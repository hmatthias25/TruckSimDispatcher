/* A new hire's clocks follow the game (found building Owner-Operator 0.93).
 *
 * Hiring filled the clocks from the US rules whatever the game, so an ETS2 driver started on 11 hours to drive,
 * a 14-hour shift and a 70-hour cycle until the first status report put them right. ETS2 now starts on
 * 561/2006: a fresh week with both 10-hour days, the 13-hour spread, 4:30 to the break and 56 hours of the week.
 * ATS keeps 11, 14 and 70.
 */
const B = `http://127.0.0.1:${process.env.TSD_PORT || 5981}/api`;
async function api(p, m = 'GET', b) {
  const r = await fetch(B + p, { method: m, headers: b ? { 'content-type': 'application/json' } : undefined, body: b ? JSON.stringify(b) : undefined });
  const t = await r.text(); let j = null; try { j = JSON.parse(t); } catch {}
  if (!r.ok) { const e = new Error(j?.error || t.slice(0, 250)); e.status = r.status; throw e; }
  return j;
}
let pass = 0, fail = 0;
const ok = (l, c, d = '') => { if (c) { pass++; console.log(`  PASS  ${l}${d ? ' -- ' + d : ''}`); } else { fail++; console.log(`  FAIL  ${l}${d ? ' -- ' + d : ''}`); } };
const head = (t) => console.log(`\n=== ${t} ===`);
const iso = (day, hm = '06:00') => {
  const d = new Date(Date.UTC(2000, 0, 1) + (day - 1) * 86400000);
  return `${d.getUTCFullYear()}-${String(d.getUTCMonth() + 1).padStart(2, '0')}-${String(d.getUTCDate()).padStart(2, '0')}T${hm}`;
};
const near = (a, b) => Math.abs(a - b) < 0.02;
const app = { driverName: 'L. Jensen', preferredDivision: 'Dry Van', transmissionPreference: 'either', experienceYears: 6, acceptsProbation: true };

async function hire(game) {
  await api('/reset', 'POST', { confirm: 'RESET' });
  await api('/career/game', 'POST', { game });
  await api('/onboarding/market', 'POST', app);
  const r = await api('/onboarding/hire', 'POST', { application: app, force: true, gameTime: iso(8, '06:00') });
  return r.snapshot.hos;
}

(async () => {
  head('1. ETS2: hired on the EU clocks');
  let h = await hire('ETS2');
  ok('ten hours to drive: a fresh week has both 10-hour days', near(h.driveRemaining, 10), `${h.driveRemaining}`);
  ok('the 13-hour spread, not a 14-hour shift', near(h.shiftRemaining, 13), `${h.shiftRemaining}`);
  ok('4:30 to the break', near(h.breakRemaining, 4.5), `${h.breakRemaining}`);
  ok('56 hours of the week, not a 70-hour cycle', near(h.cycleRemaining, 56), `${h.cycleRemaining}`);
  ok('today may be a 10-hour day, none used', h.euDailyLimit === 10 && h.euExtensionsUsed === 0, `${h.euDailyLimit}, ${h.euExtensionsUsed}`);

  head('2. ATS: the US clocks as before');
  h = await hire('ATS');
  ok('11 to drive, 14 on the shift', near(h.driveRemaining, 11) && near(h.shiftRemaining, 14), `${h.driveRemaining}, ${h.shiftRemaining}`);
  ok('8 to the break, 70 on the cycle', near(h.breakRemaining, 8) && near(h.cycleRemaining, 70), `${h.breakRemaining}, ${h.cycleRemaining}`);

  console.log(`\n${pass} passed, ${fail} failed`);
  process.exit(fail ? 1 : 0);
})().catch((e) => { console.error('DIED', e.message); process.exit(1); });
