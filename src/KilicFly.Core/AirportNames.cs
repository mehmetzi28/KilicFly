using System.Text.RegularExpressions;

namespace KilicFly.Core;

public static partial class AirportNames
{
    [GeneratedRegex(@"\s+(International\s+)?(Airport|Airfield|Aerodrome|Air Field|Airstrip)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Suffix();

    /// <summary>"Antalya International Airport" as "Antalya".</summary>
    public static string Short(string name)
    {
        var s = Suffix().Replace(name.Trim(), "").Trim();
        return s.Length > 0 ? s : name.Trim();
    }
}
