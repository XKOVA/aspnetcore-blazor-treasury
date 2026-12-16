using System.Data;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using Microsoft.Data.SqlClient;

namespace Treasury.Infrastructure;

/// <summary>One trusted database and one independent 256-bit server key per sandbox installation.</summary>
public sealed class Vault
{
    private readonly string connection;
    private readonly byte[] key;
    internal JsonSerializerOptions Json { get; }
    public Vault(string database, byte[] secret, JsonSerializerOptions json)
    {
        if (secret.Length != 32) throw new ArgumentException("Expected a 256-bit vault key.");
        key = secret.ToArray();
        Json = json;
        // Session locks must be released even on cancelled or failed work.
        connection = new SqlConnectionStringBuilder(database)
        {
            Pooling = false,
            Enlist = false,
            ConnectRetryCount = 0,
            MultipleActiveResultSets = false,
            PersistSecurityInfo = false,
            Encrypt = SqlConnectionEncryptOption.Mandatory,
            ConnectTimeout = 5,
            CommandTimeout = 15
        }.ConnectionString;
    }

    internal async Task<SqlConnection> Connect(CancellationToken token)
    {
        var db = new SqlConnection(connection);
        try { await db.OpenAsync(token); return db; }
        catch { await db.DisposeAsync(); throw; }
    }

    public async Task Migrate(CancellationToken token)
    {
        var assembly = typeof(Vault).Assembly;
        using var input = new StreamReader(assembly.GetManifestResourceStream("Treasury.Migrations.001_records.sql")!);
        await using var db = await Connect(token);
        await using var migration = new SqlCommand(await input.ReadToEndAsync(token), db);
        await migration.ExecuteNonQueryAsync(token);
    }

    public async Task<int> PurgeExpired(CancellationToken token)
    {
        await using var db = await Connect(token);
        await using var purge = new SqlCommand("DELETE FROM dbo.treasury_records_v1 WHERE retain_until <= SYSUTCDATETIME()", db);
        return await purge.ExecuteNonQueryAsync(token);
    }

    internal byte[] Locator(string bucket, string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"treasury/v1\0{bucket}\0{id}"));
    }

    internal byte[] Seal<T>(byte[] locator, T value)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        try
        {
            var box = new byte[28 + data.Length];
            RandomNumberGenerator.Fill(box.AsSpan(0, 12));
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(box.AsSpan(0, 12), data, box.AsSpan(28), box.AsSpan(12, 16), locator);
            return box;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal T Open<T>(byte[] locator, byte[] box)
    {
        var data = new byte[box.Length - 28];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(box.AsSpan(0, 12), box.AsSpan(28), box.AsSpan(12, 16), data, locator);
            return JsonSerializer.Deserialize<T>(data, Json) ?? throw new JsonException();
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

/// <summary>Serialize a full SDK callback across processes. Every successful statement commits
/// independently, including proof checkpoints before a later network failure.</summary>
public class RecordStore<T>(Vault vault, string bucket, Func<T, DateTimeOffset> expiry) where T : class
{
    private readonly AsyncLocal<SqlConnection?> current = new();
    public async Task<TResult> RunExclusiveAsync<TResult>(string reference, Func<CancellationToken, Task<TResult>> work, CancellationToken token = default)
    {
        var locator = vault.Locator(bucket, reference);
        await using var db = await vault.Connect(token);
        // A reconnect could silently lose this session-owned lock. Disable retry and pooling.
        await using var acquire = new SqlCommand("""
            DECLARE @result int;
            EXEC @result = sys.sp_getapplock @Resource=@name, @LockMode='Exclusive',
                @LockOwner='Session', @LockTimeout=10000;
            SELECT @result;
            """, db);
        acquire.Parameters.Add("@name", SqlDbType.NVarChar, 255).Value = "wallet/" + Convert.ToHexString(locator);
        if (await acquire.ExecuteScalarAsync(token) is not int result || result < 0)
            throw new TimeoutException("Another request holds this operation.");
        var previous = current.Value;
        current.Value = db;
        try { return await work(token); }
        finally { current.Value = previous; }
    }

    public async Task<T?> GetAsync(string reference, CancellationToken token = default)
    {
        var locator = vault.Locator(bucket, reference);
        await using var owned = current.Value is null ? await vault.Connect(token) : null;
        await using var cmd = new SqlCommand("SELECT payload FROM dbo.treasury_records_v1 WHERE bucket=@bucket AND locator=@locator", current.Value ?? owned);
        cmd.Parameters.Add("@bucket", SqlDbType.VarChar, 48).Value = bucket;
        cmd.Parameters.Add("@locator", SqlDbType.Binary, 32).Value = locator;
        var box = await cmd.ExecuteScalarAsync(token);
        return box is byte[] bytes ? vault.Open<T>(locator, bytes) : null;
    }

    public Task PutAsync(string reference, T record, CancellationToken token = default) =>
        Write("INSERT INTO dbo.treasury_records_v1(bucket,locator,payload,retain_until) VALUES(@bucket,@locator,@payload,@retain)", reference, record, token);
    public Task ReplaceAsync(string reference, T record, CancellationToken token = default) =>
        Write("UPDATE dbo.treasury_records_v1 SET payload=@payload,retain_until=@retain WHERE bucket=@bucket AND locator=@locator", reference, record, token);
    public Task DeleteAsync(string reference, CancellationToken token = default) =>
        Write("DELETE FROM dbo.treasury_records_v1 WHERE bucket=@bucket AND locator=@locator", reference, null, token);

    private async Task Write(string sql, string reference, T? record, CancellationToken token)
    {
        var locator = vault.Locator(bucket, reference);
        await using var owned = current.Value is null ? await vault.Connect(token) : null;
        await using var cmd = new SqlCommand(sql, current.Value ?? owned);
        cmd.Parameters.Add("@bucket", SqlDbType.VarChar, 48).Value = bucket;
        cmd.Parameters.Add("@locator", SqlDbType.Binary, 32).Value = locator;
        if (record is not null)
        {
            cmd.Parameters.Add("@payload", SqlDbType.VarBinary, -1).Value = vault.Seal(locator, record);
            cmd.Parameters.Add("@retain", SqlDbType.DateTime2).Value = expiry(record).UtcDateTime;
        }
        if (await cmd.ExecuteNonQueryAsync(token) != 1 && record is not null)
            throw new InvalidOperationException("Record is no longer available.");
    }
}
