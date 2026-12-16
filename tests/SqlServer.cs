using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Treasury.Infrastructure;

internal static class SqlServer
{
    public static async Task Run(string database, Action<bool, string> check)
    {
        var config = new SqlConnectionStringBuilder(database);
        if (config.InitialCatalog != "treasury_tests" || string.IsNullOrWhiteSpace(config.DataSource))
            throw new InvalidOperationException("Use a disposable treasury_tests database.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(40));
        var ct = timeout.Token;
        var key = RandomNumberGenerator.GetBytes(32);
        var vault = new Vault(database, key, new JsonSerializerOptions());
        await vault.Migrate(ct);
        await vault.Migrate(ct);
        await EventTests.Sql(vault, ct, check);
        var scope = Guid.NewGuid().ToString("N");
        var work = new Work("unique-key", new("sign", "1"), "staff-a", "session-a", DateTimeOffset.UtcNow, "Review");
        RecordStore<Window> Store(byte[] secret) => new(new Vault(database, secret, new JsonSerializerOptions()), "window", _ => DateTimeOffset.MaxValue);
        var one = Store(key);
        var two = Store(key);
        await one.PutAsync(scope, new("a", work), ct);
        try
        {
            check((await two.GetAsync(scope, ct))?.Work == work, "independent reader restores exact work");
            check(await Store(RandomNumberGenerator.GetBytes(32)).GetAsync(scope, ct) is null, "wrong key cannot locate row");
            var locator = HMACSHA256.HashData(key, System.Text.Encoding.UTF8.GetBytes("treasury/v1\0window\0" + scope));
            var raw = new SqlConnectionStringBuilder(database) { Pooling = false };
            await using var connection = new SqlConnection(raw.ConnectionString);
            await connection.OpenAsync(ct);
            await using var edit = new SqlCommand("UPDATE dbo.treasury_records_v1 SET payload=0x00 + payload WHERE bucket='window' AND locator=@id", connection);
            edit.Parameters.Add("@id", System.Data.SqlDbType.Binary, 32).Value = locator;
            check(await edit.ExecuteNonQueryAsync(ct) == 1, "tamper with only this test row");
            try { await two.GetAsync(scope, ct); throw new Exception("tampering accepted"); }
            catch (CryptographicException) { check(true, "tampered ciphertext rejected"); }
            await one.ReplaceAsync(scope, new("a", work), ct);
            try { await two.PutAsync(scope, new("b", null), ct); throw new Exception("overwritten"); }
            catch (SqlException ex) when (ex.Number is 2601 or 2627) { check(true, "create cannot overwrite"); }
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var original = one.RunExclusiveAsync<bool>(scope, async cancel =>
            {
                await one.ReplaceAsync(scope, new("c", work with { Phase = "Unknown" }), cancel);
                entered.SetResult();
                await release.Task.WaitAsync(cancel);
                throw new Interrupted();
            }, ct);
            await entered.Task.WaitAsync(ct);
            var contender = two.RunExclusiveAsync(scope, cancel => two.GetAsync(scope, cancel), ct);
            try
            {
                check((await Store(key).GetAsync(scope, ct))?.Work?.Phase == "Unknown" && !contender.IsCompleted,
                    "durable checkpoint while locked");
            }
            finally { release.SetResult(); }
            try { await original; throw new Exception("failure swallowed"); }
            catch (Interrupted) { check(true, "dispatch interruption propagated"); }
            check((await contender)?.Work == work with { Phase = "Unknown" }, "reconnect retains uncertain work and key");
        }
        finally { await one.DeleteAsync(scope, CancellationToken.None); }
    }
    private sealed class Interrupted : Exception;
}
