using System.Diagnostics;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KilicFly.App.Services;
using KilicFly.Core;
using KilicFly.Data;

namespace KilicFly.App.ViewModels;

/// <summary>A real airline flight as the list shows it. Aircraft is the type flying it now, or empty when it isn't in the air nearby.</summary>
public sealed record AirlineFlightRow(AirlineFlight Flight, string ArrName, double DistanceNm, bool InTheAir, string Aircraft)
{
    public string Name => Flight.Name;
    public string Airline => Flight.Airline;
    public string Arr => Flight.Arr;
    public string Distance => $"{DistanceNm:N0} nm";
    public string Now => !InTheAir ? "" : Aircraft.Length > 0 ? $"In the air ({Aircraft})" : "In the air";
}

/// <summary>
/// Real airline flights: pick one from the airport you are at, SimBrief opens with it filled in, and the plan you
/// generate there comes back by itself.
/// </summary>
public sealed partial class MainViewModel
{
    private static readonly TimeSpan SimBriefCheckEvery = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SimBriefWait = TimeSpan.FromMinutes(20);

    private readonly AirlineRouteService _airlineRoutes = new();
    private List<AirlineFlightRow> _airlineAll = [];
    private int _airlineSearch;
    private CancellationTokenSource? _simBriefWatch;

