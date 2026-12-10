/* Owner-Operator 0.93: an ETS2 career starts (the ETS2 plan, step 1).
 *
 *   - the first screen offers ETS2's own cities, and asking for them does not switch the running game
 *   - an ETS2 career starts on a European truck, EU clocks, km Long Distance limits and a cost per km
 *   - the API takes miles, as Core keeps every distance; the page converts what was typed in km (step 2)
 *   - the snapshot carries the units, and no server text in an ETS2 career is in miles, gallons or dollars (step 2)
 *   - brokers are generated over ETS2's regions, never ATS's
 *   - a start refused part-way leaves the server on the game the career on file is in
 */
const B = `http://127.0.0.1:${process.env.TSD_PORT || 5991}/api`;
async function api(p, m = 'GET', b) {
  const r = await fetch(B + p, { method: m, headers: b ? { 'content-type': 'application/json' } : undefined, body: b ? JSON.stringify(b) : undefined });
  const t = await r.text(); let j = null; try { j = JSON.parse(t); } catch {}
  if (!r.ok) { const e = new Error(j?.error || t.slice(0, 250)); e.status = r.status; throw e; }
  return j;
}
let pass = 0, fail = 0;
const ok = (l, c, d = '') => { if (c) { pass++; console.log(`  PASS  ${l}${d ? ' -- ' + d : ''}`); } else { fail++; console.log(`  FAIL  ${l}${d ? ' -- ' + d : ''}`); } };
const head = (t) => console.log(`\n=== ${t} ===`);
const refused = async (fn) => { try { await fn(); return ''; } catch (e) { return e.message || 'refused'; } };
const ATS_REGIONS = ['Northwest', 'West', 'Plains & Southwest', 'Midwest', 'South', 'Northeast'];

