using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KilicFly.Core;
using KilicFly.Data;

namespace KilicFly.App.ViewModels;

/// <summary>One labelled value under the chosen job. Level colors it: "", "Good", "Warn", or a flight category.</summary>
public sealed record JobFact(string Label, string Value, string Level = "");

/// <summary>The Job board tab: the list with its filters, the chosen job (or the jobs added together) and the route map.</summary>
public sealed partial class MainViewModel
{
    public string[] KindFilters { get; } = ["All", "Cargo", "Charter", "Medical", "Bush", AirlineKind, MissionFilter];
    private const string AirlineKind = "Airline"; // real airline flights, whatever they carry
    private const string MissionFilter = "Missions"; // every kind that is done in the air
    public string[] SortChoices { get; } = ["Best pay", "Nearest", "Expiring soon"];

    /// <summary>The jobs shown, after the filter and in the chosen order. <see cref="Jobs"/> holds them all.</summary>
    public ObservableCollection<JobRow> BoardJobs { get; } = [];
    public ObservableCollection<JobFact> JobFacts { get; } = [];

    [ObservableProperty] private string _kindFilter = "All";
    [ObservableProperty] private int _sortIndex;
    [ObservableProperty] private JobRow? _selectedJob;
    private long _selectedJobId; // the choice outlives a refresh of the board, which makes new rows
    private bool _arranging;

    [ObservableProperty] private string _boardHeading = "";
    [ObservableProperty] private string _boardEmptyText = "";
    [ObservableProperty] private string _jobTitle = "";
    [ObservableProperty] private string _jobPlaces = "";
    [ObservableProperty] private string _jobPay = "";
    [ObservableProperty] private string _jobPayNote = "";
    [ObservableProperty] private string _flyText = "Fly this job";
    [ObservableProperty] private string _boardStatus = "";
    [ObservableProperty] private bool _hasSelection;
    [ObservableProperty] private bool _hasPicked;

    [ObservableProperty] private MapSpot? _mapOrigin;
    [ObservableProperty] private MapSpot? _mapChosen;
    [ObservableProperty] private MissionSketch? _mapTour;
    [ObservableProperty] private IReadOnlyList<MapSpot> _mapSpots = [];
    /// <summary>Every destination, also those a filter hides, so the map stays put while you filter.</summary>
    [ObservableProperty] private IReadOnlyList<MapSpot> _mapArea = [];
    private string _originName = "";

    partial void OnKindFilterChanged(string value) => ArrangeBoard();
    partial void OnSortIndexChanged(int value) => ArrangeBoard();

    partial void OnSelectedJobChanged(JobRow? value)
    {
        if (_arranging) return;
        _selectedJobId = value?.Id ?? 0;
        ShowSelection();
    }

    private List<JobRow> PickedJobs => Jobs.Where(j => j.Picked).ToList();

    /// <summary>What Fly takes: every added job when the chosen one is among them, else the chosen job alone.</summary>
    private List<JobRow> SelectedGroup => SelectedJob switch
    {
        null => [],
        { Picked: true } => PickedJobs,
        { } j => [j],
    };

