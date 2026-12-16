using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.SqlClient;
using Treasury.Infrastructure;
using XKOVA.SDK;

internal static class EventTests
{
    private const string Body = """
        { "id":"evt_preview","type":"treasury.transfer.ready_to_execute","version":"1","created_at":"2026-01-01T01:02:03Z",
          "environment":"sandbox","resource_type":"treasury_transfer","resource_id":"trf_sample",
          "actor":{"type":"system"},"data":{"workspace_id":"ws_preview","resource_id":"trf_sample","treasury_wallet_id":"tw_sample"} }
        """;

    private static string Signature(string raw, byte[] secret, int skew = 0)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + skew;
        var signed = Encoding.UTF8.GetBytes($"{t}.{raw}");
        return $"t={t},v1={Convert.ToHexStringLower(HMACSHA256.HashData(secret, signed))}";
    }

    public static async Task Run(Action<bool, string> check)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var saved = new List<Delivery>();
        Task Accept(Delivery d, CancellationToken ct) { saved.Add(d); return Task.CompletedTask; }
        Task<int> Send(string raw = Body, Action<HttpRequest>? modify = null,
            Func<Delivery, CancellationToken, Task>? store = null)
        {
            var request = new DefaultHttpContext().Request;
            request.ContentType = "application/json; charset=utf-8";
            request.Body = new MemoryStream(Encoding.UTF8.GetBytes(raw));
            request.Headers["XKOVA-Webhook-Signature"] = Signature(raw, key);
            modify?.Invoke(request);
            return EventEndpoint.Receive(request, key, "ws_preview", store ?? Accept, CancellationToken.None);
        }

        check(await Send() == 202 && saved.Count == 1 && saved[0].Body.SequenceEqual(Encoding.UTF8.GetBytes(Body)),
            "webhook stores the exact signed body");
        check(await Send(Body.Replace("{ ", "{")) == 202 && saved[0].Hint == saved[1].Hint,
            "independently verified whitespace replay preserves identity");
        check(await Send(modify: r => r.Body = new MemoryStream(Encoding.UTF8.GetBytes(Body.Trim() + " "))) == 401,
            "changed raw bytes refused");
        check(await Send(modify: r => r.Headers["XKOVA-Webhook-Signature"] = Signature(Body, key, -301)) == 401,
            "expired delivery refused");
        check(await Send(modify: r => r.Headers.Append("XKOVA-Webhook-Signature", Signature(Body, key))) == 401,
            "duplicate signature headers refused");
        check(await Send(modify: r => r.Headers.Append("Content-Type", "application/json")) == 415, "duplicate content type refused");
        check(await Send(modify: r => r.Headers.ContentEncoding = "gzip") == 415, "compressed delivery refused");
        check(await Send(new string(' ', 65537)) == 413, "chunked delivery bounded");
        check(await Send(Body.Replace("sandbox", "production")) == 400, "production event refused");
        check(await Send(Body.Replace("ws_preview", "ws_other")) == 400, "other workspace refused");
        check(await Send(Body.Replace("evt_preview", "evt_preview\",\"id\":\"evt_other")) == 400, "duplicate JSON key refused");
        check(await Send(Body.Replace("treasury.transfer.ready_to_execute", "unrelated.event")) == 400, "unsubscribed event refused");
        check(await Send(Body.Replace("\"resource_type\":\"treasury_transfer\",\"resource_id\":\"trf_sample\"", "\"resource_type\":\"treasury_transfer\",\"resource_id\":\"other\"")) == 400, "changed resource refused");
        check(saved.Count == 2, "invalid deliveries never persisted");
        check(await Send(store: (_, _) => throw new IOException()) == 503, "failed commit is never acknowledged");
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = Send(store: (_, _) => committed.Task);
        check(!pending.IsCompleted, "acknowledgment waits for commit");
        committed.SetResult();
        check(await pending == 202, "accepted only after durable commit");
    }

    public static async Task Sql(Vault vault, CancellationToken ct, Action<bool, string> check)
    {
        var inbox = new EventInbox(vault);
        await inbox.Migrate(ct);
        await inbox.Migrate(ct);
        var key = RandomNumberGenerator.GetBytes(32);
        var id = Guid.NewGuid().ToString("N");
        var raw = Body.Replace("evt_preview", id);
        var hint = new EventHint(id, "treasury.transfer.ready_to_execute", "trf_sample", "tw_sample");
        var delivery = new Delivery(hint, Encoding.UTF8.GetBytes(raw), Signature(raw, key), DateTimeOffset.UtcNow);
        var locator = vault.Locator("event", id);
        await Task.WhenAll(inbox.Accept(delivery, ct), new EventInbox(vault).Accept(delivery, ct));
        await using var db = await vault.Connect(ct);
        async Task<int> Query(string sql)
        {
            await using var cmd = new SqlCommand(sql, db);
            cmd.Parameters.AddWithValue("@id", locator);
            return (int)(await cmd.ExecuteScalarAsync(ct))!;
        }
        check(await Query("SELECT COUNT(*) FROM dbo.treasury_events_v1 WHERE locator=@id") == 1, "one event after concurrent retries");
        check(await Query("SELECT COUNT(*) FROM dbo.treasury_receipts_v1 WHERE event_id=@id") == 2, "one original per accepted attempt");
        await using (var cmd = new SqlCommand("SELECT locator,original FROM dbo.treasury_receipts_v1 WHERE event_id=@id", db))
        {
            cmd.Parameters.AddWithValue("@id", locator);
            await using var rows = await cmd.ExecuteReaderAsync(ct);
            if (!await rows.ReadAsync(ct)) throw new Exception();
            var box = (byte[])rows[1];
            var opened = vault.Open<Delivery>((byte[])rows[0], box);
            check(!Encoding.UTF8.GetString(box).Contains(delivery.Signature) &&
                XKOVAWebhook.VerifyWebhookSignature(opened.Body, opened.Signature, key, opened.VerifiedAt).Valid,
                "encrypted original re-verifies at receipt time");
        }
        try
        {
            await inbox.Accept(delivery with { Hint = hint with { Resource = "other" } }, ct);
            throw new Exception("Conflicting event accepted");
        }
        catch (InvalidDataException) { check(true, "conflicting resource rejected"); }

        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = inbox.Process(async (e, token) =>
        {
            held.SetResult();
            await resume.Task.WaitAsync(token);
            return new(e.Resource, "read-from-sdk", null, DateTimeOffset.UtcNow);
        }, ct);
        await held.Task.WaitAsync(ct);
        try { check(!await inbox.Process((_, _) => throw new Exception(), ct), "parallel worker cannot overtake read"); }
        finally { resume.SetResult(); }
        check(await active && await Query("SELECT COUNT(*) FROM dbo.treasury_events_v1 WHERE locator=@id AND observed=1") == 1,
            "authoritative observation and event checkpoint commit together");
        await inbox.Accept(delivery, ct);
        check(!await inbox.Process((_, _) => throw new Exception(), ct), "completed event replay stays complete");

        var retryId = Guid.NewGuid().ToString("N");
        var retryRaw = Body.Replace("evt_preview", retryId);
        await inbox.Accept(new(hint with { Id = retryId }, Encoding.UTF8.GetBytes(retryRaw), Signature(retryRaw, key), DateTimeOffset.UtcNow), ct);
        locator = vault.Locator("event", retryId);
        for (int i = 0; i < 5; i++)
        {
            if (!await inbox.Process((_, _) => throw new IOException(), ct)) throw new Exception("Missing due retry");
            if (i < 4) await Query("UPDATE dbo.treasury_events_v1 SET due=SYSUTCDATETIME() WHERE locator=@id; SELECT 1;");
        }
        check(await Query("SELECT COUNT(*) FROM dbo.treasury_events_v1 WHERE locator=@id AND observed=0 AND attempts=5 AND due IS NULL") == 1,
            "five failed reads are set aside");
        await Query("UPDATE dbo.treasury_receipts_v1 SET retain_until=SYSUTCDATETIME() WHERE event_id=@id; SELECT 1;");
        await inbox.Purge(ct);
        check(await Query("SELECT COUNT(*) FROM dbo.treasury_receipts_v1 WHERE event_id=@id") == 0 &&
            await Query("SELECT COUNT(*) FROM dbo.treasury_events_v1 WHERE locator=@id") == 1,
            "expired original removed independently of event identity");
    }
}