(async () => {
  head('1. The cities on offer follow the game chosen');
  const ats = await api('/cities');
  const eu = await api('/cities?game=ETS2');
  ok('ATS by default', ats.some((c) => c.city === 'Kansas City'), `${ats.length}`);
  ok('ETS2 when asked', eu.length > 100 && eu.some((c) => c.state === 'DE') && !eu.some((c) => c.city === 'Kansas City'), `${eu.length}`);
  let S = await api('/bootstrap');
  ok('and asking did not switch the server to ETS2', S.settings.distanceUnit === 'mi', S.settings.distanceUnit);

  head('2. A refused start leaves the server where it was');
  const home = eu.find((c) => c.city === 'Dortmund' && c.state === 'DE') || eu.find((c) => c.state === 'DE');
  const base = { game: 'ETS2', driverName: 'E. Operator', homeCity: home.city, homeState: home.state, day: 1, time: '08:00',
    level: 0, longDistance: 1, highValue: 0, fragile: 0, justInTime: 0, adr: [], odometer: 1000, preset: 'Normal' };
  const why = await refused(() => api('/start', 'POST', { ...base, homeCity: 'Atlantis' }));
  ok('a city ETS2 does not have is refused, in ETS2 terms', /not a city I know in ETS2/.test(why), why);
  ok('no home country is asked for as a country', /country/.test(await refused(() => api('/start', 'POST', { ...base, homeState: '' }))));
  S = await api('/bootstrap');
  ok('the server is still on the career on file', S.started === false && S.settings.distanceUnit === 'mi', S.settings.distanceUnit);

  head('3. An ETS2 career starts');
  S = await api('/start', 'POST', base);
  ok('started, in ETS2', S.started === true && S.game === 'ETS2', S.game);
  ok('at home', S.status.city === home.city && S.status.state === home.state, `${S.status.city}, ${S.status.state}`);
  ok('distances in km', S.settings.distanceUnit === 'km', S.settings.distanceUnit);
  ok('a European truck, older on Normal', S.truck && S.truck.make === 'Mercedes-Benz' && S.truck.year === 2016, JSON.stringify(S.truck));
  ok('the odometer is kept in miles, as sent', Math.abs(S.status.odometer - 1000) < 1, `${S.status.odometer}`);
  ok('the page is told the units: km, litres, kg and euros', S.units && S.units.distance === 'km' && S.units.volume === 'L'
    && S.units.weight === 'kg' && S.units.symbol === '€' && Math.abs(S.units.distancePerMile - 1.609344) < 0.001, JSON.stringify(S.units));
  ok('and the game by name', S.gameName === 'ETS2', S.gameName);
  ok('EU clocks, not the US 11 and 14', S.hos.drive > 0 && S.hos.drive <= 10, JSON.stringify(S.hos));
  ok('the Long Distance table is in km', S.settings.longDistanceLimits[1] === 650, JSON.stringify(S.settings.longDistanceLimits));
  ok('and held against loads in miles', Math.abs(S.settings.longDistanceLimit - 650 / 1.609344) < 1, `${S.settings.longDistanceLimit}`);
  ok('a cost per km about €1.25, kept per mile', Math.abs(S.settings.costPerMile - 2.01) < 0.001, `${S.settings.costPerMile}`);

  head('4. Brokers work ETS2\'s regions');
  const regions = [...new Set(S.directory.flatMap((b) => b.regions))];
  ok('the directory has brokers', S.directory.length > 0, `${S.directory.length}`);
  ok('in European regions', regions.length > 0 && regions.every((r) => !ATS_REGIONS.includes(r)), regions.join(', '));
  ok('home among them', regions.includes('Central'), regions.join(', '));
  ok('based in European cities', S.directory.every((b) => eu.some((c) => c.city === b.city && c.state === b.state)),
    S.directory.map((b) => `${b.city}, ${b.state}`).slice(0, 5).join(' | '));

  head('5. The board plans European loads');
  const dest = eu.filter((c) => c.state === 'DE' && c.city !== home.city).slice(0, 2);
  const r = await api('/board/add-many', 'POST', dest.map((d, i) => ({
    cargo: `Load ${i + 1}`, destCity: d.city, destState: d.state, loadedMiles: 150 + i * 60, gameRevenue: 900 + i * 300, deadlineHours: 30,
  })));
  S = r.snapshot;
  ok('both on the board', S.board.length === 2, `${S.board.length}`);
  ok('and planned', S.board.every((v) => v.feasibility && v.feasibility.verdict !== 'Infeasible'),
    S.board.map((v) => `${v.load.destCity} ${v.feasibility?.verdict}`).join(' | '));
  ok('cost is the cost per mile times the miles', S.board.every((v) => Math.abs(v.cost - 2.01 * v.miles) < 0.05));

  head('6. Server text in an ETS2 career is in km, litres and euros');
  const cpm = await refused(() => api('/settings', 'POST', { costPerMile: 50 }));
  ok('a cost out of range is said per km, in euros', /cost per km between €0 and €12\.43/.test(cpm), cpm);
  S = await api('/fuel', 'POST', { gallons: 100, pricePerGal: 6.5, city: home.city, state: home.state, odometer: 1010 });
  // Field names are data, not words on screen: "mpg" as a key is fine, "6.5 mpg" in a sentence is not.
  const said = JSON.stringify(S).replace(/"[A-Za-z0-9_]+":/g, "");
  const fuelLine = (S.log || S.events || []).map((e) => e.message || e).find((m) => /^Fuel:/.test(m)) || '';
  ok('a fill is logged in litres at a price per litre', !fuelLine || /378\.5 L at €1\.72\/L/.test(fuelLine), fuelLine || '(not in the snapshot)');
  ok('no US units anywhere in the snapshot', !/\d mi\b|\/mi\b|\d gal\b|\/gal\b|\$\d|\bmpg\b/.test(said),
    (said.match(/.{40}(\d mi\b|\/mi\b|\d gal\b|\/gal\b|\$\d|\bmpg\b).{20}/) || [''])[0]);

  console.log(`\n${pass} passed, ${fail} failed`);
  process.exit(fail ? 1 : 0);
})().catch((e) => { console.log('FATAL', e); process.exit(1); });