    private void ArrangeBoard()
    {
        JobKind? kind = Enum.TryParse<JobKind>(KindFilter, out var k) ? k : null;
        var shown = JobBoardView.Arrange(KindFilter == AirlineKind ? Jobs.Where(j => j.Airline is not null) : Jobs, kind, (JobSort)Math.Clamp(SortIndex, 0, SortChoices.Length - 1), _wanted, missions: KindFilter == MissionFilter);
        _arranging = true;
        if (!BoardJobs.SequenceEqual(shown))
        {
            BoardJobs.Clear();
            foreach (var j in shown) BoardJobs.Add(j);
        }
        SelectedJob = shown.FirstOrDefault(j => j.Id == _selectedJobId) ?? (shown.Count > 0 ? shown[0] : null);
        _arranging = false;
        _selectedJobId = SelectedJob?.Id ?? 0;
        MapArea = Jobs.Where(j => HasPlace(j) && !j.IsMission).DistinctBy(j => j.Arr).Select(ToSpot).ToList();
        MapSpots = shown.Where(j => HasPlace(j) && !j.IsMission).DistinctBy(j => j.Arr).Select(ToSpot).ToList();
        BoardHeading = $"{(shown.Count == 0 ? "No" : shown.Count.ToString())} {(kind is { } only ? only.ToString().ToLowerInvariant() + " " : "")}{(KindFilter == MissionFilter ? "mission" : "job")}{(shown.Count == 1 ? "" : "s")} from {_originName}";
        BoardEmptyText = shown.Count > 0 ? ""
            : KindFilter == MissionFilter && Jobs.Count > 0 ? "No missions here for this aircraft. They need a single, twin or turboprop aircraft."
            : Jobs.Count > 0
            ? $"No {KindFilter.ToLowerInvariant()} jobs here right now. Choose All to see the other {Jobs.Count}."
            : "No jobs here for this aircraft right now. Name an airport next to Fly to, or press Refresh.";
        ShowSelection();
    }

    private static bool HasPlace(JobRow j) => j.ArrLat != 0 || j.ArrLon != 0;
    private static MapSpot ToSpot(JobRow j) => new(j.Arr, j.ArrLat, j.ArrLon);

    /// <summary>Fills the details under the map from the chosen job, or from the jobs added together.</summary>
    private void ShowSelection(string? status = null)
    {
        var group = SelectedGroup;
        var picked = PickedJobs;
        var type = _activeAircraft?.ToType();
        foreach (var j in Jobs) j.AddProblem = JobBoardView.AddProblem(j, picked, type);
        HasPicked = picked.Count > 0;
        HasSelection = group.Count > 0;
        JobFacts.Clear();
        FlySelectedCommand.NotifyCanExecuteChanged();
        PlanSelectedCommand.NotifyCanExecuteChanged();
        SimBriefSelectedCommand.NotifyCanExecuteChanged();
        WeatherSelectedCommand.NotifyCanExecuteChanged();

        if (group.Count == 0)
        {
            MapChosen = null;
            MapTour = null;
            JobTitle = JobPlaces = JobPay = JobPayNote = "";
            BoardStatus = status ?? "";
            return;
        }

        var job = group[0];
        var mission = job.Mission;
        MapTour = mission?.Sketch;
        MapChosen = HasPlace(job) && !job.IsMission ? ToSpot(job) : null;
        JobTitle = job.IsMission ? job.Title : $"{job.Dep} to {job.Arr}";
        JobPlaces = job.IsMission ? $"{job.Description}, from {_originName} and back" : $"{_originName} to {job.Title}{(group.Count > 1 ? $", {group.Count} jobs on one flight" : "")}";
        JobPay = $"{Math.Round(group.Sum(j => j.Reward) * job.WeatherFactor):N0} cr";
        JobPayNote = job.WeatherFactor > 1 ? $"with {Math.Round((job.WeatherFactor - 1) * 100)}% extra for the weather" : "";
        FlyText = group.Count > 1 ? $"Fly {group.Count} jobs" : job.IsMission ? "Fly this mission" : "Fly this job";

        if (mission is not null) JobFacts.Add(new("Your task", mission.Task));
        var course = !job.IsMission && MapOrigin is { } o && HasPlace(job) ? $", heading {Heading(Geo.BearingDeg(o.Lat, o.Lon, job.ArrLat, job.ArrLon))}\u00b0" : "";
        JobFacts.Add(new("Distance", $"{(job.IsMission ? "about " : "")}{job.DistanceNm:F0} nm{course}{(job.JobKind == JobKind.Skydiving ? " with the climb" : "")}"));
        if (type is { CruiseKts: > 0 } t) JobFacts.Add(new("Flight time", $"about {JobBoardView.Duration(Math.Max(5, Math.Round(job.DistanceNm / t.CruiseKts * 12) * 5))}"));
        if (job.Airline is { } flight) JobFacts.Add(new("Real flight", $"{flight.Airline} {flight.Name}"));
        JobFacts.Add(new("On board", JobBoardView.OnBoard(group, type?.MaxPayloadLbs)));
        JobFacts.Add(new("Experience", $"{group.Sum(j => j.Xp):N0} XP"));
        if (_weather.CachedMetar(job.Arr) is { } m)
            JobFacts.Add(new(job.IsMission ? "Weather here" : "Weather there", $"{m.Category}, {(m.WindKt == 0 ? "calm" : $"wind {(m.WindDir is { } d ? d.ToString("000") : "variable")} at {m.WindKt} kt")}", m.Category.ToString()));
        var limits = group.Where(j => j.HasLimit).ToList();
        if (limits.Count > 0) JobFacts.Add(new("Time limit", JobBoardView.Duration(limits.Min(j => j.LimitMinutes!.Value)), "Warn"));
        else JobFacts.Add(new("Offer open for", group.MinBy(j => j.ExpiresUtc, StringComparer.Ordinal)!.ExpiresText));

        BoardStatus = status
            ?? (group.FirstOrDefault(j => !j.CanFly) is { } no ? $"{no.Problem}."
                : FlightActive ? "Finish the flight in progress before you start this one."
                : _activeAircraft is { } a ? $"{a.Registration} is at {a.LocationIcao} and ready to go." : "");
    }

