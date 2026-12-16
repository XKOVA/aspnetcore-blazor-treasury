using System.Data;
using Microsoft.Data.SqlClient;

namespace Treasury.Infrastructure;

public sealed record EventHint(string Id, string Type, string Resource, string? Parent);
public sealed record Observation(string Resource, string Status, string? Transaction, DateTimeOffset Observed);
public sealed record Delivery(EventHint Hint, byte[] Body, string Signature, DateTimeOffset VerifiedAt)
{
    public override string ToString() => "Verified delivery";
}

/// <summary>Keep every encrypted delivery. Queue a single hint per stable event identity.</summary>
public sealed class EventInbox(Vault vault)
{
    public async Task Migrate(CancellationToken ct)
    {
        using var stream = new StreamReader(typeof(EventInbox).Assembly
            .GetManifestResourceStream("Treasury.Migrations.002_events.sql")!);
        await using var db = await vault.Connect(ct);
        await using var cmd = new SqlCommand(await stream.ReadToEndAsync(ct), db);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public async Task Accept(Delivery delivery, CancellationToken ct)
    {
        var id = vault.Locator("event", delivery.Hint.Id);
        var receipt = vault.Locator("receipt", Guid.NewGuid().ToString("N"));
        await using var db = await vault.Connect(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var existing = new SqlCommand(
            "SELECT hint FROM dbo.treasury_events_v1 WITH(UPDLOCK,HOLDLOCK) WHERE locator=@id", db, tx);
        existing.Parameters.Add("@id", SqlDbType.Binary, 32).Value = id;
        var prior = await existing.ExecuteScalarAsync(ct);
        if (prior is byte[] bytes && vault.Open<EventHint>(id, bytes) != delivery.Hint)
            throw new InvalidDataException("Event identity conflict.");
        await using var save = new SqlCommand("""
            IF @fresh=1 INSERT dbo.treasury_events_v1(locator,hint) VALUES(@id,@hint);
            INSERT dbo.treasury_receipts_v1(locator,event_id,original) VALUES(@request,@id,@delivery);
            """, db, tx);
        save.Parameters.Add("@fresh", SqlDbType.Bit).Value = prior == null;
        save.Parameters.Add("@id", SqlDbType.Binary, 32).Value = id;
        save.Parameters.Add("@request", SqlDbType.Binary, 32).Value = receipt;
        save.Parameters.Add("@hint", SqlDbType.VarBinary, -1).Value = vault.Seal(id, delivery.Hint);
        save.Parameters.Add("@delivery", SqlDbType.VarBinary, -1).Value = vault.Seal(receipt, delivery);
        await save.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>One worker across instances. The transaction lock spans one bounded, read-only SDK call.
    /// A crash rolls back the claim and the cache write together. Events cannot mutate application state.</summary>
    public async Task<bool> Process(Func<EventHint, CancellationToken, Task<Observation>> read, CancellationToken ct)
    {
        await using var db = await vault.Connect(ct);
        await using var tx = (SqlTransaction)await db.BeginTransactionAsync(ct);
        await using var claim = new SqlCommand("""
            DECLARE @lock int;
            EXEC @lock=sys.sp_getapplock @Resource=N'treasury/event-reader', @LockMode='Exclusive',
                @LockOwner='Transaction', @LockTimeout=0;
            IF @lock>=0 SELECT TOP(1) locator,hint FROM dbo.treasury_events_v1 WITH(UPDLOCK)
                WHERE due<=SYSUTCDATETIME() AND retain_until>SYSUTCDATETIME() ORDER BY due,locator;
            """, db, tx);
        byte[] id, box;
        await using (var rows = await claim.ExecuteReaderAsync(ct))
        {
            if (!await rows.ReadAsync(ct)) return false;
            id = (byte[])rows[0];
            box = (byte[])rows[1];
        }

        Observation? result = null;
        var delay = 15;
        try
        {
            var hint = vault.Open<EventHint>(id, box);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(10));
            var observed = await read(hint, limit.Token);
            if (observed.Resource != hint.Resource || string.IsNullOrWhiteSpace(observed.Status))
                throw new InvalidDataException();
            result = observed;
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            if (error is XKOVA.SDK.XKOVAApiException { RetryAfterSeconds: { } seconds })
                delay = Math.Max(delay, (int)Math.Min(int.MaxValue, Math.Ceiling(seconds)));
        }

        await using var save = new SqlCommand("""
            UPDATE dbo.treasury_events_v1 SET attempts=attempts+1,observed=@ok,
                due=CASE WHEN @ok=1 OR attempts>=4 THEN NULL ELSE DATEADD(second,@delay,SYSUTCDATETIME()) END
                WHERE locator=@id;
            IF @ok=1
            BEGIN
                UPDATE dbo.treasury_observations_v1 SET payload=@value,retain_until=DATEADD(day,7,SYSUTCDATETIME())
                    WHERE locator=@resource;
                IF @@ROWCOUNT=0 INSERT dbo.treasury_observations_v1(locator,payload,retain_until)
                    VALUES(@resource,@value,DATEADD(day,7,SYSUTCDATETIME()));
            END
            """, db, tx);
        var resource = result == null ? null : vault.Locator("observation", result.Resource);
        save.Parameters.Add("@ok", SqlDbType.Bit).Value = result != null;
        save.Parameters.Add("@delay", SqlDbType.Int).Value = delay;
        save.Parameters.Add("@id", SqlDbType.Binary, 32).Value = id;
        save.Parameters.Add("@resource", SqlDbType.Binary, 32).Value = (object?)resource ?? DBNull.Value;
        save.Parameters.Add("@value", SqlDbType.VarBinary, -1).Value =
            result == null ? DBNull.Value : vault.Seal(resource!, result);
        await save.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }

    public async Task Purge(CancellationToken ct)
    {
        await using var db = await vault.Connect(ct);
        await using var cmd = new SqlCommand("""
            DELETE FROM dbo.treasury_receipts_v1 WHERE retain_until<=SYSUTCDATETIME();
            DELETE FROM dbo.treasury_observations_v1 WHERE retain_until<=SYSUTCDATETIME();
            DELETE FROM dbo.treasury_events_v1 WHERE retain_until<=SYSUTCDATETIME();
            """, db);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
