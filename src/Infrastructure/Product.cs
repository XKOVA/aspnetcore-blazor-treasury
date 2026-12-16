using System.Text.Json;
using System.Globalization;
using XKOVA.SDK;
using XKOVA.SDK.Models;
using XKOVA.SDK.WorkforceBff;
using Treasury.Domain;
using Bound = XKOVA.SDK.WorkforceBff.ResolvedWorkforceResources<Treasury.Infrastructure.StaffBinding>;
namespace Treasury.Infrastructure;

public sealed partial class Product
{
    private readonly string chain = StaffSettings.Read("XKOVA_CHAIN_REF");
    private readonly string queueKey = StaffSettings.Read("XKOVA_QUEUE_API_KEY");
    private static WalletError Changed() => new("Check the latest operation, signer, network and assignment before continuing.");
    private static bool Same(string? left, string? right) => left != null && left.Equals(right, StringComparison.OrdinalIgnoreCase);
    private bool Network(ChainDescriptor value) => value.Ref == chain && value.Kind == "evm" && value.IsTestnet;
    private static string Identity(Command input) => input.Reference is { Length: > 0 and <= 80 } id &&
        id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') ? id : throw Changed();
    public string Describe(Command cmd) => string.Join(" · ", new[]{cmd.Action,cmd.Detail,"network "+chain,cmd.Amount,cmd.Target,cmd.Reference,
        cmd.Nonce==null?null:"nonce "+cmd.Nonce,cmd.Digest}.Where(v => v != null));

    private async Task<SafeQueue> Queue(string address, string chainId, CancellationToken ct)
    {
        if (!queueKey.StartsWith("xkv_test_", StringComparison.Ordinal)) throw Changed();
        using var tenant = XKOVAClient.ForTenant(new()
        {
            ApiKey = queueKey,
            BaseUri = new("https://sandbox-api.xkova.com"),
            TenantOnly = true,
            RequestTimeout = TimeSpan.FromSeconds(15)
        });
        var result = await tenant.Tokenization.GetSafeQueueAsync(SafeReview.Address(address), new() { ChainId = chainId }, ct);
        if (result == null || !Same(result.SafeAddress, address) || result.ChainId != chainId) throw Changed();
        return result;
    }

    private static void QueueItems(List<string> items, SafeQueue queue)
    {
        items.Add($"Safe {queue.SafeAddress} · next nonce {queue.NextSafeNonce}");
        if (queue.Truncated) items.Add("Incomplete queue. Check outstanding work in the Console.");
        items.AddRange(queue.Transfers.Select(t => $"{t.TransferId} · nonce {t.SafeNonce} · {t.State}" + (t.Blocking ? " · blocking" : "")));
        items.AddRange(queue.Operations.Select(o => $"{o.OperationId} · nonce {o.SafeNonce} · {o.Status}" + (o.Blocking ? " · blocking" : "")));
    }

    private static async Task<string?> Owner(Bound bound, CancellationToken ct)
    {
        var list = await bound.Resources.Wallets.ListAsync(ct);
        if (list == null || !list.Data.IsSet || list.Data.Value.Any(w => w.StaffId != bound.Session.Material.Session.StaffId)) throw Changed();
        if (list.Data.Value.Count == 0) return null;
        var active = list.Data.Value.Where(w => w.State == "active").ToArray();
        if (active.Length != 1) throw new WalletError("Check staff wallet provisioning before signing.");
        return SafeReview.Address(active[0].Address);
    }

    public async Task<Command> Freeze(Bound bound, Command input, CancellationToken ct)
    {
        if (input.Action == "provision" && await Owner(bound, ct) == null)
            return new("provision", input.Version, Detail: "Create current staff wallet");
        if (input.Action is "register" or "signature" or "provision") throw Changed();
        return (await Prepare(bound, input, ct)).Review;
    }

    public async Task Validate(Bound bound, Command input, CancellationToken ct)
    {
        if (input.HostedId != null)
        {
            if (input.Action is not ("register" or "signature") ||
                (await bound.Resources.Wallets.HostedStatusAsync(input.HostedId, ct))?.Status != "signed") throw Changed();
            input = input with { Action = input.Action == "register" ? "provision" : "sign", HostedId = null };
            if (input.Action == "provision") return;
        }
        if (input != await Freeze(bound, input, ct)) throw Changed();
    }

    public async Task<Outcome> Send(Bound bound, Bound writer, Command input, XKOVAMutationOptions options, CancellationToken ct)
    {
        var wallets = writer.Resources.Wallets;
        switch (input.Action)
        {
            case "provision":
                return new("Complete wallet setup.", Launch: await wallets.ProvisionAsync(options, ct) ?? throw Changed());
            case "register":
                var wallet = await wallets.RegisterAsync(new() { HostedActionId = input.HostedId! }, options, ct);
                if (wallet == null || wallet.StaffId != bound.Session.Material.Session.StaffId) throw Changed();
                return new("Wallet state · " + wallet.State, wallet.Id);
            case "sign":
                var check = await Prepare(bound, input, ct);
                if (check.Review != input || check.Signing == null) throw Changed();
                return new("Review the exact transaction with the hosted signer.", input.Reference,
                    await wallets.SigningBootstrapAsync(check.Signing, options, ct) ?? throw Changed());
            case "signature":
                var result = await wallets.CompleteHostedSignatureAsync(new() { HostedActionId = input.HostedId! }, options, ct);
                return new("Hosted signing · " + (result ?? throw Changed()).Status + ". Refresh the operation for its outcome.", input.Reference);
            default: return await Dispatch(bound, writer, input, options, ct);
        }
    }
}
