// Turns the plan KilicFly sends into the sim's own route format, and checks what the sim did with it.

const EARTH_NM = 3440.065;
/** A fix found by name must be this close to where the plan puts it. Many idents are used more than once in the world. */
const MATCH_NM = 5;

const icao = (type, region, ident) => ({ __Type: 'JS_ICAO', type, region, airport: '', ident });

function distanceNm(lat1, lon1, lat2, lon2) {
  const r = Math.PI / 180;
  const a = Math.sin((lat2 - lat1) * r / 2) ** 2
    + Math.cos(lat1 * r) * Math.cos(lat2 * r) * Math.sin((lon2 - lon1) * r / 2) ** 2;
  return 2 * EARTH_NM * Math.asin(Math.min(1, Math.sqrt(a)));
}

/** The sim's own id for a fix, or null when its database has no such fix near that position. */
async function findFix(sdk, loader, leg) {
  if (!leg.ident) return null;
  const kinds = {
    VOR: [sdk.FacilitySearchType.Vor],
    NDB: [sdk.FacilitySearchType.Ndb],
    Intersection: [sdk.FacilitySearchType.Intersection],
    Airport: [sdk.FacilitySearchType.Airport],
  }[leg.kind] || [sdk.FacilitySearchType.Vor, sdk.FacilitySearchType.Ndb, sdk.FacilitySearchType.Intersection];
  for (const kind of kinds) {
    try {
      const found = await loader.findNearestFacilitiesByIdent(kind, leg.ident, leg.lat, leg.lon, 5);
      const hit = found.find(f => distanceNm(f.lat, f.lon, leg.lat, leg.lon) <= MATCH_NM);
      if (hit) return hit.icaoStruct;
    } catch (e) {
      console.warn(`KilicFly: looking up ${leg.ident} failed`, e);
    }
  }
  return null;
}

/** Builds a JS_FlightPlanRoute. Fixes the sim doesn't know become latitude/longitude points. */
export async function buildRoute(sdk, loader, plan) {
  const route = sdk.FlightPlanRouteUtils.emptyRoute();
  route.departureAirport = icao('A', '', plan.departure);
  route.destinationAirport = icao('A', '', plan.arrival);
  setRunway(route.departureRunway, plan.departureRunway);
  setRunway(route.destinationRunway, plan.arrivalRunway);
  route.isVfr = plan.vfr === true;
  if (plan.cruiseFt > 0) {
    const level = plan.cruiseFt >= 18000;
    route.cruiseAltitude = {
      __Type: 'JS_FlightAltitude',
      altitude: level ? Math.round(plan.cruiseFt / 100) : Math.round(plan.cruiseFt),
      isFlightLevel: level,
    };
  }

  const fixes = await Promise.all(plan.legs.map(leg => findFix(sdk, loader, leg)));
  let previousKnown = true;
  plan.legs.forEach((source, i) => {
    const leg = sdk.FlightPlanRouteUtils.emptyEnrouteLeg();
    if (fixes[i]) {
      leg.fixIcao = fixes[i];
      // An airway only makes sense between two fixes the sim knows.
      if (source.airway && source.airway.length <= 7 && previousKnown && i > 0) leg.via = source.airway;
    } else {
      leg.hasLatLon = true;
      leg.lat = source.lat;
      leg.lon = source.lon;
      leg.name = source.ident;
    }
    previousKnown = !!fixes[i];
    route.enroute.push(leg);
  });
  return { route, unknown: plan.legs.filter((_, i) => !fixes[i]).map(l => l.ident) };
}

function setRunway(target, runway) {
  const m = /^(\d{1,2})([LRC]?)$/.exec(runway || '');
  if (!m) return;
  target.number = m[1].padStart(2, '0');
  target.designator = m[2];
}

/** True when a route read back from the sim is the one that was sent: same airports, same number of points. */
export function sameRoute(a, b) {
  return !!a && !!b
    && a.departureAirport.ident.trim() === b.departureAirport.ident.trim()
    && a.destinationAirport.ident.trim() === b.destinationAirport.ident.trim()
    && a.enroute.length === b.enroute.length;
}
