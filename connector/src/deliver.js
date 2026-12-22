import { buildRoute, sameRoute } from './route.js';

const wait = ms => new Promise(resolve => setTimeout(resolve, ms));

/** Rejects when the sim never answers a call, so one silent call can't stop the connector for good. */
function within(ms, promise) {
  return Promise.race([promise, wait(ms).then(() => { throw new Error('the sim did not answer'); })]);
}

/**
 * Loads a plan into the tablet's planner, the aircraft's avionics and (on the ground) the sim's ATC.
 * Reports only what could be read back:
 *   tablet:   "loaded" | "failed"
 *   avionics: "loaded" (the avionics answered with this route) | "sent" (no answer: maybe waiting for the pilot,
 *             or an aircraft that can't say) | "failed"
 *   atc:      "loaded" | "sent" | "failed" | "skipped" (in the air)
 */
export async function deliver(sdk, manager, loader, plan, onGround, checkMs = 500) {
  const { route, unknown } = await buildRoute(sdk, loader, plan);
  const report = { tablet: 'failed', avionics: 'failed', atc: 'skipped', unknown, error: '' };
  const note = (what, e) => {
    console.error(`KilicFly: ${what}`, e);
    report.error = report.error || `${what}: ${(e && e.message) || e}`;
  };

  try {
    await within(5000, manager.sendRouteToEfb(route));
    if (!await readsBack(() => manager.getEfbRoute(), route, checkMs)) {
      // The planner may not have been there to take it: store it as the tablet's route instead.
      await within(5000, manager.saveEfbRoute(route));
      if (!await readsBack(() => manager.getEfbRoute(), route, checkMs)) throw new Error('the tablet still shows another route');
    }
    report.tablet = 'loaded';
  } catch (e) { note('tablet', e); }

  try {
    await within(5000, manager.sendRouteToAvionics(route));
    report.avionics = 'sent';
    if (await avionicsHave(manager, route, checkMs)) report.avionics = 'loaded';
  } catch (e) { note('avionics', e); }

  if (onGround) {
    report.atc = 'failed';
    try {
      await within(5000, manager.fileRouteWithAtc(route));
      report.atc = 'sent';
      if (await readsBack(() => manager.getAtcRoute(), route, checkMs)) report.atc = 'loaded';
    } catch (e) { note('atc', e); }
  }
  return report;
}

async function readsBack(read, route, checkMs) {
  for (let i = 0; i < 6; i++) {
    await wait(checkMs);
    try { if (sameRoute(await within(5000, read()), route)) return true; } catch (e) { /* not there yet */ }
  }
  return false;
}

async function avionicsHave(manager, route, checkMs) {
  await wait(checkMs * 2);
  let id;
  const early = [];
  let done;
  const answer = new Promise(resolve => { done = resolve; });
  const handler = (_, response) => {
    if (id === undefined) early.push(response);
    else if (response.requestId === id) done(response.route);
  };
  const subscription = manager.avionicsRouteRequestResponse.on(handler);
  try {
    id = await within(5000, manager.requestAvionicsRoute());
    early.forEach(r => handler(null, r));
    return sameRoute(await Promise.race([answer, wait(checkMs * 6)]), route);
  } catch (e) {
    return false;
  } finally {
    subscription.destroy();
  }
}
