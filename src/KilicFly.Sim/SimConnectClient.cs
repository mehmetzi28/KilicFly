using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using KilicFly.Core;
using Microsoft.FlightSimulator.SimConnect;

namespace KilicFly.Sim;

/// <summary>
/// Connects to MSFS 2020/2024, retries until the sim is running, and raises
/// <see cref="TelemetryReceived"/> every sim frame. Uses an event handle instead of a window
/// message pump, so it works from a console app, a WPF app or a background service.
/// Events are raised on the SimConnect worker thread: marshal to the UI thread yourself
/// (Dispatcher.InvokeAsync in WPF).
/// </summary>
public sealed class SimConnectClient
{
    private enum Definition { Aircraft, LoadoutInfo, StationBase = 1000, StationWeightBase = 2000, TankLevelBase = 3000 }
    private enum Request { Aircraft, LoadoutInfo, StationBase = 1000 }
    private const int MaxStations = 40;
    private enum SystemEvent { Crashed, SimStart, SimStop, Pause }
    private enum ClientEvent : uint { FailureBase = 100 }     // FailureBase + (int)FailureKind
    private enum Group : uint { Highest = 1 }   // SIMCONNECT_GROUP_PRIORITY_HIGHEST (a static field, not a constant, in the real SDK)

    private readonly ConcurrentQueue<FailureKind> _toggles = new();
    private readonly ConcurrentQueue<string> _planLoads = new();
    private readonly ConcurrentQueue<LoadoutRequest> _loadouts = new();
    private LoadoutJob? _loadout; // only touched on the SimConnect thread

    private sealed class LoadoutJob(LoadoutRequest request)
    {
        public LoadoutRequest Request { get; } = request;
        public int StationCount = -1;
        public double FuelCapacityLbs;
        public readonly List<int> TankIndexes = [];
        public readonly Dictionary<int, PayloadStation> Stations = [];
        public DateTime StartedUtc = DateTime.UtcNow;
    }

    /// <summary>Raised on the SimConnect thread once a loadout has been written to the aircraft (arg: what was loaded).</summary>
    public event Action<string>? LoadoutApplied;

    /// <summary>
    /// Loads a job into the aircraft: reads its payload stations and tanks, spreads the payload with
    /// <see cref="Loadout.Plan"/> and writes the station weights (and fuel). False when the sim isn't connected.
    /// </summary>
    public bool ApplyLoadout(LoadoutRequest request)
    {
        if (!IsConnected) return false;
        _loadouts.Enqueue(request);
        return true;
    }
    private long _lastExceptionTicks;

    /// <summary>When SimConnect last refused a request (UTC), so a caller can tell whether its request failed.</summary>
    public DateTime LastExceptionUtc => new(Interlocked.Read(ref _lastExceptionTicks), DateTimeKind.Utc);

    /// <summary>Asks the sim to load a .PLN flight plan (path without the extension is fine). Sent from the SimConnect thread.</summary>
    public bool LoadFlightPlan(string path)
    {
        if (!IsConnected) return false;
        _planLoads.Enqueue(path);
        return true;
    }

    private const string AppName = "KilicFly";

    public event Action<Telemetry>? TelemetryReceived;
    public event Action<string>? Connected;      // arg: sim name reported by SimConnect
    public event Action? Disconnected;
    public event Action? Crashed;
    public event Action<bool>? PauseChanged;
    public event Action<string>? Log;

    public bool IsConnected { get; private set; }

    /// <summary>Toggles a failure in the sim (on if it is off, off if it is on). Sent from the SimConnect thread.</summary>
    public void ToggleFailure(FailureKind kind) => _toggles.Enqueue(kind);

    /// <summary>
    /// Runs until <paramref name="ct"/> is cancelled. Reconnects automatically when the sim
    /// is closed and started again.
    /// </summary>
    public Task RunAsync(CancellationToken ct, TimeSpan? retryEvery = null) =>
        Task.Factory.StartNew(() => Loop(ct, retryEvery ?? TimeSpan.FromSeconds(5)),
            ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);

