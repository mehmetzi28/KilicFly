using System.Text.Json;
using System.Text.Json.Serialization;

namespace KilicFly.Core;

/// <summary>The aircraft a flight is flown in, as far as the economy is concerned.</summary>
public sealed record FlightAircraft(long Id, string Registration, AircraftType Type, bool Rented);

/// <summary>What <see cref="FlightTracker"/> needs to carry on after KilicFly or the sim was closed.</summary>
public sealed record TrackerState(
    FlightPhase Phase, FlightReport Report, Telemetry? Last, DateTime StoppedUtc, DateTime? TouchdownUtc, bool FuelWarned,
    bool SimRestarted = false);

/// <summary>What the window shows about a flight, kept so it can be shown again after a restart.</summary>
public sealed record FlightContext(
    IReadOnlyList<long> JobIds, IReadOnlyList<JobKind> JobKinds, string Title, string Detail, LoadoutRequest? Loadout);

/// <summary>A flight in progress, written to the database every few seconds.</summary>
public sealed record FlightSave(
    long FlightId, long PilotId, DateTime StartedUtc, FlightPlan Plan, TrackerState Tracker, int Reward, int Xp,
    FlightAircraft? Aircraft, FailurePlan? Failure, bool FailureActive, double FuelPriceFactor, FlightContext Context)
{
    private static readonly JsonSerializerOptions Options = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals, // a glitched SimVar must not stop the saving
        IgnoreReadOnlyProperties = true,
    };

    public string ToJson() => JsonSerializer.Serialize(this, Options);

    /// <summary>Null when the text can't be read, for example because a much older version wrote it.</summary>
    public static FlightSave? FromJson(string json)
    {
        try
        {
            var save = JsonSerializer.Deserialize<FlightSave>(json, Options);
            return save is { Plan: { Departure: not null, Arrival: not null }, Tracker.Report: not null, Context: { JobIds: not null, JobKinds: not null } }
                ? save : null;
        }
        catch (JsonException) { return null; }
    }
}
