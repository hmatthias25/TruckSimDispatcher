/* Owner-Operator 0.93: cabotage and the four-week home rule (the ETS2 plan, step 7).
 *
 *   - a domestic load inside a foreign country, with no international delivery there first, is refused: on the board,
 *     on the exchange, and no forwarder offers it
 *   - an international delivery into France opens a cabotage period there, recorded at close-out
 *   - three domestic loads in France, each counted; the fourth refused
 *   - the period is shown in a line, as the Dispatcher shows it
 *   - the home promise cannot go past four weeks in ETS2 (it can in ATS)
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
const ms = (gt) => Date.parse(gt + ':00Z');
const at = (gt, plus = 0) => {
  const d = new Date(ms(gt) + plus * 60000);
  return { day: Math.floor((d - Date.parse('2000-01-01T00:00:00Z')) / 86400000) + 1, time: d.toISOString().slice(11, 16) };
};

let S;
/** One load from where the truck is, won on the exchange and delivered: the cabotage count moves at close-out. */
async function haul(from, to, miles, day) {
  await api('/status', 'POST', { locationCity: from.city, locationState: from.state, day, time: '06:00' });
  await api('/test/home', 'POST', { score: 100 });
  await api('/hos', 'POST', { driveRemaining: 9, shiftRemaining: 13, breakRemaining: 4.5, cycleRemaining: 56 });
  await api('/board/clear', 'POST');
  S = (await api('/board/add-many', 'POST', [{ cargo: `Cargo ${day}`, destCity: to.city, destState: to.state, loadedMiles: miles, gameRevenue: 3000, deadlineHours: 40 }])).snapshot;
  const p = S.exchange.open[0];
  if (!p) throw new Error(`nothing posted ${from.city} -> ${to.city}`);
  const r = await api('/exchange/bid', 'POST', { postingId: p.id, amount: Math.round(p.price * 0.7) });
  S = await api('/status', 'POST', at(r.answerGameTime, 1));
  if (!S.booking) throw new Error(`not won: ${JSON.stringify(S.exchange.answered[0])}`);
  const odo = S.status.odometer;
  await api('/run/at-shipper', 'POST', { day, time: '08:00' });
  await api('/run/loaded', 'POST', { day, time: '08:30', odometer: odo });
  await api('/run/arrived', 'POST', { day, time: '15:30' });
  const d = await api('/deliver', 'POST', { day, time: '16:00', odometer: odo + miles });
  S = await api('/bootstrap');
  return d;
}

(async () => {
  const eu = await api('/cities?game=ETS2');
  const city = (name, cc) => eu.find((c) => c.city === name && c.state === cc) || eu.find((c) => c.state === cc);
  const dortmund = city('Dortmund', 'DE');
  const fr = ['Paris', 'Lyon', 'Marseille', 'Toulouse', 'Bordeaux'].map((n) => city(n, 'FR'));
  const [paris, lyon, marseille, toulouse, bordeaux] = fr;

  S = await api('/start', 'POST', { game: 'ETS2', driverName: 'C. Abotage', homeCity: dortmund.city, homeState: 'DE', day: 1, time: '06:00',
    level: 0, longDistance: 3, highValue: 0, fragile: 0, justInTime: 0, adr: [], odometer: 500, preset: 'Easy', everyDays: 28 });

  head('1. No period in France yet: a French domestic load is refused');
  await api('/status', 'POST', { locationCity: paris.city, locationState: 'FR', day: 1, time: '07:00' });
  S = (await api('/board/add-many', 'POST', [{ cargo: 'Early', destCity: lyon.city, destState: 'FR', loadedMiles: 290, gameRevenue: 2000, deadlineHours: 40 }])).snapshot;
  const v = S.board.find((x) => x.load.cargo === 'Early');
  ok('refused on the board, as cabotage', v && v.refusals.length > 0 && /Cabotage/.test(v.refusals[0]) && v.runnable === false, v && v.refusals[0]);
  const p = S.exchange.open.find((x) => x.load.cargo === 'Early');
  ok('posted, but marked', p && p.skillNotes.some((n) => /Cabotage/.test(n)));
  ok('and a bid on it is refused', /Cabotage/.test(await refused(() => api('/exchange/bid', 'POST', { postingId: p.id, amount: 100 }))));
  await api('/board/clear', 'POST');

  head('2. An international delivery into France opens a period');
  await haul(dortmund, paris, 310, 2);
  ok('delivered to Paris', S.status.city === paris.city, S.status.city);
  ok('the period is open in France', S.cabotage && S.cabotage.host === 'FR' && S.cabotage.used === 0, JSON.stringify(S.cabotage));
  ok('and said in a line', S.cabotage && /3 of 3/.test(S.cabotage.note || ''), S.cabotage && S.cabotage.note);

  head('3. Three domestic loads in France, counted');
  await haul(paris, lyon, 290, 3);
  ok('one used', S.cabotage.used === 1, JSON.stringify(S.cabotage));
  await haul(lyon, marseille, 195, 4);
  await haul(marseille, toulouse, 250, 5);
  ok('three used', S.cabotage.used === 3 && /0 of 3/.test(S.cabotage.note || ''), S.cabotage.note);
  await api('/status', 'POST', { locationCity: toulouse.city, locationState: 'FR', day: 6, time: '06:00' });
  S = (await api('/board/add-many', 'POST', [{ cargo: 'Fourth', destCity: bordeaux.city, destState: 'FR', loadedMiles: 150, gameRevenue: 1500, deadlineHours: 40 }])).snapshot;
  const fourth = S.board.find((x) => x.load.cargo === 'Fourth');
  ok('the fourth is refused', fourth && fourth.refusals.some((n) => /all 3 loads/.test(n)), fourth && fourth.refusals[0]);
  S = (await api('/board/add-many', 'POST', [{ cargo: 'Home', destCity: dortmund.city, destState: 'DE', loadedMiles: 700, gameRevenue: 4000, deadlineHours: 60 }])).snapshot;
  const out = S.board.find((x) => x.load.cargo === 'Home');
  ok('an international load out is fine', out && out.refusals.length === 0, out && out.refusals.join(' '));

  head('4. Home at least every four weeks');
  ok('a career asked for 28 days keeps 28', S.home.everyDays === 28, `${S.home.everyDays}`);
  const why = await refused(() => api('/home/promise', 'POST', { everyDays: 35, homeDays: 3 }));
  ok('35 days is refused by EU law', /EU law/.test(why), why);
  await api('/reset', 'POST', { confirm: 'RESET' });
  S = await api('/start', 'POST', { game: 'ATS', driverName: 'U. Sa', homeCity: 'Kansas City', homeState: 'KS', day: 1, time: '06:00',
    level: 0, longDistance: 1, highValue: 0, fragile: 0, justInTime: 0, adr: [], odometer: 500, preset: 'Normal' });
  ok('ATS has no cabotage', S.cabotage == null);
  ok('and 35 days is fine in ATS', !(await refused(() => api('/home/promise', 'POST', { everyDays: 35, homeDays: 3 }))));

  console.log(`\n${pass} passed, ${fail} failed`);
  process.exit(fail ? 1 : 0);
})().catch((e) => { console.log('FATAL', e); process.exit(1); });