    private void Loop(CancellationToken ct, TimeSpan retry)
    {
        while (!ct.IsCancellationRequested)
        {
            using var signal = new EventWaitHandle(false, EventResetMode.AutoReset);
            SimConnect? sc = null;
            try
            {
                try { sc = new SimConnect(AppName, IntPtr.Zero, 0, signal, 0); _definedStations = 0; }
                catch (COMException) { sc = null; } // MSFS isn't running (or is still loading): just try again later
                if (sc is null) { ct.WaitHandle.WaitOne(retry); continue; }
                Wire(sc);
                var quit = false;
                sc.OnRecvQuit += (_, _) => quit = true;

                while (!ct.IsCancellationRequested && !quit)
                {
                    if (signal.WaitOne(TimeSpan.FromMilliseconds(500)))
                        sc.ReceiveMessage(); // dispatches to the OnRecv* handlers below
                    while (IsConnected && _planLoads.TryDequeue(out var plan))
                        sc.FlightPlanLoad(plan);
                    while (IsConnected && _loadouts.TryDequeue(out var load))
                    {
                        _loadout = new LoadoutJob(load);
                        sc.RequestDataOnSimObject(Request.LoadoutInfo, Definition.LoadoutInfo, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                            SIMCONNECT_PERIOD.ONCE, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
                    }
                    if (_loadout is { } pending && DateTime.UtcNow - pending.StartedUtc > TimeSpan.FromSeconds(10))
                    {
                        _loadout = null;
                        Log?.Invoke("The sim didn't answer about the aircraft's payload stations: load the payload in the sim's menu.");
                    }
                    while (IsConnected && _toggles.TryDequeue(out var kind))
                        sc.TransmitClientEvent(SimConnect.SIMCONNECT_OBJECT_ID_USER, (ClientEvent)((uint)ClientEvent.FailureBase + (uint)kind),
                            0, Group.Highest, SIMCONNECT_EVENT_FLAG.GROUPID_IS_PRIORITY);
                }
            }
            catch (COMException ex)
            {
                // The connection broke (usually MSFS closing). 0xC000014B = pipe gone: not worth a log line.
                if ((uint)ex.HResult != 0xC000014B) Log?.Invoke($"SimConnect connection lost (0x{(uint)ex.HResult:X8}): {ex.Message}");
            }
            finally
            {
                _toggles.Clear(); // a queued toggle must never fire into the next session
                _planLoads.Clear();
                _loadouts.Clear();
                _loadout = null;
                if (IsConnected)
                {
                    IsConnected = false;
                    Disconnected?.Invoke();
                }
                sc?.Dispose();
            }

            if (!ct.IsCancellationRequested) ct.WaitHandle.WaitOne(retry);
        }
    }

    private void Wire(SimConnect sc)
    {
        sc.OnRecvOpen += (s, data) =>
        {
            IsConnected = true;
            Connected?.Invoke($"{data.szApplicationName} {data.dwApplicationVersionMajor}.{data.dwApplicationVersionMinor}");
            Subscribe(s);
        };

        sc.OnRecvException += (_, data) =>
        {
            Interlocked.Exchange(ref _lastExceptionTicks, DateTime.UtcNow.Ticks);
            Log?.Invoke($"SimConnect exception {(SIMCONNECT_EXCEPTION)data.dwException} (send id {data.dwSendID}, index {data.dwIndex})");
        };

        sc.OnRecvSimobjectData += (s, data) =>
        {
            var request = (Request)data.dwRequestID;
            if (request == Request.Aircraft)
            {
                var v = (SimVarsStruct)data.dwData[0];
                TelemetryReceived?.Invoke(ToTelemetry(v));
            }
            else if (request == Request.LoadoutInfo) OnLoadoutInfo(s, (LoadoutInfoStruct)data.dwData[0]);
            else if (request >= Request.StationBase && request < Request.StationBase + MaxStations)
                OnStation(s, (int)(request - Request.StationBase) + 1, (StationStruct)data.dwData[0]);
        };

        sc.OnRecvEvent += (_, data) =>
        {
            switch ((SystemEvent)data.uEventID)
            {
                case SystemEvent.Crashed: Crashed?.Invoke(); break;
                case SystemEvent.Pause: PauseChanged?.Invoke(data.dwData != 0); break;
            }
        };
    }

    private static void Subscribe(SimConnect sc)
    {
        foreach (var (name, unit, type) in SimVars.Definitions)
            sc.AddToDataDefinition(Definition.Aircraft, name, unit, type, 0.0f, SimConnect.SIMCONNECT_UNUSED);
        sc.RegisterDataDefineStruct<SimVarsStruct>(Definition.Aircraft);

        // Every sim frame: needed to catch the touchdown vertical speed. The tracker is cheap.
        sc.RequestDataOnSimObject(Request.Aircraft, Definition.Aircraft, SimConnect.SIMCONNECT_OBJECT_ID_USER,
            SIMCONNECT_PERIOD.SIM_FRAME, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);

        foreach (var kind in Enum.GetValues<FailureKind>())
            sc.MapClientEventToSimEvent((ClientEvent)((uint)ClientEvent.FailureBase + (uint)kind), Failures.SimEvent(kind));

        DefineLoadout(sc);

        sc.SubscribeToSystemEvent(SystemEvent.Crashed, "Crashed");
        sc.SubscribeToSystemEvent(SystemEvent.SimStart, "SimStart");
        sc.SubscribeToSystemEvent(SystemEvent.SimStop, "SimStop");
        sc.SubscribeToSystemEvent(SystemEvent.Pause, "Pause");
    }

    private int _definedStations; // station definitions are added once per connection, only as many as the aircraft has

    private void DefineStations(SimConnect sc, int count)
    {
        for (var i = _definedStations + 1; i <= count; i++)
        {
            var read = Definition.StationBase + (i - 1);
            sc.AddToDataDefinition(read, $"PAYLOAD STATION NAME:{i}", null, SIMCONNECT_DATATYPE.STRING64, 0, SimConnect.SIMCONNECT_UNUSED);
            sc.AddToDataDefinition(read, $"PAYLOAD STATION WEIGHT:{i}", "pounds", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<StationStruct>(read);

            var write = Definition.StationWeightBase + (i - 1);
            sc.AddToDataDefinition(write, $"PAYLOAD STATION WEIGHT:{i}", "pounds", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<SingleValue>(write);
        }
        _definedStations = Math.Max(_definedStations, count);
    }

    private void OnLoadoutInfo(SimConnect sc, in LoadoutInfoStruct info)
    {
        if (_loadout is not { } job) return;
        job.StationCount = Math.Clamp((int)Math.Round(info.StationCount), 0, MaxStations);
        var caps = info.Capacities();
        for (var i = 0; i < caps.Length; i++)
            if (caps[i] > 0.01) { job.TankIndexes.Add(i); job.FuelCapacityLbs += caps[i] * info.FuelLbsPerGallon; }

        if (job.StationCount == 0) { Finish(sc, job); return; }
        DefineStations(sc, job.StationCount);
        for (var i = 1; i <= job.StationCount; i++)
            sc.RequestDataOnSimObject(Request.StationBase + (i - 1), Definition.StationBase + (i - 1), SimConnect.SIMCONNECT_OBJECT_ID_USER,
                SIMCONNECT_PERIOD.ONCE, SIMCONNECT_DATA_REQUEST_FLAG.DEFAULT, 0, 0, 0);
    }

    private void OnStation(SimConnect sc, int index, in StationStruct st)
    {
        if (_loadout is not { } job || index > job.StationCount) return;
        job.Stations[index] = new PayloadStation(index, (st.Name ?? "").Trim(), st.WeightLbs);
        if (job.Stations.Count == job.StationCount) Finish(sc, job);
    }

    private void Finish(SimConnect sc, LoadoutJob job)
    {
        _loadout = null;
        var plan = Loadout.Plan(job.Stations.Values.OrderBy(s => s.Index).ToList(), job.Request, job.FuelCapacityLbs);
        foreach (var (index, lbs) in plan.Stations)
            sc.SetDataOnSimObject(Definition.StationWeightBase + (index - 1), SimConnect.SIMCONNECT_OBJECT_ID_USER,
                SIMCONNECT_DATA_SET_FLAG.DEFAULT, new SingleValue { Value = lbs });
        if (plan.FuelFraction is { } f)
            foreach (var t in job.TankIndexes)
                sc.SetDataOnSimObject(Definition.TankLevelBase + t, SimConnect.SIMCONNECT_OBJECT_ID_USER,
                    SIMCONNECT_DATA_SET_FLAG.DEFAULT, new SingleValue { Value = f });
        LoadoutApplied?.Invoke(plan.Summary);
    }

    private static void DefineLoadout(SimConnect sc)
    {
        sc.AddToDataDefinition(Definition.LoadoutInfo, "PAYLOAD STATION COUNT", "number", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
        sc.AddToDataDefinition(Definition.LoadoutInfo, "FUEL WEIGHT PER GALLON", "pounds", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
        foreach (var tank in Loadout.TankNames)
            sc.AddToDataDefinition(Definition.LoadoutInfo, $"FUEL TANK {tank} CAPACITY", "gallons", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
        sc.RegisterDataDefineStruct<LoadoutInfoStruct>(Definition.LoadoutInfo);

        for (var t = 0; t < Loadout.TankNames.Length; t++)
        {
            var def = Definition.TankLevelBase + t;
            sc.AddToDataDefinition(def, $"FUEL TANK {Loadout.TankNames[t]} LEVEL", "percent over 100", SIMCONNECT_DATATYPE.FLOAT64, 0, SimConnect.SIMCONNECT_UNUSED);
            sc.RegisterDataDefineStruct<SingleValue>(def);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Ansi, Pack = 1)]
    private struct StationStruct
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Name;
        public double WeightLbs;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct SingleValue { public double Value; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct LoadoutInfoStruct
    {
        public double StationCount, FuelLbsPerGallon;
        public double LeftMain, RightMain, Center, Center2, Center3, LeftAux, RightAux, LeftTip, RightTip, External1, External2;
        public readonly double[] Capacities() => [LeftMain, RightMain, Center, Center2, Center3, LeftAux, RightAux, LeftTip, RightTip, External1, External2];
    }

    private static Telemetry ToTelemetry(in SimVarsStruct v) => new(
        TimeUtc: DateTime.UtcNow,
        AircraftTitle: v.Title ?? "",
        Lat: v.Latitude,
        Lon: v.Longitude,
        AltitudeFt: v.AltitudeFt,
        AltAglFt: v.AltAglFt,
        HeadingTrue: v.HeadingTrue,
        GroundSpeedKts: v.GroundSpeedKts,
        IasKts: v.IasKts,
        VerticalSpeedFpm: v.VerticalSpeedFpm,
        OnGround: v.OnGround > 0.5,
        FuelLbs: v.FuelLbs,
        TotalWeightLbs: v.TotalWeightLbs,
        EmptyWeightLbs: v.EmptyWeightLbs,
        ParkingBrake: v.ParkingBrake > 0.5,
        BatteryMaster: v.BatteryMaster > 0.5,
        AnyEngineRunning: v.Eng1 > 0.5 || v.Eng2 > 0.5 || v.Eng3 > 0.5 || v.Eng4 > 0.5,
        GForce: v.GForce,
        Overspeed: v.Overspeed > 0.5,
        StallWarning: v.Stall > 0.5,
        SimRate: v.SimRate,
        TouchdownNormalVelocityFps: v.TouchdownNormalVelocityFps,
        PitchDeg: v.PitchDeg,
        BankDeg: v.BankDeg);
}
