using System.Diagnostics;
using System.IO;
using System.Net.Http;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KilicFly.App.Services;
using KilicFly.Core;
using KilicFly.Data;

namespace KilicFly.App.ViewModels;

/// <summary>
/// A real airline flight as the list shows it. Aircraft is the type flying it now, or empty when it isn't in the air nearby.
/// Problem is why the pilot's own aircraft can't do it, or empty.
/// </summary>
public sealed record AirlineFlightRow(AirlineFlight Flight, string ArrName, double DistanceNm, bool InTheAir, string Aircraft, string Problem)
{
    public string Name => Flight.Name;
    public string Airline => Flight.Airline;
    public string Arr => Flight.Arr;
    public string Distance => $"{DistanceNm:N0} nm";
    public string Now => !InTheAir ? "" : Aircraft.Length > 0 ? $"In the air ({Aircraft})" : "In the air";
}

/// <summary>
/// Real airline flights, on the job board and in a list of all of them. SimBrief opens with the flight filled in, and the
/// plan you generate there comes back by itself.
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
    /// <summary>Leave out flights the aircraft can't do. Most airline flights are too far for a small one.</summary>
    [ObservableProperty] private bool _airlineOnlyMine = true;
    [ObservableProperty] private string _airlineStatus = "";
    [ObservableProperty] private IReadOnlyList<AirlineFlightRow> _airlineFlights = [];
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(TakeAirlineJobCommand), nameof(UseAirlineFlightCommand))]
    private AirlineFlightRow? _selectedAirlineFlight;

    partial void OnAirlineToChanged(string value) => FilterAirlineFlights();
    partial void OnAirlineFilterChanged(string value) => FilterAirlineFlights();
    partial void OnAirlineOnlyMineChanged(bool value) => FilterAirlineFlights();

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
            var ac = BoardAircraft(from);
            rows = await Task.Run(() => AirlineRows(from, flights, live, ac));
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

    private List<AirlineFlightRow> AirlineRows(AirportRef from, List<AirlineFlight> flights, IReadOnlyDictionary<string, string>? live, AircraftClass ac)
    {
        var rows = new List<AirlineFlightRow>();
        var airports = _airlineJobs.Airports(flights.Select(f => f.Arr));
        foreach (var to in flights.GroupBy(f => f.Arr))
        {
            if (!airports.TryGetValue(to.Key, out var arr)) continue;
            var problem = JobGenerator.DestinationProblem(from, arr, ac) ?? "";
            var nm = Geo.DistanceNm(from.Lat, from.Lon, arr.Lat, arr.Lon);
            rows.AddRange(to.Select(f =>
            {
                var type = "";
                var flying = live is not null && live.TryGetValue(f.Callsign, out type!);
                return new AirlineFlightRow(f, arr.Name, nm, flying, type ?? "", problem);
            }));
        }
        return rows.OrderByDescending(r => r.InTheAir).ThenBy(r => r.Airline, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.DistanceNm).ToList();
    }

    private void FilterAirlineFlights()
    {
        var to = IcaoCode.Clean(AirlineTo);
        var airline = AirlineFilter.Trim();
        // After the filters, so that typing a callsign still finds a flight the list left out.
        AirlineFlights = AirlineRoutes.OnePerAirport(_airlineAll.Where(r => (!AirlineOnlyMine || r.Problem.Length == 0)
            && (to.Length == 0 || r.Arr.StartsWith(to, StringComparison.OrdinalIgnoreCase) || r.ArrName.Contains(AirlineTo.Trim(), StringComparison.OrdinalIgnoreCase))
            && (airline.Length == 0 || r.Airline.Contains(airline, StringComparison.OrdinalIgnoreCase)
                || r.Name.StartsWith(airline, StringComparison.OrdinalIgnoreCase) || r.Flight.Callsign.StartsWith(airline, StringComparison.OrdinalIgnoreCase))),
            r => r.Flight, r => r.InTheAir).ToList();
        if (_airlineAll.Count == 0) return;
        var flying = AirlineFlights.Count(r => r.InTheAir);
        AirlineStatus = $"{Wording.Count(AirlineFlights.Count, "flight")}{(flying > 0 ? $", {flying} in the air now (listed first)" : "")}."
            + (AirlineFlights.Count == 0 && AirlineOnlyMine ? " Untick the box to see those your aircraft can't do." : "");
    }

    private bool HasAirlineFlight => SelectedAirlineFlight is not null;

    /// <summary>Flies the airline flight as a free flight: no pay, and no SimBrief unless the pilot asks for it.</summary>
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

    /// <summary>Puts the airline flight on the job board as a paid job, chooses it there and plans it in SimBrief.</summary>
    [RelayCommand(CanExecute = nameof(HasAirlineFlight))]
    private async Task TakeAirlineJob()
    {
        if (SelectedAirlineFlight is not { } row) return;
        if (!row.Flight.Dep.Equals(CurrentAirport, StringComparison.OrdinalIgnoreCase))
        {
            CardMessage = $"You are at {CurrentAirport}, and jobs start where you are. Pick a flight from {CurrentAirport}, or make this a free flight.";
            return;
        }
        if (_db.FindAirport(CurrentAirport) is not { } origin) return;
        var (id, problem) = _airlineJobs.Take(origin, row.Flight, BoardAircraft(origin), PilotRank(), payMultiplier: PayMultiplier(origin));
        if (problem is not null) { CardMessage = $"{problem}."; return; }

        CloseCard();
        TabIndex = 0;
        KindFilter = "All";
        _selectedJobId = id;
        RefreshBoard();
        if (SelectedJob is { } job && job.Id == id) await OpenSimBrief([job]);
    }

    [ObservableProperty] private int _tabIndex; // 0 is the job board

    /// <summary>What the board's jobs are sized for: the aircraft in use when it is here, else the best class the pilot may fly.</summary>
    private AircraftClass BoardAircraft(AirportRef origin) =>
        _activeAircraft is { } a && a.LocationIcao.Equals(origin.Icao, StringComparison.OrdinalIgnoreCase)
            ? a.ToType().AsClass() : AircraftClasses.Best(_db.Licenses(_pilotId));

    private int PilotRank() => Ranks.For(_db.GetPilot(_pilotId)?.Xp ?? 0).Number;
    private double PayMultiplier(AirportRef origin) => Reputation.PayMultiplier(_reputation.Get(_pilotId, origin.Icao)) * _mode.PayFactor;

    /// <summary>Tops the board up with real airline flights from here. Without internet the board just has none.</summary>
    private async Task OfferAirlineJobsAsync(AirportRef origin)
    {
        if (Jobs.Count(j => j.Airline is not null) >= AirlineJobs.BoardOffers) return;
        try
        {
            var liveTask = _airlineRoutes.LiveAsync(origin);
            var flights = await _airlineRoutes.LeavingAsync(origin.Icao);
            var flying = (await liveTask)?.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? [];
            // The pilot may have moved on, or taken off, while the list came in.
            if (_disposed || FlightActive || !origin.Icao.Equals(CurrentAirport, StringComparison.OrdinalIgnoreCase)) return;
            if (_airlineJobs.EnsureBoard(origin, flights, flying, BoardAircraft(origin), PilotRank(), payMultiplier: PayMultiplier(origin)) > 0) RefreshBoard();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException or InvalidDataException) { }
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
