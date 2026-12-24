namespace KilicFly.Core;

/// <summary>One model in the aircraft catalog (the aircraft_types table).</summary>
public sealed record AircraftType(
    long Id,
    string Name,
    string IcaoType,
    string TitleMatch,      // '|'-separated substrings matched against the sim's TITLE
    string License,
    int Seats,
    int MaxPayloadLbs,
    int MaxFuelLbs,
    string FuelType,        // AVGAS or JETA
    int BurnLbsHr,
    int CruiseKts,
    int RangeNm,
    int MinRunwayFt,
    bool UnpavedOk,
    int Price,
    int RentPerHour)
{
    public bool MultiEngine => License is "MEP" or "RJ" or "AL" || IcaoType is "B350" or "DHC6";

    /// <summary>The job generator's view of this aircraft.</summary>
    public AircraftClass AsClass() =>
        new(License, Name, MaxPayloadLbs, Seats, RangeNm, CruiseKts, MinRunwayFt, UnpavedOk);

    /// <summary>True if the sim aircraft's TITLE looks like this model.</summary>
    public bool MatchesTitle(string? simTitle) =>
        string.IsNullOrWhiteSpace(simTitle) ||
        TitleMatch.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(m => simTitle.Contains(m, StringComparison.OrdinalIgnoreCase));
}

/// <summary>A money movement caused by a flight. Amount is a cost (positive = the pilot pays).</summary>
public sealed record Charge(string Kind, int Amount, string Note);

/// <summary>Prices and wear rules for the hangar. Pure, so it is unit-tested.</summary>
public static class HangarRules
{
    public const double AvgasPerLb = 2.0;   // about 12 credits a gallon
    public const double JetAPerLb = 1.5;
    public const double GroundedBelowPct = 60;  // condition under this: repair before flying
    /// <summary>What the mark on the hangar's condition bar means.</summary>
    public static string GroundedMarkText => $"Grounded below the mark at {GroundedBelowPct:F0}%";
    public const double WarnBelowPct = 75;
    public const double RepairShareOfPrice = 0.25; // fixing 100 % of wear costs a quarter of the price
    public const double RentalCrashFeeShare = 0.20;

