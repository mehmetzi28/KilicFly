using System.Globalization;
using System.Text.RegularExpressions;

namespace KilicFly.Core;

public static class TypedNumber
{
    /// <summary>
    /// Reads a number the way people type it in English or Turkish: 1250, 1,250, 1.250 and 1 250 are all 1250, and
    /// 12.5 and 12,5 are both 12.5. A dot or comma with exactly three digits after it separates thousands.
    /// </summary>
    public static bool TryParse(string? text, out double value)
    {
        var s = (text ?? "").Trim().Replace(" ", "").Replace("\u00a0", "");
        s = Regex.IsMatch(s, @"^[+-]?[1-9]\d{0,2}([.,]\d{3})+$") ? s.Replace(",", "").Replace(".", "") : s.Replace(',', '.');
        return double.TryParse(s, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
    }

    /// <summary>Reads an amount in whole credits: 25,000 and 25.000 are both 25000, and the cents of 25000.50 are dropped.</summary>
    public static bool TryParseWhole(string? text, out long value)
    {
        value = 0;
        if (!TryParse(text, out var number) || Math.Abs(number) > 1e15) return false;
        value = (long)number;
        return true;
    }
}