    private static string Heading(double deg) => ((int)Math.Round(deg) is var h && h <= 0 ? 360 : h).ToString("000");

    // ---------- commands ----------

    private bool CanFlySelected() => Ready && !FlightActive && SelectedGroup is { Count: > 0 } g && g.All(j => j.CanFly);
    private bool CanSimBrief() => HasSelectedJob() && !SelectedJob!.IsMission; // SimBrief plans between two airports
    private bool HasSelectedJob() => Ready && SelectedJob is not null;

    [RelayCommand(CanExecute = nameof(CanFlySelected))]
    private void FlySelected() => FlyJobs(SelectedGroup);

    [RelayCommand(CanExecute = nameof(HasSelectedJob))]
    private Task PlanSelected() => SelectedJob is { } j ? SendPlanAsync(j.Dep, j.Arr, j.Mission) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(HasSelectedJob))]
    private Task WeatherSelected() => SelectedJob is { } j ? ShowBriefingAsync(j.Dep, j.Arr) : Task.CompletedTask;

    [RelayCommand(CanExecute = nameof(CanSimBrief))]
    private Task SimBriefSelected() => OpenSimBrief(SelectedGroup);

    /// <summary>A click on the map: chooses the first listed job to that airport, or the next one when it is chosen already.</summary>
    [RelayCommand]
    private void ChooseAirport(string? icao)
    {
        var there = BoardJobs.Where(j => j.Arr == icao && !j.IsMission).ToList();
        if (there.Count == 0) return;
        SelectedJob = there[(SelectedJob is null ? 0 : there.IndexOf(SelectedJob) + 1) % there.Count];
    }

    /// <summary>Adds a job to (or takes it off) the jobs flown together, and shows them.</summary>
    [RelayCommand]
    private void PickJob(JobRow? job)
    {
        if (job is null) return;
        if (job.Picked)
        {
            job.Picked = false;
            _picked.Remove(job.Id);
        }
        else
        {
            if (JobBoardView.AddProblem(job, PickedJobs, _activeAircraft?.ToType()) is { Length: > 0 } why)
            {
                ShowSelection($"Can't add the job to {job.Arr}: {why}.");
                return;
            }
            job.Picked = true;
            _picked.Add(job.Id);
        }
        // Show the group: the job just added, or one that is left.
        var show = job.Picked ? job : SelectedJob is { Picked: true } ? SelectedJob : PickedJobs.FirstOrDefault(BoardJobs.Contains) ?? job;
        if (ReferenceEquals(show, SelectedJob)) ShowSelection(); else SelectedJob = show;
    }

    [RelayCommand]
    private void ClearPicked()
    {
        foreach (var j in Jobs) j.Picked = false;
        _picked.Clear();
        ShowSelection();
    }
}
