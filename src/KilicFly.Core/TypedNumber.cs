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
}
