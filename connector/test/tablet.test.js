// Runs the built app against the real avionics framework, with a stand-in for the sim around it.
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { createServer } from 'node:http';
import { test } from 'node:test';
import vm from 'node:vm';

const framework = readFileSync(new URL('../node_modules/@microsoft/msfs-sdk/msfssdk-iife.js', import.meta.url), 'utf8');
const bundle = readFileSync(new URL('../../src/KilicFly.Core/Connector/KilicFly.js', import.meta.url), 'utf8');

const PLAN = {
  departure: 'LTBA', arrival: 'LTAC', departureRunway: '17L', arrivalRunway: '03R', cruiseFt: 21000, vfr: false,
  legs: [
    { ident: 'YAA', kind: 'VOR', lat: 40.7, lon: 29.4, airway: '' },
    { ident: 'TWICE', kind: 'Intersection', lat: 40.6, lon: 30.5, airway: 'UL610' },
    { ident: 'NOPE', kind: 'User', lat: 40.5, lon: 31.7, airway: '' },
  ],
};

class XhrOverHttp {
  open(method, url) { this.method = method; this.url = url; this.headers = {}; }
  setRequestHeader(k, v) { this.headers[k] = v; }
  send(body) {
    fetch(this.url, { method: this.method, headers: this.headers, body })
      .then(async r => { this.status = r.status; this.responseText = await r.text(); this.onload(); }, () => this.onerror());
  }
}

/** A tablet with the framework loaded. `sim` decides how the planned-route calls behave. */
function tablet(sim) {
  const handlers = {};
  const calls = [];
  const emit = (name, ...args) => (handlers[name] || []).forEach(h => h(...args));
  const listener = {
    on: (name, h) => { (handlers[name] = handlers[name] || []).push(h); },
    off: () => {},
    call: async (name, ...args) => { calls.push([name, ...args]); return sim[name] ? sim[name](args, emit) : undefined; },
    unregister: () => {},
  };
  const window = {
    console: { ...console, error: () => {}, warn: () => {} }, setTimeout, clearTimeout, setInterval, clearInterval, performance, Promise,
    XMLHttpRequest: XhrOverHttp,
    Blob: class {}, URL: { createObjectURL: () => 'blob:', revokeObjectURL() {} }, Worker: class { postMessage() {} addEventListener() {} terminate() {} },
    HTMLElement: class {}, Element: class {}, Node: class {}, CustomEvent: class {},
    customElements: { define() {}, get() {} },
    document: { addEventListener() {}, createElement: () => ({ style: {} }), documentElement: {}, body: {}, querySelector: () => null, currentScript: null },
    addEventListener() {}, removeEventListener() {}, requestAnimationFrame: f => setTimeout(f, 16), cancelAnimationFrame: clearTimeout,
    navigator: { userAgent: '' }, location: { href: '' },
    Coherent: { on: () => ({ clear() {} }), off() {}, trigger() {}, call: async () => undefined },
    SimVar: { GetRegisteredId: () => 0 }, simvar: { getValueReg: () => (sim.onGround ? 1 : 0) },
    RegisterViewListener: (name, ready) => { setTimeout(ready, 0); return listener; },
    GameState: { mainmenu: 0, loading: 1, briefing: 2, ingame: 3 },
    RunwayDesignator: Object.fromEntries(['NONE', 'LEFT', 'RIGHT', 'CENTER', 'WATER', 'A', 'B'].map((d, i) => [`RUNWAY_DESIGNATOR_${d}`, i])),
    Avionics: { Utils: { DEG2RAD: Math.PI / 180, RAD2DEG: 180 / Math.PI } },
    ViewListener: { ViewListener: class {} },
    BaseInstrument: class {}, Utils: { Clamp: (v, a, b) => Math.min(b, Math.max(a, v)) },
  };
  window.window = window.self = window.globalThis = window;
  const context = vm.createContext(window);
  vm.runInContext(framework, context);
  const sdk = window.msfssdk;
  sdk.GameStateProvider.get = () => sdk.Subject.create(window.GameState.ingame);
  // The sim's navigation database: YAA under another region, and an ident that also exists on another continent.
  sdk.FacilityRepository.getRepository = () => ({});
  sdk.FacilityLoader = class {
    async findNearestFacilitiesByIdent(kind, ident) {
      const fix = (type, region, lat, lon) => ({ lat, lon, icaoStruct: { __Type: 'JS_ICAO', type, region, airport: '', ident } });
      if (kind === sdk.FacilitySearchType.Vor && ident === 'YAA') return [fix('V', 'LB', 40.701, 29.401)];
      if (kind === sdk.FacilitySearchType.Intersection && ident === 'TWICE') return [fix('W', 'K1', 10, 10), fix('W', 'LT', 40.6, 30.5)];
      return [];
    }
  };
  // The tablet itself creates EFB_API and sets its bus before it loads apps. Here the first run of the script
  // creates it (and is refused, for want of a bus); the second run is the real one.
  assert.throws(() => vm.runInContext(bundle, context), /Bus has not been initialized/);
  window.EFB_API.setBus({});
  vm.runInContext(bundle, context);
  return calls;
}

