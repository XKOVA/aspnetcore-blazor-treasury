using System.Text.Json;
using XKOVA.SDK.Models;
using Treasury.Infrastructure;
using Treasury.Domain;

internal static class SafeTests
{
    public static void Run(Action<bool, string> check)
    {
        // Independent viem hashTypedData vector. Its value exceeds the exact range of a double.
        const string body = """{"primaryType":"SafeTx","types":{"SafeTx":[{"name":"to","type":"address"},{"name":"value","type":"uint256"},{"name":"data","type":"bytes"},{"name":"operation","type":"uint8"},{"name":"safeTxGas","type":"uint256"},{"name":"baseGas","type":"uint256"},{"name":"gasPrice","type":"uint256"},{"name":"gasToken","type":"address"},{"name":"refundReceiver","type":"address"},{"name":"nonce","type":"uint256"}]},"domain":{"chainId":43113,"verifyingContract":"0x1111111111111111111111111111111111111111"},"message":{"to":"0x2222222222222222222222222222222222222222","value":"90071992547409931234","data":"0xabcdef","operation":0,"safeTxGas":"0","baseGas":"0","gasPrice":"0","gasToken":"0x0000000000000000000000000000000000000000","refundReceiver":"0x0000000000000000000000000000000000000000","nonce":"14"}}""";
        const string expected = "0x7904652880cc0824f6d5564506f7d65814b789085f1f28d631361fffa731b36e";
        const string safe = "0x1111111111111111111111111111111111111111";
        var options = new JsonSerializerOptions();
        options.Converters.Add(new XKOVABigIntegerConverter());
        SafeEip712TypedData Parse(string json) => JsonSerializer.Deserialize<SafeEip712TypedData>(json, options)!;
        var data = Parse(body);
        check(SafeReview.Hash(data, safe, "43113", "14") == expected, "Safe EIP712 cross implementation");
        void Refuse(Action fn, string name)
        {
            try { fn(); } catch (WalletError) { check(true, name); return; }
            throw new Exception(name);
        }
        Refuse(() => SafeReview.Hash(data, safe, "1", "14"), "wrong chain");
        Refuse(() => SafeReview.Hash(data, safe, "43113", "15"), "wrong nonce");
        Refuse(() => SafeReview.Hash(data, data.Message.To, "43113", "14"), "wrong Safe");
        Refuse(() => SafeReview.Signing("test", null, Parse(body.Replace("abcdef", "abcdee")), safe, "43113", "14", expected), "modified calldata");
        Refuse(() => SafeReview.Signing("test", null, Parse(body.Replace("931234", "931235")), safe, "43113", "14", expected), "one base unit changed");
    }
}
