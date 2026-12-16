using Nethereum.ABI.EIP712;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.RegularExpressions;
using XKOVA.SDK.Models;
using Treasury.Domain;
namespace Treasury.Infrastructure;

/// <summary>Recover the exact Safe transaction digest from the SDK model. Never use a browser-supplied digest.</summary>
public static class SafeReview
{
    private static readonly string[] Names = ["to", "value", "data", "operation", "safeTxGas", "baseGas", "gasPrice", "gasToken", "refundReceiver", "nonce"];
    private static readonly string[] Types = ["address", "uint256", "bytes", "uint8", "uint256", "uint256", "uint256", "address", "address", "uint256"];
    public static string Address(string? value) => value != null && Regex.IsMatch(value, @"\A0x[0-9a-fA-F]{40}\z") && !value[2..].All(c => c == '0') ?
        value : throw new WalletError("Check the EVM address.");
    private static BigInteger Uint(string text)
    {
        if (text.Length is < 1 or > 78 || !BigInteger.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ||
            number.ToString(CultureInfo.InvariantCulture) != text || number >= BigInteger.One << 256) throw new WalletError("Invalid unsigned Safe value.");
        return number;
    }

    public static string Hash(SafeEip712TypedData data, string expectedSafe, string chain, string nonce)
    {
        var domain = data.Domain;
        var msg = data.Message;
        if (data.PrimaryType != "SafeTx" || !data.Types.SafeTx.IsSet ||
            !data.Types.SafeTx.Value.Select(f => f.Name.Value).SequenceEqual(Names) ||
            !data.Types.SafeTx.Value.Select(f => f.Type.Value).SequenceEqual(Types) ||
            !Address(domain.VerifyingContract).Equals(Address(expectedSafe), StringComparison.OrdinalIgnoreCase) ||
            domain.ChainId != Uint(chain) || domain.ChainId < 1 || msg.Nonce != nonce ||
            msg.Operation < 0 || msg.Operation > 1 || msg.AdditionalProperties?.Count > 0 || domain.AdditionalProperties?.Count > 0)
            throw new WalletError("Refusing an unexpected typed transaction, network, nonce or Safe.");
        var domainFields = new[] { new { name = "chainId", type = "uint256" }, new { name = "verifyingContract", type = "address" } };
        if (data.Types.EIP712Domain.IsSet && !data.Types.EIP712Domain.Value.Select(f => (f.Name.Value, f.Type.Value)).SequenceEqual(domainFields.Select(f => (f.name, f.type))))
            throw new WalletError("Unexpected Safe domain types.");
        var options = new JsonSerializerOptions();
        options.Converters.Add(new XKOVABigIntegerConverter());
        var typed = new
        {
            primaryType = "SafeTx",
            types = new { EIP712Domain = domainFields, SafeTx = Names.Select((name, i) => new { name, type = Types[i] }) },
            domain = new { chainId = domain.ChainId, verifyingContract = domain.VerifyingContract },
            message = new
            {
                to = msg.To,
                value = Uint(msg.Value),
                data = msg.Data,
                operation = (int)msg.Operation,
                safeTxGas = Uint(msg.SafeTxGas),
                baseGas = Uint(msg.BaseGas),
                gasPrice = Uint(msg.GasPrice),
                gasToken = msg.GasToken,
                refundReceiver = msg.RefundReceiver,
                nonce = Uint(msg.Nonce)
            }
        };
        return "0x" + Convert.ToHexStringLower(Eip712TypedDataEncoder.Current.EncodeAndHashTypedData(JsonSerializer.Serialize(typed, options)));
    }

    public static WorkforceWalletSigningRequest Signing(string id, string? tokenId, SafeEip712TypedData data, string safe,
        string chain, string nonce, string digest)
    {
        if (!Hash(data, safe, chain, nonce).Equals(digest, StringComparison.OrdinalIgnoreCase)) throw new WalletError("Safe digest mismatch.");
        var msg = data.Message;
        return new()
        {
            Purpose = tokenId == null ? "treasury" : "rwa_tokenization",
            ResourceType = tokenId == null ? "treasury_transfer" : "tokenization_operation",
            ResourceId = new(JsonSerializer.SerializeToElement(id)),
            Action = "sign",
            ExpectedSafeTxHash = digest,
            ExpectedSafeNonce = nonce,
            TokenId = tokenId == null ? default(Optional<string>) : new Optional<string>(tokenId),
            Review = new()
            {
                Domain = new() { ChainId = data.Domain.ChainId, VerifyingContract = data.Domain.VerifyingContract },
                Message = new()
                {
                    To = msg.To,
                    Value = msg.Value,
                    Data = msg.Data,
                    Operation = msg.Operation,
                    SafeTxGas = msg.SafeTxGas,
                    BaseGas = msg.BaseGas,
                    GasPrice = msg.GasPrice,
                    GasToken = msg.GasToken,
                    RefundReceiver = msg.RefundReceiver,
                    Nonce = msg.Nonce
                }
            }
        };
    }
}
