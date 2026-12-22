// KilicFly's app on the MSFS 2024 tablet. It runs in the background from the moment the tablet starts: it asks
// KilicFly (on this PC only) whether there is a plan to load, loads it, and reports back.
import * as sdk from '@microsoft/msfs-sdk';
import { App, AppBootMode, AppSuspendMode, AppView, Efb } from '@microsoft/msfs-efb-api';
import { deliver } from './deliver.js';

const SERVER = 'http://127.0.0.1:47824';
const POLL_MS = 2000;
const ICON = 'coui://html_ui/efb_ui/efb_apps/KilicFly/Assets/app-icon.svg';

const status = sdk.Subject.create('Looking for KilicFly on this PC...');
const lastPlan = sdk.Subject.create('No plan received yet. In KilicFly, press Send plan.');

function request(method, path, body) {
  return new Promise((resolve, reject) => {
    const xhr = new XMLHttpRequest();
    xhr.open(method, SERVER + path, true);
    xhr.timeout = 4000;
    if (body) xhr.setRequestHeader('Content-Type', 'text/plain'); // a "simple" request, so the browser asks no permission first
    xhr.onload = () => (xhr.status === 200 ? resolve(xhr.responseText) : reject(new Error(`HTTP ${xhr.status}`)));
    xhr.onerror = xhr.ontimeout = () => reject(new Error('KilicFly is not answering'));
    xhr.send(body);
  });
}

async function report(id, result) {
  for (let i = 0; i < 3; i++) {
    try { return await request('POST', '/result', JSON.stringify(Object.assign({ id }, result))); } catch (e) { console.warn('KilicFly: report failed', e); }
  }
}

async function run(bus) {
  const manager = await sdk.FlightPlanRouteManager.getManager(); // ready once a flight is loaded
  const loader = new sdk.FacilityLoader(sdk.FacilityRepository.getRepository(bus));
  for (;;) {
    try {
      const { id, plan } = JSON.parse(await request('GET', `/plan?v=${CONNECTOR_VERSION}`));
      status.set('Connected to KilicFly.');
      if (plan) {
        const title = `${plan.departure} to ${plan.arrival}`;
        lastPlan.set(`Loading ${title}...`);
        let result;
        try {
          result = await deliver(sdk, manager, loader, plan, !!SimVar.GetSimVarValue('SIM ON GROUND', 'bool'));
        } catch (e) {
          console.error('KilicFly: plan failed', e);
          result = { tablet: 'failed', avionics: 'failed', atc: 'skipped', unknown: [], error: String((e && e.message) || e) };
        }
        lastPlan.set(result.tablet === 'loaded' ? `Loaded ${title}. See the flight planner.` : `Could not load ${title}.`);
        await report(id, result);
      }
    } catch (e) {
      status.set('KilicFly is not running on this PC.');
    }
    await new Promise(resolve => setTimeout(resolve, POLL_MS));
  }
}

class KilicFlyView extends AppView {
  render() {
    const h = sdk.FSComponent.buildComponent.bind(sdk.FSComponent);
    const line = (text, style) => h('div', { style }, text);
    return h('div', { ref: this.rootRef, style: 'width:100%; height:100%; padding:48px; box-sizing:border-box; background:#16202B; color:#E8EEF4; font-size:26px;' },
      line('KilicFly', 'font-size:44px; font-weight:bold; margin-bottom:24px;'),
      line(status, 'margin-bottom:16px;'),
      line(lastPlan, 'color:#A9B7C6;'));
  }
}

class KilicFlyApp extends App {
  constructor() {
    super();
    this.BootMode = AppBootMode.COLD;
    this.SuspendMode = AppSuspendMode.SLEEP;
  }
  get name() { return 'KilicFly'; }
  get internalName() { return 'KilicFlyConnector'; }
  get icon() { return ICON; }
  async install(props) {
    run(props.bus).catch(e => { status.set('The connector stopped. Restart the flight.'); console.error('KilicFly connector stopped', e); });
  }
  render() { return sdk.FSComponent.buildComponent(KilicFlyView, { bus: this.bus }); }
}

Efb.use(KilicFlyApp);
