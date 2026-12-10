/* Owner-Operator 0.93: the freight exchange (the ETS2 plan, step 5).
 *
 *   - an ETS2 career starts subscribed, the fee on the monthly bills; ATS has no exchange
 *   - in ETS2 a starter forwarder posts on the exchange and takes no calls
 *   - every job read off the board is posted by a forwarder, below the game's pay; the winning price is never sent
 *   - reading the same board again gives the same postings at the same prices: no new roll
 *   - one bid to a posting; over the posted price only with a reason; never over what the game pays
 *   - the answer comes after 10 to 90 minutes of game time: lost to another carrier, or won and booked as a phone booking
 *   - a win withdraws every other bid out
 *   - cancelling the subscription takes the fee off the bills and closes the postings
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
// A game time as the day and time the status endpoint takes, some minutes on.
const at = (gt, plus = 0) => {
  const d = new Date(ms(gt) + plus * 60000);
  return { day: Math.floor((d - Date.parse('2000-01-01T00:00:00Z')) / 86400000) + 1, time: d.toISOString().slice(11, 16) };
};
const bills = (S) => S.finance?.factor?.bills || {};

const BOARD = [
  { cargo: 'Paper', destCity: 'Essen', destState: 'DE', loadedMiles: 25, gameRevenue: 600, deadlineHours: 30 },
  { cargo: 'Toys', destCity: 'Hannover', destState: 'DE', loadedMiles: 130, gameRevenue: 1500, deadlineHours: 30 },
  { cargo: 'Glass', destCity: 'Bremen', destState: 'DE', loadedMiles: 150, gameRevenue: 1700, deadlineHours: 30 },
  { cargo: 'Tyres', destCity: 'Kassel', destState: 'DE', loadedMiles: 100, gameRevenue: 1200, deadlineHours: 30 },
];

(async () => {
  head('1. ATS has no exchange');
  let S = await api('/start', 'POST', { game: 'ATS', driverName: 'A. Merican', homeCity: 'Kansas City', homeState: 'KS', day: 1, time: '06:00',
    level: 0, longDistance: 1, highValue: 0, fragile: 0, justInTime: 0, adr: [], odometer: 500, preset: 'Normal' });
  ok('not offered', S.exchange && S.exchange.applies === false, JSON.stringify(S.exchange && S.exchange.applies));
  ok('and no fee on the bills', !bills(S).exchange, JSON.stringify(bills(S)));
  await api('/reset', 'POST', { confirm: 'RESET' });

  head('2. An ETS2 career starts on the exchange');
  S = await api('/start', 'POST', { game: 'ETS2', driverName: 'X. Change', homeCity: 'Dortmund', homeState: 'DE', day: 1, time: '06:00',
    level: 0, longDistance: 1, highValue: 0, fragile: 0, justInTime: 0, adr: [], odometer: 500, preset: 'Normal' });
  ok('offered and subscribed', S.exchange.applies === true && S.exchange.subscribed === true);
  ok('€180 a month on the bills', bills(S).exchange === 180 && S.exchange.fee === 180, JSON.stringify(bills(S)));
  const starter = S.directory.find((b) => b.tier === 'Starter' && b.kind !== 'Shipper');
  let r = await api('/calls', 'POST', { brokerId: starter.id });
  ok('a starter forwarder points you at the exchange', r.call.status === 'Exchange' && /exchange/.test(r.call.turns[0].text), r.call.turns[0].text);
  ok('and is not a phone contact for a new operator', !starter.takesYou && /exchange/.test(starter.requirement), starter.requirement);

  head('3. The board, posted');
  S = (await api('/board/add-many', 'POST', BOARD)).snapshot;
  let open = S.exchange.open;
  ok('every job posted', open.length === BOARD.length, `${open.length}`);
  ok('by forwarders, below the game\'s pay', open.every((p) => p.brokerName && p.price > 0 && p.price < p.gamePay),
    open.map((p) => `${p.load.cargo} ${p.price}/${p.gamePay} ${p.brokerName}`).join(' | '));
  ok('with their payment rating and terms', open.every((p) => p.credit && p.daysToPay >= 30), open.map((p) => `${p.credit} net ${p.daysToPay}`).join(', '));
  ok('and your profit on it', open.every((p) => typeof p.net === 'number' && typeof p.netPerDay === 'number'));
  ok('the winning price is never sent', !/winning/i.test(JSON.stringify(S.exchange)));
  const before = Object.fromEntries(open.map((p) => [p.load.cargo, [p.id, p.price]]));
  await api('/board/clear', 'POST');
  S = (await api('/board/add-many', 'POST', BOARD)).snapshot;
  open = S.exchange.open;
  ok('the same board read again: the same jobs at the same prices, no new roll', open.length === BOARD.length
    && open.every((p) => before[p.load.cargo] && before[p.load.cargo][1] === p.price),
    open.map((p) => `${p.load.cargo} ${before[p.load.cargo]?.[1]} -> ${p.price}`).join(', '));

  head('4. Bidding');
  const glass = open.find((p) => p.load.cargo === 'Glass');
  ok('over the posted price without a reason is refused', /reason/.test(await refused(() => api('/exchange/bid', 'POST', { postingId: glass.id, amount: glass.price + 50 }))));
  ok('over what the game pays is refused', /More than the job pays/.test(await refused(() =>
    api('/exchange/bid', 'POST', { postingId: glass.id, amount: glass.gamePay + 50, arguments: ['tight'] }))));

  head('5. Too high: another carrier gets it');
  // The whole of the game's pay, with a reason that is not true of a new operator: far over what carriers bid.
  r = await api('/exchange/bid', 'POST', { postingId: glass.id, amount: Math.floor(glass.gamePay), arguments: ['record'] });
  S = r.snapshot;
  const mins = (ms(r.answerGameTime) - ms(S.status.gameTime)) / 60000;
  ok('waiting, with an answer in 10 to 90 minutes', S.exchange.waiting.some((p) => p.id === glass.id) && mins >= 10 && mins <= 90, `${mins} min`);
  ok('one bid to a posting', /One bid/.test(await refused(() => api('/exchange/bid', 'POST', { postingId: glass.id, amount: 100 }))));
  S = await api('/status', 'POST', at(S.status.gameTime, 5));
  ok('no answer before its time', S.exchange.waiting.some((p) => p.id === glass.id));
  S = await api('/status', 'POST', at(r.answerGameTime, 1));
  const lost = S.exchange.answered.find((p) => p.id === glass.id);
  ok('lost to another carrier', lost && lost.status === 'Lost' && /another carrier/.test(lost.said), lost && `${lost.status}: ${lost.said}`);
  ok('and nothing booked', !S.booking);
  await api('/board/clear', 'POST');
  S = (await api('/board/add-many', 'POST', BOARD)).snapshot;
  ok('read in again, a lost job is not posted to you again', !S.exchange.open.some((p) => p.load.cargo === 'Glass') && S.exchange.open.length === BOARD.length - 1,
    S.exchange.open.map((p) => p.load.cargo).join(', '));

  head('6. Under the posted price: won and booked');
  open = S.exchange.open;
  const [a, b] = open.filter((p) => p.verdict !== 'Infeasible').slice(0, 2);
  const r1 = await api('/exchange/bid', 'POST', { postingId: a.id, amount: Math.round(a.price * 0.7) });
  const r2 = await api('/exchange/bid', 'POST', { postingId: b.id, amount: Math.round(b.price * 0.7) });
  S = r2.snapshot;
  ok('two bids out', S.exchange.waiting.length === 2, `${S.exchange.waiting.length}`);
  const last = [r1.answerGameTime, r2.answerGameTime].sort().at(-1);
  S = await api('/status', 'POST', at(last, 1));
  const ans = S.exchange.answered.filter((p) => p.id === a.id || p.id === b.id);
  const won = ans.filter((p) => p.status === 'Won');
  ok('one won', won.length === 1, ans.map((p) => `${p.load.cargo} ${p.status}`).join(', '));
  ok('the other withdrawn, the truck being taken', ans.some((p) => p.status === 'Withdrawn'), ans.map((p) => `${p.status}: ${p.said}`).join(' | '));
  ok('booked at the bid, with the forwarder who posted it', S.booking && S.booking.rate === won[0].bid && S.booking.brokerName === won[0].brokerName,
    S.booking && `${S.booking.number} ${S.booking.rate} ${S.booking.brokerName}`);
  ok('on the forwarder\'s terms', S.booking && S.booking.daysToPay === won[0].daysToPay, S.booking && `${S.booking.daysToPay}`);
  ok('the board is done with', S.board.length === 0 && S.exchange.open.length === 0);
  S = (await api('/board/add-many', 'POST', [{ cargo: 'Bricks', destCity: 'Essen', destState: 'DE', loadedMiles: 25, gameRevenue: 500, deadlineHours: 30 }])).snapshot;
  const next = S.exchange.open.find((p) => p.load.cargo === 'Bricks');
  const onLoad = next ? await refused(() => api('/exchange/bid', 'POST', { postingId: next.id, amount: 100 })) : '(not posted)';
  ok('no bidding while on a load', /on a load/.test(onLoad), onLoad);
  await api('/board/clear', 'POST');
  ok('the log says it was won on the exchange', JSON.stringify(S.log || S.events || []).includes('won on the exchange'));

  head('7. Cancelling the subscription');
  r = await api('/exchange/subscribe', 'POST', { on: false });
  S = r.snapshot;
  ok('cancelled, the fee off the bills', S.exchange.subscribed === false && !bills(S).exchange, JSON.stringify(bills(S)));
  ok('the booked load stands', !!S.booking);
  r = await api('/exchange/subscribe', 'POST', { on: true });
  ok('and back on', r.snapshot.exchange.subscribed === true && bills(r.snapshot).exchange === 180);

  console.log(`\n${pass} passed, ${fail} failed`);
  process.exit(fail ? 1 : 0);
})().catch((e) => { console.log('FATAL', e); process.exit(1); });