    /// <summary>The catalog seeded into a new database. Prices are game prices, not real ones.</summary>
    public static readonly IReadOnlyList<AircraftType> Catalog =
    [
        new(1, "Cessna 152", "C152", "152", "SEP", 1, 350, 150, "AVGAS", 36, 95, 350, 1_400, true, 90_000, 600),
        new(2, "Cessna 172 Skyhawk", "C172", "172|Skyhawk", "SEP", 3, 800, 318, "AVGAS", 55, 115, 500, 1_600, true, 180_000, 900),
        new(3, "CubCrafters XCub", "XCUB", "XCub|X Cub", "SEP", 1, 400, 300, "AVGAS", 50, 105, 450, 800, true, 160_000, 830),
        new(4, "Beechcraft Baron G58", "BE58", "Baron", "MEP", 5, 1_200, 1_000, "AVGAS", 180, 190, 900, 2_500, false, 650_000, 2_600),
        new(5, "Cessna 208 Grand Caravan", "C208", "Caravan|208", "TP", 9, 2_500, 2_224, "JETA", 380, 180, 900, 2_200, true, 1_200_000, 4_500),
        new(6, "Beechcraft King Air 350", "B350", "King Air|350i", "TP", 9, 2_500, 3_611, "JETA", 600, 300, 1_500, 3_300, false, 2_400_000, 8_300),
        new(7, "Bombardier CRJ-700", "CRJ7", "CRJ", "RJ", 70, 15_000, 19_594, "JETA", 2_800, 450, 1_400, 5_500, false, 9_000_000, 30_000),
        new(8, "Airbus A320neo", "A20N", "A320", "AL", 174, 40_000, 41_000, "JETA", 5_300, 450, 3_000, 6_500, false, 25_000_000, 75_000),

        // Single-engine piston
        new(9, "Piper J-3 Cub", "J3", "J-3|J3 Cub", "SEP", 1, 250, 72, "AVGAS", 25, 70, 200, 600, true, 60_000, 450),
        new(10, "Piper PA-28 Warrior / Archer", "P28A", "PA-28|PA28|Warrior|Archer|Cherokee", "SEP", 3, 700, 288, "AVGAS", 50, 120, 500, 1_700, true, 170_000, 850),
        new(11, "Robin DR400", "DR40", "DR400|DR 400", "SEP", 3, 700, 210, "AVGAS", 50, 125, 500, 1_500, true, 150_000, 800),
        new(12, "Diamond DA40", "DA40", "DA40|DA 40", "SEP", 3, 750, 240, "AVGAS", 50, 135, 600, 1_600, true, 220_000, 950),
        new(13, "Cirrus SR22", "SR22", "SR22", "SEP", 3, 900, 552, "AVGAS", 100, 180, 900, 1_800, false, 350_000, 1_500),
        new(14, "Beechcraft Bonanza G36", "BE36", "Bonanza|G36", "SEP", 5, 1_000, 444, "AVGAS", 85, 170, 800, 1_800, false, 400_000, 1_700),
        new(15, "de Havilland DHC-2 Beaver", "DHC2", "Beaver|DHC-2|DHC2", "SEP", 6, 1_200, 570, "AVGAS", 140, 125, 400, 1_200, true, 300_000, 1_500),

        // Multi-engine piston
        new(16, "Piper PA-34 Seneca", "PA34", "Seneca|PA-34|PA34", "MEP", 5, 1_200, 732, "AVGAS", 150, 180, 800, 2_500, false, 500_000, 2_200),
        new(17, "Diamond DA62", "DA62", "DA62|DA 62", "MEP", 6, 1_300, 1_150, "JETA", 110, 180, 1_000, 2_000, false, 600_000, 2_400),

        // Turboprop
        new(18, "Daher Kodiak 100", "KODI", "Kodiak", "TP", 9, 2_000, 2_000, "JETA", 330, 170, 1_000, 1_500, true, 1_300_000, 4_800),
        new(19, "Pilatus PC-12", "PC12", "PC-12|PC12", "TP", 9, 2_500, 2_704, "JETA", 380, 270, 1_500, 2_500, true, 2_000_000, 7_500),
        new(20, "Daher TBM 930", "TBM9", "TBM", "TP", 5, 1_400, 1_900, "JETA", 380, 320, 1_500, 2_800, false, 2_200_000, 7_500),
        new(21, "de Havilland DHC-6 Twin Otter", "DHC6", "Twin Otter|DHC-6|DHC6", "TP", 19, 4_000, 2_500, "JETA", 600, 160, 700, 1_500, true, 2_500_000, 9_000),

        // Business and regional
        new(22, "Honda HA-420 HondaJet", "HDJT", "HondaJet|HA-420|HA420", "RJ", 5, 1_100, 2_900, "JETA", 600, 420, 1_200, 4_000, false, 3_000_000, 7_000),
        new(23, "Cessna Citation CJ4", "C25C", "CJ4", "RJ", 9, 2_000, 5_800, "JETA", 1_000, 420, 1_700, 3_500, false, 4_000_000, 11_000),
        new(24, "ATR 72-600", "AT76", "ATR", "RJ", 70, 16_000, 11_000, "JETA", 1_500, 275, 800, 4_000, false, 7_500_000, 25_000),
        new(25, "De Havilland Dash 8 Q400", "DH8D", "Q400|Dash 8|DHC-8", "RJ", 76, 18_000, 11_700, "JETA", 2_200, 350, 1_100, 4_500, false, 9_500_000, 30_000),
        new(26, "Cessna Citation Longitude", "C700", "Longitude", "RJ", 12, 1_600, 14_500, "JETA", 1_600, 460, 3_500, 4_000, false, 10_000_000, 14_000),
        new(27, "Embraer E175 / E190", "E190", "E175|E190|E195|E-Jet|E-Jets", "RJ", 88, 20_000, 20_000, "JETA", 3_000, 450, 1_800, 5_500, false, 12_000_000, 38_000),

        // Airliners
        new(28, "Boeing 737-800", "B738", "737", "AL", 162, 40_000, 46_000, "JETA", 5_500, 450, 2_900, 6_500, false, 22_000_000, 70_000),
        new(29, "Airbus A310", "A310", "A310", "AL", 220, 50_000, 61_000, "JETA", 11_000, 460, 4_000, 7_500, false, 25_000_000, 75_000),
        new(30, "Airbus A321neo", "A21N", "A321", "AL", 220, 50_000, 52_000, "JETA", 5_800, 450, 3_200, 7_000, false, 30_000_000, 85_000),
        new(31, "Boeing 787-10 Dreamliner", "B78X", "787", "AL", 330, 100_000, 223_000, "JETA", 15_000, 490, 6_300, 9_000, false, 80_000_000, 220_000),
        new(32, "Boeing 777-300ER", "B77W", "777", "AL", 350, 110_000, 320_000, "JETA", 17_000, 490, 7_300, 9_000, false, 85_000_000, 240_000),
        new(33, "Airbus A350-1000", "A35K", "A350", "AL", 330, 100_000, 275_000, "JETA", 14_000, 490, 8_000, 8_500, false, 90_000_000, 240_000),
        new(34, "Boeing 747-8", "B748", "747", "AL", 410, 130_000, 380_000, "JETA", 22_000, 490, 7_700, 10_000, false, 100_000_000, 280_000),
    ];

