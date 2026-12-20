-- KilicFly SQLite schema v1 (later versions are migrations in Database.cs)
PRAGMA foreign_keys = ON;
PRAGMA journal_mode = WAL;

CREATE TABLE IF NOT EXISTS schema_version (version INTEGER NOT NULL);

-- ---------- Reference data (imported from OurAirports CSV) ----------
CREATE TABLE IF NOT EXISTS airports (
    ident         TEXT PRIMARY KEY,          -- ICAO / OurAirports ident, e.g. LTFM
    type          TEXT NOT NULL,             -- large_airport, medium_airport, small_airport, heliport, seaplane_base, closed
    name          TEXT NOT NULL,
    lat           REAL NOT NULL,
    lon           REAL NOT NULL,
    elevation_ft  INTEGER,
    iso_country   TEXT,
    municipality  TEXT,
    iata_code     TEXT,
    longest_rwy_ft INTEGER,                  -- denormalised from runways for fast job generation
    has_paved_rwy INTEGER NOT NULL DEFAULT 0
);
CREATE INDEX IF NOT EXISTS ix_airports_latlon ON airports(lat, lon);

CREATE TABLE IF NOT EXISTS runways (
    id            INTEGER PRIMARY KEY,       -- OurAirports runway id
    airport_ident TEXT NOT NULL REFERENCES airports(ident),
    length_ft     INTEGER,
    width_ft      INTEGER,
    surface       TEXT,                      -- ASP, CON, GRS, GRV, DIRT, WATER ...
    lighted       INTEGER NOT NULL DEFAULT 0,
    closed        INTEGER NOT NULL DEFAULT 0,
    le_ident      TEXT, le_lat REAL, le_lon REAL, le_heading_deg REAL,
    he_ident      TEXT, he_lat REAL, he_lon REAL, he_heading_deg REAL
);
CREATE INDEX IF NOT EXISTS ix_runways_airport ON runways(airport_ident);

-- ---------- Progression ----------
CREATE TABLE IF NOT EXISTS licenses (
    code          TEXT PRIMARY KEY,          -- SEP, MEP, TP, RJ, AL
    name          TEXT NOT NULL,
    min_rank      INTEGER NOT NULL,
    cost          INTEGER NOT NULL,          -- training cost in credits
    min_hours     REAL NOT NULL DEFAULT 0
);

CREATE TABLE IF NOT EXISTS pilots (
    id            INTEGER PRIMARY KEY,
    name          TEXT NOT NULL,
    callsign      TEXT,
    xp            INTEGER NOT NULL DEFAULT 0,
    rank          INTEGER NOT NULL DEFAULT 1, -- derived from xp, cached
    cash          INTEGER NOT NULL DEFAULT 0, -- whole credits; ledger in transactions
    home_icao     TEXT NOT NULL REFERENCES airports(ident),
    current_icao  TEXT NOT NULL REFERENCES airports(ident),
    total_hours   REAL NOT NULL DEFAULT 0,
    created_at    TEXT NOT NULL DEFAULT (datetime('now'))
);

CREATE TABLE IF NOT EXISTS pilot_licenses (
    pilot_id      INTEGER NOT NULL REFERENCES pilots(id) ON DELETE CASCADE,
    license_code  TEXT NOT NULL REFERENCES licenses(code),
    earned_at     TEXT NOT NULL DEFAULT (datetime('now')),
    PRIMARY KEY (pilot_id, license_code)
);

-- ---------- Hangar ----------
CREATE TABLE IF NOT EXISTS aircraft_types (
    id              INTEGER PRIMARY KEY,
    name            TEXT NOT NULL,           -- "Cessna 172 Skyhawk"
    icao_type       TEXT,                    -- C172
    title_match     TEXT NOT NULL,           -- substring matched against SimVar TITLE
    license_code    TEXT NOT NULL REFERENCES licenses(code),
    seats           INTEGER NOT NULL,
    empty_weight_lbs INTEGER NOT NULL,
    mtow_lbs        INTEGER NOT NULL,
    max_payload_lbs INTEGER NOT NULL,
    max_fuel_lbs    INTEGER NOT NULL,
    fuel_type       TEXT NOT NULL,           -- AVGAS, JETA
    burn_lbs_hr     INTEGER NOT NULL,
    cruise_kts      INTEGER NOT NULL,
    range_nm        INTEGER NOT NULL,
    min_runway_ft   INTEGER NOT NULL,
    unpaved_ok      INTEGER NOT NULL DEFAULT 0,
    price           INTEGER NOT NULL,
    rent_per_hour   INTEGER NOT NULL,
    maint_per_hour  INTEGER NOT NULL
);

CREATE TABLE IF NOT EXISTS aircraft (
    id              INTEGER PRIMARY KEY,
    type_id         INTEGER NOT NULL REFERENCES aircraft_types(id),
    pilot_id        INTEGER REFERENCES pilots(id),   -- NULL = for sale on the market
    registration    TEXT NOT NULL UNIQUE,
    ownership       TEXT NOT NULL CHECK (ownership IN ('market','owned','rented')),
    location_icao   TEXT NOT NULL REFERENCES airports(ident),
    airframe_hours  REAL NOT NULL DEFAULT 0,
    hours_since_check REAL NOT NULL DEFAULT 0,
    condition_pct   REAL NOT NULL DEFAULT 100,       -- wear: hours + hard landings
    fuel_lbs        REAL NOT NULL DEFAULT 0,
    asking_price    INTEGER,                          -- market listings
    rent_until      TEXT,
    status          TEXT NOT NULL DEFAULT 'available'
                    CHECK (status IN ('available','in_flight','maintenance','grounded'))
);
CREATE INDEX IF NOT EXISTS ix_aircraft_pilot ON aircraft(pilot_id);
CREATE INDEX IF NOT EXISTS ix_aircraft_location ON aircraft(location_icao);

