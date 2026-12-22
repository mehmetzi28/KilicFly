using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace KilicFly.Core.Connector;

/// <summary>One enroute point. Kind is the .PLN type: VOR, NDB, Intersection, Airport or User.</summary>
public sealed record PlanRouteLeg(string Ident, string Kind, double Lat, double Lon, string Airway);

/// <summary>A flight plan as the MSFS tablet connector takes it. Read from a .PLN file, so KilicFly's and SimBrief's plans both work.</summary>
public sealed partial record PlanRoute(
    string Departure,
    string Arrival,
    string DepartureRunway,
    string ArrivalRunway,
    int CruiseFt,
    bool Vfr,
    IReadOnlyList<PlanRouteLeg> Legs)
{
    [JsonIgnore] public string Title => $"{Departure} \u2192 {Arrival}";

    /// <summary>Reads a .PLN. Throws <see cref="FormatException"/> when it isn't a usable flight plan.</summary>
    public static PlanRoute FromPln(string xml)
    {
        XElement plan;
        try { plan = XDocument.Parse(xml).Descendants("FlightPlan.FlightPlan").First(); }
        catch (Exception ex) when (ex is XmlException or InvalidOperationException) { throw new FormatException("This isn't an MSFS flight plan file.", ex); }

        var dep = Text(plan, "DepartureID").ToUpperInvariant();
        var arr = Text(plan, "DestinationID").ToUpperInvariant();
        if (dep.Length == 0 || arr.Length == 0) throw new FormatException("The flight plan has no departure or destination.");

        var points = plan.Elements("ATCWaypoint").ToList();
        // The first and last points are the airports themselves. Points of a SID or STAR are left out: they are
        // the procedure's own, and the pilot picks the procedure in the aircraft.
        var enroute = points
            .Where((p, i) => !((i == 0 && Ident(p) == dep) || (i == points.Count - 1 && Ident(p) == arr)))
            .Where(p => Text(p, "DepartureFP").Length == 0 && Text(p, "ArrivalFP").Length == 0)
            .Select(p =>
            {
                var (lat, lon) = Position(Text(p, "WorldPosition"));
                return new PlanRouteLeg(Ident(p), Text(p, "ATCWaypointType"), lat, lon, Text(p, "ATCAirway"));
            })
            .ToList();

        double.TryParse(Text(plan, "CruisingAlt"), NumberStyles.Float, CultureInfo.InvariantCulture, out var cruise);
        return new PlanRoute(dep, arr,
            points.Count > 0 ? Runway(points[0]) : "",
            points.Count > 1 ? Runway(points[^1]) : "",
            (int)Math.Round(cruise), Text(plan, "FPType").Equals("VFR", StringComparison.OrdinalIgnoreCase), enroute);
    }

    private static string Text(XElement e, string name) => e.Element(name)?.Value.Trim() ?? "";

    private static string Ident(XElement point) =>
        (point.Element("ICAO")?.Element("ICAOIdent")?.Value ?? point.Attribute("id")?.Value ?? "").Trim().ToUpperInvariant();

    /// <summary>"17L" from RunwayNumberFP 17 and RunwayDesignatorFP LEFT.</summary>
    private static string Runway(XElement point)
    {
        if (!int.TryParse(Text(point, "RunwayNumberFP"), NumberStyles.None, CultureInfo.InvariantCulture, out var number) || number is < 1 or > 36) return "";
        return number.ToString("00", CultureInfo.InvariantCulture) + Text(point, "RunwayDesignatorFP").ToUpperInvariant() switch
        {
            "LEFT" or "L" => "L", "RIGHT" or "R" => "R", "CENTER" or "C" => "C", _ => "",
        };
    }

    [GeneratedRegex("""([NS])\s*(\d+)\D+?(\d+)\D+?([\d.]+)"?\s*,\s*([EW])\s*(\d+)\D+?(\d+)\D+?([\d.]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex Lla();

    /// <summary>Reads N40° 58' 36.84",E28° 48' 52.56",+000163.00</summary>
    private static (double Lat, double Lon) Position(string lla)
    {
        var m = Lla().Match(lla);
        if (!m.Success) throw new FormatException($"The flight plan has a point KilicFly can't read: {lla}");
        double N(int g) => double.Parse(m.Groups[g].Value, CultureInfo.InvariantCulture);
        return ((m.Groups[1].Value == "S" ? -1 : 1) * (N(2) + N(3) / 60 + N(4) / 3600),
                (m.Groups[5].Value == "W" ? -1 : 1) * (N(6) + N(7) / 60 + N(8) / 3600));
    }
}