    /// <summary>Condition lost on a flight: 0.5 % per air hour, plus hard-landing damage, everything on a crash.</summary>
    public static double ConditionLoss(FlightReport r, FlightPhase finalPhase)
    {
        if (finalPhase == FlightPhase.Crashed) return 100;
        var loss = r.AirMinutes / 60.0 * 0.5;
        if (r.LandingVsFpm is { } vs && vs < Scorer.HardLandingFpm) loss += (Scorer.HardLandingFpm - vs) / 50.0;
        return Math.Round(loss, 2);
    }

    public static int RepairCost(AircraftType t, double conditionPct) =>
        Round10(Math.Clamp(100 - conditionPct, 0, 100) / 100.0 * t.Price * RepairShareOfPrice);

    /// <summary>What a dealer pays: 70 % of new, less for a worn airframe.</summary>
    public static int SaleValue(AircraftType t, double conditionPct) =>
        (int)(Math.Round(t.Price * 0.7 * (0.4 + 0.6 * Math.Clamp(conditionPct, 0, 100) / 100.0) / 100) * 100);

    public static double FuelPricePerLb(AircraftType t) => t.FuelType == "JETA" ? JetAPerLb : AvgasPerLb;

    /// <summary>
    /// What a flight costs the pilot. Fuel always (estimated from the type's burn when the sim burned none);
    /// on a rental also the hourly rate and any damage, since the owner repairs it.
    /// </summary>
    public static IReadOnlyList<Charge> FlightCharges(FlightReport r, FlightPhase finalPhase, AircraftType t, bool rented,
        double fuelPriceFactor = 1)
    {
        var charges = new List<Charge>();

        var fuelLbs = r.FuelNotTracked
            ? t.BurnLbsHr * r.AirMinutes / 60.0 * 1.1
            : Math.Max(0, r.FuelUsedLbs);
        var fuel = Round10(fuelLbs * FuelPricePerLb(t) * fuelPriceFactor);
        if (fuel > 0)
            charges.Add(new("fuel", fuel, r.FuelNotTracked
                ? $"Fuel, estimated {fuelLbs:F0} lb (the sim burned none)"
                : $"Fuel, {fuelLbs:F0} lb {(t.FuelType == "JETA" ? "Jet A" : "avgas")}"));

        if (!rented) return charges;
        if (r.BlockMinutes > 0)
        {
            var hours = Math.Max(0.5, r.BlockMinutes / 60.0);
            charges.Add(new("rent", Round10(hours * t.RentPerHour), $"Rental, {hours:F1} h at {t.RentPerHour:N0}/h"));
        }
        if (finalPhase == FlightPhase.Crashed)
            charges.Add(new("damage", Round10(t.Price * RentalCrashFeeShare), "Rental written off"));
        else if (r.LandingVsFpm is { } vs && vs < Scorer.HardLandingFpm)
        {
            var damage = (Scorer.HardLandingFpm - vs) / 50.0;
            charges.Add(new("damage", RepairCost(t, 100 - damage), $"Hard-landing repairs ({damage:F1} % wear)"));
        }
        return charges;
    }

    /// <summary>Why this aircraft can't fly a job right now, or null if it can.</summary>
    public static string? JobProblem(AircraftType t, int payloadLbs, int pax, double distanceNm, string requiredLicense)
    {
        if (pax > t.Seats) return $"Needs {pax} seats, the {t.Name} has {t.Seats}";
        if (payloadLbs > t.MaxPayloadLbs) return $"Load {payloadLbs:N0} lb is over the {t.Name}'s {t.MaxPayloadLbs:N0} lb";
        if (distanceNm > t.RangeNm) return $"{distanceNm:F0} nm is beyond its {t.RangeNm:N0} nm range";
        if (LicenseOrder(requiredLicense) > LicenseOrder(t.License)) return $"Needs {Wording.A(requiredLicense)} aircraft";
        return null;
    }

    public static int LicenseOrder(string code) => code.ToUpperInvariant() switch
    {
        "SEP" => 1, "MEP" => 2, "TP" => 3, "RJ" => 4, "AL" => 5, _ => 0,
    };

    private static int Round10(double v) => (int)(Math.Round(v / 10) * 10);
}