/** Plays KilicFly: hands out the plan once and returns the report. */
async function fly(sim) {
  let given = false;
  let finish;
  const reported = new Promise(resolve => { finish = resolve; });
  const server = createServer((req, res) => {
    let body = '';
    req.on('data', d => { body += d; }).on('end', () => {
      if (req.method === 'POST') { finish(JSON.parse(body)); res.end('{}'); return; }
      res.end(JSON.stringify(given ? { id: null, plan: null } : { id: 'p1', plan: PLAN }));
      given = true;
    });
  });
  await new Promise((resolve, reject) => server.once('error', reject).listen(47824, '127.0.0.1', resolve));
  try {
    const calls = tablet(sim);
    return { report: await reported, calls };
  } finally {
    server.close();
    server.closeAllConnections();
  }
}

const routeOf = (calls, name) => calls.find(c => c[0] === name)?.[1];

test('loads the plan everywhere and reports what it read back', async () => {
  const sim = { onGround: true };
  sim.SEND_ROUTE_TO_EFB = ([r]) => { sim.efb = r; };
  sim.GET_EFB_ROUTE = () => sim.efb;
  sim.SEND_ROUTE_TO_AVIONICS = ([r]) => { sim.gps = r; };
  sim.REQUEST_AVIONICS_ROUTE = (_, emit) => { setTimeout(() => emit('AvionicsRouteRequestResponse', sim.gps, 7), 20); return 7; };
  sim.FILE_ROUTE_WITH_ATC = ([r]) => { sim.atc = r; };
  sim.GET_ATC_ROUTE = () => sim.atc;
  const { report, calls } = await fly(sim);
  assert.deepEqual(report, { id: 'p1', tablet: 'loaded', avionics: 'loaded', atc: 'loaded', unknown: ['NOPE'], error: '' });
  assert.equal(routeOf(calls, 'SAVE_EFB_ROUTE'), undefined);

  const r = JSON.parse(JSON.stringify(routeOf(calls, 'SEND_ROUTE_TO_AVIONICS')));
  assert.equal(r.departureAirport.ident, 'LTBA');
  assert.deepEqual([r.departureRunway.number, r.departureRunway.designator], ['17', 'L']);
  assert.deepEqual([r.cruiseAltitude.altitude, r.cruiseAltitude.isFlightLevel], [210, true]);
  assert.deepEqual(r.enroute.map(l => [l.fixIcao.region + l.fixIcao.ident, l.via, l.hasLatLon]),
    [['LBYAA', '', false], ['LTTWICE', 'UL610', false], ['', '', true]]);
  assert.deepEqual([r.enroute[2].lat, r.enroute[2].lon, r.enroute[2].name], [40.5, 31.7, 'NOPE']);
});

test('a planner that ignores the send still gets the route; silent avionics are not called loaded; no ATC filing in the air', async () => {
  const sim = { onGround: false };
  sim.efb = null;
  sim.SAVE_EFB_ROUTE = ([r]) => { sim.efb = r; };
  sim.GET_EFB_ROUTE = () => sim.efb;
  sim.REQUEST_AVIONICS_ROUTE = () => 1;
  const { report, calls } = await fly(sim);
  assert.equal(report.tablet, 'loaded');
  assert.equal(report.avionics, 'sent');
  assert.equal(report.atc, 'skipped');
  assert.equal(routeOf(calls, 'FILE_ROUTE_WITH_ATC'), undefined);
});

test('a sim that refuses is reported as failed', async () => {
  const no = () => { throw new Error('refused'); };
  const sim = { onGround: true, SEND_ROUTE_TO_EFB: no, SEND_ROUTE_TO_AVIONICS: no, FILE_ROUTE_WITH_ATC: no };
  const { report } = await fly(sim);
  assert.deepEqual([report.tablet, report.avionics, report.atc], ['failed', 'failed', 'failed']);
  assert.match(report.error, /refused/);
});
