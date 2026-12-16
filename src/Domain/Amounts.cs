using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Treasury.Domain;

public sealed class WalletError(string message, int status = 409) : Exception(message)
{
    public int Status { get; } = status;
}

public static partial class Amounts
{
    [GeneratedRegex(@"\A(0|[1-9][0-9]*)(?:\.([0-9]+))?\z", RegexOptions.CultureInvariant)]
    private static partial Regex DecimalText();

    /// <summary>Use the selected asset's precision. Never round excess nonzero digits.</summary>
    public static BigInteger Units(string? input, int decimals, bool allowZero = false)
    {
        if (decimals is < 0 or > 77 || input is null || input.Length is < 1 or > 160)
            throw new WalletError("Enter an amount in decimal notation.", 400);
        var match = DecimalText().Match(input);
        var fraction = match.Groups[2].Value.TrimEnd('0');
        if (!match.Success || fraction.Length > decimals)
            throw new WalletError($"Enter a decimal amount with up to {decimals} fractional digits.", 400);
        var units = BigInteger.Parse(match.Groups[1].Value + fraction.PadRight(decimals, '0'), CultureInfo.InvariantCulture);
        if ((!allowZero && units.IsZero) || units >= BigInteger.One << 256)
            throw new WalletError("Enter a positive amount within the asset limit.", 400);
        return units;
    }

    public static string Text(BigInteger units, int decimals)
    {
        if (decimals is < 0 or > 77 || units.Sign < 0) throw new ArgumentOutOfRangeException(nameof(units));
        var text = units.ToString(CultureInfo.InvariantCulture).PadLeft(decimals + 1, '0');
        return decimals == 0 ? text : text.Insert(text.Length - decimals, ".").TrimEnd('0').TrimEnd('.');
    }
}
