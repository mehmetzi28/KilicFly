# KilicFly

A career mode for Microsoft Flight Simulator 2020 and 2024: jobs, money, hangar and logbook,
scored from live SimConnect telemetry. Windows desktop app (WPF) with a local SQLite database.

## Layout

| Project | What it is | Depends on |
| --- | --- | --- |
| `src/KilicFly.Core` | Telemetry model, `FlightTracker` state machine, `Scorer`, geo math. No Windows deps. | nothing |
| `src/KilicFly.Data` | SQLite schema (`Schema.sql`), `Database`, `AirportImporter` (OurAirports), `FlightLogRepository` | Core, Microsoft.Data.Sqlite, Dapper |
| `src/KilicFly.Sim` | `SimConnectClient`: connects, auto-reconnects, streams `Telemetry` every sim frame | Core, MSFS SDK |
| `src/KilicFly.App` | Desktop app (WPF): job board, hangar, map, live flight bar, company, logbook, finance, career | all of the above |
| `src/KilicFly.Probe` | Console app: live telemetry, CSV import, track and score a flight | all of the above |
| `connector` | The KilicFly app for the MSFS 2024 tablet (JavaScript). `npm install && npm run build && npm test` | Node, only to change it |
| `tests/KilicFly.Tests` | Tests of the flight tracking, scoring, jobs, economy, company, recovery and import | Core, Data |


## Setup (once)

1. Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) (x64) and Visual Studio 2022/2026 or Rider.
2. Install the MSFS SDK: in MSFS, Options > General > Developers > Developer Mode on, then
   Help > SDK Installer. The installer sets `MSFS2024_SDK` (2024) or `MSFS_SDK` (2020).
   Open a **new** terminal afterwards so the variable is visible.
   - If your SDK is elsewhere: `dotnet build -p:SimConnectSdkRoot="D:\MSFS 2024 SDK"`
3. The build copies `SimConnect.dll` (native) next to the exe. The app must run as x64.

## Run

```powershell
cd KilicFly
dotnet test tests/KilicFly.Tests                         # logic tests, no sim needed

# 1. Load airports + runways (the two OurAirports CSVs in this folder) into %LOCALAPPDATA%\KilicFly\kilicfly.db
dotnet run --project src/KilicFly.Probe -- import .

# 2. Start MSFS, load a flight, then watch raw telemetry
dotnet run --project src/KilicFly.Probe

# 3. Track and score a real flight (optional 3rd arg: contracted payload in lbs)
dotnet run --project src/KilicFly.Probe -- fly LTBA LTFM
```

Or use the desktop app instead of the console:

```powershell
dotnet run --project src/KilicFly.App
```

Pick a job on the board and press **Fly this job**, or press **New free flight** at the bottom. The bar at the
bottom then says what to do next.

### Real airline flights

The job board has up to five real airline flights that suit your aircraft (filter: **Airline**), paid like any other job.
**Real airline flights** at the bottom lists the rest, one per airline and destination; **Take job and plan it** puts one on the board. Press
**SimBrief** on a job and it opens in the browser with the flight filled in; choose a route there (real-world ones are
marked) and press Generate. KilicFly checks every 10 seconds for
20 minutes and imports the plan by itself, then **Send plan to MSFS** sends it. You need a free SimBrief account.

### Missions

For single, twin and turboprop aircraft, the board also has missions that end where they began (`Missions.cs`):

- **Sightseeing tour**: pass each sight within 1 nm, 1,000 to 5,000 ft above ground, in any order.
- **Skydiving**: climb to the jump height, slow down and fly straight over the drop zone.
- **Search and rescue** (from Private Pilot): search the circled area below 2,500 ft with the help of the emergency
  beacon's signal, then circle over the place for two and a half minutes.
- **Bush supply run**: take supplies to one to three short strips, unpaved ones first if the aircraft can use them. Land
  at each, in any order, and stand still for a minute (the engine may keep running). A strip pays in full for a landing at
  300 fpm or softer. Then fly home. Strips come from OurAirports, so a small one can look different in the sim.

Precise flying earns full pay, sloppier flying down to 60 % of a part's share, and Casual mode takes half as much off.
The sights come from Wikidata (CC0, `Landmarks.cs`) and from towns with a small airfield.

### Flight plans in MSFS 2024

MSFS 2024 ignores plans sent over SimConnect. In KilicFly, open **Flight options** and press **Install** next to
"MSFS 2024 tablet connector", then restart MSFS. From then on **Send plan** loads the route into the tablet's flight
planner, the aircraft's GPS and ATC, and KilicFly says what MSFS confirmed. The app talks to KilicFly on this PC only
(`127.0.0.1:47824`). MSFS 2020 still gets plans over SimConnect.

Small planes (cruising below 18,000 ft) get VFR plans, bigger ones IFR. The runways face the real wind right now,
taken from the airport's own weather report or the nearest one within 25 nm. In calm wind, or without a report, they
follow the route. Set MSFS to live weather to have the same wind there.

For `fly`: spawn parked at the departure airport, set the parking brake and wait 60 s for
boarding, then taxi, fly, land, park with the brake set and engines off, and wait 60 s for
unloading. The probe prints each phase change, then the score sheet, and writes the flight
to the logbook.

## Tuning

Every threshold (takeoff speed, airport radius, debounce times, bounce rules) is in
`src/KilicFly.Core/FlightRules.cs`. Scoring bands and payout math are in `Scorer.cs`.

## Pictures, font and map data

- Aircraft photos (`src/KilicFly.App/Assets/Aircraft`) come from Wikimedia Commons under free licenses. Author, license
  and source page of each one are in `credits.json`, and in the app under Hangar > Photo credits. Keep that list with the photos.
- The B612 font (`src/KilicFly.App/Assets/Fonts`) is under the SIL Open Font License, included as `OFL.txt`.
- The coastlines on the job board map are Natural Earth data (public domain).
- The airline flights come from the [Virtual Radar Server standing data](https://github.com/vradarserver/standing-data)
  (CC0), downloaded once a week to `%LOCALAPPDATA%\KilicFly\airlines`. Volunteers keep it, so some flights are out of date.
  Which ones are in the air comes from [adsb.lol](https://www.adsb.lol) (ODbL). Neither has the route (waypoints): that is SimBrief's.
