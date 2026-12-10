/* Owner-Operator 0.93: Europe's freight year and Easter (the ETS2 plan, step 6).
 *
 *   - ETS2 has its own seasons over its own regions, said in European words ("central Europe", "Iberia")
 *   - the August shutdown: freight for the shops out of France, Italy and Spain goes soft, the harvest does not
 *   - Spanish produce is busy in the winter
 *   - with a family, Easter takes Thanksgiving's place, on the app's own Sunday, and freight is quiet over it
 *   - an ATS career keeps the US seasons and Thanksgiving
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
const FAMILY = { partner: true, kids: [{ name: 'Lena', kind: 'Daughter' }] };
const start = (game, startMonth, family) => api('/start', 'POST', {
  game, driverName: 'S. Eason', homeCity: game === 'ETS2' ? 'Dortmund' : 'Kansas City', homeState: game === 'ETS2' ? 'DE' : 'KS', day: 1, time: '08:00',
  level: 0, longDistance: 2, highValue: 0, fragile: 0, justInTime: 0, adr: [], odometer: 0, preset: 'Normal', startMonth, family });
const find = (S, kind, region) => (S.seasons || []).find((x) => x.kind === kind && x.region === region);
const reset = () => api('/reset', 'POST', { confirm: 'RESET' });

(async () => {
  head('1. August in Europe');
  let S = await start('ETS2', 8);
  const shut = find(S, 'Retail', 'Iberia');
  ok('the shutdown: retail out of Iberia is slow', shut && !shut.busy && shut.index <= 0.85, JSON.stringify(shut));
  ok('and France\'s too', find(S, 'Building', 'Benelux & France') && !find(S, 'Building', 'Benelux & France').busy);
  const harvest = find(S, 'Grain', 'Central');
  ok('the harvest is busy in central Europe', harvest && harvest.busy, JSON.stringify(harvest));
  ok('said in European words', harvest && /out of central Europe/.test(harvest.says) && /forwarders/.test(harvest.says), harvest && harvest.says);
  ok('no US region anywhere', !(S.seasons || []).some((x) => ['Midwest', 'South', 'West', 'Northeast', 'Northwest', 'Plains & Southwest'].includes(x.region)));
  ok('germany has no shutdown', !find(S, 'Retail', 'Central'), JSON.stringify(find(S, 'Retail', 'Central')));
  await reset();

  head('2. December in Europe');
  S = await start('ETS2', 12);
  const veg = find(S, 'Produce', 'Iberia');
  ok('Spanish produce is busy', veg && veg.busy, JSON.stringify(veg));
  ok('the Nordic winter slows building', find(S, 'Building', 'Nordic') && !find(S, 'Building', 'Nordic').busy);
  ok('the Christmas peak in retail', find(S, 'Retail', 'Central') && find(S, 'Retail', 'Central').busy);
  await reset();

  head('3. Easter, with a family');
  S = await start('ETS2', 4, FAMILY);
  const easter = S.home.dates.find((d) => d.title === 'Easter');
  // 2000's Easter is 23 April; the app keeps it on its own Sunday (Day 1 a Monday, so day % 7 is 0), within three days.
  ok('Easter is on the calendar, on a Sunday near 23 April', easter && easter.holiday && easter.day % 7 === 0 && easter.day >= 20 && easter.day <= 26,
    JSON.stringify(S.home.dates.map((d) => [d.day, d.title])));
  ok('no Thanksgiving', !S.home.dates.some((d) => d.title === 'Thanksgiving'));
  S = await api('/status', 'POST', { day: easter.day - 1, time: '10:00' });
  ok('freight is quiet over Easter', S.home.holiday === 'Easter', JSON.stringify(S.home.holiday));
  await reset();

  head('4. ATS keeps its own year');
  S = await start('ATS', 11, FAMILY);
  ok('Thanksgiving, not Easter', S.home.dates.some((d) => d.title === 'Thanksgiving') && !S.home.dates.some((d) => d.title === 'Easter'));
  ok('US regions in the seasons', (S.seasons || []).every((x) => !['Iberia', 'Central', 'Nordic'].includes(x.region)) && (S.seasons || []).length > 0,
    (S.seasons || []).map((x) => x.region).join(', '));
  ok('said the US way', (S.seasons || []).every((x) => /out of the /.test(x.says)), (S.seasons || [])[0]?.says);

  console.log(`\n${pass} passed, ${fail} failed`);
  process.exit(fail ? 1 : 0);
})().catch((e) => { console.log('FATAL', e); process.exit(1); });
