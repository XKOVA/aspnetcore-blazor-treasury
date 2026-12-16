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
    private readonly string walletId = StaffSettings.Read("XKOVA_TREASURY_WALLET");
    private readonly string assetId = StaffSettings.Read("XKOVA_ASSET_ID");

    private async Task<(TreasuryWallet Wallet, TreasuryAsset Asset)> Catalog(Bound bound, CancellationToken ct)
    {
        var human = bound.Session.Material.Session;
        if (!human.ResourceGrants.TreasuryWalletIds.Contains(walletId)) throw Changed();
        var resource = bound.Resources.Treasury;
        var wallet = await resource.GetTreasuryWalletAsync(walletId, ct);
        if (wallet == null || wallet.Id != walletId || wallet.TenantId != human.TenantId || !Network(wallet.Chain) || wallet.State != "active") throw Changed();
        var assets = await resource.ListTreasuryAssetsAsync(new() { ChainId = wallet.ChainId }, ct);
        if (assets == null || !assets.Data.IsSet) throw Changed();
        var asset = assets.Data.Value.SingleOrDefault(a => a.Id.Json.GetString() == assetId && a.IsStable && a.ChainId == wallet.ChainId) ?? throw Changed();
        SafeReview.Address(asset.TokenAddress);
        SafeReview.Address(wallet.Address);
        return (wallet, asset);
    }

    private async Task<TreasuryTransferList> Transfers(Bound bound, CancellationToken ct)
    {
        var list = await bound.Resources.Treasury.ListTreasuryTransfersAsync(walletId, new() { Limit = new System.Numerics.BigInteger(100) }, ct);
        if (list == null || list.Data.Any(t => t.TreasuryWalletId != walletId || !Network(t.Chain))) throw Changed();
        return list;
    }

    public async Task<(string[] Items, Step[] Actions)> Read(Bound bound, CancellationToken ct)
    {
        var (wallet, asset) = await Catalog(bound, ct);
        var list = await Transfers(bound, ct);
        var items = new List<string> { $"{wallet.Name} · {asset.Symbol} · {asset.Decimals} decimals · threshold {wallet.Threshold}" };
        QueueItems(items, await Queue(wallet.Address, wallet.ChainId, ct));
        items.AddRange(list.Data.Select(t => $"{t.Id} · {t.State} · {t.Signatures.Count}/{t.Threshold} signatures · {t.ExecuteTxHash}"));
        return (items.ToArray(), [new("draft","Review Transfer"),new("sign","Review Signature"),new("execute","Review Execution"),
             new("cancel","Review Cancellation",true),new("provision","Set Up Staff Wallet",true)]);
    }

    private static string Units(string? amount, TreasuryAsset asset) => Amounts.Units(amount, (int)asset.Decimals).ToString(CultureInfo.InvariantCulture);
    private async Task<(Command Review, WorkforceWalletSigningRequest? Signing)> Prepare(Bound bound, Command input, CancellationToken ct)
    {
        var (wallet, asset) = await Catalog(bound, ct);
        var detail = $"{walletId} · {wallet.Address} · {asset.Symbol} · {asset.TokenAddress} · {assetId}";
        if (input.Action == "draft")
        {
            var list = await Transfers(bound, ct);
            if (list.HasMore || list.Data.Any(t => !Lifecycles.IsTerminal("TreasuryTransferState", t.State))) throw Changed();
            var amount = Amounts.Text(Amounts.Units(input.Amount, (int)asset.Decimals), (int)asset.Decimals);
            return (new("draft", input.Version, Amount: amount, Target: SafeReview.Address(input.Target), Detail: detail + " · " + asset.Decimals + " decimals"), null);
        }
        var id = Identity(input);
        var t = await bound.Resources.Treasury.GetTreasuryTransferAsync(id, cancellationToken: ct);
        if (t == null || t.Id != id || t.TreasuryWalletId != walletId || !Network(t.Chain) || !Same(t.AssetTokenAddress, asset.TokenAddress) ||
            t.Amount == null || t.Threshold != wallet.Threshold) throw Changed();
        var review = new Command(input.Action, input.Version, Amount: t.Amount + " base units", Target: SafeReview.Address(t.ToAddress), Reference: t.Id,
            Digest: t.SafeTxHash, Nonce: t.SafeNonce, Detail: detail + " · " + t.State + " · threshold " + t.Threshold);
        if (input.Action == "execute" && t.ThresholdMet && t.State == "ready_to_execute") return (review, null);
        if (t.State is not ("drafted" or "partially_signed")) throw Changed();
        if (input.Action == "cancel") return (review, null);
        var staff = bound.Session.Material.Session.StaffId;
        if (input.Action != "sign" || !t.SigningContext.IsSet || t.SigningContext.Value is not { } context ||
            !context.SignersPending.Contains(staff) || context.SignersSigned.Contains(staff) || await Owner(bound, ct) == null) throw Changed();
        return (review, SafeReview.Signing(id, null, context.Eip712TypedData, wallet.Address, chain, t.SafeNonce, t.SafeTxHash));
    }

    private async Task<Outcome> Dispatch(Bound bound, Bound writer, Command input, XKOVAMutationOptions options, CancellationToken ct)
    {
        var api = writer.Resources.Treasury;
        var (_, asset) = await Catalog(bound, ct);
        var response = input.Action switch
        {
            "draft" => await api.DraftTreasuryTransferAsync(walletId, new() { To = input.Target!, AssetId = new CreateTreasuryTransferRequestAssetId(JsonSerializer.SerializeToElement(assetId)), Amount = Units(input.Amount, asset) }, options: options, cancellationToken: ct),
            "execute" => await api.ExecuteTreasuryTransferAsync(Identity(input), options: options, cancellationToken: ct),
            "cancel" => await api.CancelTreasuryTransferAsync(Identity(input), options: options, cancellationToken: ct),
            _ => throw Changed()
        };
        if (response == null || response.TreasuryWalletId != walletId || !Network(response.Chain) ||
            !Same(response.ToAddress, input.Target) || !Same(response.AssetTokenAddress, asset.TokenAddress) ||
            (input.Action == "draft" ? response.Amount != Units(input.Amount, asset) : response.Id != input.Reference || response.SafeTxHash != input.Digest)) throw Changed();
        return new("Transfer · " + response.State + ". Refresh for settlement.", response.Id);
    }
}