-- ---------- Jobs ----------
CREATE TABLE IF NOT EXISTS jobs (
    id              INTEGER PRIMARY KEY,
    pilot_id        INTEGER REFERENCES pilots(id),    -- NULL until accepted
    aircraft_id     INTEGER REFERENCES aircraft(id),
    kind            TEXT NOT NULL CHECK (kind IN ('cargo','charter','bush','medical')),
    dep_icao        TEXT NOT NULL REFERENCES airports(ident),
    arr_icao        TEXT NOT NULL REFERENCES airports(ident),
    distance_nm     REAL NOT NULL,
    pax             INTEGER NOT NULL DEFAULT 0,
    payload_lbs     INTEGER NOT NULL,
    cargo_desc      TEXT,
    required_license TEXT NOT NULL REFERENCES licenses(code),
    min_rank        INTEGER NOT NULL DEFAULT 1,
    reward          INTEGER NOT NULL,
    xp_reward       INTEGER NOT NULL,
    deadline_utc    TEXT,                             -- medical / VIP time limit
    expires_utc     TEXT NOT NULL,                    -- disappears from the board
    status          TEXT NOT NULL DEFAULT 'available'
                    CHECK (status IN ('available','accepted','in_progress','completed','failed','expired')),
    created_utc     TEXT NOT NULL DEFAULT (datetime('now')),
    accepted_utc    TEXT
);
CREATE INDEX IF NOT EXISTS ix_jobs_board ON jobs(dep_icao, status);

-- ---------- Logbook ----------
CREATE TABLE IF NOT EXISTS flight_logs (
    id               INTEGER PRIMARY KEY,
    pilot_id         INTEGER NOT NULL REFERENCES pilots(id),
    job_id           INTEGER REFERENCES jobs(id),
    aircraft_id      INTEGER REFERENCES aircraft(id),
    sim_title        TEXT,                    -- SimVar TITLE, for audits
    sim_version      TEXT,                    -- 2020 / 2024
    dep_icao         TEXT NOT NULL,
    arr_icao_planned TEXT,
    arr_icao_actual  TEXT,
    block_off_utc    TEXT,
    takeoff_utc      TEXT,
    landing_utc      TEXT,
    block_on_utc     TEXT,
    air_minutes      REAL,
    block_minutes    REAL,
    distance_nm      REAL,
    fuel_used_lbs    REAL,
    landing_vs_fpm   REAL,                    -- negative = descending
    landing_g        REAL,
    max_g            REAL,
    min_g            REAL,
    bounces          INTEGER NOT NULL DEFAULT 0,
    overspeed_sec    REAL NOT NULL DEFAULT 0,
    stall_sec        REAL NOT NULL DEFAULT 0,
    max_sim_rate     REAL NOT NULL DEFAULT 1,
    slew_or_teleport INTEGER NOT NULL DEFAULT 0,
    score            INTEGER,                 -- 0..100
    payout           INTEGER,
    xp_earned        INTEGER,
    result           TEXT NOT NULL DEFAULT 'in_progress'
                     CHECK (result IN ('in_progress','completed','diverted','failed','crashed','aborted'))
);
CREATE INDEX IF NOT EXISTS ix_flight_logs_pilot ON flight_logs(pilot_id, id DESC);

CREATE TABLE IF NOT EXISTS flight_events (     -- phase changes, penalties, notes
    id          INTEGER PRIMARY KEY,
    flight_id   INTEGER NOT NULL REFERENCES flight_logs(id) ON DELETE CASCADE,
    t_utc       TEXT NOT NULL,
    kind        TEXT NOT NULL,                 -- phase, penalty, touchdown, bounce ...
    detail      TEXT                           -- JSON
);

CREATE TABLE IF NOT EXISTS track_points (      -- 1 point / 10 s for the map replay
    flight_id   INTEGER NOT NULL REFERENCES flight_logs(id) ON DELETE CASCADE,
    t_utc       TEXT NOT NULL,
    lat REAL NOT NULL, lon REAL NOT NULL, alt_ft REAL NOT NULL,
    gs_kts REAL NOT NULL, vs_fpm REAL NOT NULL
);
CREATE INDEX IF NOT EXISTS ix_track_flight ON track_points(flight_id);

-- ---------- Economy ledger ----------
CREATE TABLE IF NOT EXISTS transactions (
    id          INTEGER PRIMARY KEY,
    pilot_id    INTEGER NOT NULL REFERENCES pilots(id),
    t_utc       TEXT NOT NULL DEFAULT (datetime('now')),
    amount      INTEGER NOT NULL,              -- + income, - expense
    kind        TEXT NOT NULL,                 -- job_payout, fuel, rent, purchase, sale, maintenance, license, fee
    ref_table   TEXT,                          -- jobs, aircraft, flight_logs ...
    ref_id      INTEGER,
    note        TEXT
);
CREATE INDEX IF NOT EXISTS ix_tx_pilot ON transactions(pilot_id, t_utc DESC);

-- ---------- Seed ----------
INSERT OR IGNORE INTO licenses(code, name, min_rank, cost, min_hours) VALUES
  ('SEP','Single-Engine Piston', 1,      0,   0),
  ('MEP','Multi-Engine Piston',  3,  15000,  20),
  ('TP', 'Turboprop',            5,  60000,  50),
  ('RJ', 'Regional Jet',         8, 250000, 150),
  ('AL', 'Airliner',            12, 750000, 375);
