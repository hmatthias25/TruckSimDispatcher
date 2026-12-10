/* Owner-Operator 0.93: getting paid in Europe (the ETS2 plan, step 4).
 *
 *   - terms run by region, in game days: 30 to 60 in the north and west, 60 to 90 in the south
 *   - starters slowest, premium fastest, the companies that hire directly on 30
 *   - a factor charges a point more for every full 30 days past net 30; ATS's terms never reach it
 *   - the record and the directory say licence and new operators, not authority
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
const start = (city, cc) => api('/start', 'POST', { game: 'ETS2', driverName: 'T. Erms', homeCity: city, homeState: cc, day: 3, time: '06:00',
  level: 0, longDistance: 1, highValue: 0, fragile: 0, justInTime: 0, adr: [], odometer: 1000, preset: 'Easy' });
const terms = (dir, tier) => [...new Set(dir.filter((b) => b.tier === tier && b.kind !== 'Shipper').map((b) => b.daysToPay))].sort((a, b) => a - b);

let broker;
// One load, booked with the broker on the given terms, delivered, and invoiced.
async function haul(day, daysToPay) {
  await api('/test/broker', 'POST', { id: broker.id, credit: 'A', personality: 'Friend', daysToPay });
  await api('/test/home', 'POST', { score: 100 });
  await api('/status', 'POST', { locationCity: 'Dortmund', locationState: 'DE', day, time: '06:00' });
  await api('/hos', 'POST', { driveRemaining: 9, shiftRemaining: 13, breakRemaining: 4.5, cycleRemaining: 56 });
  await api('/board/add-many', 'POST', [
    { cargo: 'Paper', destCity: 'Essen', destState: 'DE', loadedMiles: 25, gameRevenue: 380, deadlineHours: 30 },
    { cargo: 'Corn', destCity: 'Essen', destState: 'DE', loadedMiles: 26, gameRevenue: 390, deadlineHours: 30 },
  ]);
  let r = await api('/calls', 'POST', { brokerId: broker.id });
  r = await api(`/calls/${r.call.id}/say`, 'POST', { kind: 'accept' });
  const odo = r.snapshot.status.odometer;
  await api('/run/at-shipper', 'POST', { day, time: '06:30' });
  await api('/run/loaded', 'POST', { day, time: '07:30', odometer: odo });
  await api('/run/arrived', 'POST', { day, time: '08:30' });
  return api('/deliver', 'POST', { day, time: '09:00', odometer: odo + 26 });
}

(async () => {
  head('1. The south pays slowest');
  let S = await start('Madrid', 'ES');
  ok('starters on 75 or 90 days', terms(S.directory, 'Starter').every((d) => d === 75 || d === 90), terms(S.directory, 'Starter').join(','));
  ok('established on 75', terms(S.directory, 'Established').every((d) => d === 75), terms(S.directory, 'Established').join(','));
  ok('premium on 60', terms(S.directory, 'Premium').every((d) => d === 60), terms(S.directory, 'Premium').join(','));

  head('2. The north and west faster');
  await api('/reset', 'POST', { confirm: 'RESET' });
  S = await start('Dortmund', 'DE');
  ok('starters on 45 or 60 days', terms(S.directory, 'Starter').every((d) => d === 45 || d === 60), terms(S.directory, 'Starter').join(','));
  ok('established on 45', terms(S.directory, 'Established').every((d) => d === 45), terms(S.directory, 'Established').join(','));
  ok('premium on 30', terms(S.directory, 'Premium').every((d) => d === 30), terms(S.directory, 'Premium').join(','));
  const shippers = S.directory.filter((b) => b.kind === 'Shipper');
  ok('the companies that hire directly on 30', shippers.length > 0 && shippers.every((b) => b.daysToPay === 30), shippers.map((b) => b.daysToPay).join(','));

  head('3. The record says licence');
  const premium = S.directory.find((b) => b.tier === 'Premium' && b.kind !== 'Shipper');
  ok('what a premium forwarder wants, in days with your licence', /days with your licence/.test(premium.notYet || ''), premium.notYet);
  const starter = S.directory.find((b) => b.tier === 'Starter' && b.kind !== 'Shipper');
  ok('a starter posts on the exchange and takes no calls', /exchange/.test(starter.requirement || ''), starter.requirement);

  head('4. Factoring costs more on long terms');
  // Booked by phone with a forwarder opened up for it: the exchange has its own suite.
  broker = S.directory.find((b) => b.tier === 'Established' && b.kind !== 'Shipper' && b.specialty === 'General');
  S = await api('/test/broker', 'POST', { id: broker.id, open: true, standing: 30 });
  const fees = {};
  let day = 3;
  for (const net of [30, 60, 90]) {
    const r = await haul(day, net);
    const inv = r.invoice;
    S = await api('/bootstrap');
    fees[net] = S.factorFees && S.factorFees[inv.id];
    const f = await api(`/invoices/${inv.id}/factor`, 'POST');
    const fi = f.snapshot.invoices.find((i) => i.id === inv.id);
    ok(`net ${net}: the fee is what the page showed`, Math.abs(fi.factorFee - Math.round(inv.amount * fees[net]) / 100) < 0.02, `${fees[net]}% of ${inv.amount} = ${fi.factorFee}`);
    day++;
  }
  ok('net 30 at the credit\'s 2.5%', fees[30] === 2.5, `${fees[30]}`);
  ok('net 60 a point more', fees[60] === 3.5, `${fees[60]}`);
  ok('net 90 two points more', fees[90] === 4.5, `${fees[90]}`);

  console.log(`\n${pass} passed, ${fail} failed`);
  process.exit(fail ? 1 : 0);
})().catch((e) => { console.log('FATAL', e); process.exit(1); });