    [ObservableProperty] private bool _airlineOpen;
    [ObservableProperty] private string _airlineFrom = "";
    [ObservableProperty] private string _airlineTo = "";
    [ObservableProperty] private string _airlineFilter = "";
    [ObservableProperty] private string _airlineStatus = "";
    [ObservableProperty] private IReadOnlyList<AirlineFlightRow> _airlineFlights = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(PlanAirlineFlightCommand), nameof(UseAirlineFlightCommand))]
    private AirlineFlightRow? _selectedAirlineFlight;

    partial void OnAirlineToChanged(string value) => FilterAirlineFlights();
    partial void OnAirlineFilterChanged(string value) => FilterAirlineFlights();

    [RelayCommand(CanExecute = nameof(CanOpenFreeFlight))]
    private async Task OpenAirlineFlights()
    {
        CloseCard();
        CardMessage = "";
        AirlineTo = AirlineFilter = "";
        AirlineFrom = CurrentAirport;
        AirlineOpen = true;
        await FindAirlineFlights();
    }

    [RelayCommand]
    private async Task FindAirlineFlights()
    {
        var search = ++_airlineSearch; // a slower, older search mustn't replace a newer one
        _airlineAll = [];
        AirlineFlights = [];
        var icao = IcaoCode.Clean(AirlineFrom);
        if (_db.FindAirport(icao) is not { } from) { AirlineStatus = $"Unknown airport: {icao}. Type its ICAO code, such as LTFM."; return; }

        AirlineStatus = $"Looking up airline flights from {icao}\u2026";
        List<AirlineFlightRow> rows;
        bool liveKnown;
        try
        {
            var liveTask = _airlineRoutes.LiveAsync(from);
            var flights = await _airlineRoutes.LeavingAsync(icao);
            var live = await liveTask;
            liveKnown = live is not null;
            rows = await Task.Run(() => AirlineRows(from, flights, live));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            if (search == _airlineSearch) AirlineStatus = $"Couldn't get the list of airline flights: {ex.Message}";
            return;
        }
        if (search != _airlineSearch) return;
        _airlineAll = rows;
        FilterAirlineFlights();
        if (rows.Count == 0) AirlineStatus = $"No airline flights are known from {icao}. Try a bigger airport nearby.";
        else if (!liveKnown) AirlineStatus += " Couldn't check which are in the air now.";
    }

    private List<AirlineFlightRow> AirlineRows(AirportRef from, List<AirlineFlight> flights, IReadOnlyDictionary<string, string>? live)
    {
        var rows = new List<AirlineFlightRow>();
        var airports = _db.FindAirports(flights.Select(f => f.Arr).Distinct().ToList());
        foreach (var to in flights.GroupBy(f => f.Arr))
        {
            if (!airports.TryGetValue(to.Key, out var found)) continue;
            var (arr, name) = found;
            var nm = Geo.DistanceNm(from.Lat, from.Lon, arr.Lat, arr.Lon);
            rows.AddRange(to.Select(f =>
            {
                var type = "";
                var flying = live is not null && live.TryGetValue(f.Callsign, out type!);
                return new AirlineFlightRow(f, name, nm, flying, type ?? "");
            }));
        }
        return rows.OrderByDescending(r => r.InTheAir).ThenBy(r => r.Airline, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DistanceNm).ToList();
    }

    private void FilterAirlineFlights()
    {
        var to = IcaoCode.Clean(AirlineTo);
        var airline = AirlineFilter.Trim();
        AirlineFlights = _airlineAll.Where(r =>
            (to.Length == 0 || r.Arr.StartsWith(to, StringComparison.OrdinalIgnoreCase) || r.ArrName.Contains(AirlineTo.Trim(), StringComparison.OrdinalIgnoreCase))
            && (airline.Length == 0 || r.Airline.Contains(airline, StringComparison.OrdinalIgnoreCase)
                || r.Name.StartsWith(airline, StringComparison.OrdinalIgnoreCase) || r.Flight.Callsign.StartsWith(airline, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (_airlineAll.Count == 0) return;
        var flying = AirlineFlights.Count(r => r.InTheAir);
        AirlineStatus = $"{AirlineFlights.Count:N0} flights{(flying > 0 ? $", {flying} in the air now (listed first)" : "")}.";
    }

    private bool HasAirlineFlight => SelectedAirlineFlight is not null;

    /// <summary>Puts the flight's airports into the free flight card, without SimBrief.</summary>
    [RelayCommand(CanExecute = nameof(HasAirlineFlight))]
    private void UseAirlineFlight()
    {
        if (SelectedAirlineFlight is not { } row) return;
        Departure = row.Flight.Dep;
        Arrival = row.Arr;
        PayloadLbs = "";
        OpenFreeFlight();
        CardMessage = $"{row.Airline} {row.Name} to {row.ArrName}.";
    }

    [RelayCommand(CanExecute = nameof(HasAirlineFlight))]
    private async Task PlanAirlineFlight()
    {
        if (SelectedAirlineFlight is not { } row) return;
        if (!EnsureSimBriefUser()) return;
        UseAirlineFlight();
        await PlanInSimBriefAsync(row.Flight.Dep, row.Arr, 0, 0, row.Flight);
    }

    /// <summary>SimBrief gives a plan only to someone who names its owner, so ask once.</summary>
    private bool EnsureSimBriefUser()
    {
        if (!string.IsNullOrWhiteSpace(SimBriefUser)) return true;
        var name = Views.Dialogs.AskText("SimBrief", "Your SimBrief username or pilot ID", "");
        if (string.IsNullOrWhiteSpace(name)) return false;
        SimBriefUser = name.Trim();
        return true;
    }

    /// <summary>
    /// Opens SimBrief with the flight filled in, then checks for the plan until the pilot has generated it, and imports
    /// it. Generating itself stays with the pilot: SimBrief lets only sites with its own key do that.
    /// </summary>
    private async Task PlanInSimBriefAsync(string dep, string arr, int pax, double cargoLbs, AirlineFlight? flight = null)
    {
        _simBriefWatch?.Cancel();
        var watch = _simBriefWatch = new CancellationTokenSource(SimBriefWait);
        var user = SimBriefUser.Trim();
        var opened = DateTime.UtcNow;

        var url = SimBrief.DispatchUrl(dep, arr, _activeAircraft?.ToType().IcaoType, pax, cargoLbs,
            flight?.AirlineIcao, flight?.FlightNumber, flight?.Callsign);
        // What is there before the pilot generates anything, so an old plan for the same route isn't taken for the new one.
        var before = await LatestPlanTimeAsync(user, opened);
        if (watch.IsCancellationRequested) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { AddLog($"Couldn't open the browser: {ex.Message}"); return; }
        AddLog($"SimBrief opened for {dep} \u2192 {arr}. Choose a route (\"real world\" ones are marked) and press Generate there. KilicFly then imports the plan by itself.");

        try
        {
            while (true)
            {
                await Task.Delay(SimBriefCheckEvery, watch.Token);
                SimBriefPlan plan;
                try { plan = await FetchSimBriefAsync(user, watch.Token); }
                catch (Exception ex) when (ex is FormatException or HttpRequestException || (ex is TaskCanceledException && !watch.IsCancellationRequested)) { continue; }
                if (!SimBrief.IsNewPlan(plan, dep, arr, before)) continue;
                await UseSimBriefAsync(plan);
                return;
            }
        }
        catch (OperationCanceledException)
        {
            if (_simBriefWatch == watch && !_disposed)
                AddLog($"No new SimBrief plan for {dep} \u2192 {arr} yet, so KilicFly stopped checking. Press Import plan when it is ready.");
        }
        finally
        {
            if (_simBriefWatch == watch) _simBriefWatch = null;
        }
    }

    /// <summary>When the pilot's latest plan was made. Null when there is none; the PC's own time when SimBrief can't say.</summary>
    private static async Task<DateTime?> LatestPlanTimeAsync(string user, DateTime now)
    {
        try { return (await FetchSimBriefAsync(user, CancellationToken.None)).GeneratedUtc ?? now; }
        catch (FormatException) { return null; }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { return now; }
    }
}
