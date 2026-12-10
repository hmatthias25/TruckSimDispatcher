/* Owner-Operator 0.93: in ETS2 the brokers are European forwarders (the ETS2 plan, step 3).
 *
 *   - forwarders are named in their own country's words, never off the US lists
 *   - the rep on the phone has a first name from the forwarder's own country, one name to a desk
 *   - the game's companies that hire directly are ETS2's own
 *   - on the phone they say forwarder, transport order and country, not broker, rate con and state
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

const US_FIRST = ['Bluestem', 'Ironwood', 'Redrock', 'Cottonwood', 'Sandhill', 'Tallgrass', 'Copper Ridge', 'Silver Creek', 'Twin Rivers',
  'Blackwater', 'Mesa Verde', 'Northwind', 'Lone Pine', 'High Desert', 'Riverbend', 'Cedar Gap', 'Sagebrush', 'Thunder Basin', 'Bridgewater',
  'Stonefield', 'Crosswind', 'Pinecrest', 'Saltgrass', 'Juniper'];
const GERMAN_SUFFIX = /(Spedition|Logistik|Transporte)$/;
const GERMAN_REPS = ['Jens', 'Katrin', 'Lukas', 'Sabine', 'Uwe', 'Anke', 'Florian', 'Heike', 'Tobias', 'Birgit', 'Stefan', 'Jana',
  'Markus', 'Claudia', 'Dirk', 'Nadine', 'Sven', 'Monika', 'Kai', 'Petra'];
const ETS2_SHIPPERS = ['IKA Bohag', 'SellPlan', 'Sanbuilders', 'Trameri', 'EuroAcres', 'Low Field Family Plant Farm', 'NS Oil', 'CNP'];
const ATS_SHIPPERS = ['Wallbert', 'Shop Town', 'Plaster & Sons', 'Taylor Construction Group', 'Sunshine Crops', "Farmer's Barn", 'Vortex', 'Gallon Oil'];

(async () => {
  let S = await api('/start', 'POST', { game: 'ETS2', driverName: 'F. Orwarder', homeCity: 'Dortmund', homeState: 'DE', day: 1, time: '06:00',
    level: 0, longDistance: 1, highValue: 0, fragile: 0, justInTime: 0, adr: [], odometer: 500, preset: 'Normal' });
  ok('an ETS2 career', S.game === 'ETS2', S.game);

  head('1. Forwarders, named in their own words');
  const dir = S.directory;
  const firms = dir.filter((b) => b.kind !== 'Shipper');
  ok('the directory has forwarders', firms.length >= 8, `${firms.length}`);
  ok('none off the US lists', firms.every((b) => !US_FIRST.some((f) => b.name.startsWith(f + ' '))), firms.map((b) => b.name).join(' | '));
  const german = firms.filter((b) => b.state === 'DE' || b.state === 'AT' || b.state === 'CH');
  ok('a German-speaking forwarder calls itself a Spedition, Logistik or Transporte', german.length > 0 && german.every((b) => GERMAN_SUFFIX.test(b.name)),
    german.map((b) => `${b.name} (${b.state})`).join(' | '));
  ok('no two forwarders share a name', new Set(firms.map((b) => b.name)).size === firms.length);

  head('2. Someone local on the phone');
  const inGermany = firms.filter((b) => b.state === 'DE');
  ok('a forwarder in Germany has a German name on the phone', inGermany.length > 0 && inGermany.every((b) => GERMAN_REPS.includes(b.rep)),
    inGermany.map((b) => `${b.rep} at ${b.name}`).join(' | '));
  ok('one name to a desk', new Set(dir.map((b) => b.rep)).size === dir.length, dir.map((b) => b.rep).join(','));

  head('3. The companies that hire directly are ETS2\'s');
  S = await api('/bootstrap');
  const companies = (S.companies || []).map((x) => x.name ?? x.baseName ?? x);
  const shippers = dir.filter((b) => b.kind === 'Shipper').map((b) => b.name);
  const named = [...companies, ...shippers].map(String);
  ok('ETS2 firms', named.length > 0 && named.some((n) => ETS2_SHIPPERS.includes(n)), named.join(', '));
  ok('no ATS firm', !named.some((n) => ATS_SHIPPERS.includes(n)), named.join(', '));

  head('4. On the phone');
  const board = [
    { cargo: 'Paper', destCity: 'Essen', destState: 'DE', loadedMiles: 25, gameRevenue: 380, deadlineHours: 30 },
    { cargo: 'Toys', destCity: 'Hannover', destState: 'DE', loadedMiles: 130, gameRevenue: 900, deadlineHours: 30 },
    { cargo: 'Glass', destCity: 'Frankfurt am Main', destState: 'DE', loadedMiles: 140, gameRevenue: 1100, deadlineHours: 30 },
    { cargo: 'Tyres', destCity: 'Bremen', destState: 'DE', loadedMiles: 150, gameRevenue: 980, deadlineHours: 30 },
  ];
  S = (await api('/board/add-many', 'POST', board)).snapshot;
  // Starter forwarders only post on the exchange in ETS2 (step 5): the phone is for the bigger firms, opened up here.
  const est = S.directory.filter((b) => b.tier === 'Established' && b.kind !== 'Shipper' && b.specialty === 'General').slice(0, 2);
  // Standing 30: a forwarder who knows you never gives the day's freight to someone else (BrokerMarket.RefusalPct).
  for (const e of est) S = await api('/test/broker', 'POST', { id: e.id, open: true, standing: 30 });
  const starters = S.directory.filter((b) => est.some((e) => e.id === b.id) && b.takesYou);
  ok('two forwarders opened to a new operator', starters.length >= 2, `${starters.length}`);
  let r = await api('/calls', 'POST', { brokerId: starters[0].id });
  let call = r.call;
  ok('an offer, in euros', call.status === 'Open' && /€/.test(call.turns[0].text) && !/\$/.test(call.turns[0].text), call.turns[0].text);
  ok('distances in km', /\d km\b/.test(call.turns[0].text) && !/\d mi\b/.test(call.turns[0].text), call.turns[0].text);
  r = await api(`/calls/${call.id}/say`, 'POST', { kind: 'where', where: 'out' });
  call = r.call;
  const asked = call.turns.filter((t) => t.who !== 'broker').map((t) => t.text).join(' ');
  ok('asking to leave says country, not state', /out of this country/.test(asked) && !/\bstate\b/.test(asked), asked);
  if (call.status === 'Open') await api(`/calls/${call.id}/say`, 'POST', { kind: 'decline' });

  r = await api('/calls', 'POST', { brokerId: starters[1].id });
  call = r.call;
  if (call.status === 'Open') {
    r = await api(`/calls/${call.id}/say`, 'POST', { kind: 'accept' });
    call = r.call;
    const last = call.turns.at(-1).text;
    ok('booked, with a transport order, not a rate con', call.status === 'Booked' && !/rate con/i.test(last) && (/transport order/i.test(last) || !/con/.test(last)), `${call.status}: ${last}`);
  } else ok('the second forwarder had an offer', false, call.status);
  const words = JSON.stringify(r.snapshot.log || r.snapshot.events || []);
  ok('the log says nothing of rate cons', !/rate con/i.test(words));

  console.log(`\n${pass} passed, ${fail} failed`);
  process.exit(fail ? 1 : 0);
})().catch((e) => { console.log('FATAL', e); process.exit(1); });
