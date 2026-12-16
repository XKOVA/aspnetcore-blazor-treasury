using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using XKOVA.SDK;
using XKOVA.SDK.Models;

namespace Treasury.Infrastructure;

/// <summary>Verify exact bytes before decoding. A signed event is only a locator for a sandbox read.</summary>
public static class EventEndpoint
{
    private const int MaxBody = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 24
    };

    private static bool Identifier(string? value) => value is { Length: > 0 and <= 128 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static EventHint Parse(byte[] body, string workspace)
    {
        var e = JsonSerializer.Deserialize<WebhookEventEnvelope>(body, Json) ?? throw new JsonException();
        if (e.Id.Length is 0 or > 200 || string.IsNullOrWhiteSpace(e.Id) ||
            e.Version.Length is 0 or > 80 || e.ResourceType.Length is 0 or > 80 ||
            string.IsNullOrWhiteSpace(e.Actor.Type) || !Identifier(e.ResourceId) ||
            !DateTimeOffset.TryParseExact(e.CreatedAt, ["yyyy-MM-dd'T'HH:mm:ssK", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFK"], CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            (e.Environment.IsSet && e.Environment.Value != "sandbox"))
            throw new JsonException();
        string? Field(string field) => e.Data.TryGetValue(field, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        if (Field("workspace_id") != workspace || e.Id.Any(char.IsControl)) throw new JsonException();
        if (e.Type is not ("treasury.transfer.cancelled" or "treasury.transfer.drafted" or "treasury.transfer.executed" or
            "treasury.transfer.ready_to_execute" or "treasury.transfer.signed" or "treasury.transfer.confirmed" or "treasury.transfer.failed")
            || !e.ResourceId.StartsWith("trf_", StringComparison.Ordinal) || Field("resource_id") != e.ResourceId ||
            !Identifier(Field("treasury_wallet_id"))) throw new JsonException();
        _ = e.ReadData();
        return new(e.Id, e.Type, e.ResourceId, Field("treasury_wallet_id"));
    }

    /// <summary>Commit the event and original signed attempt before returning 202.</summary>
    public static async Task<int> Receive(HttpRequest request, byte[] secret, string workspace,
        Func<Delivery, CancellationToken, Task> accept, CancellationToken ct)
    {
        var headers = request.Headers;
        if (headers.ContainsKey("Content-Encoding") || headers.ContentType.Count != 1 ||
            !MediaTypeHeaderValue.TryParse(request.ContentType, out var media) ||
            !string.Equals(media.MediaType, "application/json", StringComparison.OrdinalIgnoreCase) ||
            media.Parameters.Count > 1 || media.Parameters.Count == 1 &&
            !string.Equals(media.CharSet?.Trim('"'), "utf-8", StringComparison.OrdinalIgnoreCase))
            return 415;
        var signatures = headers["XKOVA-Webhook-Signature"];
        if (signatures.Count != 1 || signatures[0] is not { Length: > 0 and <= 2048 } signature ||
            secret.Length == 0 || string.IsNullOrWhiteSpace(workspace)) return 401;
        if (request.ContentLength > MaxBody) return 413;
        var bytes = new byte[MaxBody + 1];
        var length = 0;
        while (length <= MaxBody)
        {
            var n = await request.Body.ReadAsync(bytes.AsMemory(length), ct);
            if (n == 0) break;
            length += n;
        }
        if (length > MaxBody) return 413;
        var body = bytes[..length];
        var now = DateTimeOffset.UtcNow;
        if (!XKOVAWebhook.VerifyWebhookSignature(body, signature, secret, now).Valid) return 401;
        EventHint hint;
        try { hint = Parse(body, workspace); }
        catch (Exception ex) when (ex is JsonException or FormatException or OverflowException or ArgumentException) { return 400; }
        try { await accept(new(hint, body, signature, now), ct); }
        catch (InvalidDataException) { return 409; }
        catch (Exception) when (!ct.IsCancellationRequested) { return 503; }
        return 202;
    }

    public static void Configure(IServiceCollection services, StaffSettings settings)
    {
        var secret = Environment.GetEnvironmentVariable("XKOVA_WEBHOOK_SECRET");
        var observer = Environment.GetEnvironmentVariable("XKOVA_WEBHOOK_OBSERVER_API_KEY");
        var tenant = Environment.GetEnvironmentVariable("XKOVA_WEBHOOK_TENANT_ID");
        if (secret == null && observer == null && tenant == null) return;
        if (string.IsNullOrWhiteSpace(secret) || secret.Trim() != secret || secret.Any(char.IsControl) ||
            !Identifier(tenant) || observer == null || !observer.StartsWith("xkv_test_", StringComparison.Ordinal) ||
            observer.Any(char.IsWhiteSpace) || observer.Any(char.IsControl) || observer == settings.Api.ApiKey ||
            observer == Environment.GetEnvironmentVariable("XKOVA_QUEUE_API_KEY") ||
            observer == Environment.GetEnvironmentVariable("XKOVA_RELAY_KEY"))
            throw new InvalidOperationException("Provide a dedicated webhook secret, sandbox observer and tenant together.");
        services.AddSingleton(_ => new EventReader(new(settings.Vault), settings, tenant!, observer, Encoding.UTF8.GetBytes(secret)));
        services.AddHostedService(sp => sp.GetRequiredService<EventReader>());
    }

    public static async Task Map(WebApplication app, CancellationToken ct)
    {
        if (app.Services.GetService<EventReader>() is not { } reader) return;
        try { await reader.Initialize(ct); }
        catch { throw new InvalidOperationException("Check the webhook database, sandbox workspace and read-only observer grants."); }
        app.MapPost("/api/webhooks/xkova", async (HttpContext ctx, CancellationToken token) =>
        {
            var size = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (size is { IsReadOnly: false }) size.MaxRequestBodySize = MaxBody;
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(TimeSpan.FromSeconds(12));
            try { return Results.StatusCode(await reader.Accept(ctx.Request, limit.Token)); }
            catch (BadHttpRequestException error) { return Results.StatusCode(error.StatusCode); }
            catch { return Results.StatusCode(503); }
        });
    }
}

/// <summary>One isolated, read-only SDK principal. No member or workforce session is involved.</summary>
internal sealed class EventReader(EventInbox inbox, StaffSettings settings, string tenant, string observer, byte[] secret)
    : BackgroundService
{
    private readonly XKOVAClient client = XKOVAClient.ForTenant(new()
    {
        ApiKey = observer,
        BaseUri = new("https://sandbox-api.xkova.com"),
        RequestTimeout = TimeSpan.FromSeconds(6)
    });
    private readonly string chain = StaffSettings.Read("XKOVA_CHAIN_REF");
    public async Task Initialize(CancellationToken ct)
    {
        var workspace = await client.Workspaces.GetWorkspaceAsync(settings.Workspace, ct);
        if (workspace == null || workspace.Id != settings.Workspace || workspace.TenantId != tenant ||
            workspace.Type != "sandbox") throw new InvalidDataException();
        await inbox.Migrate(ct);
    }

    public Task<int> Accept(HttpRequest request, CancellationToken ct) =>
        EventEndpoint.Receive(request, secret, settings.Workspace, inbox.Accept, ct);

    private async Task<Observation> Read(EventHint hint, CancellationToken ct)
    {
        var transfer = await client.Treasury.GetTreasuryTransferAsync(hint.Resource, cancellationToken: ct);
        if (transfer == null || transfer.Id != hint.Resource || transfer.TreasuryWalletId != hint.Parent ||
            transfer.Chain.Ref != chain || !transfer.Chain.IsTestnet) throw new InvalidDataException();
        return new(transfer.Id, transfer.State, transfer.ExecuteTxHash, DateTimeOffset.UtcNow);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var cleanup = DateTimeOffset.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (DateTimeOffset.UtcNow >= cleanup)
                {
                    await inbox.Purge(stoppingToken);
                    cleanup = DateTimeOffset.UtcNow.AddHours(1);
                }
                if (await inbox.Process(Read, stoppingToken)) continue;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch { Console.Error.WriteLine("Webhook worker unavailable. Check the database and observer."); }
            await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
        }
    }

    public override void Dispose()
    {
        base.Dispose();
        client.Dispose();
    }
}
