using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using KilicFly.App.Services;
using KilicFly.Core;
using KilicFly.Data;

namespace KilicFly.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly Database _db = new();
    private readonly FlightLogRepository _logbook;
    private readonly JobRepository _jobs;
    private readonly AirlineJobs _airlineJobs;
    private readonly HangarRepository _hangar;
    private FleetRow? _activeAircraft;
    private List<long> _activeJobIds = [];
    private DateTime? _activeDeadlineUtc;
    private readonly ReputationRepository _reputation;
    private readonly CompanyRepository _company;
    private readonly CareerRepository _career;
    private readonly FinanceRepository _finance;
    private readonly CheatRepository _cheats;
    private readonly WeatherService _weather = new();
    private static readonly System.Net.Http.HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private SimBriefPlan? _simBrief;
    private string? _simBriefPln;
    private List<JobKind> _activeJobKinds = [];
    private Mission? _activeMission;
    private bool _missingFound; // the rescue in progress has found what it searches for
    private GameMode _mode = GameModes.Normal;
    private readonly CompanyOperations _operations;
    private readonly DispatcherTimer _companyTimer;
    private const int PilotAllowanceLbs = 170; // the sim counts the pilot as payload
    private readonly FlightSession _session;
    private readonly DispatcherTimer _uiTimer;
    private readonly Dispatcher _ui = Application.Current.Dispatcher;
    private long _pilotId;

    public MainViewModel()
    {
        _db.EnsureCreated();
        _logbook = new FlightLogRepository(_db);
        _jobs = new JobRepository(_db);
        _airlineJobs = new AirlineJobs(_db);
        _hangar = new HangarRepository(_db);
        _reputation = new ReputationRepository(_db);
        _career = new CareerRepository(_db);
        _finance = new FinanceRepository(_db);
        _cheats = new CheatRepository(_db);
        _company = new CompanyRepository(_db);
        _operations = new CompanyOperations(_db);
        _companyTimer = new DispatcherTimer(TimeSpan.FromSeconds(30), DispatcherPriority.Background, (_, _) => CompanyTick(), _ui);
        _session = new FlightSession(_db);

        _session.ConnectionChanged += (up, name) => _ui.InvokeAsync(() =>
        {
            _simName = name;
            IsConnected = up;
            ConnectionText = up ? $"Connected to {name}" : "Waiting for MSFS ...";
            if (!up) ClearLive();
        });
        _session.TelemetryReceived += t => Volatile.Write(ref _latestBox, new Box(t));
        _session.Message += m => _ui.InvokeAsync(() => AddLog(m));
        _session.PhaseChanged += c => _ui.InvokeAsync(() => AddLog($"{c.From.Name()} \u2192 {c.To.Name()}"));
        _session.Resumed += due => _ui.InvokeAsync(() => { _activeDeadlineUtc = _activeJobIds.Count > 0 ? due : null; UpdateDeadline(); });
        _session.StopDone += s => _ui.InvokeAsync(() => OnStopDone(s));
        _session.Finished += o => _ui.InvokeAsync(() => OnFinished(o));

        // Above input: a stream of mouse messages (an open tooltip is enough) must not freeze the live numbers.
        _uiTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Normal, (_, _) => RefreshLive(), _ui);
        _uiTimer.Start();

        _ = StartAsync();
    }

    // ---------- bindable state ----------

    [ObservableProperty] private string _connectionText = "Waiting for MSFS ...";
    [ObservableProperty] private bool _isConnected;
    [ObservableProperty] private string _setupText = "";

    [ObservableProperty] private string _pilotName = "";
    [ObservableProperty] private string _rankTitle = "";
    [ObservableProperty] private string _xpText = "";
    [ObservableProperty] private double _rankProgress;
    [ObservableProperty] private string _cashText = "";
    [ObservableProperty] private string _hoursText = "";
    [ObservableProperty] private string _currentAirport = "";
    [ObservableProperty] private string _aircraftText = "";
    [ObservableProperty] private bool _randomFailures;
    [ObservableProperty] private bool _hasCurrentJob;
    [ObservableProperty] private string _simBriefUser = "";
    [ObservableProperty] private string _modeText = "";
    [ObservableProperty] private string _financeSummary = "";
    [ObservableProperty] private string _weatherStatus = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LoanQuote))] private string _loanAmount = "25000";
    [ObservableProperty] private string _loanLimitText = "";
    public ObservableCollection<WeekRow> FinanceWeeks { get; } = [];
    public ObservableCollection<KindRow> FinanceBreakdown { get; } = [];
    public ObservableCollection<LedgerRow> LedgerList { get; } = [];
    public ObservableCollection<LoanRow> LoanList { get; } = [];

    private bool TryLoanAmount(out int amount)
    {
        var ok = TypedNumber.TryParseWhole(LoanAmount, out var typed) && typed is > 0 and <= int.MaxValue;
        amount = ok ? (int)typed : 0;
        return ok;
    }

    public string LoanQuote
    {
        get
        {
            if (!TryLoanAmount(out var amount)) return "Type an amount in credits.";
            var rate = Loans.WeeklyRate(_mode.Id);
            var pay = Loans.WeeklyPayment(amount, rate);
            return $"{Loans.TermWeeks} weekly payments of {pay:N0} cr ({rate:P1} interest a week), {pay * (long)Loans.TermWeeks - amount:N0} cr interest in total.";
        }
    }
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(JumpCommand))] private bool _canJump;
    [ObservableProperty] private bool _failuresAllowed = true;
    [ObservableProperty] private string _careerSummary = "";
    [ObservableProperty] private string _dailyBonusText = "";
    [ObservableProperty] private string _passportTitle = "Airport passport";
    public ObservableCollection<GoalRow> DailyGoalList { get; } = [];
    public ObservableCollection<AchievementView> AchievementList { get; } = [];
    public ObservableCollection<PassportRow> PassportList { get; } = [];
    [ObservableProperty] private string _currentJobTitle = "";
    [ObservableProperty] private string _currentJobDetail = "";
    [ObservableProperty] private string _currentJobDeadline = "";
    [ObservableProperty] private bool _autoLoad = true;
    [ObservableProperty] private bool _autoFuel = true;
    [ObservableProperty] private string _fuelText = "";
    [ObservableProperty] private string _fuelTip = "";

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartFlightCommand), nameof(SendPlanCommand), nameof(JumpCommand), nameof(WeatherCommand))] private string _departure = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartFlightCommand), nameof(SendPlanCommand), nameof(WeatherCommand))] private string _arrival = "";
    [ObservableProperty] private string _payloadLbs = "";
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartFlightCommand), nameof(AbortFlightCommand), nameof(FlySelectedCommand), nameof(JumpCommand),
        nameof(CheatLicensesCommand), nameof(CheatRepairCommand), nameof(CheatReputationCommand), nameof(CheatNewBoardCommand), nameof(CheatJumpCommand))]
    private bool _flightActive;
    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(StartFlightCommand), nameof(FlySelectedCommand), nameof(PlanSelectedCommand), nameof(WeatherSelectedCommand), nameof(SimBriefSelectedCommand), nameof(SendPlanCommand), nameof(JumpCommand), nameof(WeatherCommand), nameof(RequestJobsCommand))] private bool _ready;

    [ObservableProperty] private string _phase = "No flight";
    [ObservableProperty] private string _waitingFor = "";
    [ObservableProperty] private string _aircraft = "";
    [ObservableProperty] private string _altitude = "\u2013";
    [ObservableProperty] private string _agl = "\u2013";
    [ObservableProperty] private string _groundSpeed = "\u2013";
    [ObservableProperty] private string _verticalSpeed = "\u2013";
    [ObservableProperty] private string _fuel = "\u2013";
    [ObservableProperty] private string _payload = "\u2013";
    [ObservableProperty] private string _gForce = "\u2013";
    [ObservableProperty] private bool _onGround;
    [ObservableProperty] private bool _parkingBrake;
    [ObservableProperty] private bool _enginesRunning;

    [ObservableProperty] private string _resultTitle = "";
    [ObservableProperty] private string _resultBody = "";
    [ObservableProperty] private bool _hasResult;

    public ObservableCollection<LogbookRow> Logbook { get; } = [];
    public ObservableCollection<JobRow> Jobs { get; } = [];
    [ObservableProperty] private string _boardTitle = "";
    public ObservableCollection<string> Events { get; } = [];
    public ObservableCollection<FleetRow> Fleet { get; } = [];
    public ObservableCollection<ReputationRow> Standings { get; } = [];
    public ObservableCollection<AiPilotRow> AiPilots { get; } = [];
    public ObservableCollection<AiPilotProfile> Applicants { get; } = [];
    public ObservableCollection<AiFlightLogRow> CompanyLog { get; } = [];
    public ObservableCollection<AircraftChoice> AssignableAircraft { get; } = [];
    [ObservableProperty] private bool _hasCompany;
    [ObservableProperty] private string _companyTitle = "";
    [ObservableProperty] private string _newCompanyName = "";
    public MapPresenter MapView { get; } = new();
    [ObservableProperty] private string _mapTitle = "Your aircraft, the planned route and the flown track. Pick a logbook flight to replay it here.";
    [ObservableProperty] private LogbookRow? _selectedFlight;
    public ObservableCollection<CatalogRow> Catalog { get; } = [];
    public ObservableCollection<LicenseRow> LicenseList { get; } = [];
    [ObservableProperty] private string _hangarTitle = "";

    // ---------- commands ----------

    private bool CanStart() => Ready && !FlightActive && Departure.Trim().Length >= 3 && Arrival.Trim().Length >= 3;

    [RelayCommand(CanExecute = nameof(CanStart))]
    private void StartFlight()
    {
        var dep = _db.FindAirport(Departure.Trim());
        var arr = _db.FindAirport(Arrival.Trim());
        if (dep is null || arr is null)
        {
            AddLog($"Unknown airport: {(dep is null ? Departure : Arrival)}");
            return;
        }

        var payload = 0.0;
        if (PayloadLbs.Trim().Length > 0 && (!TypedNumber.TryParse(PayloadLbs, out payload) || payload < 0))
        {
            AddLog($"The payload \"{PayloadLbs.Trim()}\" isn't a weight in pounds. Type a number, or leave it empty.");
            return;
        }
        var nm = Geo.DistanceNm(dep.Lat, dep.Lon, arr.Lat, arr.Lon);
        var reward = Economy.FreeFlightReward;
        var xp = Economy.FlightXp(nm);
        // Flown in the active aircraft if it is parked at the departure (a ferry: fuel, rent and wear apply);
        // otherwise a personal flight outside the economy.
        var ac = _activeAircraft is { Grounded: false } a && a.LocationIcao.Equals(dep.Icao, StringComparison.OrdinalIgnoreCase)
            ? ToFlightAircraft(a) : null;

        var plan = new FlightPlan(dep, arr, payload, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(60),
            DepartureRunways: _db.Runways(dep.Icao));

        HasResult = false;
        Events.Clear();
        _activeJobIds = [];
        _activeJobKinds = [];
        _activeMission = null;
        var brief = _simBrief is { } sbp && sbp.Matches(dep.Icao, arr.Icao) && AutoLoad ? sbp : null;
        var loadout = brief is null ? null
            : new LoadoutRequest((int)brief.PayloadLbs, brief.Pax, PilotAllowanceLbs, AutoFuel && brief.RampFuelLbs > 0 ? brief.RampFuelLbs : null);
        var context = new FlightContext([], [], $"Free flight, {dep.Icao} \u2192 {arr.Icao}",
            $"{nm:N0} nm \u00b7 XP only, no pay{(ac is null ? "" : $" \u00b7 {ac.Registration} {ac.Type.Name}")}", loadout);
        _session.BeginFlight(_pilotId, plan, reward, xp, jobId: null, ac,
            PlanFailure(ac is not null ? _activeAircraft : null, nm), FuelFactor(dep.Icao), _mode, context);
        ShowNewFlightOnMap(dep, arr);
        FlightActive = true;
        ShowCurrentJob(context.Title, context.Detail);
        if (loadout is not null && _session.ApplyLoadout(loadout))
            AddLog($"Loading your SimBrief payload ({brief!.PayloadLbs:N0} lb){(AutoFuel ? $" and {brief.RampFuelLbs:N0} lb of fuel" : "")}\u2026");
        AddLog($"Free flight, {nm:F0} nm, earns up to {xp} XP (no pay; take a job from the board to earn credits).");
        AddLog(ac is null
            ? "Personal flight: no aircraft costs, and none of your aircraft moves."
            : $"Ferry in {ac.Registration} {ac.Type.Name}: fuel{(ac.Rented ? ", rent" : "")} and wear apply.");
    }

    private readonly HashSet<long> _picked = []; // jobs added to fly together, by id

    private void FlyJobs(IReadOnlyList<JobRow> jobs)
    {
        if (jobs.Count == 0 || FlightActive || _activeAircraft is null) return;
        var aircraft = ToFlightAircraft(_activeAircraft);
        var items = new List<BundleItem>();
        foreach (var j in jobs)
        {
            if (JobBundles.Problem(items, j.ToBundleItem(), aircraft.Type) is { } why) { AddLog($"Can't fly these jobs together: {why}."); return; }
            items.Add(j.ToBundleItem());
        }
        var first = jobs[0];
        if (first is { IsMission: true, Mission: null }) { AddLog("This mission can't be read any more. Pick another one."); return; }
        var dep = _db.FindAirport(first.Dep);
        var arr = _db.FindAirport(first.Arr);
        var accepted = new List<JobRow>();
        foreach (var j in jobs)
        {
            if (dep is null || arr is null || !_jobs.Accept(j.Id, _pilotId))
            {
                foreach (var a in accepted) _jobs.Unaccept(a.Id);
                AddLog(jobs.Count == 1 ? "That job is no longer available." : $"The job to {j.Arr} ({j.Description}) is no longer available, so none were started.");
                RefreshBoard();
                return;
            }
            accepted.Add(j);
        }

        var payloadLbs = jobs.Sum(j => j.PayloadLbs);
        var pax = (int)jobs.Sum(j => j.Pax);
        var limit = JobBundles.TimeLimit(items);
        var boarding = TimeSpan.FromSeconds(Math.Clamp(60 + payloadLbs / 10, 60, 120));
        var plan = new FlightPlan(dep!, arr!, payloadLbs + PilotAllowanceLbs, boarding,
            first.JobKind is JobKind.Skydiving or JobKind.Supply ? TimeSpan.FromSeconds(15) : boarding, // it comes back empty
            DeadlineUtc: limit is { } m ? DateTime.UtcNow.AddMinutes(m * _mode.DeadlineFactor) : null,
            DepartureRunways: _db.Runways(dep!.Icao), Mission: first.Mission);

        HasResult = false;
        Events.Clear();
        _activeJobIds = jobs.Select(j => j.Id).ToList();
        _activeJobKinds = jobs.Select(j => j.JobKind).ToList();
        _activeMission = first.Mission;
        _missingFound = false;
        _activeDeadlineUtc = plan.DeadlineUtc;
        Departure = first.Dep;
        Arrival = first.Arr;
        PayloadLbs = payloadLbs.ToString();
        var (wxFactor, wxWhy) = Metars.PayFactor(_weather.CachedMetar(first.Dep), _weather.CachedMetar(first.Arr));
        var reward = (int)Math.Round(jobs.Sum(j => j.Reward) * wxFactor);
        var loadText = pax > 0 ? $"{pax} pax ({payloadLbs:N0} lb)" : $"{payloadLbs:N0} lb";
        var what = jobs.Count == 1 ? first.Description : string.Join(" + ", jobs.Select(j => j.Description));
        var fromSimBrief = AutoLoad && _simBrief is { } sb && sb.Matches(first.Dep, first.Arr) && sb.RampFuelLbs > 0;
        var fuel = !AutoFuel ? (double?)null : fromSimBrief ? _simBrief!.RampFuelLbs : Loadout.TripFuelLbs(aircraft.Type, first.DistanceNm)
            + (first.JobKind == JobKind.Rescue ? aircraft.Type.BurnLbsHr * 0.5 : 0); // half an hour more, in case the search takes long
        var loadout = AutoLoad ? new LoadoutRequest((int)payloadLbs, pax, PilotAllowanceLbs, fuel) : null;
        var context = new FlightContext(_activeJobIds, _activeJobKinds,
            first.IsMission ? $"{first.KindText} from {first.Dep}"
                : jobs.Count == 1 ? $"{first.KindText}, {first.Dep} \u2192 {first.Arr} {first.ArrName}"
                : $"{jobs.Count} jobs, {first.Dep} \u2192 {first.Arr} {first.ArrName}",
            $"{what} \u00b7 {payloadLbs:N0} lb \u00b7 {(first.IsMission ? "about " : "")}{first.DistanceText} \u00b7 pays up to {reward:N0} cr \u00b7 {aircraft.Registration} {aircraft.Type.Name}", loadout);
        _session.BeginFlight(_pilotId, plan, reward, (int)jobs.Sum(j => j.Xp), first.Id, aircraft,
            PlanFailure(_activeAircraft, first.DistanceNm), FuelFactor(dep.Icao), _mode, context);
        ShowNewFlightOnMap(dep, arr!, first.Mission);
        FlightActive = true;
        foreach (var j in jobs) { Jobs.Remove(j); _picked.Remove(j.Id); }
        ArrangeBoard();
        ShowCurrentJob(context.Title, context.Detail);

        if (first.Mission is { } mission) AddLog($"{first.KindText}: {first.Description}. {mission.Task}. Then land back at {first.Dep}. Pays up to {reward:N0} cr.");
        else foreach (var j in jobs)
            AddLog($"{j.KindText} job: {j.Description} to {j.Arr} ({j.ArrName}), {j.PayloadLbs:N0} lb, pays up to {j.Reward:N0} cr.");
        if (jobs.Count > 1) AddLog($"{jobs.Count} jobs on one flight: {loadText}, {first.DistanceText}, pays up to {reward:N0} cr in total.");
        if (wxWhy.Length > 0) AddLog(wxWhy + ".");
        foreach (var line in WeatherWarnings(first.Dep, first.Arr, aircraft.Type)) AddLog("\u26a0 " + line);
        if (LandingFees.Fee(_db.AirportType(first.Arr), aircraft.Type) is var fee and > 0)
            AddLog($"Landing fee at {first.Arr}: about {fee * _mode.CostFactor:N0} cr.");
        AddLog($"Fly it in {aircraft.Registration}, {Wording.A(aircraft.Type.Name)}{(aircraft.Rented ? $" rented at {Math.Round(aircraft.Type.RentPerHour * _mode.CostFactor):N0} cr per hour" : "")}. Fuel is charged at the end.");
        if (fromSimBrief && AutoFuel) AddLog($"Using your SimBrief block fuel: {fuel:N0} lb.");
        if (loadout is not null && _session.ApplyLoadout(loadout))
            AddLog($"Loading {loadText}{(fuel is { } f ? $" and {f:N0} lb of fuel" : "")} into the aircraft\u2026");
        else
            AddLog($"Load {loadText} in the sim's payload menu. KilicFly expects about {payloadLbs + PilotAllowanceLbs:N0} lb including you.");
        if (limit is { } lim)
            AddLog($"Time limit {lim * _mode.DeadlineFactor:0} min from now: park at {first.Arr} by {DateTime.Now.AddMinutes(lim * _mode.DeadlineFactor):HH:mm} or the pay is halved.");
    }

    [RelayCommand]
    private void RefreshBoard()
    {
        var origin = _db.FindAirport(CurrentAirport);
        if (origin is null) return;
        var p = _db.GetPilot(_pilotId);
        var rank = Ranks.For(p?.Xp ?? 0).Number;

        // Jobs are sized for the aircraft in use when it is here; otherwise for the best class you're licensed for.
        var here = _activeAircraft is { } a && a.LocationIcao.Equals(origin.Icao, StringComparison.OrdinalIgnoreCase) ? a : null;
        var ac = here?.ToType().AsClass() ?? AircraftClasses.Best(_db.Licenses(_pilotId));
        var rep = _reputation.Get(_pilotId, origin.Icao);
        _jobs.EnsureBoard(origin, ac, rank, Reputation.BoardSize(rep), payMultiplier: Reputation.PayMultiplier(rep) * _mode.PayFactor);
        var standing = $"Your standing is {rep:F0} ({Reputation.Label(rep)})";
        var fuelFactor = FuelFactor(origin.Icao);
        var shown = fuelFactor * _mode.CostFactor;
        var jet = (here ?? _activeAircraft)?.FuelType.StartsWith("JET", StringComparison.OrdinalIgnoreCase) ?? false;
        FuelText = $"{(jet ? "Jet A" : "Avgas")} is {(jet ? HangarRules.JetAPerLb : HangarRules.AvgasPerLb) * shown:F2} cr/lb here today. {standing}.";
        FuelTip = $"Avgas {HangarRules.AvgasPerLb * shown:F2}, Jet A {HangarRules.JetAPerLb * shown:F2} cr/lb at {origin.Icao} ({fuelFactor - 1:+0%;-0%;0%} vs usual{(_mode.CostFactor < 1 ? $", {_mode.Name} price" : "")})";

        string? common = _activeAircraft switch
        {
            null => "Rent or buy an aircraft in the Hangar tab first",
            { } x when here is null => $"Your {x.Registration} is at {x.LocationIcao}",
            { Grounded: true } x => $"{x.Registration} needs repairs (Hangar tab)",
            _ => null,
        };

        Jobs.Clear();
        var offers = _jobs.Board(origin.Icao);
        _airlineJobs.Mark(offers);
        foreach (var j in offers)
        {
            j.DeadlineFactor = _mode.DeadlineFactor;
            j.Problem = common ?? HangarRules.JobProblem(here!.ToType(), (int)j.PayloadLbs, (int)j.Pax, j.DistanceNm, j.License) ?? "";
            j.Picked = j.CanFly && _picked.Contains(j.Id);
            Jobs.Add(j);
        }
        _picked.IntersectWith(Jobs.Where(j => j.Picked).Select(j => j.Id)); // taken by an AI pilot, expired, or another aircraft
        MapOrigin = new MapSpot(origin.Icao, origin.Lat, origin.Lon);
        _originName = JobBoardView.ShortAirportName(_db.FindAirportName(origin.Icao) is { Length: > 0 } name ? name : origin.Icao);
        ArrangeBoard();
        _ = LoadBoardWeatherAsync(origin.Icao);
        _ = OfferAirlineJobsAsync(origin);
        MapView.ShowJobs(new MapPoint(origin.Lat, origin.Lon), origin.Icao,
            Jobs.Where(j => HasPlace(j) && !j.IsMission).Select(j => (new MapPoint(j.ArrLat, j.ArrLon), j.Arr, j.CanFly)));
        BoardTitle = here is null ? $"{common}."
            : $"For your {here.Name} {here.Registration}: up to {(ac.Seats > 0 ? JobBoardView.Passengers(ac.Seats) + ", " : "")}{ac.MaxPayloadLbs:N0} lb."
              + (MissionGenerator.Suits(ac) && rank < MissionGenerator.RescueRank ? $" Search and rescue opens at {Ranks.All[MissionGenerator.RescueRank - 1].Title}." : "");
    }

    [ObservableProperty, NotifyCanExecuteChangedFor(nameof(RequestJobsCommand))] private string _wantedAirport = "";

    private bool CanRequestJobs() => Ready && WantedAirport.Trim().Length >= 3;

    /// <summary>Puts jobs to an airport you name on the board, for the aircraft you have here.</summary>
    [RelayCommand(CanExecute = nameof(CanRequestJobs))]
    private void RequestJobs()
    {
        var icao = IcaoCode.Clean(WantedAirport);
        if (_db.FindAirport(CurrentAirport) is not { } origin) return;
        var here = _activeAircraft is { } a && a.LocationIcao.Equals(origin.Icao, StringComparison.OrdinalIgnoreCase) ? a : null;
        var ac = here?.ToType().AsClass() ?? AircraftClasses.Best(_db.Licenses(_pilotId));
        var rank = Ranks.For(_db.GetPilot(_pilotId)?.Xp ?? 0).Number;
        var (added, problem) = _jobs.Request(origin, icao, ac, rank,
            payMultiplier: Reputation.PayMultiplier(_reputation.Get(_pilotId, origin.Icao)) * _mode.PayFactor);
        WantedStatus = problem is not null ? $"{problem}."
            : added > 0 ? $"{Wording.Count(added, "new job")} to {icao}, at the top of the board."
            : $"The jobs to {icao} are at the top of the board.";
        _wanted = problem is null ? icao : "";
        RefreshBoard();
        // The jobs asked for may be of a kind the filter hides.
        if (_wanted.Length > 0 && !BoardJobs.Any(j => j.Arr == _wanted)) KindFilter = "All";
    }

    private string _wanted = ""; // jobs to this airport are listed first
    // Asked for at the airport left behind: its jobs are not on this board.
    partial void OnCurrentAirportChanged(string value) => _wanted = WantedAirport = WantedStatus = "";
    [ObservableProperty] private string _wantedStatus = "";

    // ---------- company ----------

    private bool CanFound() => Ready && !HasCompany;

    [RelayCommand(CanExecute = nameof(CanFound))]
    private void FoundCompany()
    {
        var name = NewCompanyName.Trim();
        if (name.Length >= 2 && !Confirm($"Found {name} for {Company.FoundingCost:N0} cr?")) return;
        CompanyResult(_company.Found(_pilotId, name), $"{name} is open for business. Hire a pilot and give them one of your aircraft.");
    }

    [RelayCommand]
    private void HirePilot(AiPilotProfile? who)
    {
        if (who is null) return;
        if (!Confirm($"Hire {who.Name} ({who.License}, skill {who.Skill}) for {who.SalaryPerDay:N0} cr a day? The first two days ({who.HiringFee:N0} cr) are paid now.")) return;
        CompanyResult(_company.Hire(_pilotId, who, DateTime.UtcNow), $"Hired {who.Name}. Give them an aircraft and put them on duty.");
    }

    [RelayCommand]
    private void FirePilot(AiPilotRow? p)
    {
        if (p is null || !Confirm($"Let {p.Name} go? Their salary stops now.")) return;
        CompanyResult(_company.Fire(_pilotId, p.Id), $"{p.Name} has left the company.");
    }

    [RelayCommand]
    private void ToggleDuty(AiPilotRow? p)
    {
        if (p is null) return;
        if (!p.OnDuty && p.AircraftId is null) { AddLog($"Give {p.Name} an aircraft first."); return; }
        _company.SetOnDuty(_pilotId, p.Id, !p.OnDuty);
        RefreshCompany();
        if (!p.OnDuty) CompanyTick(); // send them off straight away
    }

    /// <summary>Called by the window when a pilot's aircraft is picked in the Company tab.</summary>
    public void AssignAircraft(AiPilotRow p, long aircraftId)
    {
        if ((p.AircraftId ?? 0) == aircraftId) return;
        CompanyResult(_company.Assign(_pilotId, p.Id, aircraftId == 0 ? null : aircraftId),
            aircraftId == 0 ? $"{p.Name} has no aircraft now." : $"{p.Name} now flies {AssignableAircraft.FirstOrDefault(a => a.Id == aircraftId)?.Text}.");
    }

    private void CompanyResult(string? error, string success)
    {
        if (error is not null)
        {
            AddLog(error);
            MessageBox.Show(error, "KilicFly", MessageBoxButton.OK, MessageBoxImage.Information);
            RefreshCompany();
            return;
        }
        AddLog(success);
        RefreshPilot();
    }

    private void CompanyTick()
    {
        if (!Ready) return;
        IReadOnlyList<string> log;
        try { log = [.. _operations.Tick(_pilotId, DateTime.UtcNow, Random.Shared), .. _finance.ProcessLoans(_pilotId, DateTime.UtcNow)]; }
        catch (Exception ex) { App.Log("Company tick", ex); return; }
        foreach (var m in log) AddLog(m);
        // Also when time alone changed something: a new day brings new goals and fuel prices, and offers run out.
        var newDay = _shownDays != (Today, DateOnly.FromDateTime(DateTime.UtcNow));
        if (log.Count > 0 || newDay) RefreshPilot();
        if (!FlightActive && (log.Count > 0 || newDay || Jobs.Any(j => CompanyRepository.FromSql(j.ExpiresUtc) <= DateTime.UtcNow))) RefreshBoard();
        _shownDays = (Today, DateOnly.FromDateTime(DateTime.UtcNow));
        DrawAiFlights();
    }

    private (DateOnly Local, DateOnly Utc) _shownDays; // the goals change at local midnight, the fuel price at UTC midnight

    private void DrawAiFlights()
    {
        var now = DateTime.UtcNow;
        var flights = new List<(MapPoint, MapPoint, MapPoint, double, string)>();
        foreach (var f in _company.Flying(_pilotId))
        {
            if (_db.FindAirport(f.Dep) is not { } dep || _db.FindAirport(f.Arr) is not { } arr) continue;
            var (lat, lon, hdg) = Company.Position(dep, arr, CompanyRepository.FromSql(f.StartUtc), CompanyRepository.FromSql(f.EndUtc), now);
            flights.Add((new MapPoint(dep.Lat, dep.Lon), new MapPoint(arr.Lat, arr.Lon), new MapPoint(lat, lon), hdg, $"{f.Registration} {f.PilotName}"));
        }
        MapView.ShowAiFlights(flights);
    }

    private void RefreshCompany()
    {
        var company = _company.Get(_pilotId);
        HasCompany = company is not null;
        FoundCompanyCommand.NotifyCanExecuteChanged();

        AiPilots.Clear();
        foreach (var p in _company.Pilots(_pilotId)) AiPilots.Add(p);

        AssignableAircraft.Clear();
        AssignableAircraft.Add(new AircraftChoice(0, "none"));
        foreach (var a in Fleet.Where(a => !a.IsRented)) AssignableAircraft.Add(new AircraftChoice(a.AircraftId, $"{a.Registration} {a.Name} ({a.License}) at {a.LocationIcao}"));

        Applicants.Clear();
        foreach (var c in _company.Applicants(_pilotId, DateOnly.FromDateTime(DateTime.UtcNow))) Applicants.Add(c);

        CompanyLog.Clear();
        foreach (var l in _company.Recent(_pilotId)) CompanyLog.Add(l);

        var payroll = AiPilots.Sum(p => p.SalaryPerDay);
        CompanyTitle = company is null
            ? $"Found a company to hire AI pilots who fly your owned aircraft in real time, even while KilicFly is closed. Costs {Company.FoundingCost:N0} cr and needs the rank {Ranks.All.First(r => r.Number == Company.MinRank).Title}."
            : $"{company.Name}: {Wording.Count(AiPilots.Count, "pilot")}, {AiPilots.Count(p => p.FlyingTo is not null)} flying, payroll {payroll:N0} cr a day. Last 50 flights earned {CompanyLog.Sum(l => l.Net):+#,0;-#,0;0} cr.";
    }

    // ---------- pilot and career ----------

    [RelayCommand]
    private void RenamePilot()
    {
        if (Views.Dialogs.AskText("Pilot name", "Pilot name", PilotName) is not { } name || name == PilotName) return;
        _db.RenamePilot(_pilotId, name);
        RefreshPilot();
        AddLog($"Pilot renamed to {name}.");
    }

    /// <summary>Backs up the database, deletes the career and restarts on the new-career screen.</summary>
    [RelayCommand]
    private void NewCareer()
    {
        if (FlightActive) { AddLog("Finish or cancel the flight first."); return; }
        if (!Confirm("Start a new career? Your pilot, money, aircraft, company, logbook and achievements are deleted. " +
                     "A backup copy of the database is saved first.")) return;
        var career = Views.Dialogs.NewCareer(PilotName, CurrentAirport, icao => _db.FindAirport(icao) is not null, canCancel: true);
        if (career is null) return;
        var backup = _db.BackupPath("backup");
        _companyTimer.Stop();
        _db.ResetCareer(backup);
        _pilotId = _db.CreatePilot(career.Value.Name, career.Value.Home, career.Value.Mode, career.Value.Start);
        Events.Clear();
        HasResult = false;
        _picked.Clear();
        _wanted = WantedAirport = WantedStatus = "";
        SelectedFlight = null;
        RefreshPilot();
        Departure = CurrentAirport;
        Arrival = "";
        RefreshBoard();
        _companyTimer.Start();
        AddLog($"New {career.Value.Mode.Name} career for {career.Value.Name} at {career.Value.Home}, starting with the {career.Value.Start.Name.ToLowerInvariant()}. The old one was saved to {backup}.");
    }

    private bool CanJumpTo() => CanJump && Ready && !FlightActive && Departure.Trim().Length >= 3;

    /// <summary>Casual mode: move yourself and your active aircraft to the departure airport.</summary>
    [RelayCommand(CanExecute = nameof(CanJumpTo))]
    private void Jump()
    {
        var dest = _db.FindAirport(Departure.Trim());
        if (dest is null) { AddLog($"Unknown airport: {Departure}"); return; }
        var aircraft = _activeAircraft is { HasCrew: false } a ? a.AircraftId : (long?)null;
        _db.Jump(_pilotId, dest.Icao, aircraft);
        RefreshPilot();
        RefreshBoard();
        MapView.CentreOn(new MapPoint(dest.Lat, dest.Lon), 300);
        AddLog($"Jumped to {dest.Icao}{(aircraft is null ? "" : $" with {_activeAircraft!.Registration}")}. Move your aircraft there in the sim too.");
    }

    // ---------- cheats ----------

    [ObservableProperty] private string _cheatCash = "100000";
    [ObservableProperty] private string _cheatXp = "1000";
    [ObservableProperty] private string _cheatAirport = "";
    [ObservableProperty] private string _cheatHours = "10";

    private void Cheated(string what)
    {
        AddLog($"Cheat: {what}");
        RefreshPilot();
        if (!FlightActive) RefreshBoard();
    }

    private bool NotFlying() => !FlightActive;

    [RelayCommand]
    private void CheatAddCash()
    {
        if (!TypedNumber.TryParseWhole(CheatCash, out var amount) || amount == 0) { AddLog("Type an amount of credits (negative takes money away)."); return; }
        amount = Math.Clamp(amount, -1_000_000_000, 1_000_000_000);
        _cheats.AddCash(_pilotId, amount);
        Cheated($"{amount:+#,0;-#,0} cr.");
    }

    [RelayCommand]
    private void CheatAddXp()
    {
        if (!TypedNumber.TryParseWhole(CheatXp, out var xp) || xp == 0) { AddLog("Type an amount of XP."); return; }
        xp = Math.Clamp(xp, -10_000_000, 10_000_000);
        _cheats.AddXp(_pilotId, (int)xp);
        Cheated($"{xp:+#,0;-#,0} XP.");
    }

    [RelayCommand]
    private void CheatAddHours()
    {
        if (!TypedNumber.TryParse(CheatHours, out var h) || h == 0)
        { AddLog("Type a number of hours."); return; }
        h = Math.Clamp(h, -100_000, 100_000);
        _cheats.AddHours(_pilotId, h);
        Cheated($"{h:+0.#;-0.#} flight hours.");
    }

    [RelayCommand]
    private void CheatNextRank()
    {
        if (!_cheats.NextRank(_pilotId)) { AddLog("You already have the top rank."); return; }
        Cheated("promoted to the next rank.");
    }

    [RelayCommand(CanExecute = nameof(NotFlying))]
    private void CheatLicenses() => Cheated(_cheats.AllLicenses(_pilotId) is var n and > 0 ? $"{Wording.Count(n, "new license")}." : "you already hold every license.");

    [RelayCommand(CanExecute = nameof(NotFlying))]
    private void CheatRepair() => Cheated(_cheats.RepairAll(_pilotId) is var n and > 0 ? $"{n} aircraft repaired to 100 %." : "nothing needed repairs.");

    [RelayCommand]
    private void CheatClearLoans() => Cheated(_cheats.ClearLoans(_pilotId, DateTime.UtcNow) is var n and > 0 ? $"{Wording.Count(n, "loan")} written off." : "no open loans.");

    [RelayCommand(CanExecute = nameof(NotFlying))]
    private void CheatReputation()
    {
        if (CurrentAirport.Length == 0) return;
        _cheats.MaxReputation(_pilotId, CurrentAirport);
        _cheats.NewBoard(CurrentAirport);
        Cheated($"standing 100 at {CurrentAirport} (bigger board, best pay).");
    }

    [RelayCommand(CanExecute = nameof(NotFlying))]
    private void CheatNewBoard()
    {
        if (CurrentAirport.Length == 0) return;
        ClearPicked();
        Cheated($"{_cheats.NewBoard(CurrentAirport)} old offers at {CurrentAirport} replaced with new ones.");
    }

    /// <summary>Moves you, and your active aircraft unless an AI pilot flies it, to any airport, in every mode.</summary>
    [RelayCommand(CanExecute = nameof(NotFlying))]
    private void CheatJump()
    {
        var dest = _db.FindAirport(CheatAirport.Trim());
        if (dest is null) { AddLog($"Unknown airport: {CheatAirport}"); return; }
        var aircraft = _activeAircraft is { HasCrew: false } a ? a.AircraftId : (long?)null;
        _db.Jump(_pilotId, dest.Icao, aircraft);
        Departure = dest.Icao;
        ClearPicked();
        MapView.CentreOn(new MapPoint(dest.Lat, dest.Lon), 300);
        Cheated($"jumped to {dest.Icao}{(aircraft is null ? "" : $" with {_activeAircraft!.Registration}")}. Move your aircraft there in the sim too.");
    }

    // ---------- weather ----------

    /// <summary>Fetches METARs for the board and shows each destination's weather (and the weather pay) on its row.</summary>
    private async Task LoadBoardWeatherAsync(string origin)
    {
        var jobs = Jobs.ToList();
        var online = await _weather.RefreshAsync(jobs.Select(j => j.Arr).Prepend(origin));
        if (!CurrentAirport.Equals(origin, StringComparison.OrdinalIgnoreCase)) return; // you moved on while it loaded
        if (!online)
        {
            WeatherStatus = "Real-world weather is unavailable (no internet?), so jobs pay no weather bonus.";
            return;
        }
        var dep = _weather.CachedMetar(origin);
        WeatherStatus = dep is null ? $"{origin} has no weather report." : $"{origin} now: {dep.Decoded}";
        foreach (var j in jobs)
        {
            var arr = _weather.CachedMetar(j.Arr);
            var (factor, _) = Metars.PayFactor(dep, arr);
            j.SetWeather(arr, factor);
        }
        ShowSelection();
    }

    private IEnumerable<string> WeatherWarnings(string depIcao, string arrIcao, AircraftType? type)
    {
        foreach (var icao in new[] { depIcao, arrIcao }.Distinct())
        {
            if (_weather.CachedMetar(icao) is not { } m) continue;
            if (m.Thunder) yield return $"Thunderstorms at {icao}.";
            if (m.Category == FlightCategory.LIFR) yield return $"{icao} is below normal minimums (LIFR): {m.Decoded}.";
            if (type is not null && Metars.BestRunway(m, _db.Runways(icao), type.MinRunwayFt) is { } rw && rw.CrossKt > Metars.CrosswindLimitKt(type.License))
                yield return $"Crosswind {rw.CrossKt} kt on the best runway at {icao} ({rw.Runway}), above the {Metars.CrosswindLimitKt(type.License)} kt {Wording.A(type.Name)} handles well.";
        }
    }

    private string Briefing(string depIcao, string arrIcao)
    {
        var type = _activeAircraft?.ToType();
        var lines = new List<string>();
        foreach (var (label, icao) in new[] { ("DEPARTURE", depIcao), ("ARRIVAL", arrIcao) })
        {
            lines.Add($"{label} {icao} {_db.FindAirportName(icao)}");
            if (_weather.CachedMetar(icao) is { } m)
            {
                lines.Add($"  {(m.Raw.StartsWith("METAR") || m.Raw.StartsWith("SPECI") ? "" : "METAR ")}{m.Raw}");
                lines.Add($"  {m.Decoded}");
                if (Metars.BestRunway(m, _db.Runways(icao), type?.MinRunwayFt ?? 0) is { } rw)
                    lines.Add($"  Best runway {rw.Runway}: {(rw.HeadKt >= 0 ? $"headwind {rw.HeadKt}" : $"tailwind {-rw.HeadKt}")} kt, crosswind {rw.CrossKt} kt" +
                              (type is null ? "" : $" (your {type.IcaoType} limit {Metars.CrosswindLimitKt(type.License)} kt)"));
            }
            else lines.Add("  No METAR (the airport has no weather station). Check the nearest big airport.");
            if (_weather.CachedTaf(icao) is { } taf) lines.Add($"  {(taf.StartsWith("TAF") ? "" : "TAF ")}{taf}");
            lines.Add("");
        }
        var (factor, why) = Metars.PayFactor(_weather.CachedMetar(depIcao), _weather.CachedMetar(arrIcao));
        lines.Add(factor > 1 ? $"Jobs on this route pay {why}." : "No weather bonus on this route.");
        lines.AddRange(WeatherWarnings(depIcao, arrIcao, type).Select(w => "\u26a0 " + w));
        lines.Add("");
        lines.Add("Real-world weather from aviationweather.gov. Set the sim to live weather to fly in it.");
        return string.Join(Environment.NewLine, lines);
    }

    private async Task ShowBriefingAsync(string dep, string arr)
    {
        dep = IcaoCode.Clean(dep);
        arr = IcaoCode.Clean(arr);
        if (!await _weather.RefreshAsync([dep, arr]))
        {
            AddLog("Couldn't get weather from aviationweather.gov (no internet?).");
            return;
        }
        Views.Dialogs.ShowText($"Weather briefing {dep} \u2192 {arr}", Briefing(dep, arr));
    }

    [RelayCommand(CanExecute = nameof(CanSendPlan))]
    private Task Weather() => ShowBriefingAsync(Departure, Arrival);

    // ---------- finance ----------

    private void RefreshFinance()
    {
        var now = DateTime.UtcNow;
        FinanceWeeks.Clear();
        foreach (var w in _finance.Weeks(_pilotId, now)) FinanceWeeks.Add(w);
        FinanceBreakdown.Clear();
        foreach (var k in _finance.Breakdown(_pilotId, now)) FinanceBreakdown.Add(k);
        LedgerList.Clear();
        foreach (var l in _finance.Ledger(_pilotId)) LedgerList.Add(l);
        LoanList.Clear();
        foreach (var l in _finance.OpenLoans(_pilotId)) LoanList.Add(l);

        var cash = _db.GetPilot(_pilotId)?.Cash ?? 0;
        var fleet = _finance.FleetValue(_pilotId);
        var debt = LoanList.Sum(l => l.Balance);
        var limit = _finance.LoanLimit(_pilotId);
        FinanceSummary = $"Cash {cash:N0} cr  \u00b7  Fleet worth {fleet:N0} cr  \u00b7  Loans {debt:N0} cr  \u00b7  Net worth {cash + fleet - debt:N0} cr";
        LoanLimitText = $"The bank lends you up to {limit:N0} cr in total ({Math.Max(0, limit - debt):N0} cr left). It grows with your rank and fleet.";
        OnPropertyChanged(nameof(LoanQuote));
    }

    [RelayCommand]
    private void TakeLoan()
    {
        if (!TryLoanAmount(out var amount)) { AddLog("Type the loan amount in credits."); return; }
        if (!Confirm($"Borrow {amount:N0} cr? {LoanQuote}")) return;
        var error = _finance.TakeLoan(_pilotId, amount, _mode, DateTime.UtcNow);
        AddLog(error ?? $"Borrowed {amount:N0} cr. The first payment is due in a week.");
        RefreshPilot();
    }

    [RelayCommand]
    private void RepayLoan(LoanRow? loan)
    {
        if (loan is null || !Confirm($"Pay off this loan now for {loan.Balance:N0} cr?")) return;
        AddLog(_finance.RepayLoan(_pilotId, loan.Id, DateTime.UtcNow) ?? "Loan paid off.");
        RefreshPilot();
    }

    // ---------- SimBrief ----------

    partial void OnSimBriefUserChanged(string value)
    {
        if (Ready) _db.SetSetting("simbrief_user", value.Trim());
    }

    private static string PlansFolder()
    {
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "KilicFly", "Flight Plans");
        Directory.CreateDirectory(folder);
        return folder;
    }

    /// <summary>The pilot's latest SimBrief plan. Throws <see cref="FormatException"/> with a readable reason when there is none.</summary>
    private static async Task<SimBriefPlan> FetchSimBriefAsync(string user, CancellationToken cancel)
    {
        using var response = await Http.GetAsync(SimBrief.LatestPlanUrl(user), cancel);
        var body = await response.Content.ReadAsStringAsync(cancel);
        try { return SimBrief.Parse(body); }
        catch (System.Text.Json.JsonException)
        {
            throw new FormatException(response.IsSuccessStatusCode
                ? "SimBrief sent something KilicFly couldn't read."
                : $"SimBrief answered {(int)response.StatusCode}. Check the username or pilot ID.");
        }
    }

    /// <summary>Fetches the pilot's latest SimBrief plan, whatever it is for.</summary>
    [RelayCommand]
    private async Task ImportSimBrief()
    {
        if (string.IsNullOrWhiteSpace(SimBriefUser)) { AddLog("Type your SimBrief username (or pilot ID) first."); return; }
        try { await UseSimBriefAsync(await FetchSimBriefAsync(SimBriefUser.Trim(), CancellationToken.None)); }
        catch (FormatException ex) { AddLog($"SimBrief: {ex.Message}"); }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            AddLog($"Couldn't reach SimBrief: {ex.Message}");
        }
    }

    /// <summary>Takes a SimBrief plan: fills the route and keeps its fuel, payload and MSFS .PLN.</summary>
    private async Task UseSimBriefAsync(SimBriefPlan plan)
    {
        _simBrief = plan;
        _simBriefPln = null;
        if (plan.PlnUrl is { } url)
        {
            try
            {
                var path = Path.Combine(PlansFolder(), $"SimBrief {plan.Origin}-{plan.Destination}.pln");
                await File.WriteAllBytesAsync(path, await Http.GetByteArrayAsync(url));
                _simBriefPln = path;
            }
            catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or IOException or UnauthorizedAccessException)
            {
                AddLog($"Couldn't save the SimBrief plan file: {ex.Message}");
            }
        }
        if (!FlightActive)
        {
            Departure = plan.Origin;
            Arrival = plan.Destination;
            PayloadLbs = plan.PayloadLbs > 0 ? Math.Round(plan.PayloadLbs).ToString("0") : "";
        }
        if (_activeAircraft?.ToType() is { } t && plan.AircraftIcao.Length > 0 && !t.IcaoType.Equals(plan.AircraftIcao, StringComparison.OrdinalIgnoreCase))
            AddLog($"\u26a0 The plan is for {Wording.A(plan.AircraftIcao)}, but your active aircraft is {Wording.A(t.IcaoType)}.");
        var age = plan.GeneratedUtc is { } g ? $", made {(DateTime.UtcNow - g).TotalHours:0.#} h ago" : "";
        AddLog($"SimBrief plan{(plan.FlightNumber is { } fn ? $" {fn}" : "")}: {plan.Summary}{age}.");
        if (plan.Route.Length > 0) AddLog($"Route: {plan.Route}");
        AddLog(_simBriefPln is null
            ? "SimBrief gave no MSFS plan file, so Send plan to MSFS will use KilicFly's own route."
            : $"\u2713 SimBrief plan {plan.Origin} \u2192 {plan.Destination} imported. Send plan to MSFS now sends its route, and Fly uses its block fuel.");
    }

    private async Task OpenSimBrief(IReadOnlyList<JobRow> jobs)
    {
        if (jobs.Count == 0 || !EnsureSimBriefUser()) return;
        await PlanInSimBriefAsync(jobs[0].Dep, jobs[0].Arr, (int)jobs.Sum(j => j.Pax), jobs.Where(j => j.Pax == 0).Sum(j => j.PayloadLbs),
            jobs.FirstOrDefault(j => j.Airline is not null)?.Airline);
    }

    // ---------- career: achievements, daily goals, passport ----------

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    private void RefreshCareer()
    {
        var stats = _career.Stats(_pilotId);
        var unlocked = _career.Unlocked(_pilotId);
        AchievementList.Clear();
        foreach (var a in Achievements.All
                     .OrderByDescending(a => unlocked.ContainsKey(a.Code))
                     .ThenByDescending(a => a.Progress(stats) / a.Target))
            AchievementList.Add(new AchievementView(a, stats, unlocked.GetValueOrDefault(a.Code)));

        DailyGoalList.Clear();
        foreach (var g in _career.Goals(_pilotId, Today)) DailyGoalList.Add(g);
        var (bonusCr, bonusXp) = DailyGoals.Bonus(stats.Rank);
        DailyBonusText = DailyGoalList.All(g => g.Done)
            ? "All three done today, bonus collected. New goals tomorrow."
            : $"Finish all three today for a bonus of {bonusCr:N0} cr and {bonusXp} XP. New goals every day at midnight.";

        PassportList.Clear();
        foreach (var p in _career.Passport(_pilotId)) PassportList.Add(p);
        PassportTitle = $"Airport passport: {Wording.Count(stats.Airports, "airport")} in {Wording.Count(stats.Countries, "country", "countries")}";
        CareerSummary = $"{Wording.Count(stats.Flights, "flight")}, {Wording.Count(stats.JobsDelivered, "job")} delivered, {stats.Hours:N1} h, {stats.TotalNm:N0} nm. " +
                        $"{unlocked.Count} of {Achievements.All.Count} achievements, {Wording.Count(stats.ButterLandings, "butter landing")}.";
    }

    /// <summary>Daily goals and achievements after a flight. Returns lines for the result card.</summary>
    private IEnumerable<string> RecordCareer(FlightOutcome o, bool delivered)
    {
        var r = o.Report;
        var lines = new List<string>();
        try
        {
            var arr = r.ActualArrivalIcao;
            var newAirport = arr is not null && !r.SlewOrTeleport && _career.IsNewAirport(_pilotId, arr, _career.LastFlightId(_pilotId));
            var flight = new GoalFlight(o.Phase == FlightPhase.Completed && !r.SlewOrTeleport, delivered, _activeJobKinds.FirstOrDefault() is var k && _activeJobKinds.Count > 0 ? k : null,
                r.DistanceFlownNm, r.AirMinutes, r.LandingVsFpm ?? 0, o.Score.Score, newAirport, Math.Max(1, _activeJobKinds.Count), _activeJobKinds);
            if (newAirport) lines.Add($"New airport in your passport: {arr}");
            lines.AddRange(_career.RecordFlight(_pilotId, Today, flight));
            lines.AddRange(_career.CheckAchievements(_pilotId).Select(a => $"\U0001F3C6 Achievement: {a.Title} (+{a.RewardCr:N0} cr, +{a.RewardXp} XP)"));
        }
        catch (Exception ex) { lines.Add($"Career update failed: {ex.Message}"); }
        foreach (var l in lines) AddLog(l);
        return lines;
    }

    // ---------- failures and market ----------

    partial void OnAutoLoadChanged(bool value)
    {
        if (Ready) _db.SetSetting("auto_payload", value ? "1" : "0");
    }

    partial void OnAutoFuelChanged(bool value)
    {
        if (Ready) _db.SetSetting("auto_fuel", value ? "1" : "0");
    }

    partial void OnRandomFailuresChanged(bool value)
    {
        if (Ready) _db.SetSetting("random_failures", value ? "1" : "0");
    }

    /// <summary>Rolls a hidden failure for this flight when random failures are on. Worn aircraft fail more often.</summary>
    private FailurePlan? PlanFailure(FleetRow? aircraft, double distanceNm)
    {
        if (!RandomFailures) return null;
        var type = aircraft?.ToType();
        var condition = aircraft is { IsRented: false } owned ? owned.ConditionPct : 100;
        if (_mode.FailureFactor <= 0) return null;
        return Failures.Plan(Random.Shared, condition, type?.MultiEngine ?? false, distanceNm / (type?.CruiseKts ?? 115) * 60, _mode.FailureFactor);
    }

    private static double FuelFactor(string icao) => MarketEvents.FuelPriceFactor(icao, DateOnly.FromDateTime(DateTime.UtcNow));

    // ---------- flight plans ----------

    private bool CanSendPlan() => Ready && Departure.Trim().Length >= 3 && Arrival.Trim().Length >= 3;

    [RelayCommand(CanExecute = nameof(CanSendPlan))]
    private Task SendPlan() => IcaoCode.Clean(Departure) is var dep && IcaoCode.Clean(Arrival) is var arr && FlightActive && dep == arr
        ? SendPlanAsync(dep, arr, _activeMission) : SendPlanAsync(dep, arr);

    /// <summary>
    /// Builds a realistic plan for the aircraft in use, saves it as a .PLN and gives it to MSFS: through the tablet
    /// connector in MSFS 2024, through SimConnect in MSFS 2020. The file is the fallback for loading it by hand.
    /// </summary>
    private async Task SendPlanAsync(string depIcao, string arrIcao, Mission? mission = null)
    {
        if (mission is null && _simBrief is { } sb && sb.Matches(depIcao, arrIcao) && _simBriefPln is { } sbPath && File.Exists(sbPath))
        {
            AddLog($"Sending your SimBrief plan: {sb.Route}");
            await LoadPlanInSim(sbPath);
            return;
        }

        var dep = _db.PlanAirport(depIcao);
        var arr = _db.PlanAirport(arrIcao);
        if (dep is null || arr is null) { AddLog($"Unknown airport: {(dep is null ? depIcao : arrIcao)}"); return; }

        var type = _activeAircraft?.ToType();
        var depStations = _db.WeatherStationsNear(dep.Lat, dep.Lon).Prepend(dep.Icao).ToList();
        var arrStations = _db.WeatherStationsNear(arr.Lat, arr.Lon).Prepend(arr.Icao).ToList();
        var online = await _weather.RefreshAsync(depStations.Concat(arrStations));
        if (!online) AddLog("Couldn't get the current wind (no internet?), so the plan's runways follow the route instead.");
        var depWeather = online ? _weather.NearestMetar(depStations) : null;
        var arrWeather = online ? _weather.NearestMetar(arrStations) : null;
        var plan = FlightPlanner.Build(dep, arr, type, _db.NavaidsBetween(dep.Lat, dep.Lon, arr.Lat, arr.Lon), mission, depWeather, arrWeather);
        string path;
        try
        {
            path = Path.Combine(PlansFolder(), plan.FileName);
            await File.WriteAllTextAsync(path, FlightPlanner.ToPln(plan), new System.Text.UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddLog($"Couldn't save the flight plan: {ex.Message}");
            return;
        }

        MapView.ShowPlan(plan.Waypoints.Select(w => (new MapPoint(w.Lat, w.Lon), w.Ident)).ToList());
        MapTitle = $"Plan: {plan.Summary}";
        AddLog($"Flight plan{(type is null ? "" : $" for the {type.Name}")}: {plan.Summary}.");
        foreach (var note in plan.Notes) AddLog(note);
        if (mission is null && plan.RouteType == "Direct" && plan.DirectNm >= 40 && _db.NavaidCount() == 0)
            AddLog("Direct route: put OurAirports navaids.csv next to airports.csv and restart to get VOR waypoints.");

        await LoadPlanInSim(path);
    }

    private async Task LoadPlanInSim(string path)
    {
        if (OfferToTablet(path)) return;

        var sentAt = DateTime.UtcNow;
        if (!_session.LoadFlightPlan(Path.ChangeExtension(path, null)))
        {
            AddLog($"MSFS isn't connected, so the plan was saved instead: load {path} from the sim's world map (Load/Save).");
            return;
        }
        await Task.Delay(TimeSpan.FromSeconds(2));
        if (!IsMsfs2020)
        {
            AddLog("MSFS 2024 usually ignores plans sent this way. Install the tablet connector in Flight options, " +
                   $"or open the plan yourself in the tablet's flight planner: {path}");
            return;
        }
        AddLog(_session.LastSimExceptionUtc >= sentAt
            ? $"MSFS didn't accept the plan through SimConnect. Load it from the world map instead: {path}"
            : $"Sent to MSFS. If it doesn't show in the flight planner or GPS, load {path} from the world map.");
    }

    // ---------- map ----------

    private void ShowNewFlightOnMap(AirportRef dep, AirportRef arr, Mission? mission = null)
    {
        MapView.ClearTrack();
        MapView.FollowAircraft = true;
        if (mission is not null)
        {
            MapView.ShowMission(new MapPoint(dep.Lat, dep.Lon), dep.Icao, mission.Sketch);
            MapTitle = $"Live: mission from {dep.Icao}";
            return;
        }
        MapView.ShowRoute(new MapPoint(dep.Lat, dep.Lon), dep.Icao, new MapPoint(arr.Lat, arr.Lon), arr.Icao);
        MapTitle = $"Live: {dep.Icao} \u2192 {arr.Icao}";
    }

    /// <summary>A search that found something shows the place on the map.</summary>
    private void OnStopDone(StopResult s)
    {
        if (_activeMission is not { Kind: JobKind.Rescue } m || _missingFound || _db.FindAirport(Departure) is not { } dep) return;
        _missingFound = true;
        var found = m.Stops[s.Index];
        MapView.ShowMission(new MapPoint(dep.Lat, dep.Lon), dep.Icao, m.Sketch with { Stops = [new MapSpot(found.Name, found.Lat, found.Lon)] }, zoom: false);
    }

    partial void OnSelectedFlightChanged(LogbookRow? value)
    {
        if (value is null || FlightActive) return;
        var track = _logbook.Track(value.Id).Select(p => new MapPoint(p.Lat, p.Lon)).ToList();
        var dep = _db.FindAirport(value.Dep);
        var arr = _db.FindAirport(value.Arr);
        MapView.ShowFlight(track,
            dep is null ? null : new MapPoint(dep.Lat, dep.Lon), value.Dep,
            arr is null ? null : new MapPoint(arr.Lat, arr.Lon), value.Arr);
        MapTitle = track.Count > 1
            ? $"Replay: {value.Route} on {value.Date}, {track.Count} track points. Open the Map tab to see it."
            : $"{value.Route} on {value.Date} has no recorded track.";
    }

    [RelayCommand]
    private void FollowAircraft()
    {
        MapView.FollowAircraft = true;
        if (Volatile.Read(ref _latestBox) is { } b) MapView.CentreOn(new MapPoint(b.Value.Lat, b.Value.Lon), 60);
        else if (_db.FindAirport(CurrentAirport) is { } a) MapView.CentreOn(new MapPoint(a.Lat, a.Lon));
    }

    // ---------- hangar ----------

    private bool CanUseHangar(object? _) => Ready && !FlightActive;
    private bool CanRent(object? row) => CanUseHangar(row) && row is CatalogRow { CanRent: true };
    private bool CanBuy(object? row) => CanUseHangar(row) && row is CatalogRow { CanBuy: true };
    private bool CanRepair(object? row) => CanUseHangar(row) && row is FleetRow { CanRepair: true };

    [RelayCommand(CanExecute = nameof(CanRent))]
    private void RentAircraft(object? row)
    {
        if (row is not CatalogRow t) return;
        HangarResult(_hangar.Rent(_pilotId, t.Id), $"Rented {Wording.A(t.Name)} at {CurrentAirport}, {t.EffectiveRent:N0} cr per block hour plus fuel.");
    }

    [RelayCommand(CanExecute = nameof(CanBuy))]
    private void BuyAircraft(object? row)
    {
        if (row is not CatalogRow t) return;
        if (!Confirm($"Buy a new {t.Name} for {t.Price:N0} cr? It will be delivered to {CurrentAirport}.")) return;
        HangarResult(_hangar.Buy(_pilotId, t.Id), $"Bought {Wording.A(t.Name)} for {t.Price:N0} cr.");
    }

    [RelayCommand(CanExecute = nameof(CanUseHangar))]
    private void UseAircraft(object? row)
    {
        if (row is not FleetRow a) return;
        if (a.HasCrew) { AddLog($"{a.CrewName} flies {a.Registration}. Take them off it in the Company tab to fly it yourself."); return; }
        _hangar.SetActive(_pilotId, a.AircraftId);
        HangarResult(null, $"Now flying {a.Registration} {a.Name}.");
    }

    [RelayCommand(CanExecute = nameof(CanRepair))]
    private void RepairAircraft(object? row)
    {
        if (row is not FleetRow a) return;
        if (a.IsRented) { AddLog("Rentals are maintained by their owner."); return; }
        if (a.RepairCost <= 0) { AddLog($"{a.Registration} doesn't need any work."); return; }
        if (!Confirm($"Repair {a.Registration} from {a.ConditionPct:F0} % to 100 % for {a.RepairCost:N0} cr?")) return;
        HangarResult(_hangar.Repair(_pilotId, a.AircraftId), $"{a.Registration} repaired for {a.RepairCost:N0} cr.");
    }

    [RelayCommand(CanExecute = nameof(CanUseHangar))]
    private void ReleaseAircraft(object? row)
    {
        if (row is not FleetRow a) return;
        var question = a.IsRented
            ? $"Return the rented {a.Registration} {a.Name}?"
            : $"Sell {a.Registration} {a.Name} for {a.SaleValue:N0} cr? This can't be undone.";
        if (!Confirm(question)) return;
        HangarResult(_hangar.Release(_pilotId, a.AircraftId),
            a.IsRented ? $"Returned {a.Registration}." : $"Sold {a.Registration} for {a.SaleValue:N0} cr.");
    }

    private bool CanTrain(object? row) => CanUseHangar(row) && row is LicenseRow { Held: false, MissingText: "" };

    [RelayCommand(CanExecute = nameof(CanTrain))]
    private void TrainLicense(object? row)
    {
        if (row is not LicenseRow l || l.Held) return;
        if (l.Cost > 0 && !Confirm($"Train for the {l.Name} license for {l.Cost:N0} cr?")) return;
        HangarResult(_hangar.BuyLicense(_pilotId, l.Code), $"You now hold the {l.Name} license.");
    }

    private void HangarResult(string? error, string success)
    {
        if (error is not null)
        {
            AddLog(error);
            MessageBox.Show(error, "KilicFly", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        AddLog(success);
        RefreshPilot();
        RefreshBoard();
    }

    private static bool Confirm(string question) =>
        MessageBox.Show(question, "KilicFly", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

    private static FlightAircraft ToFlightAircraft(FleetRow a) => new(a.AircraftId, a.Registration, a.ToType(), a.IsRented);

    private void NotifyHangarCommands()
    {
        RentAircraftCommand.NotifyCanExecuteChanged();
        BuyAircraftCommand.NotifyCanExecuteChanged();
        UseAircraftCommand.NotifyCanExecuteChanged();
        RepairAircraftCommand.NotifyCanExecuteChanged();
        ReleaseAircraftCommand.NotifyCanExecuteChanged();
        TrainLicenseCommand.NotifyCanExecuteChanged();
    }

    private bool CanAbort() => FlightActive;

    [RelayCommand(CanExecute = nameof(CanAbort))]
    private void AbortFlight()
    {
        if (_session.Interrupted)
        {
            if (!Confirm("Give up this interrupted flight? There is no pay and there are no costs or penalties. Its jobs go back on the board until they expire.")) return;
            DropFlight();
            return;
        }
        if (!Confirm("Cancel this flight? It will be logged as aborted with no pay.")) return;
        // The sim may have closed while the question was open. Giving up a flight on hold is free.
        if (_session.Interrupted) DropFlight();
        else _session.AbortFlight();
    }

    /// <summary>Gives up the flight on hold: no pay, no costs, and its jobs go back on the board.</summary>
    private void DropFlight()
    {
        _session.DropFlight();
        if (_session.FlightActive) return; // it carried on while the question was open
        foreach (var id in _activeJobIds) _jobs.Unaccept(id);
        _activeJobIds = [];
        _activeJobKinds = [];
        _activeMission = null;
        _activeDeadlineUtc = null;
        FlightActive = false;
        FlightInterrupted = false;
        HasCurrentJob = false;
        Phase = "No flight";
        WaitingFor = "";
        AddLog("Interrupted flight given up: no pay, no costs.");
        RefreshPilot();
        RefreshBoard();
    }

    [ObservableProperty] private bool _flightInterrupted;

    [RelayCommand]
    private void StartOver()
    {
        if (_session.StartOver() is not { } start)
        {
            AddLog($"To start over, load your aircraft at {Departure} in the sim first.");
            return;
        }
        FlightInterrupted = false;
        _activeDeadlineUtc = _activeJobIds.Count > 0 ? start.DeadlineUtc : null;
        UpdateDeadline();
        AddLog("Flight started over: set the parking brake to begin boarding.");
        if (_activeMission is not null && _db.FindAirport(Departure) is { } home)
        {
            _missingFound = false;
            ShowNewFlightOnMap(home, home, _activeMission);
        }
        if (start.Loadout is { } load && _session.ApplyLoadout(load)) AddLog("Loading the aircraft again\u2026");
    }

    /// <summary>Picks up the flight that was in progress when KilicFly closed. It carries on once the sim shows the aircraft.</summary>
    private void RestoreFlight(FlightSave save)
    {
        _activeJobIds = [.. save.Context.JobIds];
        _activeJobKinds = [.. save.Context.JobKinds];
        _activeDeadlineUtc = _activeJobIds.Count > 0 ? save.Plan.DeadlineUtc : null;
        _session.Restore(save, _mode);
        Departure = save.Plan.Departure.Icao;
        Arrival = save.Plan.Arrival.Icao;
        _activeMission = save.Plan.Mission;
        _missingFound = false;
        ShowNewFlightOnMap(save.Plan.Departure, save.Plan.Arrival, _activeMission);
        if (save.Tracker.Report.StopsDone is [{ } done, ..]) OnStopDone(done);
        FlightActive = true;
        FlightInterrupted = true;
        ShowCurrentJob(save.Context.Title, save.Context.Detail);
        Phase = save.Tracker.Phase.Name();
        WaitingFor = _session.WaitingFor ?? "";
        AddLog($"Your flight {save.Plan.Departure.Icao} \u2192 {save.Plan.Arrival.Icao} was interrupted and is saved. It carries on when MSFS is connected.");
    }

    [RelayCommand]
    private void DismissResult() => HasResult = false;

    // ---------- internals ----------

    private sealed record Box(Telemetry Value);
    private Box? _latestBox;

    private async Task StartAsync()
    {
        try { await InitialiseAsync(); }
        catch (Exception ex)
        {
            App.Log("Startup", ex);
            SetupText = $"KilicFly couldn't start properly: {ex.Message} Details are in {App.CrashLogPath}.";
        }
    }

    private async Task InitialiseAsync()
    {
        if (_db.AirportCount() == 0)
        {
            var folder = FindCsvFolder();
            if (folder is null)
            {
                SetupText = "Airport data missing: put OurAirports airports.csv and runways.csv next to KilicFly.exe and restart.";
                return;
            }
            SetupText = $"Importing airports from {folder} ...";
            var (a, r) = await Task.Run(() => new AirportImporter(_db).Import(
                Path.Combine(folder, "airports.csv"), Path.Combine(folder, "runways.csv")));
            SetupText = $"Imported {a:N0} airports and {r:N0} runways.";
        }
        if (_db.NavaidCount() == 0 && FindCsvFolder() is { } navFolder && File.Exists(Path.Combine(navFolder, "navaids.csv")))
        {
            try
            {
                var n = await Task.Run(() => new AirportImporter(_db).ImportNavaids(Path.Combine(navFolder, "navaids.csv")));
                SetupText = $"Imported {n:N0} navaids for flight plans.";
            }
            catch (Exception ex)
            {
                // Only flight plans use them, so a damaged file mustn't stop everything else.
                App.Log("Navaids", ex);
                SetupText = $"navaids.csv couldn't be read, so flight plans have no VORs: {ex.Message}";
            }
        }

        FlightSave? save = null;
        var existing = _db.FirstPilotId();
        if (existing is { } known) save = _logbook.LoadSave(known);
        _logbook.CloseAbandoned(save?.FlightId);
        _jobs.FailAbandoned(save?.Context.JobIds);
        if (existing is { } id) _pilotId = id;
        else
        {
            // Let the main window open first, so the form appears on top of it.
            await _ui.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            var career = Views.Dialogs.NewCareer(Environment.UserName, "LTBA", icao => _db.FindAirport(icao) is not null, canCancel: false);
            if (career is null) { Application.Current.Shutdown(); return; }
            _pilotId = _db.CreatePilot(career.Value.Name, career.Value.Home, career.Value.Mode, career.Value.Start);
        }
        RandomFailures = _db.GetSetting("random_failures") == "1";
        AutoLoad = _db.GetSetting("auto_payload") != "0";
        AutoFuel = _db.GetSetting("auto_fuel") != "0";
        SimBriefUser = _db.GetSetting("simbrief_user") ?? "";
        RefreshPilot();
        Departure = CurrentAirport;
        if (_db.FindAirport(CurrentAirport) is { } home) MapView.CentreOn(new MapPoint(home.Lat, home.Lon), 300);
        Ready = true;
        RefreshBoard();
        if (save is not null) RestoreFlight(save);
        StartConnector();
        _session.Start();
        CompanyTick();
        _companyTimer.Start();
    }

    /// <summary>Looks for the OurAirports CSVs next to the exe and in the folders above it (the repo root).</summary>
    private static string? FindCsvFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "airports.csv")) && File.Exists(Path.Combine(dir.FullName, "runways.csv")))
                return dir.FullName;
        return null;
    }

    private void RefreshPilot()
    {
        // Buying an aircraft or founding a company can unlock achievements too (and old careers get theirs on first start).
        foreach (var a in _career.CheckAchievements(_pilotId))
            AddLog($"\U0001F3C6 Achievement: {a.Title} (+{a.RewardCr:N0} cr, +{a.RewardXp} XP)");
        var p = _db.GetPilot(_pilotId);
        if (p is null) return;
        var rank = Ranks.For(p.Xp);
        var next = Ranks.Next(p.Xp);
        PilotName = p.Name;
        _mode = p.GameMode;
        ModeText = $"{_mode.Name} mode";
        CanJump = _mode.CanJump;
        FailuresAllowed = _mode.FailureFactor > 0;
        RankTitle = rank.Title;
        RankLine = $"{rank.Title}, {p.Xp:N0} XP";
        XpText = next is null ? $"{p.Xp:N0} XP (top rank)" : $"{p.Xp:N0} / {next.MinXp:N0} XP to {next.Title}";
        RankProgress = next is null ? 1 : (double)(p.Xp - rank.MinXp) / (next.MinXp - rank.MinXp);
        CashText = $"{p.Cash:N0} cr";
        HoursText = $"{p.TotalHours:F1} h";
        CurrentAirport = p.CurrentIcao;
        RefreshHangar();
        RefreshCompany();
        RefreshCareer();
        RefreshFinance();

        Logbook.Clear();
        foreach (var row in _logbook.Recent(_pilotId)) Logbook.Add(row);
    }

    private void RefreshLive()
    {
        FlightInterrupted = FlightActive && _session.Interrupted;
        if (FlightInterrupted)
        {
            Phase = "On hold";
            WaitingFor = _session.WaitingFor ?? "";
            UpdateDeadline();
        }
        if (_session.FlightActive && !FlightInterrupted)
        {
            Phase = _session.Phase?.Name() ?? "";
            WaitingFor = _session.WaitingFor ?? "";
            if (HasCurrentJob) UpdateDeadline();
        }
        var box = Volatile.Read(ref _latestBox);
        if (box is null) return;
        var t = box.Value;
        Aircraft = t.AircraftTitle;
        Altitude = $"{t.AltitudeFt:N0} ft";
        Agl = $"{t.AltAglFt:N0} ft";
        GroundSpeed = $"{t.GroundSpeedKts:F0} kt";
        VerticalSpeed = $"{t.VerticalSpeedFpm:+0;-0;0} fpm";
        Fuel = $"{t.FuelLbs:N0} lb";
        Payload = $"{t.PayloadLbs:N0} lb";
        GForce = $"{t.GForce:F2} G";
        OnGround = t.OnGround;
        if (!t.InSimMenu)
            MapView.UpdateAircraft(new MapPoint(t.Lat, t.Lon), t.HeadingTrue, _session.FlightActive);
        ParkingBrake = t.ParkingBrake;
        EnginesRunning = t.AnyEngineRunning;
    }

    /// <summary>Without MSFS nothing is known about the aircraft, so the last numbers mustn't look live.</summary>
    private void ClearLive()
    {
        Volatile.Write(ref _latestBox, null);
        Aircraft = "";
        Altitude = Agl = GroundSpeed = VerticalSpeed = Fuel = Payload = GForce = "\u2013";
        OnGround = ParkingBrake = EnginesRunning = false;
    }

    private void ShowCurrentJob(string title, string detail)
    {
        CurrentJobTitle = title;
        CurrentJobDetail = detail;
        UpdateDeadline();
        HasCurrentJob = true;
    }

    /// <summary>Time left on a job with a deadline; refreshed with the live numbers.</summary>
    private void UpdateDeadline()
    {
        if (_activeDeadlineUtc is not { } due) { CurrentJobDeadline = ""; return; }
        if (_session.Interrupted) { CurrentJobDeadline = "The time limit is paused"; return; }
        var left = due - DateTime.UtcNow;
        CurrentJobDeadline = left > TimeSpan.Zero
            ? $"Time left {(int)left.TotalHours}:{left.Minutes:00} \u00b7 park by {due.ToLocalTime():HH:mm}"
            : $"Late by {(int)(-left).TotalHours}:{(-left).Minutes:00} \u00b7 pay will be halved";
    }

    private void OnFinished(FlightOutcome o)
    {
        FlightActive = false;
        HasCurrentJob = false;
        var r = o.Report;
        var s = o.Score;
        string? standingLine = null;
        var jobDelivered = false;
        if (_activeJobIds.Count > 0)
        {
            var delivered = r.Delivered(o.Phase);
            jobDelivered = delivered;
            foreach (var jobId in _activeJobIds) _jobs.Finish(jobId, delivered, o.FlightId);
            var change = Reputation.Change(delivered, s.Score,
                late: _activeDeadlineUtc is { } due && r.BlockOnUtc > due,
                hardLanding: Scorer.IsHard(r.LandingVsFpm, _mode.Rules),
                aborted: o.Phase == FlightPhase.Aborted);
            // Diverting after a failure is good airmanship: customers don't hold it against you.
            if (o.Failure is not null && r.Diverted && o.Phase == FlightPhase.Completed) change = 0;
            var depRep = _reputation.Apply(_pilotId, r.DepartureIcao, change, delivered);
            if (r.PlannedArrivalIcao == r.DepartureIcao) standingLine = $"Standing {r.DepartureIcao} {change:+0.#;-0.#;0} \u2192 {depRep:F0}";
            else
            {
                var arrRep = _reputation.Apply(_pilotId, r.PlannedArrivalIcao, change / 2, delivered);
                standingLine = $"Standing {r.DepartureIcao} {change:+0.#;-0.#;0} \u2192 {depRep:F0}, {r.PlannedArrivalIcao} {change / 2:+0.#;-0.#;0} \u2192 {arrRep:F0}";
            }
            _activeJobIds = [];
            _activeDeadlineUtc = null;
        }
        Phase = o.Phase.Name();
        WaitingFor = "Flight finished. Start the next one when you're ready.";

        ResultTitle = o.Phase switch
        {
            FlightPhase.Completed when r.SlewOrTeleport => $"Void: {r.DepartureIcao} \u2192 {r.PlannedArrivalIcao}",
            FlightPhase.Completed when r.Diverted => $"Diverted: {r.DepartureIcao} \u2192 {r.ActualArrivalIcao ?? "?"}",
            FlightPhase.Completed when _activeMission is { } m => $"{JobRow.KindName(m.Kind)} {(jobDelivered ? "completed" : "not finished")}: {r.DepartureIcao}",
            FlightPhase.Completed => $"Completed: {r.DepartureIcao} \u2192 {r.ActualArrivalIcao}",
            _ => $"{o.Phase}: {r.DepartureIcao} \u2192 {r.PlannedArrivalIcao}",
        };

        var costs = o.Charges.Sum(c => c.Amount);
        var lines = new List<string>
        {
            $"Score {s.Score}/100    Payout {s.Payout:N0} cr    Costs {costs:N0} cr    Net {s.Payout - costs:+#,0;-#,0;0} cr    XP {s.Xp}",
            $"Block {r.BlockMinutes:F0} min, air {r.AirMinutes:F0} min, {r.DistanceFlownNm:F0} nm, fuel used {r.FuelUsedLbs:F0} lb",
        };
        if (r.LandingVsFpm is { } vs)
            lines.Add($"Landing {vs:F0} fpm ({Scorer.Classify(vs * _mode.Rules.LandingFactor)}{(r.SimTouchdownFpm is { } sv ? $", sim says {sv:F0}" : "")}), {r.LandingG:F2} G, {Wording.Count(r.Bounces, "bounce")}");
        lines.AddRange(r.StopsDone.Select(d => $"{d.Quality * 100,3:0} %  {d.Note}"));
        lines.AddRange(s.Lines.Select(l => $"{l.Points,4:+0;-0}  {l.Reason}"));
        if (standingLine is not null) lines.Add(standingLine);
        if (o.Failure is { } fail) lines.Add($"Failure in flight: {fail.Name}");
        if (o.Aircraft is { } ac)
        {
            lines.Add("");
            lines.Add($"{ac.Registration} {ac.Type.Name}{(ac.Rented ? " (rented)" : o.ConditionLoss < 0.05 ? ": no noticeable wear" : $": condition -{o.ConditionLoss:F1} %")}");
            lines.AddRange(o.Charges.Select(c => $"{-c.Amount,8:#,0}  {c.Note}"));
        }
        lines.AddRange(s.Warnings.Select(w => $"\u26a0 {w}"));
        if (o.Aircraft is { } flown && !string.IsNullOrWhiteSpace(r.AircraftTitle) && !flown.Type.MatchesTitle(r.AircraftTitle))
            lines.Add($"\u26a0 You flew the sim's \"{r.AircraftTitle}\", but {flown.Registration} is {Wording.A(flown.Type.Name)}. No penalty yet.");
        var career = RecordCareer(o, jobDelivered).ToList();
        if (career.Count > 0) { lines.Add(""); lines.AddRange(career); }
        _activeJobKinds = [];
        _activeMission = null;
        ResultBody = string.Join(Environment.NewLine, lines);
        HasResult = true;

        RefreshPilot();
        Departure = CurrentAirport;
        Arrival = "";
        PayloadLbs = "";
        RefreshBoard();
    }

    private readonly MessageLog _messageLog = new(Path.Combine(Path.GetDirectoryName(App.CrashLogPath)!, "messages.log"));

    private void AddLog(string m)
    {
        _messageLog.Add(DateTime.Now, m);
        LastMessage = m;
        if (FreeFlightOpen || OptionsOpen || AirlineOpen) CardMessage = m;
        Events.Insert(0, $"{DateTime.Now:HH:mm:ss}  {m}");
        while (Events.Count > 200) Events.RemoveAt(Events.Count - 1);
    }

    private bool _disposed;

    public void Dispose()
    {
        _disposed = true;
        _simBriefWatch?.Cancel();
        _uiTimer.Stop();
        _companyTimer.Stop();
        _connector.Dispose();
        _session.Dispose();
    }
}

public sealed record AircraftChoice(long Id, string Text);

public sealed class AchievementView(Achievement a, CareerStats stats, string? unlockedUtc)
{
    public string Mark => Unlocked ? "\u2605" : "\u2606";
    public string Title => a.Title;
    public string Description => a.Description;
    public bool Unlocked => unlockedUtc is not null;
    public double Percent => Unlocked ? 100 : Math.Clamp(100 * a.Progress(stats) / a.Target, 0, 100);
    public int RewardCr => a.RewardCr;
    public string RewardText => $"{a.RewardCr:N0} cr \u00b7 {a.RewardXp:N0} XP";
    public string ProgressText => Unlocked ? "Done" : $"{a.Progress(stats):N0} / {a.Target:N0}";
    public string UnlockedText => DateTime.TryParse(unlockedUtc, null, System.Globalization.DateTimeStyles.AssumeUniversal, out var d)
        ? d.ToLocalTime().ToString("d MMM yyyy") : "";
}
