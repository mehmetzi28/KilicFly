namespace KilicFly.Core;

/// <summary>A payload station as the sim reports it (index starts at 1).</summary>
public sealed record PayloadStation(int Index, string Name, double WeightLbs);

/// <summary>What a job asks to load. FuelLbs null = leave the fuel alone.</summary>
public sealed record LoadoutRequest(int PayloadLbs, int Pax, int PilotLbs, double? FuelLbs);

/// <summary>A fuel tank that exists in the aircraft (capacity in gallons).</summary>
public sealed record FuelTank(string LevelVar, double CapacityGal);

public sealed record LoadoutPlan(IReadOnlyList<(int Index, double Lbs)> Stations, double? FuelFraction, string Summary);

/// <summary>Spreads a job's passengers or cargo over the aircraft's payload stations, and works out the fuel.</summary>
public static class Loadout
{
    /// <summary>Simple fuel tanks every aircraft may have, as "FUEL TANK X LEVEL" / "FUEL TANK X CAPACITY" pairs.</summary>
    public static readonly string[] TankNames =
    [
        "LEFT MAIN", "RIGHT MAIN", "CENTER", "CENTER2", "CENTER3", "LEFT AUX", "RIGHT AUX",
        "LEFT TIP", "RIGHT TIP", "EXTERNAL1", "EXTERNAL2",
    ];

    private const double BaggageLbs = 100;
    private const int LightAircraftLbs = 1_500; // the largest load a piston aircraft in the catalog carries is less

    public const double ReserveHours = 0.75; // 45 minutes, the usual VFR/IFR reserve
    public const double TaxiAndClimbHours = 0.2;

    /// <summary>Trip fuel plus taxi, climb and a 45-minute reserve, in pounds.</summary>
    public static double TripFuelLbs(AircraftType type, double distanceNm) =>
        type.BurnLbsHr * (distanceNm / Math.Max(60, type.CruiseKts) + TaxiAndClimbHours + ReserveHours);

    private static readonly string[] PilotWords = ["pilot", "captain", "crew", "front left", "left seat"];
    private static readonly string[] CopilotWords = ["copilot", "co-pilot", "co pilot", "first officer", "f/o"];
    private static readonly string[] CargoWords = ["cargo", "baggage", "bag", "luggage", "hold", "freight", "pod", "compartment", "trunk", "locker"];

    private static bool Has(string name, string[] words) => words.Any(w => name.Contains(w, StringComparison.OrdinalIgnoreCase));

    public static bool IsPilot(PayloadStation s) => Has(s.Name, PilotWords) && !Has(s.Name, CopilotWords);
    public static bool IsCargo(PayloadStation s) => Has(s.Name, CargoWords);

    public static LoadoutPlan Plan(IReadOnlyList<PayloadStation> stations, LoadoutRequest req, double fuelCapacityLbs)
    {
        var result = new Dictionary<int, double>();
        string text;

        if (stations.Count == 0)
            text = "The aircraft reports no payload stations, so load the payload in the sim's menu.";
        else
        {
            // The pilot sits in the first station called pilot, or in station 1.
            var pilot = stations.FirstOrDefault(IsPilot) ?? stations.OrderBy(s => s.Index).First();
            var others = stations.Where(s => s != pilot).ToList();
            var cargo = others.Where(IsCargo).ToList();
            var seats = others.Where(s => !IsCargo(s)).ToList();
            foreach (var s in others) result[s.Index] = 0;
            result[pilot.Index] = req.PilotLbs;

            var parts = new List<string>();
            var left = (double)Math.Max(0, req.PayloadLbs);
            if (others.Count == 0)
            {
                result[pilot.Index] += left; // single-station aircraft: everything sits there
                parts.Add($"{left:N0} lb in {pilot.Name}");
            }
            else if (req.Pax > 0)
            {
                // People in the seats (bags in the hold when there is one).
                var seatTargets = seats.Count > 0 ? seats : others;
                var bodies = Math.Min(left, req.Pax * JobGenerator.PassengerLbs * (cargo.Count > 0 ? 0.85 : 1.0));
                left -= bodies;
                // The copilot's seat takes one person, however many are on board. The others share the cabin.
                if (seatTargets.Count > 1 && seatTargets.FirstOrDefault(s => Has(s.Name, CopilotWords)) is { } front)
                {
                    var one = Math.Min(bodies / req.Pax, bodies / seatTargets.Count);
                    result[front.Index] = one;
                    Spread(result, seatTargets.Where(s => s != front).ToList(), bodies - one);
                }
                else Spread(result, seatTargets, bodies);
                if (left > 0) Spread(result, cargo.Count > 0 ? cargo : seatTargets, left);
                parts.Add($"{req.Pax} passenger{(req.Pax == 1 ? "" : "s")} ({req.PayloadLbs:N0} lb) over {seatTargets.Count} seat station{(seatTargets.Count == 1 ? "" : "s")}"
                          + (cargo.Count > 0 && left > 0 ? $", bags in {string.Join(", ", cargo.Select(c => c.Name))}" : ""));
            }
            else
            {
                // Cargo in the cargo stations; spill into the seats when there are none.
                var targets = cargo.Count > 0 ? cargo : others;
                // A light aircraft's baggage area holds about 100 lb: more than that so far aft makes it hard to fly,
                // so the rest rides in the cabin.
                if (cargo.Count > 0 && seats.Count > 0 && req.PayloadLbs <= LightAircraftLbs && left > cargo.Count * BaggageLbs)
                {
                    Spread(result, cargo, cargo.Count * BaggageLbs);
                    Spread(result, seats, left - cargo.Count * BaggageLbs);
                    targets = others;
                }
                else Spread(result, targets, left);
                parts.Add($"{left:N0} lb of cargo in {string.Join(", ", targets.Select(t => t.Name))}");
            }
            text = req.PayloadLbs <= 0 ? $"Only the pilot is on board now, {req.PilotLbs:N0} lb." : $"Loaded {string.Join("; ", parts)}, pilot {req.PilotLbs:N0} lb.";
        }

        double? fraction = null;
        if (req.FuelLbs is { } need && fuelCapacityLbs > 1)
        {
            fraction = Math.Clamp(need / fuelCapacityLbs, 0.05, 1.0);
            text += need > fuelCapacityLbs
                ? $" Fuel full ({fuelCapacityLbs:N0} lb), less than the {need:N0} lb this trip wants with reserve: watch it."
                : $" Fuel {fraction:P0} ({need:N0} lb: trip, taxi and 45 min reserve).";
        }

        return new LoadoutPlan(result.OrderBy(kv => kv.Key).Select(kv => (kv.Key, Math.Round(kv.Value, 1))).ToList(), fraction, text);
    }

    private static void Spread(Dictionary<int, double> into, List<PayloadStation> targets, double lbs)
    {
        if (targets.Count == 0 || lbs <= 0) return;
        var each = lbs / targets.Count;
        foreach (var t in targets) into[t.Index] = into.GetValueOrDefault(t.Index) + each;
    }
}
