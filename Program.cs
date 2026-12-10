using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using TruckSimDispatcher.Models;
using TruckSimDispatcher.Services;

// ---------------------------------------------------------------- startup

var exeDir = Path.GetDirectoryName(Environment.ProcessPath) ?? AppContext.BaseDirectory;
var store = new StateStore(exeDir);

var port = 5173;
var openBrowser = true;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] is "--port" or "-p" && i + 1 < args.Length && int.TryParse(args[i + 1], out var p)) port = p;
    if (args[i] is "--no-browser") openBrowser = false;
}
port = FindFreePort(port);

var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args });
builder.Logging.ClearProviders();
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.PropertyNameCaseInsensitive = true;
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
    o.SerializerOptions.NumberHandling = JsonNumberHandling.AllowReadingFromString;
    // A whole-number field sent a decimal (a converted 90 km/h is 55.92 mph) takes the nearest whole number.
    o.SerializerOptions.Converters.Add(new WholeNumberConverter());
});
// A body that will not bind throws rather than answering a bare 400, so the handler below can say which
// field it was. A settings save refused over one value used to reach the player as "Request failed (400)"
// and nothing else.
builder.Services.Configure<Microsoft.AspNetCore.Routing.RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

var app = builder.Build();
var ui = LoadEmbeddedUi();

app.Use(async (ctx, next) =>
{
    try { await next(); }
    catch (Exception ex)
    {
        ctx.Response.StatusCode = 400;
        ctx.Response.ContentType = "application/json";
        // A body that would not bind: the JSON reader's own message names the field ("Path: $.governedMph").
        var why = ex is BadHttpRequestException && ex.InnerException is JsonException je
            ? $"The app could not read what was sent: {je.Message}"
            : ex.Message;
        await ctx.Response.WriteAsJsonAsync(new { error = why });
    }
});

// ---------------------------------------------------------------- UI

app.MapGet("/", () => Results.Content(ui["ui/index.html"], "text/html; charset=utf-8"));
app.MapGet("/app.js", () => Results.Content(ui["ui/app.js"], "text/javascript; charset=utf-8"));
app.MapGet("/styles.css", () => Results.Content(ui["ui/styles.css"], "text/css; charset=utf-8"));
app.MapGet("/favicon.ico", () => Results.NoContent());

// ---------------------------------------------------------------- state

app.MapGet("/api/bootstrap", () => Results.Ok(Snapshot()));

app.MapPost("/api/status", (StatusUpdate u) => Results.Ok(store.Mutate<object>(s =>
{
    // A board is a snapshot of what ATS is offering WHERE THE DRIVER IS STANDING. Once they have moved,
    // it is not that any more — and nothing was clearing it. The board survived authorize only, so rows
    // typed in at one stop were still on it at the next, and every rule that reasons about "the board"
    // read them as current.
    //
    // Reported from play twice on the same lane: a dock board at Oklahoma City that dispatch committed
    // off without ever asking for the city board. That hold asks two questions of the board — has this
    // city been looked at, and does anything on it get the driver home — and a leftover row from a
    // previous stop can answer either one wrongly. Scoping the first question to the current city fixed
    // half of it; this fixes the cause.
    var movedTo = (u.LocationCity ?? "").Trim();
    if (movedTo.Length > 0 && s.Board.Count > 0
        && !movedTo.Equals(s.Status.LocationCity ?? "", StringComparison.OrdinalIgnoreCase))
    {
        var dropped = s.Board.Count;
        s.Board.Clear();
        store.Log(s, "dispatch",
            $"Board of {dropped} job(s) cleared — that was {s.Status.LocationCity}'s freight and you are " +
            $"in {movedTo} now. Enter what is on offer here.");
    }

    // The place in the last town is not the place in this one. The form fills the detail in from what is on file, so
    // a move that left it alone would carry the old receiver's name into the new town — and a dock row is checked
    // against that name (see BoardIntake.AtThisDock). Cleared on a move unless a new one was given.
    var moved = movedTo.Length > 0 && !movedTo.Equals(s.Status.LocationCity ?? "", StringComparison.OrdinalIgnoreCase);
    if (moved && (u.LocationDetail == null || u.LocationDetail == s.Status.LocationDetail)) s.Status.LocationDetail = "";
    else if (u.LocationDetail != null) s.Status.LocationDetail = u.LocationDetail;
    if (u.LocationCity != null) s.Status.LocationCity = u.LocationCity.Trim();
    if (u.LocationState != null) s.Status.LocationState = Ets2Data.Region(s, u.LocationState);
    if (u.LocationKind != null) s.Status.LocationKind = u.LocationKind;
    // Where the clock and the odometer stood, so a jump long enough to have been a rest can be asked about.
    var clockBefore = GameClock.TryParse(s.Status.GameTime);
    var odometerBefore = s.Status.AtsOdometer;
    if (u.GameTime != null) s.Status.GameTime = u.GameTime;
    if (u.FuelPct.HasValue) s.Status.FuelPct = Math.Clamp(u.FuelPct.Value, 0, 100);
    if (u.TruckDamagePct.HasValue) s.Status.TruckDamagePct = Math.Clamp(u.TruckDamagePct.Value, 0, 100);
    if (u.TrailerDamagePct.HasValue) s.Status.TrailerDamagePct = Math.Clamp(u.TrailerDamagePct.Value, 0, 100);
    if (u.AtsOdometer.HasValue) s.Status.AtsOdometer = u.AtsOdometer.Value;
    if (u.AtsBankBalance.HasValue)
    {
        s.Status.AtsBankBalance = u.AtsBankBalance.Value;
        s.Status.AtsBalanceGameTime = s.Status.GameTime;
    }
    if (u.DutyStatus != null) s.Status.DutyStatus = u.DutyStatus;
    if (u.Notes != null) s.Status.Notes = u.Notes;
    s.Status.UpdatedUtc = DateTime.UtcNow.ToString("o");

    // A fresh reading is what starts the damage clock, and what stops it once the truck is fixed.
    Shop.SyncDamageClock(s, DispatchEngine.AssignedTruck(s), DispatchEngine.AssignedTrailer(s));

    // The driver has now signed off on these readings, whether they edited them or accepted what the
    // last close-out carried forward.
    s.Status.Confirmed = true;
    s.Status.CarriedForwardFrom = "";

    // Keep the assigned units in step with what the driver reports from the game.
    var tk = DispatchEngine.AssignedTruck(s);
    if (tk != null)
    {
        if (u.TruckDamagePct.HasValue) tk.DamagePct = s.Status.TruckDamagePct;
        if (u.AtsOdometer.HasValue) tk.AtsOdometer = s.Status.AtsOdometer;
    }
    var tr = DispatchEngine.AssignedTrailer(s);
    // Drop and hook has nothing of ours on the back. Whatever damage the driver read belongs to the
    // shipper's trailer, and writing it onto the arrangement would invent a repair bill for a box the
    // company does not own.
    if (tr != null && u.TrailerDamagePct.HasValue && !DropHook.Is(tr.Type))
        tr.DamagePct = s.Status.TrailerDamagePct;

    // A place the map does not know is measured from a guess, and everything that reads a distance off it is out — home
    // time's trigger among them. Said, with the nearest spelling the map does know. Reported from play on 2026-11-04:
    // "Gedster, DK" was taken without a word and put about 600 km from Rotterdam, where Gedser is nearer 1,000.
    string? unplaced = null;
    if (moved && !Geo.Knows(s.Status.LocationCity, s.Status.LocationState) && Geo.KnowsState(s.Status.LocationState))
    {
        var place = DispatchEngine.Place(s.Status.LocationCity, s.Status.LocationState);
        unplaced = $"I cannot find {place} on the map, so distances from here are a guess." +
                   (Geo.Nearest(s.Status.LocationCity, s.Status.LocationState) is { } near
                       ? $" Did you mean {near}? Correct the city and report in again."
                       : " Check the spelling against the game's map, and report in again. A town a map mod adds may simply not be on file.");
        store.Log(s, "dispatch", unplaced);
    }

    // Arriving somewhere new grows the network — and may be worth a yard.
    var discovery = DiscoveryService.Note(s, s.Status.LocationCity, s.Status.LocationState, s.Status.GameTime);

    // Rank and rates as they stand before the yard review gets a look at them. A probation that clears
    // itself has to be announced, not left for the driver to spot on a settlement two days later.
    var rankBefore = s.Driver.Rank;
    var loadedBefore = s.Driver.Pay.LoadedCpm;
    var deadheadBefore = s.Driver.Pay.DeadheadCpm;

    // Reporting in at the home yard is how home time gets taken — we observe it, we do not schedule it.
    var wentHome = HomeTime.Touch(s);
    Restart.NoteGap(s, clockBefore, odometerBefore, wentHome);
    if (wentHome)
        store.Log(s, "career", $"Home time taken at {DispatchEngine.Place(s.Status.LocationCity, s.Status.LocationState)}.");
    var homeBrief = wentHome ? HomeTime.ArrivalBrief(s) : null;
    if (homeBrief != null) HomeTime.KeepBrief(s, homeBrief);

    // Earning the ordinary market back happens on its own as the clock advances, rather than being
    // something the driver has to remember to claim.
    var redeemed = Redemption.CheckEarned(s);
    if (redeemed != null) store.Log(s, "career", redeemed);

    // Payday is Friday. The app cannot see the game, so it settles the moment it is told the clock has
    // crossed one — and pays each Friday in turn if several have gone by. Reporting the clock is also
    // the commonest way a tax year gets crossed, which is why this goes through the same routine as
    // everywhere else rather than keeping its own copy of it.
    var paid = SettleDue(s);

    // Either the yard review just cleared probation, or the driver has earned the next rung. Both are
    // the company acting on its own, and both get said out loud.
    var advance = s.Driver.Rank != rankBefore
        ? CareerService.NoticeFor(s, rankBefore == "probationary" ? "probation" : "promotion",
                                  loadedBefore, deadheadBefore)
        : CareerService.AutoAdvance(s);
    if (advance != null) store.Log(s, "career", advance.Headline);

    return new { snapshot = Snapshot(s), discovery, wentHome, homeBrief, paid, redeemed, advance, unplaced };
})));

// ---------------------------------------------------------------- discovery

app.MapPost("/api/discovery/note", (DiscoverRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    if (string.IsNullOrWhiteSpace(req.City)) throw new InvalidOperationException("Which city?");
    var notice = DiscoveryService.Note(s, req.City, req.State, s.Status.GameTime);
    return new { snapshot = Snapshot(s), discovery = notice, already = notice == null };
})));

app.MapPost("/api/discovery/decline", (DiscoverRequest req) => Results.Ok(store.Mutate(s =>
{
    var hit = DiscoveryService.Find(s, req.City, req.State)
              ?? throw new InvalidOperationException("That city is not on our discovered list.");
    hit.Declined = true;
    hit.Notified = true;
    store.Log(s, "dispatch", $"Passed on a yard in {DispatchEngine.Place(hit.City, hit.State)}.");
    return Snapshot(s);
})));

app.MapPost("/api/discovery/reconsider", (DiscoverRequest req) => Results.Ok(store.Mutate(s =>
{
    var hit = DiscoveryService.Find(s, req.City, req.State)
              ?? throw new InvalidOperationException("That city is not on our discovered list.");
    hit.Declined = false;
    return Snapshot(s);
})));

app.MapPost("/api/hos", (HosSnapshot h) => Results.Ok(store.Mutate(s =>
{
    // The week's driving as it stood, so an ETS2 report can tell how much was driven since. See EuCounters.
    var weekDrivenBefore = s.Hos.EuWeekDriven;
    var weekBefore = s.Hos.EuDayWeek;
    s.Hos.DriveRemaining = Math.Max(0, h.DriveRemaining);
    s.Hos.ShiftRemaining = Math.Max(0, h.ShiftRemaining);
    s.Hos.BreakRemaining = Math.Max(0, h.BreakRemaining);
    s.Hos.CycleRemaining = Math.Max(0, h.CycleRemaining);
    s.Hos.Recap = h.Recap ?? new();
    // The EU counters, on an ETS2 career. Sent as the driver read them; an ATS career never sends them.
    s.Hos.EuWeekDriven = h.EuWeekDriven is { } wd ? Math.Max(0, wd) : null;
    s.Hos.EuLastWeekDriven = h.EuLastWeekDriven is { } lw ? Math.Max(0, lw) : null;
    s.Hos.EuExtensionsUsed = Math.Max(0, h.EuExtensionsUsed);
    s.Hos.EuReducedRestsUsed = Math.Max(0, h.EuReducedRestsUsed);
    s.Hos.EuHoursSinceWeeklyRest = h.EuHoursSinceWeeklyRest is { } sw ? Math.Max(0, sw) : null;
    s.Hos.EuLastWeeklyRestReduced = h.EuLastWeeklyRestReduced;
    s.Hos.EuCompensationOwed = Math.Max(0, h.EuCompensationOwed);
    s.Hos.EuDayDriven = h.EuDayDriven is { } dd ? Math.Max(0, dd) : null;
    var reportedAt = GameClock.TryParse(string.IsNullOrWhiteSpace(h.AsOfGameTime) ? s.Status.GameTime : h.AsOfGameTime);
    // ETS2: the driver types B, D, W and 2W off the HOS companion's status line, and the app works out the
    // rest — 10-hour days used, the day's limit, reduced rests, the weekly rest and the spread.
    if (HosEngine.Eu(s) && h.SpreadEstimated && reportedAt is { } at)
        EuCounters.Derive(s, at, weekDrivenBefore, weekBefore);
    else
    {
        s.Hos.SpreadEstimated = false;
        s.Hos.EuDriveCapped = false;
    }
    // A dock stop that counted as the break: the display never saw it.
    var dockBreak = reportedAt is { } rat ? TripService.CreditDockBreak(s, rat) : null;
    // A reading typed in by the driver is a reading: not a projection, and not stale. Nothing here used
    // to set Confirmed, so once it went false it stayed false and the driver was told their clocks were
    // out of date however many times they reported them.
    s.Hos.Projected = false;
    s.Hos.Confirmed = true;
    // A fresh reading is a fresh chance to have copied a break-capped drive figure off the display.
    ClockCheck.Rearm(s);
    s.Hos.Source = h.Source ?? "";
    s.Hos.Notes = h.Notes ?? "";
    s.Hos.AsOfGameTime = string.IsNullOrWhiteSpace(h.AsOfGameTime) ? s.Status.GameTime : h.AsOfGameTime;
    s.Hos.UpdatedUtc = DateTime.UtcNow.ToString("o");
    store.Log(s, "dispatch", HosEngine.Eu(s)
        ? $"Clocks reported: B {Hhmm.Of(s.Hos.BreakRemaining)} · D {Hhmm.Of(s.Hos.DriveRemaining)} · W {Hhmm.Of(Math.Max(0, (s.Settings.EuHos ?? new EuHosRules()).WeeklyDriving - (s.Hos.EuWeekDriven ?? 0)))} · 2W {Hhmm.Of(s.Hos.CycleRemaining)}, spread {Hhmm.Of(s.Hos.ShiftRemaining)}"
        : $"HOS reported: drive {s.Hos.DriveRemaining:0.##}, shift {s.Hos.ShiftRemaining:0.##}, break {s.Hos.BreakRemaining:0.##}, cycle {s.Hos.CycleRemaining:0.##}");
    if (dockBreak != null) store.Log(s, "hos", dockBreak);
    if (ClockCheck.Capped(s) is { } q)
        store.Log(s, "dispatch",
            $"Queried the drive clock: {Hhmm.Of(s.Hos.DriveRemaining)} reported with the break clock on the " +
            $"same figure. Either the display is capping and there is {Hhmm.Of(q.Recovered)}, or it is not.");
    return Snapshot(s);
})));

app.MapPost("/api/hos/plan", (PlanRequest req) =>
{
    var s = store.State;
    var truck = DispatchEngine.AssignedTruck(s);
    if (req.UsableFuelRangeMiles >= 9999)
        req.UsableFuelRangeMiles = HosEngine.UsableRange(s.Settings, truck, s.Status.FuelPct);
    if (req.LoadingHours <= 0) req.LoadingHours = s.Settings.DefaultLoadingHours;
    if (req.UnloadingHours <= 0) req.UnloadingHours = s.Settings.DefaultUnloadingHours;
    return Results.Ok(Crossings.PlanBest(s, req, truck));
});

app.MapPost("/api/settings", (AppSettings incoming) => Results.Ok(store.Mutate(s =>
{
    var keepKey = s.Settings.AnthropicApiKey;

    // Typing a speed factor in is a decision, and it stops the learning — the same bargain a hand-set
    // dock time has always had. Detected by the value changing rather than by a checkbox nobody would
    // find: the browser sends the whole settings object back, so an untouched field arrives identical.
    // The sample count is carried over either way, so clearing the override later resumes rather than
    // starting from nothing.
    var handSetSpeed = Math.Abs(incoming.SpeedFactor - s.Settings.SpeedFactor) > 0.0005;
    var keepSamples = s.Settings.SpeedFactorSamples;

    s.Settings = incoming;
    // A blank key in the payload means "unchanged", so the key is never echoed to the browser.
    if (string.IsNullOrWhiteSpace(incoming.AnthropicApiKey)) s.Settings.AnthropicApiKey = keepKey;
    s.Settings.SpeedFactorSamples = keepSamples;
    if (handSetSpeed) s.Settings.SpeedFactorManual = true;
    if (string.IsNullOrWhiteSpace(s.Settings.FreightPrefix)) s.Settings.FreightPrefix = s.Company.Code;

    // The map the driver runs, tidied on the way in: the list is a set of boxes this app drew, so
    // anything else in it came from a hand-edited file. Kept in the order the picker shows them, which
    // is the order anybody reading the career file would expect to find them.
    s.Settings.RunnableStates = MapCoverage.Clean(s.Settings.RunnableStates);
    s.Settings.FerriesOff = Ferries.Clean(s.Settings.FerriesOff);
    return Snapshot(s);
})));

// ---------------------------------------------------------------- onboarding

/// Which game this career is: chosen on the application, before the first hire, and fixed from then on.
/// Choosing the other game starts the settings from that game's defaults. See GameSetup.
/// What the screenshot reader is told, for the career's game. Read-only; the tests check the ETS2 one
/// asks for kilometres, euros and country codes rather than miles, dollars and states.
app.MapGet("/api/ai/extract-prompt", () => Results.Text(AiService.ExtractPromptFor(store.State)));

app.MapPost("/api/career/game", (CareerGameRequest r) => Results.Ok(store.Mutate(s =>
{
    if (s.Onboarded)
        throw new InvalidOperationException(
            $"This career is {GameProfile.For(s).Name}, and that is fixed once you are hired. Start a new career for the other game.");
    GameSetup.Choose(s, r.Game ?? "");
    return Snapshot(s);
})));

app.MapPost("/api/onboarding/screen", (DriverApplication a) => Results.Ok(Seed.Screen(a)));

/// The job market. Records the application, then shows every carrier and whether they would take
/// this driver right now. A "no" here is not final — it is a target to come back to.
app.MapPost("/api/onboarding/market", (DriverApplication a) => Results.Ok(store.Mutate(s =>
{
    s.Application = a;
    if (a.CarrierRoster is "Real" or "Fictional") s.Settings.CarrierRoster = a.CarrierRoster;
    return new { market = Carriers.Market(s, includeCurrent: true), application = a };
})));

app.MapGet("/api/market", () => Results.Ok(new
{
    market = Carriers.Market(store.State),
    current = store.State.Company.Code,
    canQuit = store.State.Onboarded
}));

/// Applying to another carrier while employed. Being accepted ends the current stint and starts a
/// new one; the driver's record follows them, the company's books do not.
app.MapPost("/api/market/apply", (CarrierApplication req) => Results.Ok(store.Mutate<object>(s =>
{
    if (!s.Onboarded) throw new InvalidOperationException("Finish onboarding first.");
    if (string.Equals(req.Code, s.Company.Code, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("That is who you already work for.");

    var open = s.Trips.FirstOrDefault(t => t.Status is "Authorized" or "InTransit");
    if (open != null)
        throw new InvalidOperationException($"{open.Number} is still open. Finish or cancel it before you resign.");
    var decision = Carriers.Screen(s, req.Code);
    if (!decision.Hired)
        return new { hired = false, decision, snapshot = (object?)null };

    // Settle up before anything else. You do not leave wages on a previous employer's books, and the
    // driver should not have to remember to press a button to avoid it.
    var finalPay = PayEngine.SettleOnLeaving(s);
    if (finalPay != null)
        store.Log(s, "pay", $"{finalPay.Number} — final settlement from {s.Company.Name}, " +
                            $"{Units.Money(finalPay.Gross)} gross, {Units.Money(finalPay.Stub?.Net ?? finalPay.Gross)} net.", finalPay.Number);

    // Close out the stint that is ending. A driver who was let go did not resign, and is not asked why they are leaving:
    // the record says why. Reported from play — fired, then asked for a reason for leaving at the second-chance carrier.
    var fired = s.Driver.Status == "Terminated";
    var stats = CareerService.Compute(s);
    s.Driver.EmploymentHistory.Insert(0, new EmploymentRecord
    {
        CarrierCode = s.Company.Code,
        CarrierName = s.Company.Name,
        StartedGameDate = s.Driver.HiredGameDate,
        EndedGameDate = s.Status.GameTime,
        RankAtExit = s.Driver.RankTitle,
        LoadsDelivered = stats.LoadsDelivered,
        Miles = stats.TotalMiles,
        OnTimePct = stats.OnTimePct,
        DriverFaultIncidents = stats.DriverFaultIncidents,
        Earnings = s.Driver.LifetimeEarnings,
        // Taken now, because the trips it is read from are cleared a few lines down.
        DivisionDays = DivisionExperience.ServedDaysByDivision(s),
        Separation = fired ? "Terminated" : "Resigned",
        Reason = fired ? s.Driver.TerminationReason : req.Reason ?? ""
    });
    s.Driver.PriorLoads += stats.LoadsDelivered;
    s.Driver.PriorMiles += stats.TotalMiles;
    s.Driver.PriorFaultIncidents += stats.DriverFaultIncidents;

    var leaving = s.Company.Name;

    // What the player actually owns in ATS, read BEFORE the hire clears our books. After this line the
    // fleet is gone from the app and still sitting in their garage, which is the whole problem.
    var had = Changeover.Read(s, req.Code);

    // New employer: new books, new fleet, new probation. The driver's record carries over.
    //
    // Settlements are deliberately NOT cleared. They are the driver's pay history, not the company's
    // books — including the final stub issued moments ago, which they have not even seen yet.
    Carriers.ClearTheOldJob(s);

    var carriedApp = s.Application ?? new DriverApplication();
    Carriers.Employ(s, req.Code, carriedApp, markHqReached: had.NewHqAlreadyReached);
    Seed.CreateFleet(s, carriedApp);
    Carriers.ApplyPayScale(s, req.Code, carriedApp);
    var (truck, trailer) = Seed.AssignEquipment(s, carriedApp);

    s.Driver.Status = "Probation";
    s.Driver.Rank = "probationary";
    s.Driver.RankTitle = "Probationary Company Driver";
    s.Driver.HiredGameDate = s.Status.GameTime;
    // Scaled to the move: reaching above your record buys a longer look, clearing the new bar with room
    // buys a shorter one, and a specialised carrier holds a floor under it whatever the record says.
    // The work targets are scaled to the period too, so a shorter one cannot be sat out.
    s.Driver.Probation = ProbationPlanner.For(s, req.Code, s.Status.GameTime);
    s.Driver.EmployeeId = $"{s.Company.Code}-{1000 + Math.Abs(s.Driver.Name.GetHashCode() % 9000)}";
    s.Driver.UnsettledPay = 0;
    // Starting at the new yard assumes the driver can get to it, which is only true if they have been
    // there before. A carrier based somewhere they have never driven leaves them exactly where they
    // resigned, with the trip to their new job still to make — see the changeover instruction below.
    if (had.NewHqAlreadyReached)
    {
        s.Status.LocationCity = s.Company.TerminalCity;
        s.Status.LocationState = s.Company.TerminalState;
        s.Status.LocationKind = "Terminal";
        s.Status.LocationDetail = $"{s.Company.Name} yard";
    }
    var hqTerminal = s.Company.Terminals.FirstOrDefault(t => t.IsHeadquarters);
    if (hqTerminal != null) s.Driver.HomeTerminalId = hqTerminal.Id;

    store.Log(s, "career", fired
        ? $"Let go by {leaving}; hired at {s.Company.Name} as {s.Driver.RankTitle}."
        : $"Resigned from {leaving} and hired at {s.Company.Name} as {s.Driver.RankTitle}.");

    // Sell what belonged to the last company, buy what this one runs, and get to the cities where that
    // has to happen. The app cannot do any of it, so it is written down and worked through.
    s.Changeover = Changeover.Raise(s, had);
    store.Log(s, "career",
        $"{s.Changeover.Number} raised — {s.Changeover.Steps.Count(x => !x.Done)} thing(s) to do in ATS " +
        $"to bring the game into line with the move to {s.Company.Name}.");

    return new
    {
        hired = true, decision, truck, trailer,
        finalPay,
        setup = Carriers.SetupChecklist(s),
        changeover = Changeover.View(s),
        snapshot = (object?)Snapshot(s)
    };
})));

app.MapPost("/api/onboarding/hire", (HireRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var a = req.Application;
    s.Application = a;

    // The driver picks who to apply to; that carrier decides whether to take them.
    var decision = string.IsNullOrWhiteSpace(req.Code) ? Seed.Screen(a) : Carriers.Screen(s, req.Code);
    if (!decision.Hired && !req.Force)
        return new { hired = false, decision, snapshot = (object?)null };

    if (!string.IsNullOrWhiteSpace(req.GameTime)) s.Status.GameTime = req.GameTime;
    if (!string.IsNullOrWhiteSpace(a.HomeCity)) { s.Status.LocationCity = a.HomeCity; s.Status.LocationState = a.HomeState; }

    if (string.IsNullOrWhiteSpace(req.Code)) Seed.CreateCompany(s, a);
    else Carriers.Employ(s, req.Code, a);
    Seed.CreateFleet(s, a);
    // Read before the hire replaces the driver object — SkillsExceed reads the skills off it.
    var comesInStrong = !string.IsNullOrWhiteSpace(req.Code) && Carriers.SkillsExceed(s, req.Code);

    Seed.HireDriver(s, a, decision);
    // HireDriver has its own generic starting-rate table; the employer's posted scale wins.
    if (!string.IsNullOrWhiteSpace(req.Code)) Carriers.ApplyPayScale(s, req.Code, a);

    // Somebody who turns up already levelled for the work is not a probationary hire. Promote rather
    // than hand-set the fields, so the rate comes off the employer's own scale like any other rung.
    if (comesInStrong)
    {
        s.Driver.Probation.Active = false;
        s.Driver.Probation.ClearedGameDate = s.Status.GameTime;
        s.Driver.Status = "Active";
        CareerService.Promote(s, "company", "Hired straight onto the company scale — skills already at the level the work needs.", force: true);
        store.Log(s, "career",
            $"{s.Driver.Name} starts as a Company Driver rather than on probation: the skill levels are " +
            "already there for the freight they run.");
    }
    // The terms of the job, set by whoever you signed with.
    //
    // The application used to ask for a trip length and a home-time interval, and the carrier then
    // overrode both — the app offering a choice it was about to take back. They are not preferences:
    // a regional carrier does not run coast to coast however much you want it, a big over-the-road
    // carrier will not hand a rookie its regional board, and a three-star home-time outfit will not
    // sign weekly. Every card states both before you apply, so the choice is the carrier.
    //
    // Anything already on the application still wins where the carrier will actually sign it — an
    // import, or a career moving employers, carries a real arrangement that should not be flattened.
    if (!string.IsNullOrWhiteSpace(req.Code))
    {
        var (homeKeys, _) = Carriers.HomeTimeOffer(s, Carriers.StandingFor(req.Code).HomeTime);
        if (string.IsNullOrWhiteSpace(a.HomeTimePreference)
            || !homeKeys.Contains(a.HomeTimePreference, StringComparer.OrdinalIgnoreCase))
        {
            a.HomeTimePreference = homeKeys.FirstOrDefault() ?? "biweekly";
            s.Driver.HomeTimeIntervalDays = HomeTime.DaysFor(a.HomeTimePreference);
        }

        var (lengthKeys, _, lengthDefault) = Carriers.TripLengthOffer(
            Carriers.SizeOf(req.Code), Carriers.CreditedExperienceFor(s));

        // A PROBATIONARY DRIVER STARTS ON WHAT THE CARRIER RUNS, not on what they asked for.
        //
        // The preference was honoured wherever the carrier would sign it, which is right for somebody
        // already cleared and wrong for somebody starting a period. An experienced driver joining a
        // big over-the-road carrier has all four lengths open to them — they have the years their
        // regional seats ask for — so they could serve their probation on "short" at a carrier whose
        // work is OTR, and be measured on four loads and 700 miles a week while running freight that
        // pays out at one and 1,400. The period is meant to show them doing the carrier's actual work.
        //
        // Regional and small carriers default to medium, over-the-road carriers to otr, so this lands
        // where it should on both. Once the period is served it becomes theirs to change, within what
        // the carrier offers — which is the point of clearing it.
        if (Probation.IsOn(s))
            a.PreferredTripLength = Carriers.ProbationTripLength(Carriers.SizeOf(req.Code));
        else if (string.IsNullOrWhiteSpace(a.PreferredTripLength)
            || !lengthKeys.Contains(a.PreferredTripLength, StringComparer.OrdinalIgnoreCase))
            a.PreferredTripLength = lengthDefault;

        // LabelFor already starts with "Home every…", so do not prefix another one.
        store.Log(s, "career",
            $"{s.Company.Name} runs you {a.PreferredTripLength} and gets you " +
            $"{HomeTime.LabelFor(a.HomeTimePreference).ToLowerInvariant()}. Both are theirs to set — they " +
            "were on the card when you applied, and they move as you put time in.");
    }

    var (truck, trailer) = Seed.AssignEquipment(s, a);

    s.Status.LocationCity = s.Company.TerminalCity;
    s.Status.LocationState = s.Company.TerminalState;
    s.Status.LocationKind = "Terminal";
    s.Status.LocationDetail = $"{s.Company.Name} yard";
    s.Status.DutyStatus = "OffDuty";
    s.Status.FuelPct = 100;

    // Fresh driver starts a clean cycle, on the rules its game plans on. ETS2 is 561/2006: a fresh week with both
    // 10-hour days, a 13-hour spread, 4:30 to the break and 56 hours of the week. Before this an ETS2 hire started on
    // the US 11, 14 and 70 until the first status report put them right.
    var eu = Restart.IsEu(s);
    var euR = s.Settings.EuHos ?? new EuHosRules();
    var fresh = eu ? euR.AsPlanningRules(s.Settings.Hos) : s.Settings.Hos;
    s.Hos = new HosSnapshot
    {
        DriveRemaining = eu ? euR.ExtendedDailyDriving : fresh.DriveLimit,
        ShiftRemaining = fresh.ShiftLimit,
        BreakRemaining = fresh.DrivingBeforeBreak,
        CycleRemaining = fresh.CycleLimit,
        AsOfGameTime = s.Status.GameTime,
        Source = "Orientation — full clocks",
        UpdatedUtc = DateTime.UtcNow.ToString("o")
    };
    // The week's counters as a first status line would set them: nothing driven yet, so today may be a 10-hour day.
    if (eu && GameClock.TryParse(s.Status.GameTime) is { } hiredAt)
    {
        EuCounters.Derive(s, hiredAt, 0, null, report: false);
        if (s.Hos.EuDailyLimit > 0) s.Hos.DriveRemaining = Math.Min(s.Hos.DriveRemaining, s.Hos.EuDailyLimit);
    }

    LedgerService.Post(s, LedgerService.Operating, 0, "Opening",
        $"Driver {s.Driver.Name} onboarded as {s.Driver.RankTitle}.");
    s.Onboarded = true;
    store.Log(s, "career", $"{s.Driver.Name} hired at {s.Company.Name} as {s.Driver.RankTitle}.");

    var hqTerminal = s.Company.Terminals.FirstOrDefault(t => t.IsHeadquarters);
    if (hqTerminal != null) s.Driver.HomeTerminalId = hqTerminal.Id;

    return new
    {
        hired = true,
        decision,
        company = s.Company,
        truck,
        trailer,
        directive = BuildFirstDispatch(s, truck, trailer),
        setup = Carriers.SetupChecklist(s),
        snapshot = (object?)Snapshot(s)
    };
})));

// ---------------------------------------------------------------- freight board

app.MapPost("/api/board", (List<BoardLoad> loads) => Results.Ok(store.Mutate(s =>
{
    s.Board = loads ?? new();
    foreach (var l in s.Board)
    {
        if (string.IsNullOrWhiteSpace(l.Id)) l.Id = Guid.NewGuid().ToString("N")[..8];
        if (string.IsNullOrWhiteSpace(l.OriginCity)) { l.OriginCity = s.Status.LocationCity; l.OriginState = s.Status.LocationState; }
        l.OriginState = Ets2Data.RegionFor(s, l.OriginCity, l.OriginState);
        l.DestState = Ets2Data.RegionFor(s, l.DestCity, l.DestState);
    }
    return EvaluateBoard(s);
})));

app.MapPost("/api/board/add", (BoardLoad l) => Results.Ok(store.Mutate(s =>
{
    BoardIntake.Add(s, l);
    return EvaluateBoard(s);
})));

// The screenshot importer's rows, all at once: each added as /api/board/add would add it, and the board evaluated
// ONCE at the end. One call per row re-planned the whole board every time, which is what made "Add ticked rows"
// sit there for a long while on a full board. A row under the expiry floor is refused on its own and said, and
// the rest still go on.
app.MapPost("/api/board/add-many", (List<BoardLoad> loads) => Results.Ok(store.Mutate(s =>
{
    var refused = new List<object>();
    var added = 0;
    foreach (var l in loads ?? new())
    {
        try { BoardIntake.Add(s, l); added++; }
        catch (InvalidOperationException ex) { refused.Add(new { cargo = l.Cargo, destCity = l.DestCity, reason = ex.Message }); }
    }
    return new { added, refused, decision = EvaluateBoard(s) };
})));


app.MapPost("/api/board/{id}/pass", (string id, PassRequest? req) => Results.Ok(store.Mutate(s =>
{
    var load = s.Board.FirstOrDefault(b => b.Id == id)
               ?? throw new InvalidOperationException("That load is not on the current board.");

    // Rationed by the weekly allowance, and SPENT here.
    //
    // This used to ask a rank flag whether the driver could refuse at all and then charge them nothing
    // for doing it, which made passing a way round the allowance rather than a way of using it: a
    // passed-over load picks up a hard fail, so it drops out of LoadsSkippedToReach, so the load behind
    // it is then dispatch's own pick and costs nothing to take. Pass the top load for free, take the
    // second for free, and the ration never came into it.
    //
    // A listing about to expire is still free at every rank, including on probation — Rejections.Check
    // says so and Record files it as free. That is arithmetic, not preference.
    // Found by the wider search: free to turn down at any rank, and nothing spent. See LoadSearch.
    if (LoadSearch.Found(s, load))
    {
        load.PassedOver = true;
        store.Log(s, "dispatch", $"Turned down {load.Cargo} out of {DispatchEngine.Place(load.OriginCity, load.OriginState)}, found by the wider search. Free.");
        return EvaluateBoard(s);
    }

    var mayRefuse = Rejections.Check(s, load);
    if (!mayRefuse.Allowed) throw new InvalidOperationException(mayRefuse.Reason);

    var spent = Rejections.Record(s, load, req?.Reason is { Length: > 0 } why
        ? why : "Passed at the board.");

    load.PassedOver = true;
    var left = BoardExpiry.Countdown(s, load);
    store.Log(s, "dispatch", $"Passed on {load.Cargo} out of {DispatchEngine.Place(load.OriginCity, load.OriginState)}" +
                             (left.Length > 0 ? $" — {left} left on the listing." : ".") +
                             (spent.Free ? " Free — the listing was going anyway."
                                         : $" {Rejections.Remaining(s)} refusal(s) left this week."));
    return EvaluateBoard(s);
})));

app.MapDelete("/api/board/{id}", (string id) => Results.Ok(store.Mutate(s =>
{
    s.Board.RemoveAll(b => b.Id == id);
    return EvaluateBoard(s);
})));

app.MapPost("/api/board/clear", () => Results.Ok(store.Mutate(s =>
{
    s.Board.Clear();
    return EvaluateBoard(s);
})));

app.MapPost("/api/board/evaluate", () => Results.Ok(store.Mutate(EvaluateBoard)));
app.MapGet("/api/board/evaluate", () => Results.Ok(store.Mutate(EvaluateBoard)));

/// Reads freight-board screenshots into candidate loads. Deliberately does NOT touch the board —
/// the driver confirms the numbers first, because a misread payout or mileage would silently
/// corrupt every feasibility and rate decision downstream.
app.MapPost("/api/board/extract", async (ExtractRequest req, CancellationToken ct) =>
{
    // Not clear to run: nothing on any board could be taken, so the screenshots are not read — reading them costs
    // the driver API tokens for a board that would only be rejected. Asked for from play. Said in the reply, with
    // the reason, the same one the Dispatch tab shows.
    var notClear = DispatchEngine.DispatchBlockers(store.State, DispatchEngine.AssignedTruck(store.State), DispatchEngine.AssignedTrailer(store.State));
    if (notClear.Count > 0 && (req.Images?.Count ?? 0) > 0)
        return Results.Ok(new ExtractionResult { Ok = false, Error = "Not read — you are not clear to run, so nothing on the board could be taken. " + notClear[0] });
    var result = await AiService.ExtractLoadsAsync(store.State, req.Images ?? new(), ct);
    if (result.Ok)
        store.Mutate(s => store.Log(s, "dispatch",
            $"Read {result.Loads.Count} candidate load(s) from {req.Images!.Count} screenshot(s) via {result.Model}."));
    return Results.Ok(result);
});

/// Reads the driver's clocks off a GDC Companion recap screenshot.
///
/// Deliberately does NOT save. The four clocks gate every dispatch decision the app makes, so the read
/// is staged for the driver to look at and confirm — one glance at their own screen is all it takes to
/// catch a misread, and there is no way to catch one after it has silently become the plan.
app.MapPost("/api/hos/extract", async (ExtractRequest req, CancellationToken ct) =>
{
    var result = await AiService.ExtractHosAsync(store.State, req.Images ?? new(), ct);
    if (!result.Ok) return Results.Ok(new { reading = result, snapshot = Snapshot(store.State) });

    // Paste it and it is entered. That is the whole point of pasting it: a driver doing this daily
    // should not be deciding which of two panels a number came off, which is the mistake the screen
    // invites. What it could not read keeps its old value rather than being written as zero, and the
    // previous clocks come back on the reply so a bad read is one button away from undone.
    var applied = store.Mutate(s =>
    {
        var was = new HosSnapshot
        {
            DriveRemaining = s.Hos.DriveRemaining, ShiftRemaining = s.Hos.ShiftRemaining,
            BreakRemaining = s.Hos.BreakRemaining, CycleRemaining = s.Hos.CycleRemaining,
            Recap = s.Hos.Recap.Select(r => new RecapDay { InDays = r.InDays, Hours = r.Hours }).ToList(),
            Source = s.Hos.Source, Notes = s.Hos.Notes, AsOfGameTime = s.Hos.AsOfGameTime,
        };

        void Put(double? read, string label, Action<double> set, double current)
        {
            if (read is { } v) { set(v); result.Saved.Add($"{label} {Hhmm.Of(v)}"); }
            else { result.Kept.Add($"{label} left at {Hhmm.Of(current)}"); }
        }
        Put(result.DriveRemaining, "drive", v => s.Hos.DriveRemaining = v, s.Hos.DriveRemaining);
        Put(result.ShiftRemaining, "shift", v => s.Hos.ShiftRemaining = v, s.Hos.ShiftRemaining);
        Put(result.BreakRemaining, "break", v => s.Hos.BreakRemaining = v, s.Hos.BreakRemaining);
        Put(result.CycleRemaining, "cycle", v => s.Hos.CycleRemaining = v, s.Hos.CycleRemaining);

        if (result.Recap.Count > 0 || result.TodayDay != null)
        {
            s.Hos.Recap = result.Recap.Select(r => new RecapDay { InDays = r.InDays, Hours = r.Hours }).ToList();
            result.Saved.Add($"{s.Hos.Recap.Count} recap batch(es)");
        }

        s.Hos.Source = "GDC Companion";
        s.Hos.AsOfGameTime = s.Status.GameTime;
        s.Hos.Confirmed = true;
        // The reader is as faithful as the driver is: it reads the capped figure straight off the image.
        ClockCheck.Rearm(s);
        s.Hos.UpdatedUtc = DateTime.UtcNow.ToString("o");
        result.Applied = true;

        store.Log(s, "dispatch",
            "Clocks read from a GDC Companion recap screenshot and entered: " +
            string.Join(", ", result.Saved) +
            (result.Kept.Count > 0 ? $" ({string.Join(", ", result.Kept)})" : "") +
            (result.UnaccountedHours is { } gap ? $" — {Hhmm.Of(gap)} of cycle unaccounted for" : ""));

        return was;
    });

    return Results.Ok(new { reading = result, previous = applied, snapshot = Snapshot(store.State) });
});

/// The driver settling the break-cap question about the clocks on file.
///
/// The one place in the app a reported clock is changed, and it changes because the driver just said to.
/// "Stop asking" is a statement about their mod rather than about this reading, so it is remembered on
/// the rules and can be undone in Settings.
app.MapPost("/api/hos/clock-check", (ClockCheckRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var (message, drive) = ClockCheck.Answer(s, req.Uncap == true, req.StopAsking == true);
    store.Log(s, "dispatch", req.Uncap == true
        ? $"Drive clock corrected to {Hhmm.Of(drive)} — the display was capping it at the break clock."
        : $"Drive clock confirmed at {Hhmm.Of(drive)} as reported.");
    return new { message, driveRemaining = drive, snapshot = Snapshot(s) };
})));

/// Ticking off one of the things a change of employer left to do in ATS.
///
/// Selling a yard is the only one with a consequence for our books — the app was carrying a garage the
/// player no longer owns. Reaching a city puts it on the map, because they just drove there.
app.MapPost("/api/changeover/confirm", (ChangeoverRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var said = Changeover.Confirm(s, req.StepId);
    store.Log(s, "career", said);
    return new { message = said, changeover = Changeover.View(s), snapshot = Snapshot(s) };
})));

/// Putting the changeover instruction away. Allowed — a player who did all of it before being asked
/// should not have to tick boxes about it.
app.MapPost("/api/changeover/close", () => Results.Ok(store.Mutate<object>(s =>
{
    Changeover.Close(s);
    store.Log(s, "career", "Changeover instruction closed off.");
    return new { message = "Closed. It stays in your career file if you want to look back at it.",
                 snapshot = Snapshot(s) };
})));

/// Puts back the clocks that were on file before a screenshot read. One button, because a misread that
/// has already been saved needs an obvious way back rather than a re-typing exercise.
app.MapPost("/api/hos/undo", (HosSnapshot was) => Results.Ok(store.Mutate(s =>
{
    s.Hos.DriveRemaining = Math.Max(0, was.DriveRemaining);
    s.Hos.ShiftRemaining = Math.Max(0, was.ShiftRemaining);
    s.Hos.BreakRemaining = Math.Max(0, was.BreakRemaining);
    s.Hos.CycleRemaining = Math.Max(0, was.CycleRemaining);
    s.Hos.Recap = was.Recap ?? new();
    s.Hos.Source = was.Source ?? "";
    s.Hos.AsOfGameTime = string.IsNullOrWhiteSpace(was.AsOfGameTime) ? s.Status.GameTime : was.AsOfGameTime;
    s.Hos.UpdatedUtc = DateTime.UtcNow.ToString("o");
    store.Log(s, "dispatch", "Screenshot read undone — the previous clocks are back on file.");
    return new { message = "Put back the clocks that were on file before the read.", snapshot = Snapshot(s) };
})));

/// The same interpretation the screenshot reader runs, over a payload you supply instead of an image.
///
/// Exposed for the same reason as /api/geo/distance: the arithmetic that matters here is the day
/// subtraction and the never-guess handling, and neither should need an API key or a picture to check.
app.MapPost("/api/hos/interpret", (HosPayload payload) =>
    Results.Ok(AiService.Interpret(store.State, payload)));

/// The board-reading equivalent: hand it what the model transcribed and get back the figures the app
/// would plan on. Exposed so the conversion can be checked without a key — it is where a delivery
/// window's opening half was being dropped.
app.MapPost("/api/board/interpret", (List<ExtractedLoad> rows) =>
    Results.Ok(new { loads = (rows ?? new()).Select(r => AiService.InterpretLoad(store.State, r)).ToList() }));

app.MapPost("/api/dispatch/authorize", (AuthorizeRequest req) => Results.Ok(store.Mutate(s =>
{
    var trip = DispatchEngine.Authorize(s, req.LoadId, req.Rationale, req.OverrideTight);
    // A load found: the search is over.
    s.Search = null;
    store.Log(s, "dispatch", $"{trip.Number} authorized: {trip.Cargo} {DispatchEngine.Place(trip.OriginCity, trip.OriginState)} → {DispatchEngine.Place(trip.DestCity, trip.DestState)}", trip.Number);
    return new { trip, snapshot = Snapshot(s) };
})));

/// A driver below lead rank cannot take a different load, but they can put a request on the record.
/// Operations still decides — this only makes the ask visible in the log and the dispatch packet.
app.MapPost("/api/dispatch/request-alternate", (AlternateRequest req) => Results.Ok(store.Mutate(s =>
{
    var load = s.Board.FirstOrDefault(b => b.Id == req.LoadId)
               ?? throw new InvalidOperationException("That load is not on the current board.");
    var privileges = CareerService.Privileges(s);
    if (!privileges.CanRequestAlternate && !privileges.CanChooseAlternateLoad)
        throw new InvalidOperationException(privileges.Summary);

    // Operations answers, rather than the app telling the driver to go and ask the app. The odds climb
    // with how often they have asked lately and come back down while they leave it alone — see
    // Alternates, which also explains why the answer cannot be re-rolled by asking again about a
    // different load on the same day.
    var (granted, chance, position, message) = Alternates.Decide(s, load);
    Alternates.Record(s, load, req.Reason, granted, position);

    var lane = DispatchEngine.Place(load.DestCity, load.DestState);
    store.Log(s, "dispatch",
        $"Driver asked for {load.Cargo} to {lane}, {Alternates.PositionOf(s, load)} on the board, instead " +
        $"of the assignment ({chance}% of a no). Operations said {(granted ? "yes" : "no")}. " +
        $"Reason given: {req.Reason}");

    return new
    {
        granted,
        message,
        position,
        // What THIS ask faced, beside what the next one will face. The view is computed after the ask
        // is filed, so on its own it answers a different question than the one just asked.
        chancePct = chance,
        alternates = Alternates.View(s),
        snapshot = Snapshot(s)
    };
})));

app.MapPost("/api/dispatch/reject-all", (RejectRequest req) => Results.Ok(store.Mutate(s =>
{
    // During the wider search, turning the board down is turning every load on it down, free: dispatch then picks
    // the town to run empty to.
    if (LoadSearch.Current(s) != null && s.Board.Count > 0)
    {
        foreach (var l in s.Board.Where(l => LoadSearch.Found(s, l))) l.PassedOver = true;
        store.Log(s, "dispatch", $"Turned down every load found by the wider search ({s.Board.Count}). Free.");
        return new { rejected = s.Board.Count, next = (BoardDecision?)EvaluateBoard(s), snapshot = Snapshot(s) };
    }
    var count = s.Board.Count;
    store.Log(s, "dispatch", $"Board of {count} job(s) rejected: {req.Reason}");
    s.Board.Clear();
    // The dock was rejected and the driver says the city has nothing either: the next step, not silence.
    var next = req.CityChecked ? DispatchEngine.AfterCityBoard(s) : null;
    if (next?.Search != null) store.Log(s, "dispatch", $"Nothing in {DispatchEngine.Place(s.Status.LocationCity, s.Status.LocationState)} for the trailer: the wider search starts. {next.Headline}");
    return new { rejected = count, next, snapshot = Snapshot(s) };
})));

// ---------------------------------------------------------------- the wider search (see LoadSearch)

/// "No loads for my trailer in this town": the rest first where the hours are short, otherwise the towns around.
app.MapPost("/api/search/start", () => Results.Ok(store.Mutate<object>(s =>
{
    var decision = DispatchEngine.AfterCityBoard(s);
    store.Log(s, "dispatch", $"No freight in {DispatchEngine.Place(s.Status.LocationCity, s.Status.LocationState)} for the trailer. {decision.Headline}");
    return new { decision, snapshot = Snapshot(s) };
})));

/// "Nothing in these towns either": the next ring out, or past the last, the run home.
app.MapPost("/api/search/widen", () => Results.Ok(store.Mutate<object>(s =>
{
    var decision = LoadSearch.Widen(s);
    store.Log(s, "dispatch", $"Wider search: {decision.Headline}");
    return new { decision, snapshot = Snapshot(s) };
})));

app.MapPost("/api/search/stop", () => Results.Ok(store.Mutate<object>(s =>
{
    LoadSearch.Stop(s);
    store.Log(s, "dispatch", "Wider search called off.");
    return new { decision = EvaluateBoard(s), snapshot = Snapshot(s) };
})));

/// The driver acknowledges dispatch's pick: the empty run is booked.
app.MapPost("/api/search/reposition", () => Results.Ok(store.Mutate<object>(s =>
{
    var trip = LoadSearch.BookReposition(s);
    store.Log(s, "dispatch", $"{trip.Number} — empty to {DispatchEngine.Place(trip.DestCity, trip.DestState)} ({Units.Distance(trip.DeadheadMiles)}): {trip.AuthorizationRationale}", trip.Number);
    return new { trip, snapshot = Snapshot(s) };
})));

app.MapPost("/api/moves", (MoveRequest req) => Results.Ok(store.Mutate(s =>
{
    // Miles are the app's job, not the driver's. It has coordinates for both ends, so asking somebody to
    // work out Austin to San Antonio by hand — and then judging their empty pay on what they typed — is
    // the same mistake as asking them to convert a delivery window into hours from now.
    var miles = req.Miles;
    if (miles <= 0
        && Geo.MilesBetween(s.Status.LocationCity, s.Status.LocationState, req.DestCity, req.DestState)
           is { } measured)
        miles = Math.Round(measured, 0);

    var trip = req.Kind == "Maintenance"
        ? DispatchEngine.CreateMaintenanceMove(s, req.DestCity, req.DestState, miles, req.Reason)
        : DispatchEngine.CreateEmptyMove(s, req.DestCity, req.DestState, miles, req.Reason);
    store.Log(s, "dispatch", $"{trip.Number} — {trip.Cargo} to {DispatchEngine.Place(trip.DestCity, trip.DestState)} ({Units.Distance(miles)}): {req.Reason}", trip.Number);
    return new { trip, snapshot = Snapshot(s) };
})));

/// Booking empty running that nothing was dispatched against — the run home, most often.
///
/// One press, because the app already has every number: where the last load closed, where the driver
/// is now, and the two odometer readings between them. Telling somebody the figure and then making
/// them retype it into a form is the same mistake as making them work the mileage out in the first
/// place — see Repositioning.Unbooked.
app.MapPost("/api/moves/book-empty", () => Results.Ok(store.Mutate<object>(s =>
{
    var leg = Repositioning.Unbooked(s)
              ?? throw new InvalidOperationException(
                  "Nothing to book — no empty running since the last load closed, or no odometer reading to measure it with.");

    var from = s.Trips
        .Where(t => t.EndOdometer > 0 && t.Status == "Delivered")
        .OrderByDescending(t => GameClock.TryParse(t.DeliveredGameTime) ?? DateTime.MinValue)
        .First();

    var trip = DispatchEngine.CreateEmptyMove(s, s.Status.LocationCity, s.Status.LocationState,
        leg.Miles, $"Empty running after {from.Number}, measured off the odometer.");

    // Already driven, so it closes the moment it opens. The odometer readings ARE the record — there is
    // nothing for the driver to report that they have not already reported.
    trip.OriginCity = from.DestCity;
    trip.OriginState = from.DestState;
    trip.StartOdometer = leg.FromOdometer;
    trip.EndOdometer = leg.ToOdometer;
    trip.ActualMiles = leg.Miles;
    trip.DeliveredGameTime = s.Status.GameTime;
    trip.Status = "Delivered";
    trip.Events.Add(new TripEvent
    {
        GameTime = s.Status.GameTime, Kind = "Note", Detail = leg.Explanation
    });

    // Settlement reads the pay stored ON the trip, not recomputed from it — so a delivered trip with no
    // Pay block is a trip that quietly pays nothing, which is the whole bug this button exists to fix.
    trip.Pay = PayEngine.ComputeTripPay(s, trip);

    store.Log(s, "dispatch",
        $"{trip.Number} — {Units.Dist(leg.Miles):N0} empty {Units.DistUnit} from {DispatchEngine.Place(from.DestCity, from.DestState)} " +
        $"booked off the odometer ({leg.FromOdometer:N0} → {leg.ToOdometer:N0}).", trip.Number);

    return new { trip, miles = leg.Miles, snapshot = Snapshot(s) };
})));

/// The box was not there. The driver says how long until it is back, and the app works out whether
/// that is dead time or a restart they were going to need anyway.
app.MapPost("/api/rerig/missing", (RerigMissingRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var order = TrailerSwap.ReportMissing(s, req.HoursUntilBack, req.Note ?? "");
    store.Log(s, "dispatch", $"{order.Number}: {order.TakeUnit} not at {order.TerminalLabel}. {order.WaitAdvice}");
    return new { order, snapshot = Snapshot(s) };
})));

/// Swapped. The books follow the equipment.
app.MapPost("/api/rerig/done", (RerigRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var order = TrailerSwap.Complete(s, req.Number ?? "");
    store.Log(s, "dispatch",
        $"{order.Number}: on {order.TakeUnit}; {order.DropUnit} left at {order.TerminalLabel}.");
    return new { order, snapshot = Snapshot(s) };
})));

/// Called off — the box is gone for good, or operations changed its mind.
app.MapPost("/api/rerig/cancel", (RerigRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var order = TrailerSwap.Cancel(s, req.Number ?? "", req.Note ?? "");
    store.Log(s, "dispatch", $"{order.Number} called off. {order.MissingNote}");
    return new { order, snapshot = Snapshot(s) };
})));

// ---------------------------------------------------------------- trips

// Payday is Friday, and the app only learns the date when the driver tells it. Anything that moves the
// game clock can cross a payday — closing a load out is the commonest of all — so every one of those
// paths settles what the calendar owes rather than leaving it for whenever a status report happens next.
// RunDuePaydays advances LastPaydayDay and skips what is already settled, so calling it often is safe.
List<Settlement> SettleDue(AppState s)
{
    // Rent on the yards, on the same calendar beat as the wages. Deliberately here rather than on the
    // settlement itself or the fleet report: a settlement only runs when there is driver pay to settle,
    // and a fleet report needs hired drivers to have figures — so a solo owner-operator with three
    // garages paid nothing to keep any of them. Property costs money whether or not anybody worked.
    // ChargeUpkeep stamps each yard and bills only whole unbilled weeks, so calling it often is safe.
    var rent = Yards.ChargeUpkeep(s, s.Status.GameTime);
    if (rent > 0) store.Log(s, "ledger", $"Yard upkeep — {Units.Money(rent)} across the company's garages.");

    var due = PayEngine.RunDuePaydays(s);
    foreach (var st in due)
        store.Log(s, "pay", $"{st.Number} paid — {Units.Money(st.Gross)} gross, {Units.Money(st.Stub?.Net ?? st.Gross)} net.", st.Number);

    // The year closes on the 365th day. Issued here rather than on its own timer because the last
    // cheque of the year has just run, and a W-2 that is a week behind the stubs is no use to anyone.
    foreach (var w2 in W2Service.IssueDue(s))
        store.Log(s, "pay",
            $"{w2.Number} issued — year {w2.TaxYear} at {w2.EmployerName}: {Units.Money(w2.Box1Wages)} in box 1, " +
            $"{Units.Money(w2.Box2FederalWithheld)} federal withheld.", w2.Number);

    return due;
}

app.MapGet("/api/trips", () => Results.Ok(store.State.Trips));

app.MapPost("/api/trips/{id}/event", (string id, TripEvent ev) => Results.Ok(store.Mutate(s =>
{
    if (string.IsNullOrWhiteSpace(ev.GameTime)) ev.GameTime = s.Status.GameTime;
    TripService.LogEvent(s, id, ev);
    var paid = SettleDue(s);
    return new { paid, snapshot = Snapshot(s) };
})));

// What dispatch asks for once the trailer is on: real weight, trailer condition as hooked, odometer.
// It used to ask with nowhere to answer, which sent players looking for a field that did not exist.
/// Correcting a stamp already logged, or dropping the event.
///
/// An AM/PM swap on an End unload made a two-hour dock read as thirteen and trained the planner on it,
/// with no way back — the log only ever appended. On a closed trip this re-derives the dock times and
/// works the learned averages out again from every trip, because the average keeps a result rather than
/// its samples and deriving it twice is the only honest way to un-teach one.
app.MapPost("/api/trips/{id}/event/{eventId}", (string id, string eventId, AmendEventRequest req) =>
    Results.Ok(store.Mutate<object>(s =>
{
    var (ev, message, rebuilt) = TripService.AmendEvent(
        s, id, eventId, req.GameTime, req.Detail, req.Remove == true, req.EndGameTime);
    store.Log(s, "dispatch", message);
    return new { message, ev, rebuilt, snapshot = Snapshot(s) };
})));

/// The rest of a running load planned again from where the driver is — a missed sailing, a late start. See Replan.
app.MapPost("/api/trips/{id}/replan", (string id, Replan.Request req) =>
    Results.Ok(store.Mutate<object>(s =>
{
    var result = Replan.Run(s, id, req);
    return new { result, snapshot = Snapshot(s) };
})));

/// EU: a long stretch off, 24 to 45 hours, counted as the weekly rest or as a long daily one — the driver's call.
app.MapPost("/api/trips/{id}/event/{eventId}/weekly", (string id, string eventId, WeeklyRestRequest req) =>
    Results.Ok(store.Mutate<object>(s =>
{
    var ev = TripService.SetWeeklyRest(s, id, eventId, req.Weekly);
    store.Log(s, "hos", ev.WeeklyRest == "weekly" ? "Counted as the weekly rest, at your word." : "Counted as a long daily rest, at your word.");
    return new { ev, snapshot = Snapshot(s) };
})));

/// Working the dock averages out again from every trip log. Offered on its own because a career that
/// already learned from a bad reading needs a way back that does not involve editing the reading.
app.MapPost("/api/facility/rebuild", () => Results.Ok(store.Mutate<object>(s =>
{
    var rebuilt = FacilityLearning.Rebuild(s);
    var said = rebuilt.Count == 0
        ? "Nothing to work from yet — no closed trip has a logged Begin/End pair on it. The seeds stand."
        : "Dock times worked out again from every trip log: " +
          string.Join(", ", rebuilt.Select(x => $"{x.Type} off {x.Samples} load(s)")) + ".";
    store.Log(s, "system", said);
    return new { message = said, facilityTimes = FacilityLearning.View(s), snapshot = Snapshot(s) };
})));

app.MapPost("/api/trips/{id}/loaded", (string id, LoadedReportRequest req) => Results.Ok(store.Mutate(s =>
{
    var (trip, notes) = TripService.ReportLoaded(s, id, req.WeightLbs, req.TrailerDamagePct, req.Odometer, req.PulledOutGameTime);
    store.Log(s, "dispatch", $"{trip.Number} loaded report: {string.Join(" ", notes)}", trip.Number);
    var paid = SettleDue(s);
    return new { trip, notes, paid, snapshot = Snapshot(s) };
})));

app.MapPost("/api/trips/{id}/complete", (string id, CompleteTripRequest req) => Results.Ok(store.Mutate(s =>
{
    // Taken BEFORE anything moves, so a close-out can be undone exactly rather than approximately.
    //
    // This is the widest thing the app does in one press — pay, ledger, learned dock times, planning
    // speed, the truck's position, the city's discovery, career advance, possibly home time and
    // possibly a whole settlement. Reported from play after closing out a load that had not actually
    // been delivered. Writing an inverse for all of that would be a dozen guesses; the file as it
    // stood one instant earlier is not a guess.
    var reversalPoint = "";
    try { reversalPoint = Path.GetFileName(store.Snapshot($"before-closeout-{id}")); }
    catch { /* a career that cannot write a backup still gets to close its load out */ }

    var audit = TripService.Complete(s, id, req);
    audit.Trip.ReversalSnapshot = reversalPoint;
    store.Log(s, "trip", audit.Headline, audit.Trip.Number);

    // A yard they are passing may have the box the next month's freight wants. Decided here because
    // this is the one moment the driver is standing somewhere with nothing hooked to them.
    var rerig = TrailerSwap.Consider(s, audit.Trip);
    if (rerig != null)
    {
        audit.Directives.Add($"{rerig.Number}: {rerig.Instruction}");
        audit.WhatsNext.Add(rerig.Bookkeeping);
        store.Log(s, "dispatch", $"{rerig.Number} — {rerig.Instruction}");
    }

    // Closing out AT the home yard is arriving home. It was not, so the review just filed on the
    // driver, the trailer instruction, parking and paperwork were all skipped — while the maintenance
    // directives came through on the audit, which is why it looked half-broken rather than broken.
    //
    // Gated on where the TRIP ended rather than on the location kind, which the client hard-codes to
    // Receiver on every close-out. Delivering a load to a customer that happens to be in your home city
    // is not taking home time — you are at a dock. Running the empty move home and closing it out at
    // the yard is, and that is the case this exists for.
    //
    // Touch latches on AtHomeYard, so this cannot double-count with a status report: whichever the
    // driver does first fires it and the second is a no-op. That matters — Touch bumps HomeTimesTaken
    // and re-rolls the trailer decision, which is seeded on it.
    var yard = HomeTime.HomeTerminal(s);
    var endedAtYard = yard != null
                      && audit.Trip.DestCity.Equals(yard.City, StringComparison.OrdinalIgnoreCase)
                      && audit.Trip.DestState.Equals(yard.State, StringComparison.OrdinalIgnoreCase)
                      && !audit.Trip.Kind.Equals("Freight", StringComparison.OrdinalIgnoreCase);
    var wentHome = endedAtYard && HomeTime.Touch(s);
    if (wentHome) store.Log(s, "career",
        $"Home time taken at {DispatchEngine.Place(s.Status.LocationCity, s.Status.LocationState)}.");
    var homeBrief = wentHome ? HomeTime.ArrivalBrief(s) : null;
    if (homeBrief != null) HomeTime.KeepBrief(s, homeBrief);

    // The commonest way the clock crosses a Friday, and the one that never used to pay.
    var paid = SettleDue(s);
    // The load that was run to get them home: the run home next, not a board. See DispatchEngine.RunHomeNow.
    var runHome = audit.Trip.IsHomeRun && !wentHome ? DispatchEngine.RunHomeNow(s) : null;
    return new { audit, paid, wentHome, homeBrief, rerig, runHome, snapshot = Snapshot(s) };
})));

/// <summary>
/// Undo a close-out by putting the career back exactly as it stood the instant before it.
///
/// <para>Reported from play: "I accidentally closed out and audited a load that was not delivered. I
/// need a way to reverse that and if the settlement hasn't happened pull back that settlement."</para>
///
/// <para>The settlement comes back on its own, and so does everything else, because this restores the
/// file rather than trying to compute an inverse. That is the whole argument for doing it this way: a
/// close-out pays the driver, posts the ledger, folds the run into two running averages, moves the
/// truck, discovers the city and can advance a career — an inverse for that is a dozen chances to get
/// the arithmetic wrong, and a wrong inverse is worse than no button.</para>
///
/// <para><b>It takes back everything since, not just the close-out.</b> Loads run after it, reports
/// filed, money reported — all of it goes with the restore, because the restore is a point in time. The
/// caller is told exactly what that costs before it happens, and a backup of the present is taken first,
/// so undoing the undo is possible too.</para>
/// </summary>
app.MapPost("/api/trips/{id}/reverse-closeout", (string id) =>
{
    var s = store.State;
    var trip = s.Trips.FirstOrDefault(t => t.Id == id)
               ?? throw new InvalidOperationException("Trip not found.");
    if (!trip.Status.Equals("Delivered", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException(
            $"{trip.Number} is {trip.Status.ToLowerInvariant()}, not closed out — there is nothing to reverse.");
    if (string.IsNullOrWhiteSpace(trip.ReversalSnapshot))
        throw new InvalidOperationException(
            $"{trip.Number} was closed out before the app started keeping a reversal point, so there is " +
            "nothing to put back. The backups on the Settings tab may still have something from around " +
            "that time.");

    var number = trip.Number;
    store.RestoreBackup(trip.ReversalSnapshot);
    store.Log(store.State, "trip",
        $"{number} close-out reversed — the career is back as it stood immediately before it was closed. " +
        "Anything done after that close-out went back with it. A backup of the moment before this " +
        "reversal is on the Settings tab if you want it.", number);
    return Results.Ok(new { reversed = number, snapshot = Snapshot() });
});

/// <summary>
/// What a reversal would cost, so the driver is asked with the facts in front of them rather than a
/// bare "are you sure". Everything listed here goes back with the restore.
/// </summary>
app.MapGet("/api/trips/{id}/reverse-closeout/preview", (string id) =>
{
    var s = store.State;
    var trip = s.Trips.FirstOrDefault(t => t.Id == id);
    if (trip == null) return Results.NotFound(new { error = "Trip not found." });

    var canReverse = trip.Status.Equals("Delivered", StringComparison.OrdinalIgnoreCase)
                     && !string.IsNullOrWhiteSpace(trip.ReversalSnapshot);

    // Everything closed out AFTER this one goes back too, because the restore is a point in time.
    var closedSince = s.Trips
        .Where(t => t.Id != trip.Id
                    && t.Status.Equals("Delivered", StringComparison.OrdinalIgnoreCase)
                    && string.CompareOrdinal(t.DeliveredGameTime, trip.DeliveredGameTime) > 0)
        .Select(t => t.Number)
        .ToList();

    // Whether this load has already been paid out, which is the thing actually asked about: "if the
    // settlement hasn't happened pull back that settlement". Either way the restore handles it — a
    // settlement that has happened simply goes back with everything else — but the driver should be
    // told which case they are in, because one of them means a payslip they have seen is being undone.
    var settledOn = s.Settlements
        .Where(x => x.TripNumbers.Contains(trip.Number, StringComparer.OrdinalIgnoreCase))
        .Select(x => x.Number)
        .ToList();

    return Results.Ok(new
    {
        canReverse,
        number = trip.Number,
        status = trip.Status,
        lane = DispatchEngine.Place(trip.OriginCity, trip.OriginState)
               + " → " + DispatchEngine.Place(trip.DestCity, trip.DestState),
        deliveredGameTime = trip.DeliveredGameTime,
        driverPay = trip.Pay?.Total ?? 0,
        unsettledPayNow = s.Driver.UnsettledPay,
        closedSince,
        settledOn,
        alreadyPaid = settledOn.Count > 0,
        why = canReverse ? "" :
            !trip.Status.Equals("Delivered", StringComparison.OrdinalIgnoreCase)
                ? $"{trip.Number} is {trip.Status.ToLowerInvariant()}, not closed out."
                : $"{trip.Number} was closed out before the app kept a reversal point.",
    });
});

app.MapPost("/api/trips/{id}/cancel", (string id, CancelRequest req) => Results.Ok(store.Mutate(s =>
{
    var trip = TripService.Cancel(s, id, req.Reason, req.Fault, req.ChargeCompany);
    store.Log(s, "trip", $"{trip.Number} cancelled ({trip.FaultAttribution} fault): {req.Reason}", trip.Number);
    return new { trip, snapshot = Snapshot(s) };
})));

app.MapPost("/api/trips/{id}/notes", (string id, NoteRequest req) => Results.Ok(store.Mutate(s =>
{
    var trip = s.Trips.FirstOrDefault(t => t.Id == id) ?? throw new InvalidOperationException("Trip not found.");
    if (req.Notes != null) trip.Notes = req.Notes;
    if (req.SafetyNotes != null) trip.SafetyNotes = req.SafetyNotes;
    if (!string.IsNullOrWhiteSpace(req.FaultAttribution)) trip.FaultAttribution = req.FaultAttribution;
    return trip;
})));

// ---------------------------------------------------------------- fleet

app.MapPost("/api/fleet/truck", (Truck t) => Results.Ok(store.Mutate(s =>
{
    // See the trailer endpoint: the fleet number is the company's, the ATS id is the player's.
    if (string.IsNullOrWhiteSpace(t.Unit)) t.Unit = Seed.NextTruckUnit(s);
    if (string.IsNullOrWhiteSpace(t.HomeTerminalId))
        t.HomeTerminalId = (s.Company.Terminals.FirstOrDefault(x => x.IsHeadquarters)
                            ?? s.Company.Terminals.FirstOrDefault())?.Id ?? "";

    var existing = s.Trucks.FirstOrDefault(x => x.Unit == t.Unit);

    // See the trailer endpoint: what the tractor cost goes on the books when it joins the fleet.
    if (existing == null && t.PurchasePrice > 0)
        LedgerService.Post(s, LedgerService.Operating, -t.PurchasePrice, "Equipment",
            $"Unit {t.Unit} ({t.Year} {t.Make} {t.Model}) bought");

    // Where this unit's service clocks count from. GDC's guide takes the dealer baseline as complete at
    // purchase, so a truck bought at 600,000 mi does not owe every review ever published — but that rule
    // is about a unit with NO service history. Where the form carries a last-service reading, that is
    // history, and starting the clocks at today's odometer instead would throw it away and call a
    // tractor 180,000 mi past its last PM freshly serviced.
    if (t.BaselineOdometer <= 0)
        t.BaselineOdometer = existing?.BaselineOdometer > 0
            ? existing.BaselineOdometer
            : t.LastServiceMiles > 0 && t.LastServiceMiles <= ServicePlan.Odometer(t)
                ? t.LastServiceMiles
                : ServicePlan.Odometer(t);
    // One game ID per unit, or the label is ambiguous in exactly the case it exists to resolve.
    Equip.GuardGameId(s, t.GameId, t.Unit);

    // A yard can only hold what its tier allows. Check before committing the change, and only
    // when the unit is actually moving into a different yard.
    var movingYards = existing == null || existing.HomeTerminalId != t.HomeTerminalId;
    if (movingYards && !string.IsNullOrWhiteSpace(t.HomeTerminalId))
    {
        var yard = Migrations.TerminalOf(s, t.HomeTerminalId)
                   ?? throw new InvalidOperationException("That terminal is not one of ours.");
        if (Migrations.RoomAt(s, yard) <= 0)
            throw new InvalidOperationException(
                $"{yard.City} is a {yard.Level.ToLowerInvariant()} yard and holds {yard.TruckCapacity} tractor(s) — " +
                $"all {Migrations.TrucksBasedAt(s, yard.Id)} slots are taken. Upgrade the yard, or base this unit elsewhere.");
    }

    if (existing == null)
    {
        // Dated on arrival, so "did I only just get this one" is answerable later without guessing from
        // mileage. A truck the company buys new and one bought to replace a write-off both start here.
        if (string.IsNullOrWhiteSpace(t.AcquiredGameTime)) t.AcquiredGameTime = s.Status.GameTime;
        s.Trucks.Add(t);
    }
    else s.Trucks[s.Trucks.IndexOf(existing)] = t;

    // A driver with no tractor gets put in this one.
    //
    // The write-off steps end "add it on the Fleet tab and I will pick it up from there", and until now
    // nothing did: the truck went on the books and the driver stayed grounded with "No truck assigned",
    // one self-assignment guard away from the tractor they had just been told to buy. There is nothing
    // to decide here — they have no truck and this is one.
    if (string.IsNullOrWhiteSpace(s.Driver.AssignedTruckUnit)
        && t.Status == "InService"
        && !s.HiredDrivers.Any(h => h.AssignedTruckUnit.Equals(t.Unit, StringComparison.OrdinalIgnoreCase)))
    {
        t.AssignedDriver = s.Driver.Name;
        s.Driver.AssignedTruckUnit = t.Unit;
        s.Settings.GovernedMph = t.GovernedMph;
        s.Status.TruckDamagePct = t.DamagePct;
        s.Status.AtsOdometer = t.AtsOdometer;

        var box = s.Trailers.FirstOrDefault(x =>
            x.Unit.Equals(s.Driver.AssignedTrailerUnit, StringComparison.OrdinalIgnoreCase));
        if (box != null) box.AssignedTruckUnit = t.Unit;

        store.Log(s, "career", $"Unit {t.Ref} added and assigned — you had no tractor.");
    }

    // A unit joining a fleet already on the GDC schedule gets its checkpoints started the same way
    // every other unit's were: from its last real service. Without this it arrives with an empty log,
    // which reads as the dealer baseline being complete today, and the tractor owes nothing however far
    // past its last PM it actually is.
    if (ServicePlan.GdcActive(s) && t.ServiceLog.Count == 0) ServicePlan.SeedFromHistory(t);

    CareerService.Recalculate(s);
    return Snapshot(s);
})));

app.MapPost("/api/fleet/trailer", (Trailer t) => Results.Ok(store.Mutate(s =>
{
    // The company numbers its own boxes. Asking the player to invent one was asking them to do the
    // app's bookkeeping, and what they can actually read off the game is the ATS id below.
    if (string.IsNullOrWhiteSpace(t.Unit)) t.Unit = Seed.NextTrailerUnit(s);

    // A box with no yard is invisible: the changeover planner, the swap candidates and every yard
    // utilisation figure filter on HomeTerminalId, so an orphan cannot be found by the machinery that
    // is supposed to put a driver on it. The UI had no way to set this at all, which is how one ended
    // up on the books and unreachable.
    if (string.IsNullOrWhiteSpace(t.HomeTerminalId))
        t.HomeTerminalId = (s.Company.Terminals.FirstOrDefault(x => x.IsHeadquarters)
                            ?? s.Company.Terminals.FirstOrDefault())?.Id ?? "";

    Equip.GuardGameId(s, t.GameId, t.Unit);
    var existing = s.Trailers.FirstOrDefault(x => x.Unit == t.Unit);

    // Booked once, on the way in. A trailer bought through a company request has always posted what it
    // cost; one added by hand posted nothing, so the same box was free or not depending on which screen
    // it arrived through.
    if (existing == null && t.PurchasePrice > 0)
        LedgerService.Post(s, LedgerService.Operating, -t.PurchasePrice, "Equipment",
            $"Trailer {t.Unit} ({t.Type}) bought");

    if (existing == null) s.Trailers.Add(t);
    else s.Trailers[s.Trailers.IndexOf(existing)] = t;
    CareerService.Recalculate(s);
    return Snapshot(s);
})));

app.MapDelete("/api/fleet/truck/{unit}", (string unit) => Results.Ok(store.Mutate(s =>
{
    if (string.Equals(unit, s.Driver.AssignedTruckUnit, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("That is the unit you are assigned to. Assign yourself to another tractor first.");
    if (s.Trips.Any(t => t.Status is "Authorized" or "InTransit" && t.TruckUnit == unit))
        throw new InvalidOperationException("That unit is on an open load.");
    var removed = s.Trucks.RemoveAll(t => string.Equals(t.Unit, unit, StringComparison.OrdinalIgnoreCase));
    if (removed == 0) throw new InvalidOperationException($"Unit {unit} is not in the fleet.");
    store.Log(s, "system", $"Unit {unit} removed from the fleet.");
    return Snapshot(s);
})));

app.MapDelete("/api/fleet/trailer/{unit}", (string unit) => Results.Ok(store.Mutate(s =>
{
    if (string.Equals(unit, s.Driver.AssignedTrailerUnit, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("That is the trailer you are assigned to. Assign yourself another first.");
    if (s.Trips.Any(t => t.Status is "Authorized" or "InTransit" && t.TrailerUnit == unit))
        throw new InvalidOperationException("That trailer is on an open load.");
    var removed = s.Trailers.RemoveAll(t => string.Equals(t.Unit, unit, StringComparison.OrdinalIgnoreCase));
    if (removed == 0) throw new InvalidOperationException($"Trailer {unit} is not in the fleet.");
    store.Log(s, "system", $"Trailer {unit} removed from the fleet.");
    return Snapshot(s);
})));

app.MapPost("/api/fleet/stock", (StockRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var before = s.Trucks.Select(t => t.Unit).ToHashSet(StringComparer.OrdinalIgnoreCase);
    var beforeTrailers = s.Trailers.Select(t => t.Unit).ToHashSet(StringComparer.OrdinalIgnoreCase);

    var result = Seed.StockYard(s, req.TerminalId, req.Count, req.AlreadyBought, req.AddTrailers);
    store.Log(s, "system", $"Yard stocked: {result.Message}");
    CareerService.Recalculate(s);

    // A shopping list for what just went on the books.
    //
    // Stocking a yard puts five tractors on the record and the driver then has to go and buy them in
    // ATS — and the answer to "buy what, exactly" was a type on a table row. Every one of these is a
    // different truck with a different engine and gearbox, so the list says which, the same way the
    // new-hire checklist does for the first one. Reported from play.
    var yard = s.Company.Terminals.FirstOrDefault(t => t.Id == req.TerminalId);
    var buy = s.Trucks.Where(t => !before.Contains(t.Unit)).Select(t => new
    {
        unit = t.Ref,
        what = $"{t.Year} {t.Make} {t.Model}",
        // Which dealer to walk into. "2021 Mack Anthem" is the answer to what, not to where, and ATS
        // puts every make behind its own dealer door.
        dealer = t.Make,
        t.Engine,
        transmission = t.Transmission,
        dealerHint = Seed.DealerHint(t.Make, t.Model, t.Year),
    }).ToList();
    var buyTrailers = s.Trailers.Where(t => !beforeTrailers.Contains(t.Unit)).Select(t => new
    {
        unit = t.Ref,
        what = $"{t.Length} {TrailerSpec.Describe(t.Type, t.Subtype)}",
        advice = TrailerSpec.LengthAdvice(t.Type, t.Length),
    }).ToList();

    return new
    {
        snapshot = Snapshot(s),
        result,
        buy,
        buyTrailers,
        limiter = Carriers.LimitsSpeed(s.Company.Code),
        yardLabel = yard == null ? "" : $"{yard.City}, {yard.State}",
        // The axle advice for the career's game — California's rule on ATS, none in Europe.
        californiaRule = TrailerSpec.AxleRule,
    };
})));

app.MapPost("/api/fleet/trim", (TrimRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var notes = Migrations.TrimBackdropEquipment(s, req.IncludeYards);
    foreach (var n in notes) store.Log(s, "maintenance", n);
    return new { snapshot = Snapshot(s), notes };
})));

app.MapPost("/api/fleet/assign", (AssignRequest req) => Results.Ok(store.Mutate(s =>
{
    // A driver does not put themselves in a different truck. They ask, and they can be told no.
    Requests.GuardSelfAssignment(s, req.TruckUnit, req.TrailerUnit);

    if (!string.IsNullOrWhiteSpace(req.TruckUnit))
    {
        var truck = s.Trucks.FirstOrDefault(t => t.Unit == req.TruckUnit)
                    ?? throw new InvalidOperationException($"Unit {req.TruckUnit} is not in the fleet.");
        if (truck.Status is "OutOfService" or "Shop" && !req.Force)
            throw new InvalidOperationException($"Unit {truck.Ref} is {truck.Status}. Repair it or force the assignment.");
        foreach (var t in s.Trucks.Where(t => t.AssignedDriver == s.Driver.Name)) t.AssignedDriver = "";
        truck.AssignedDriver = s.Driver.Name;
        s.Driver.AssignedTruckUnit = truck.Unit;
        s.Settings.GovernedMph = truck.GovernedMph;
        s.Status.TruckDamagePct = truck.DamagePct;
        s.Status.AtsOdometer = truck.AtsOdometer;
    }
    if (!string.IsNullOrWhiteSpace(req.TrailerUnit))
    {
        var trailer = s.Trailers.FirstOrDefault(t => t.Unit == req.TrailerUnit)
                      ?? throw new InvalidOperationException($"Trailer {req.TrailerUnit} is not in the fleet.");
        foreach (var t in s.Trailers.Where(t => t.AssignedTruckUnit == s.Driver.AssignedTruckUnit)) t.AssignedTruckUnit = "";
        trailer.AssignedTruckUnit = s.Driver.AssignedTruckUnit;
        s.Driver.AssignedTrailerUnit = trailer.Unit;
        s.Status.TrailerDamagePct = trailer.DamagePct;
    }
    store.Log(s, "career", $"Equipment assignment: unit {s.Driver.AssignedTruckUnit}, trailer {s.Driver.AssignedTrailerUnit}.");
    return Snapshot(s);
})));

// ---------------------------------------------------------------- equipment

app.MapGet("/api/equipment", () => Results.Ok(new
{
    orders = store.State.EquipmentOrders.Take(20).ToList(),
    openOrder = EquipmentService.OpenOrder(store.State),
    pm = EquipmentService.PmCheck(store.State),
    shops = EquipmentService.ShopOptions(store.State),
    trailers = store.State.Trailers,
    yards = store.State.Company.Terminals.Select(t => new
    {
        t.Id, t.City, t.State, t.Level, t.TruckCapacity, t.HasShop, t.HasFuel,
        Based = Migrations.TrucksBasedAt(store.State, t.Id),
        Room = Migrations.RoomAt(store.State, t)
    }).ToList()
}));

app.MapGet("/api/equipment/swap-options", (string? trailerType) =>
    Results.Ok(EquipmentService.PlanSwap(store.State,
        string.IsNullOrWhiteSpace(trailerType)
            ? DispatchEngine.AssignedTrailer(store.State)?.Type ?? ""
            : trailerType)));

/// What is ACTUALLY hooked to the truck, reported by the one person who can see it.
///
/// Separate from /equipment/swap on purpose. That is a swap the company sanctioned and it is guarded as
/// such; this is a driver telling the app a fact about their own truck, which the app has no standing to
/// refuse. It exists because a career can otherwise wedge with no trailer and no way to say otherwise —
/// reported from play after a write-off, a trailer order pointing at another state, and a declined order.
app.MapPost("/api/equipment/report-trailer", (ReportTrailerRequest req) => Results.Ok(store.Mutate(s =>
{
    var message = EquipmentService.ReportTrailer(s, req.TrailerUnit, req.Type, req.Subtype,
                                                 req.GameId, req.Length);
    store.Log(s, "career", message);
    return new { message, snapshot = Snapshot(s) };
})));

app.MapPost("/api/equipment/swap", (SwapRequest req) => Results.Ok(store.Mutate(s =>
{
    var message = EquipmentService.SwapTrailer(s, req.TrailerUnit, req.Force);
    store.Log(s, "system", message);
    return new { message, snapshot = Snapshot(s) };
})));

app.MapPost("/api/equipment/move", (EquipMoveRequest req) => Results.Ok(store.Mutate(s =>
{
    var trip = EquipmentService.CreateEquipmentMove(s, req.TrailerUnit, req.Miles, req.Reason ?? "");
    store.Log(s, "dispatch", $"{trip.Number} — {trip.Cargo} to {DispatchEngine.Place(trip.DestCity, trip.DestState)}.", trip.Number);
    return new { trip, snapshot = Snapshot(s) };
})));

/// Re-homes a unit to another yard — how the player mirrors what they have actually done in ATS.
app.MapPost("/api/equipment/relocate", (RelocateRequest req) => Results.Ok(store.Mutate(s =>
{
    var yard = Migrations.TerminalOf(s, req.TerminalId)
               ?? throw new InvalidOperationException("That terminal is not one of ours.");

    if (req.UnitKind == "Trailer")
    {
        var tr = s.Trailers.FirstOrDefault(t => t.Unit.Equals(req.Unit, StringComparison.OrdinalIgnoreCase))
                 ?? throw new InvalidOperationException($"Trailer {req.Unit} is not in the fleet.");
        tr.HomeTerminalId = yard.Id;
        tr.CurrentLocation = $"{yard.City}, {yard.State}";
        store.Log(s, "system", $"Trailer {tr.Ref} re-homed to {yard.City}, {yard.State}.");
    }
    else
    {
        var tk = s.Trucks.FirstOrDefault(t => t.Unit.Equals(req.Unit, StringComparison.OrdinalIgnoreCase))
                 ?? throw new InvalidOperationException($"Unit {req.Unit} is not in the fleet.");
        if (tk.HomeTerminalId != yard.Id && Migrations.RoomAt(s, yard) <= 0)
            throw new InvalidOperationException(
                $"{yard.City} holds {yard.TruckCapacity} tractor(s) and is full. Move something out first, or upgrade the yard.");
        tk.HomeTerminalId = yard.Id;
        store.Log(s, "system", $"Unit {tk.Ref} re-homed to {yard.City}, {yard.State}.");
    }
    return Snapshot(s);
})));

app.MapPost("/api/equipment/orders/{number}/complete", (string number) => Results.Ok(store.Mutate(s =>
{
    var message = EquipmentService.CompleteOrder(s, number);
    store.Log(s, "career", $"{number} completed. {message}", number);
    return new { message, snapshot = Snapshot(s) };
})));

app.MapPost("/api/equipment/orders/{number}/decline", (string number, NoteRequest req) => Results.Ok(store.Mutate(s =>
{
    var message = EquipmentService.DeclineOrder(s, number, req.Notes ?? "");
    store.Log(s, "career", message, number);
    return new { message, snapshot = Snapshot(s) };
})));

// ---------------------------------------------------------------- economics

app.MapGet("/api/economics", (double? miles) =>
{
    var s = store.State;
    var m = miles ?? CostModel.AverageLoadedMiles(s);
    var (floor, target, detail) = CostModel.Thresholds(s, m);
    return Results.Ok(new { floor, target, detail, manual = s.Settings.Scoring.UseManualThresholds });
});

app.MapGet("/api/economics/calibrate", () => Results.Ok(CostModel.Calibrate(store.State)));

/// Writes the calibration's recommended cost settings into the career.
app.MapPost("/api/economics/apply", (ApplyCalibration req) => Results.Ok(store.Mutate(s =>
{
    var before = CostModel.Compute(s, CostModel.AverageLoadedMiles(s));
    if (req.OverheadPerLoad.HasValue) s.Settings.OverheadPerLoad = Math.Max(0, req.OverheadPerLoad.Value);
    if (req.FuelPricePerGal.HasValue) s.Settings.FuelPricePerGal = Math.Max(0.1m, req.FuelPricePerGal.Value);
    if (req.MarginGoal.HasValue) s.Settings.MarginGoal = Math.Clamp(req.MarginGoal.Value, 1.0, 3.0);
    if (req.PayMileMultiplier.HasValue) s.Settings.PayMileMultiplier = Math.Clamp(req.PayMileMultiplier.Value, 0.1, 20);
    if (req.RevenueFactor.HasValue) s.Settings.RevenueFactor = Math.Clamp(req.RevenueFactor.Value, 0.05, 3.0);
    if (req.UseManualThresholds.HasValue) s.Settings.Scoring.UseManualThresholds = req.UseManualThresholds.Value;

    var after = CostModel.Compute(s, CostModel.AverageLoadedMiles(s));
    store.Log(s, "ledger",
        $"Cost model adjusted — break-even {Units.PerDistance(before.BreakEvenRpm, "0.00")} → {Units.PerDistance(after.BreakEvenRpm, "0.00")}.");
    return new { before, after, calibration = CostModel.Calibrate(s), snapshot = Snapshot(s) };
})));

// ---------------------------------------------------------------- hired fleet

app.MapGet("/api/fleetops", () => Results.Ok(new
{
    summary = FleetOpsService.Summary(store.State),
    drivers = store.State.HiredDrivers,
    // What the roster does not itself say: what a level is called, and what each driver has actually
    // done. Kept beside the drivers rather than merged into them so a screen can always tell a stored
    // figure from a worked-out one.
    dossiers = store.State.HiredDrivers.Select(d => DriverRank.Dossier(store.State, d)).ToList(),
    reports = store.State.FleetReports.Take(20).ToList(),
    // Decisions the last report left open: seats to fill, terminations to confirm, units to trade.
    openUnits = FleetOpsService.OpenUnitDecisions(store.State),
    pendingTerminations = store.State.FleetReports
        .SelectMany(r => r.Personnel).Where(p => p.Pending).ToList(),
    // A recommendation is a button, and a button has to be actionable. The stored report is history and
    // stays as it was filed — but a unit the player has since got rid of by hand cannot be traded, and
    // offering to do it produced the reported "T517 is not in the fleet" every time the Fleet tab was
    // opened. Filtered on the way out rather than swept out of the report: what the company recommended
    // at the time is a true record of what it recommended at the time.
    retirements = FleetOpsService.ActionableRetirements(store.State),
    watching = FleetOpsService.ActionableWatching(store.State),
    recommendedTruck = Seed.RecommendedTruck(store.State)
}));

app.MapPost("/api/fleetops/drivers", (HiredDriver d) => Results.Ok(store.Mutate(s =>
{
    var created = string.IsNullOrWhiteSpace(d.Id) || s.HiredDrivers.All(x => x.Id != d.Id)
        ? FleetOpsService.AddDriver(s, d)
        : FleetOpsService.UpdateDriver(s, d);
    store.Log(s, "system", $"Hired driver {created.Name} on unit {created.AssignedTruckUnit}.");
    return new { driver = created, snapshot = Snapshot(s) };
})));

app.MapDelete("/api/fleetops/drivers/{id}", (string id) => Results.Ok(store.Mutate(s =>
{
    FleetOpsService.RemoveDriver(s, id);
    return Snapshot(s);
})));

app.MapPost("/api/fleetops/terminate", (TerminateRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var change = FleetOpsService.Terminate(s, req.DriverId, req.Reason ?? "");
    store.Log(s, "career", $"{change.DriverName} terminated: {string.Join(" ", change.Evidence)}");
    return new { snapshot = Snapshot(s), change };
})));

app.MapPost("/api/fleetops/retire", (RetireRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var message = FleetOpsService.RetireUnit(s, req.Unit, req.ReplacementUnit ?? "", req.SoldFor ?? 0m);
    store.Log(s, "maintenance", message);
    return new { snapshot = Snapshot(s), message };
})));

// The company asking for a yard. Same bargain as a trailer: it cannot buy a garage and cannot know
// what ATS charged, so the yard goes on the books when the player says they bought it and what it cost.
app.MapPost("/api/fleetops/yard-request/confirm", (YardBoughtRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var yard = Yards.Confirm(s, req.RequestId, req.PaidPrice, req.GameTime ?? "");
    var where = DispatchEngine.Place(yard.City, yard.State);
    var message = req.PaidPrice > 0
        ? $"{where} on the books as a {yard.Level.ToLowerInvariant()} yard — {Units.Money0(req.PaidPrice)}."
        : $"{where} on the books as a {yard.Level.ToLowerInvariant()} yard.";
    var room = Migrations.RoomAt(s, yard);
    if (room > 0)
        message += $" {room} empty slot(s) there now — buy the tractors in ATS, hire drivers into them, and add " +
                   "them with Stock on the Terminals tab.";
    store.Log(s, "ledger", message);
    return new { snapshot = Snapshot(s), message };
})));

app.MapPost("/api/fleetops/yard-request/decline", (DeclineRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var declined = Yards.Decline(s, req.RequestId, "");
    var message = $"{declined.Number} declined — no yard at {DispatchEngine.Place(declined.City, declined.State)}.";
    store.Log(s, "ledger", message);
    return new { snapshot = Snapshot(s), message };
})));

// The company asking for a trailer. It cannot buy one, so the player does and reports the price.
app.MapPost("/api/fleetops/trailer-request/confirm", (TrailerBoughtRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var trailer = TrailerFleet.Confirm(s, req.RequestId, req.Unit, req.PaidPrice, req.GameTime ?? "", req.GameId ?? "");
    var message = $"Trailer {trailer.Ref} ({trailer.Type}) added to the fleet.";
    store.Log(s, "maintenance", message);
    return new { snapshot = Snapshot(s), message };
})));

app.MapPost("/api/fleetops/trailer-request/decline", (TrailerDeclineRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var declined = TrailerFleet.Decline(s, req.RequestId, req.GameTime ?? "");
    var message = $"{declined.Number} declined — I will not ask about {declined.TrailerType} at {declined.TerminalLabel} again.";
    store.Log(s, "maintenance", message);
    return new { snapshot = Snapshot(s), message };
})));

// Reading a delivery window the way ATS shows it. Exposed so the arithmetic can be checked directly
// rather than only through a screenshot import.
app.MapPost("/api/window/read", (WindowReadRequest req) =>
{
    // The destination is optional and only matters with the game's time zones on, where it is what
    // says which clock the window text is written in.
    var parsed = DeliveryWindow.Read(store.State, req.Text, req.DestState);
    return Results.Ok(parsed == null
        ? new { readable = false, hadRange = false, opensAt = (string?)null, dueAt = (string?)null,
                hoursUntilDue = 0.0, hoursUntilOpens = 0.0, zoneShiftHours = 0.0 }
        : new
        {
            readable = true,
            hadRange = parsed.HadRange,
            opensAt = parsed.OpensAt is { } o ? GameClock.Format(o) : null,
            dueAt = (string?)GameClock.Format(parsed.DueAt),
            hoursUntilDue = parsed.HoursUntilDue,
            hoursUntilOpens = parsed.HoursUntilOpens,
            zoneShiftHours = GameZones.ShiftHours(store.State, GameZones.HereState(store.State), req.DestState),
        });
});

// The 34-hour restart, as a sequence. Report arriving, sit it, report back — and the app checks the
// elapsed game time and the cycle before freight goes back on the truck.
app.MapPost("/api/restart/arrived", (RestartArrivedRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var order = Restart.ReportArrived(s, req.GameTime ?? "", req.City ?? "", req.State ?? "");
    var message = $"{order.Number}: clock started {GameClock.Pretty(order.ArrivedGameTime)}. " +
                  $"Eligible {GameClock.Pretty(order.EligibleGameTime)}.";
    store.Log(s, "hos", message, order.Number);
    return new { snapshot = Snapshot(s), message, order };
})));

// EU: the weekly rest taken where the truck is, now — offered on a board with nothing to run before Monday.
app.MapPost("/api/restart/take-here", () => Results.Ok(store.Mutate<object>(s =>
{
    var order = Restart.TakeHere(s);
    var message = $"{order.Number}: weekly rest in {DispatchEngine.Place(order.ArrivedCity, order.ArrivedState)} from " +
                  $"{GameClock.Pretty(order.ArrivedGameTime)}, {Hhmm.Of(order.RequiredHours)}. Back on the road " +
                  $"{GameClock.Pretty(order.EligibleGameTime)} — report your clocks then.";
    store.Log(s, "hos", message, order.Number);
    s.Board.Clear();
    return new { snapshot = Snapshot(s), message, order };
})));

app.MapPost("/api/restart/complete", (RestartCompleteRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var (order, accepted, message) = Restart.ReportComplete(s, req.GameTime ?? "");
    store.Log(s, "hos", (accepted ? "" : "REFUSED — ") + message, order.Number);
    return new { snapshot = Snapshot(s), message, accepted, order };
})));

// The driver says they are taking a rest — daily or weekly (the 34 in ATS) — and it goes through the same two
// steps: parked up, then done. Reported from play: a 45 sat while the truck was repaired, with nowhere to say so.
app.MapPost("/api/rest/take", (RestTakeRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var order = Restart.Take(s, req.Kind ?? "");
    var message = $"{order.Number}: {Restart.What(s, order)} — report in when you have parked up.";
    store.Log(s, "hos", message, order.Number);
    return new { snapshot = Snapshot(s), message, order };
})));

app.MapPost("/api/rest/cancel", () => Results.Ok(store.Mutate<object>(s =>
{
    var order = Restart.Cancel(s);
    var message = $"{order.Number}: {Restart.What(s, order)} called off — not counted.";
    store.Log(s, "hos", message, order.Number);
    return new { snapshot = Snapshot(s), message, order };
})));

// A jump in the clock answered: yes, a rest, from then to then — or no.
app.MapPost("/api/rest/gap", (RestGapRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var (order, message) = Restart.LogGap(s, req.Kind ?? "", req.From ?? "", req.To ?? "");
    store.Log(s, "hos", message, order.Number);
    return new { snapshot = Snapshot(s), message, order };
})));

app.MapPost("/api/rest/gap/dismiss", () => Results.Ok(store.Mutate(s =>
{
    Restart.DismissGap(s);
    return Snapshot(s);
})));

// Asking to be moved into a better unit sitting at the yard. Answered on the spot, because the driver
// is standing there looking at it.
app.MapPost("/api/equipment/ask-better-unit", () => Results.Ok(store.Mutate<object>(s =>
{
    var (granted, message, order) = Requests.AskForBetterUnit(s);
    store.Log(s, "career", (granted ? "" : "Refused — ") + message, order?.Number ?? "");
    return new { snapshot = Snapshot(s), granted, message, order };
})));

// Distance between two places, and whether it was measured from real coordinates or guessed from a
// state centroid. Exposed so the arithmetic can be checked directly.
app.MapGet("/api/geo/distance", (string? cityA, string? stateA, string? cityB, string? stateB) =>
    Results.Ok(new
    {
        miles = Geo.MilesBetween(cityA, stateA, cityB, stateB),
        measured = Geo.IsMeasured(cityA, stateA, cityB, stateB)
    }));

app.MapGet("/api/geo/meta", () => Results.Ok(new { knownCityCount = Geo.KnownCityCount }));

// Whether a receiver will let a truck sit overnight. Seeded on the facility, so the same customer in
// the same city always answers the same way and refreshing cannot re-roll it.
app.MapGet("/api/facility/parking", (string? city, string? state, string? receiver) =>
    Results.Ok(new
    {
        allowsOvernight = Facilities.AllowsOvernightParking(store.State, city, state, receiver),
        note = Facilities.OvernightNote(store.State, city, state, receiver, 12)
    }));

app.MapGet("/api/window/check", (double deadlineHours, double miles, string? trailerType) =>
    Results.Ok(new
    {
        needed = DeliveryWindow.HoursNeeded(store.State, miles, trailerType),
        warning = DeliveryWindow.Implausible(store.State, deadlineHours, miles, trailerType)
    }));

// Correcting a window on a load already in flight. There was no way to do this at all.
app.MapPost("/api/trips/{id}/window", (string id, WindowFixRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var trip = TripService.CorrectWindow(s, id, req.DeadlineHours, req.Note ?? "");
    var message = $"{trip.Number} is now due {GameClock.Pretty(trip.DueGameTime)}.";
    store.Log(s, "dispatch", message, trip.Number);
    return new { snapshot = Snapshot(s), message };
})));

/// Where one of the company's trailers is, as the player last saw it. Asked when they report in at the
/// yard, because that is the moment it matters and the only moment they are looking at the game's
/// trailer screen anyway.
///
/// Keyed on the TRAILER. It used to be keyed on the hired driver the app had down as pulling it, which
/// AI drivers make wrong the first time they hook something else.
/// Every trailer's position at once, and THEN the decision.
///
/// The per-trailer endpoint below stays for a single correction, but it is the wrong shape for the
/// question the app actually asks: five boxes on a yard, one answer each, one call to make once they are
/// all in. Filing them one at a time meant dispatch settled the changeover on the first row before it had
/// heard about the other four — and re-rendering after each one cleared the form underneath the driver,
/// which is how it was reported.
app.MapPost("/api/fleetops/whereabouts/all", (WhereaboutsBulkRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    // How long they are staying, which is what decides whether a box being out costs anything at all.
    // Clamped to the range the form offers: two days is a 34 and ten is a long furlough, and a figure
    // outside that is a typo rather than an answer.
    if (req.HomeDays is > 0) s.Driver.HomeDaysPlanned = Math.Clamp(req.HomeDays.Value, 2, 10);
    // EU: not the driver's to say. The contract gives the days.
    if (EuHomeContract.Applies(s)) s.Driver.HomeDaysPlanned = EuHomeContract.DaysOff(s);

    var filed = new List<object>();
    foreach (var one in req.Trailers ?? new List<WhereaboutsRequest>())
    {
        var t = s.Trailers.FirstOrDefault(x =>
            x.Unit.Equals((one.TrailerUnit ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
        if (t == null) continue;

        t.Whereabouts = Whereabouts.Normalise(one.Direction);
        t.WhereaboutsCity = (one.City ?? "").Trim();
        t.WhereaboutsState = (one.State ?? "").Trim().ToUpperInvariant();
        t.WhereaboutsGameTime = s.Status.GameTime;

        var est = Whereabouts.Assess(s, t);
        store.Log(s, "fleet", $"{t.Ref}: {est.Text}");
        filed.Add(new { unit = t.Unit, trailer = t.Ref, estimate = est });
    }

    // One decision, once everything is in — and the whole of it handed back, not just the prose.
    //
    // This is the moment the driver finds out whether they are swapping, so the answer has to be legible
    // as an answer: swapping or not, onto what, what it costs, and whether they have to go and mark it as
    // their own before they pull out. It used to return the note alone and the screen had to guess the
    // rest out of the sentence.
    var plan = TrailerChangeover.Decide(s);
    TrailerChangeover.Remember(s, plan);
    if (plan != null) store.Log(s, "fleet", plan.Note);

    return new
    {
        filed,
        changeover = plan?.Note ?? "",
        decision = plan == null ? null : new
        {
            swapping = plan.Trailer != null,
            unit = plan.Trailer?.Unit ?? "",
            trailer = plan.Trailer?.Ref ?? "",
            type = plan.Trailer?.Type ?? plan.Type,
            idle = plan.Idle,
            waitDays = plan.WaitDays,
            reserve = plan.Reserve,
            homeDays = s.Driver.HomeDaysPlanned,
            note = plan.Note,
        },
        snapshot = Snapshot(s)
    };
})));

app.MapPost("/api/fleetops/whereabouts", (WhereaboutsRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var t = s.Trailers.FirstOrDefault(x => x.Unit.Equals((req.TrailerUnit ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("No such trailer in the fleet.");

    t.Whereabouts = Whereabouts.Normalise(req.Direction);
    t.WhereaboutsCity = (req.City ?? "").Trim();
    t.WhereaboutsState = (req.State ?? "").Trim().ToUpperInvariant();
    t.WhereaboutsGameTime = s.Status.GameTime;

    var estimate = Whereabouts.Assess(s, t);
    store.Log(s, "fleet", $"{t.Ref}: {estimate.Text}");

    // Answer the question they were actually asked. These rows are put in front of a driver at the drop
    // that ends their tour so operations can settle which box they are changing onto, and the point of
    // asking there is that the answer changes something while there is still time to act on it. Filing
    // it and saying nothing back made it feel like paperwork.
    var plan = TrailerChangeover.Decide(s);
    TrailerChangeover.Remember(s, plan);
    if (plan != null) store.Log(s, "fleet", plan.Note);

    return new { estimate, changeover = plan?.Note ?? "", snapshot = Snapshot(s) };
})));

// The driver has now actually seen a settlement. Separate from paying it on purpose: paying is the
// calendar's job and telling them is the screen's, and conflating the two is what let a payday land on a
// fuel-stop log and go unmentioned.
/// The driver is on the receiver's property. The one moment the receiver gets an opinion.
///
/// Deliberately an ACTION rather than something read off the status clock. Arriving is a thing that
/// happens once, the answer is rolled once, and a driver refreshing the page must not be able to shop for
/// a free door. Re-reporting a genuinely different arrival time is a different arrival and is allowed to
/// give a different answer — turning up two hours earlier really is a different situation.
app.MapPost("/api/trips/{id}/arrived", (string id, ArrivedRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var trip = s.Trips.FirstOrDefault(t => t.Id == id)
               ?? throw new InvalidOperationException("Trip not found.");
    if (trip.Status == "Delivered") throw new InvalidOperationException($"{trip.Number} is already closed out.");

    var at = GameClock.TryParse(string.IsNullOrWhiteSpace(req.GameTime) ? s.Status.GameTime : req.GameTime)
             ?? throw new InvalidOperationException("I need the game date and time you are looking at.");

    var call = ReceiverCall.Assess(s, trip, at);

    trip.ArrivedGameTime = GameClock.Format(at);
    trip.ReceiverCallKind = call?.Kind ?? "StraightIn";
    trip.WorkStartsGameTime = call?.WorkStartsGameTime ?? GameClock.Format(at);
    trip.ReceiverCallNote = call?.Instruction ?? "";
    trip.QueuePosition = call?.Position ?? 0;

    store.Log(s, "dispatch", call == null
        ? $"{trip.Number}: arrived {GameClock.Pretty(trip.ArrivedGameTime)} — straight onto a door."
        : $"{trip.Number}: arrived {GameClock.Pretty(trip.ArrivedGameTime)} — {call.Headline}.", trip.Number);

    return new
    {
        call = call ?? new ReceiverCall.Call
        {
            Kind = "StraightIn",
            ArrivedGameTime = trip.ArrivedGameTime,
            WorkStartsGameTime = trip.ArrivedGameTime,
            Headline = "Straight onto a door",
            Instruction = "Nothing to wait for. Log Begin unload now and get it off.",
        },
        snapshot = Snapshot(s),
    };
})));

/// The driver is at the shipper, ready to load. The pickup's version of the arrival above, and held to the
/// same rules: an action rather than a reading, rolled once, and not rolled again once it is recorded —
/// the freight being ready is not something a refresh gets to change.
app.MapPost("/api/trips/{id}/at-shipper", (string id, ArrivedRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var trip = s.Trips.FirstOrDefault(t => t.Id == id)
               ?? throw new InvalidOperationException("Trip not found.");
    if (trip.Status is "Delivered" or "Cancelled") throw new InvalidOperationException($"{trip.Number} is already closed out.");
    if (trip.Kind != "Freight") throw new InvalidOperationException($"{trip.Number} has nothing to pick up.");
    if (!string.IsNullOrWhiteSpace(trip.ShipperArrivedGameTime))
        throw new InvalidOperationException(
            $"{trip.Number}: already at the shipper from {GameClock.Pretty(trip.ShipperArrivedGameTime)}.");

    var at = GameClock.TryParse(string.IsNullOrWhiteSpace(req.GameTime) ? s.Status.GameTime : req.GameTime)
             ?? throw new InvalidOperationException("I need the game date and time you are looking at.");

    var call = ShipperCall.Assess(s, trip, at)!;
    ShipperCall.Record(trip, call);

    store.Log(s, "dispatch",
        $"{trip.Number}: at the shipper {GameClock.Pretty(trip.ShipperArrivedGameTime)} — {call.Headline}.", trip.Number);

    return new { call, snapshot = Snapshot(s) };
})));

/// ETS2's crossings, with the real routes and sailings the app plans on. See Services.Ferries.
app.MapGet("/api/ferries", () => Results.Ok(Ferries.View(store.State)));

/// The driver is at a port, ready to board. Which sailing they make, and what to set the clock to — the same
/// answer the shipper and the receiver give. Nothing is stored: the crossing is logged as a Ferry event.
/// "Not in my game": one crossing switched off (or back on) without a trip to Settings. The board is
/// re-planned by the browser straight after, so the load that offered it is planned without it.
app.MapPost("/api/ferries/switch", (FerrySwitchRequest req) => Results.Ok(store.Mutate(s =>
{
    var route = Ferries.Find(req.Route) ?? throw new InvalidOperationException("Which crossing? Pick it from the list.");
    var off = s.Settings.FerriesOff ?? new();
    off.RemoveAll(x => x.Equals(route.Id, StringComparison.OrdinalIgnoreCase));
    if (!req.On) off.Add(route.Id);
    s.Settings.FerriesOff = Ferries.Clean(off);
    return Snapshot(s);
})));

app.MapPost("/api/ferries/at-port", (FerryAtPortRequest req) =>
{
    var s = store.State;
    var route = Ferries.Find(req.Route) ?? throw new InvalidOperationException("Which crossing? Pick it from the list.");
    var at = GameClock.TryParse(string.IsNullOrWhiteSpace(req.GameTime) ? s.Status.GameTime : req.GameTime)
             ?? throw new InvalidOperationException("I need the game date and time you are looking at.");
    return Results.Ok(new { call = Ferries.Call(s, route, req.FromA, at) });
});

app.MapPost("/api/pay/acknowledge", (AcknowledgePayRequest? req) => Results.Ok(store.Mutate<object>(s =>
{
    var marked = PayEngine.MarkAnnounced(s, req?.Numbers);
    return new { marked, snapshot = Snapshot(s) };
})));

app.MapPost("/api/fleetops/report", (FleetReport report) => Results.Ok(store.Mutate(s =>
{
    var filed = FleetOpsService.FileReport(s, report);
    store.Log(s, "ledger",
        $"{filed.Number} filed — {filed.Lines.Count} driver(s), contribution {Units.Money(filed.TotalContribution)}, net {Units.Money(filed.NetContribution)}.",
        filed.Number);
    return new { report = filed, snapshot = Snapshot(s) };
})));

// ---------------------------------------------------------------- terminals

app.MapPost("/api/terminals", (Terminal t, bool? book) => Results.Ok(store.Mutate<object>(s =>
{
    var existing = s.Company.Terminals.FirstOrDefault(x => x.Id == t.Id);
    t.State = Ets2Data.Region(s, t.State);
    string? warning = null;

    // A yard already standing that nobody ever priced — the ones the company used to help itself to
    // before it started asking. Booked only when the player ticks the box, because a figure typed into
    // an edit form is not by itself an instruction to move money, and saving the yard twice must not
    // charge for it twice.
    if (book == true && t.PurchasePrice > 0)
        LedgerService.Post(s, LedgerService.Operating, -t.PurchasePrice, "Property",
            $"{DispatchEngine.Place(t.City, t.State)} garage — cost recorded after the fact");
    if (existing == null)
    {
        if (string.IsNullOrWhiteSpace(t.City)) throw new InvalidOperationException("A terminal needs a city.");
        if (string.IsNullOrWhiteSpace(t.Id)) t.Id = Guid.NewGuid().ToString("N")[..8];
        if (string.IsNullOrWhiteSpace(t.Name)) t.Name = $"{s.Company.Name} — {t.City}";

        // The tier decides the capacity, the fuel price, the shop and the rent. Opening a yard AT a tier
        // set the label and nothing else, so a yard could call itself Large and refuse the second tractor
        // — "Oklahoma City is a large yard and holds 1 tractor(s)", which is nonsense on its face. The
        // re-tier endpoint has always done this; creating one never did.
        Migrations.ApplyLevel(t, t.Level);

        s.Company.Terminals.Add(t);
        store.Log(s, "system", $"Terminal opened: {t.City}, {t.State} ({t.Level}).");

        // Buying a yard somewhere proves you have been there, so it counts as discovered. The warning
        // is advisory only — the player can see their own game and we cannot.
        warning = DiscoveryService.YardWarning(s, t.City, t.State);
        DiscoveryService.Note(s, t.City, t.State, s.Status.GameTime);
    }
    else
    {
        s.Company.Terminals[s.Company.Terminals.IndexOf(existing)] = t;
    }
    Migrations.SyncHeadquarters(s);
    DiscoveryService.SyncOwnership(s);
    return new { snapshot = Snapshot(s), warning };
})));

app.MapDelete("/api/terminals/{id}", (string id) => Results.Ok(store.Mutate(s =>
{
    var t = s.Company.Terminals.FirstOrDefault(x => x.Id == id)
            ?? throw new InvalidOperationException("No such terminal.");
    if (t.IsHeadquarters) throw new InvalidOperationException("That is headquarters. Make another yard the HQ first.");
    if (s.Driver.HomeTerminalId == id) throw new InvalidOperationException("You are domiciled there. Transfer first.");
    s.Company.Terminals.Remove(t);
    store.Log(s, "system", $"Terminal closed: {t.City}, {t.State}.");
    Migrations.SyncHeadquarters(s);
    return Snapshot(s);
})));

/// Pick which of the employer's yards you are domiciled at, and get told what to buy in ATS.
///
/// The application used to ask for a home city BEFORE you had an employer, which is the wrong question
/// in the wrong order — you do not choose where to live and then find a carrier to match, you take a job
/// and then pick which of THEIR yards you run out of. Reported in those terms.
///
/// Only their network. A company driver does not get domiciled somewhere their employer has no terminal,
/// and the app has always had the list — it is what the yard offers are checked against.
app.MapPost("/api/career/domicile", (DomicileRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var city = (req.City ?? "").Trim();
    var state = (req.State ?? "").Trim().ToUpperInvariant();
    if (city.Length == 0) throw new InvalidOperationException("Which yard?");

    var inNetwork = s.Company.NetworkCities.Any(n =>
    {
        var p = n.Split(',');
        return p.Length >= 2 && p[0].Trim().Equals(city, StringComparison.OrdinalIgnoreCase)
               && p[1].Trim().Equals(state, StringComparison.OrdinalIgnoreCase);
    });
    if (!inNetwork)
        throw new InvalidOperationException(
            $"{s.Company.Name} does not run a terminal at {city}, {state}. You can only be domiciled where " +
            "your employer has a yard.");

    // The yard moves rather than a second one appearing. You hold one garage; this is which city it is
    // in, not an extra purchase — the rest of the network still opens a yard at a time as you reach it.
    var home = s.Company.Terminals.FirstOrDefault(t => t.IsHeadquarters) ?? s.Company.Terminals.FirstOrDefault();
    if (home == null) throw new InvalidOperationException("No yard on the books to move.");

    // The city we are moving OFF was marked reached at hire, because being hired at a carrier normally
    // means standing in their headquarters. Choosing a different yard says you never were: the truck
    // starts where you are based. Leaving it behind offered a garage in a city the driver had not
    // driven to and dated it the morning of day one — reported from play at a Schneider career
    // domiciled in Phoenix, being told it could open a yard in Green Bay.
    //
    // Forget refuses where anything else evidences the city, so this only ever clears the seeding.
    var leaving = (home.City ?? "").Trim();
    var leavingState = (home.State ?? "").Trim();

    var level = Carriers.HqLevelFor(Carriers.SizeOf(s.Company.Code));
    home.City = city;
    home.State = state;
    home.Name = $"{s.Company.Name} — {city} (HQ)";
    Migrations.ApplyLevel(home, level);
    s.Company.TerminalCity = city;
    s.Company.TerminalState = state;
    s.Driver.HomeTerminalId = home.Id;
    Migrations.SyncHeadquarters(s);

    // You are standing in it, so it counts as reached — same rule as being hired at the HQ.
    DiscoveryService.Note(s, city, state, s.Status.GameTime);
    s.Status.LocationCity = city;
    s.Status.LocationState = state;
    s.Status.LocationKind = "Terminal";
    s.Status.LocationDetail = $"{s.Company.Name} yard";

    // The boxes based at that yard move with it. A trailer records where it is as text rather than by
    // yard id, so mutating the terminal left T501 sitting in the city the company no longer has a yard
    // in — the driver in one place and their trailer in another, on day one, having driven nowhere.
    if (!leaving.Equals(city, StringComparison.OrdinalIgnoreCase))
    {
        foreach (var tr in s.Trailers.Where(t =>
                     (t.CurrentLocation ?? "").Trim()
                         .Equals($"{leaving}, {leavingState}", StringComparison.OrdinalIgnoreCase)))
            tr.CurrentLocation = $"{city}, {state}";

        // Only once nothing is left there: the yard, the truck and the boxes have all moved, so
        // anything Forget still finds is real history and the city stays.
        DiscoveryService.Forget(s, leaving, leavingState);
    }
    DiscoveryService.SyncOwnership(s);

    store.Log(s, "career", $"Domiciled at {city}, {state} — a {level.ToLowerInvariant()} yard.");
    return new
    {
        level,
        // The checklist again, because half of it names this city. It is built once at hire and was then
        // left on screen saying "buy a garage in Green Bay" under a note saying you are domiciled in
        // Phoenix. Reported from play. The caller swaps it for this one.
        setup = Carriers.SetupChecklist(s),
        // What to go and do in the game, because the app cannot buy a garage for you.
        buyThis = $"In ATS, buy a garage at {city}, {state} and take it to {level.ToLowerInvariant()} " +
                $"({Migrations.CapacityOf(level)} truck slot{(Migrations.CapacityOf(level) == 1 ? "" : "s")}). " +
                "That is the one garage you own for now — the rest of their network opens up a yard at a " +
                "time as you actually deliver to those cities.",
        snapshot = Snapshot(s),
    };
})));

/// <summary>
/// Opens one of the employer's own yards, at the size the employer runs it.
///
/// <para>Nothing is asked. This is not the player buying property — it is a terminal the company
/// already has, in a city the driver has now reached, appearing in the app because there is finally a
/// reason for it to. Reported from play looking at the full yard form for Green Bay: "I click on open
/// yard it needs to open EXACTLY what the company has (this is a large yard why is it asking me what
/// size it is!)". The tier, the capacity, the fuel price and the services all follow from the carrier.
/// Nothing happens at the yard until it is stocked, which is its own button.</para>
///
/// <para>A city the employer does NOT run is a different thing — that is the player opening a yard of
/// their own, it costs money in ATS, and it goes through POST /api/terminals with a price.</para>
/// </summary>
app.MapPost("/api/terminals/open-network", (OpenNetworkYardRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var city = (req.City ?? "").Trim();
    var state = (req.State ?? "").Trim().ToUpperInvariant();
    if (city.Length == 0) throw new InvalidOperationException("Which city?");

    if (s.Company.Terminals.Any(t => t.City.Equals(city, StringComparison.OrdinalIgnoreCase)))
        throw new InvalidOperationException($"{s.Company.Name} already has a yard at {city}.");

    var level = Carriers.NetworkYardLevelFor(s.Company.Code, city, state);
    if (string.IsNullOrWhiteSpace(level))
        throw new InvalidOperationException(
            $"{s.Company.Name} does not run a terminal at {DispatchEngine.Place(city, state)}. " +
            "Opening a yard of your own somewhere they do not run is a purchase — add it on the " +
            "Equipment tab and put what it cost you in ATS against it.");

    // Driven to, not revealed. ATS generates no cargo for a city opened in a save editor, so a yard
    // there is a yard with nothing coming out of it.
    if (!DiscoveryService.IsDiscovered(s, city, state))
        throw new InvalidOperationException(
            $"You have not been to {DispatchEngine.Place(city, state)} yet. Drive there and report in, " +
            "then the yard is worth opening — ATS will not generate freight for a city you have not " +
            "actually reached.");

    var t = Migrations.BuildTerminal(s, city, state, isHq: false, level);
    s.Company.Terminals.Add(t);
    Migrations.SyncHeadquarters(s);
    DiscoveryService.SyncOwnership(s);

    store.Log(s, "system",
        $"{city}, {state} yard opened — {level.ToLowerInvariant()}, {t.TruckCapacity} tractor slot(s). " +
        $"{s.Company.Name} already holds this one, so it cost you nothing; it is on the books now " +
        "because you have been there. Stock it when you want trucks based out of it.");

    return new
    {
        snapshot = Snapshot(s),
        terminal = t,
        level,
        message = $"{city}, {state} is on the books — a {level.ToLowerInvariant()} yard with "
                  + $"{t.TruckCapacity} tractor slot(s). Nothing is based there until you stock it.",
    };
})));

app.MapPost("/api/terminals/{id}/level", (string id, LevelRequest req) => Results.Ok(store.Mutate(s =>
{
    var t = s.Company.Terminals.FirstOrDefault(x => x.Id == id)
            ?? throw new InvalidOperationException("No such terminal.");
    var was = t.Level;
    Migrations.ApplyLevel(t, req.Level);

    // Expanding a yard is a purchase in ATS and the company should feel it. Opening one the employer
    // already runs costs nothing; taking it up a tier is money the player actually spent, so it is
    // asked for and booked. Reported from play: "for any added/expanded yards the app should ask how
    // much it cost IN GAME and this should go down in finance as an expense."
    if (req.CostPaid is > 0 && !string.Equals(was, t.Level, StringComparison.OrdinalIgnoreCase))
    {
        t.PurchasePrice += req.CostPaid.Value;
        LedgerService.Post(s, LedgerService.Operating, -req.CostPaid.Value, "Property",
            $"{DispatchEngine.Place(t.City, t.State)} garage expanded {was.ToLowerInvariant()} → {t.Level.ToLowerInvariant()}");
    }

    store.Log(s, "system", $"{t.City} yard re-tiered to {t.Level} ({t.TruckCapacity} tractors)."
                           + (req.CostPaid is > 0 ? $" Cost {Units.Money0(req.CostPaid.Value)}, booked to Property." : ""));
    return Snapshot(s);
})));

app.MapPost("/api/terminals/{id}/headquarters", (string id) => Results.Ok(store.Mutate(s =>
{
    var t = s.Company.Terminals.FirstOrDefault(x => x.Id == id)
            ?? throw new InvalidOperationException("No such terminal.");
    foreach (var x in s.Company.Terminals) x.IsHeadquarters = false;
    t.IsHeadquarters = true;
    Migrations.SyncHeadquarters(s);
    store.Log(s, "system", $"Headquarters moved to {t.City}, {t.State}.");
    return Snapshot(s);
})));

app.MapPost("/api/terminals/transfer", (TransferReq req) => Results.Ok(store.Mutate(s =>
{
    var result = CareerService.RequestTransfer(s, req.TerminalId, req.Reason);
    store.Log(s, "career", $"Transfer request to {result.ToTerminalName}: {result.Outcome}. {result.Decision}");
    return new { request = result, snapshot = Snapshot(s) };
})));

app.MapPost("/api/terminals/transfer/{id}/settle", (string id) => Results.Ok(store.Mutate(s =>
{
    var message = CareerService.SettleConditionalTransfer(s, id);
    store.Log(s, "career", message);
    return new { message, snapshot = Snapshot(s) };
})));

// ---------------------------------------------------------------- maintenance

app.MapPost("/api/maintenance/workorder", (WorkOrder wo) => Results.Ok(store.Mutate(s =>
{
    var created = MaintenanceService.OpenWorkOrder(s, wo);
    store.Log(s, "maintenance", $"{created.Number} {created.Kind} on {created.UnitKind.ToLowerInvariant()} {Equip.Label(s, created.Unit)}: {created.Description}", created.Number);
    return new { workOrder = created, snapshot = Snapshot(s) };
})));

app.MapPost("/api/maintenance/workorder/{number}/complete", (string number, CompleteWoRequest req) => Results.Ok(store.Mutate(s =>
{
    var wo = MaintenanceService.CompleteWorkOrder(s, number, req.Cost, req.DamageAfter, req.Vendor, req.PaidBy, req.Notes);
    store.Log(s, "maintenance", $"{wo.Number} closed — {Units.Money(wo.Cost)} paid by {wo.PaidBy}, damage now {wo.DamageAfter:0.#}%.", wo.Number);
    return new { workOrder = wo, snapshot = Snapshot(s) };
})));

// What the shop will cost you in hours, before you commit to it. Quoted against whatever damage the
// driver asks about, so they can price a repair they have not taken yet.
// A recovery: the truck went in on a hook rather than driving. Changes what can be ordered, not what
// the damage means — see Shop.RecordTow.
app.MapPost("/api/maintenance/tow", (TowReport tow) => Results.Ok(store.Mutate(s =>
{
    var t = Shop.RecordTow(s, tow);
    store.Log(s, "maintenance",
        $"Recovered from {DispatchEngine.Place(t.FromCity, t.FromState)}, {Units.Distance(t.Miles)}, {Units.Money0(t.Cost)}.");
    return new { tow = t, order = Shop.Assess(s, DispatchEngine.AssignedTruck(s), DispatchEngine.AssignedTrailer(s)), snapshot = Snapshot(s) };
})));

app.MapGet("/api/maintenance/quote", (double? truck, double? trailer, bool? companyShop) =>
{
    var s = store.State;
    var atShop = companyShop ?? Shop.AtCompanyShop(s);
    var td = truck ?? Math.Max(s.Status.TruckDamagePct,
        s.Trucks.FirstOrDefault(t => t.Unit == s.Driver.AssignedTruckUnit)?.DamagePct ?? 0);
    var rd = trailer ?? Math.Max(s.Status.TrailerDamagePct,
        s.Trailers.FirstOrDefault(t => t.Unit == s.Driver.AssignedTrailerUnit)?.DamagePct ?? 0);
    return Results.Ok(Shop.Quote(s, td, rd, atShop,
        s.Trucks.FirstOrDefault(t => t.Unit == s.Driver.AssignedTruckUnit)));
});

// A tractor past the write-off line. The player reports what the wreck fetched for scrap; the app
// never guesses at it, and never invents a number ATS did not show them.
app.MapPost("/api/maintenance/writeoff", (WriteOffRequest req) => Results.Ok(store.Mutate(s =>
{
    // The wreck as it stood, before the write-off clears it off the truck.
    var wreck = s.Trucks.FirstOrDefault(t => t.Unit.Equals(req.Unit ?? "", StringComparison.OrdinalIgnoreCase));
    // Only the driver's own tractor is theirs to answer for; a hired driver's wreck is on their file, not the player's.
    var mine = wreck != null && wreck.Unit.Equals(s.Driver.AssignedTruckUnit, StringComparison.OrdinalIgnoreCase);
    var damageAtWriteOff = wreck == null ? 0 : Math.Max(wreck.DamagePct, mine ? s.Status.TruckDamagePct : 0);
    var damageBefore = wreck == null ? 0 : SafetyService.DamageBefore(s, wreck, Math.Max(damageAtWriteOff, s.Settings.Maintenance.TotalLossPct));
    var result = Shop.WriteOff(s, req.Unit, req.DriverFault, req.ScrapRecovery, req.Notes ?? "");
    store.Log(s, "maintenance",
        $"Unit {Equip.Label(s, result.Unit)} written off — insurance {Units.Money(result.InsurancePayout)} less {Units.Money(result.Deductible)} deductible, " +
        $"scrap {Units.Money(result.ScrapRecovery)}, net {Units.Money(result.NetRecovery)}.", result.Unit);

    // Down to the driver, and no incident on file for it: the wreck goes on the record now, and what follows is said
    // in the same place as the write-off. See SafetyService.CoverWriteOff.
    object? filed = null;
    if (req.DriverFault && mine && SafetyService.CoverWriteOff(s, wreck, damageAtWriteOff, damageBefore) is var (inc, action, probation))
    {
        store.Log(s, "safety", $"{inc.Number} {inc.Kind} (Driver fault): {inc.Description}", inc.Number);
        result.Instructions.Add($"{inc.Number}: the wreck is on your safety record — a preventable, graded {inc.Severity.ToLowerInvariant()}.");
        if (probation != null) result.Instructions.Add(probation.Message);
        if (action != null)
        {
            store.Log(s, "safety", $"{action.Number} {action.Level} issued on {inc.Number}.", action.Number);
            result.Instructions.Add($"{action.Number}: {SafetyService.CorrectiveFor(action.Level, inc)}");
        }
        filed = new { incident = inc, action, probation };
    }
    return new { writeOff = result, filed, snapshot = Snapshot(s) };
})));

// ---------------------------------------------------------------- safety

// Filing an incident produces a decision, not a form. The driver reports; the company decides.
app.MapPost("/api/incidents", (Incident inc) => Results.Ok(store.Mutate<object>(s =>
{
    // Damage reported with the incident goes on the truck first, because whether the tractor survives is
    // read off that figure and the driver has just told us what it is.
    var truck = DispatchEngine.AssignedTruck(s);
    // What the wreck did, measured against the truck BEFORE the figure goes on it. It used to be measured after, so
    // every incident with a damage reading was graded against itself: a 100% rollover came out as no damage, below
    // the noise floor, and neither discipline nor probation heard of it. Reported from play.
    if (inc.DamageIncurredPct < 0 && inc.TruckDamagePctAfter >= 0)
        inc.DamageIncurredPct = Math.Max(0, inc.TruckDamagePctAfter
            - SafetyService.DamageBefore(s, truck, inc.TruckDamagePctAfter, inc.TripNumber));
    if (inc.TruckDamagePctAfter >= 0 && truck != null)
    {
        truck.DamagePct = Math.Clamp(inc.TruckDamagePctAfter, 0, 100);
        s.Status.TruckDamagePct = truck.DamagePct;
    }

    // And the trailer, which had nowhere to go at all. Filed the same way and for the same reason: this
    // is the screen where somebody says what an accident did to the equipment, and it was taking half the
    // answer. Written through to status as well, so the dispatch screen already knows it and the driver
    // does not type the same figure twice.
    var box = DispatchEngine.AssignedTrailer(s);
    if (inc.TrailerDamagePctAfter >= 0 && box != null)
    {
        box.DamagePct = Math.Clamp(inc.TrailerDamagePctAfter, 0, 100);
        s.Status.TrailerDamagePct = box.DamagePct;
    }

    var (created, action, probationOutcome) = SafetyService.FileAndDecide(s, inc);
    store.Log(s, "safety", $"{created.Number} {created.Kind} ({created.FaultAttribution} fault): {created.Description}", created.Number);
    if (action != null)
        store.Log(s, "safety", $"{action.Number} {action.Level} issued on {created.Number}.", action.Number);

    // A tractor past the write-off line is not a shop job, and nobody goes looking for a repair estimate
    // after putting a truck in a ditch — so it is said here, where they reported it.
    List<string>? writeOff = null;
    if (TotalLoss.Pending(s) is { } wrecked)
    {
        // Order the replacement before writing the steps, so they can name it.
        TotalLoss.OrderReplacement(s, wrecked);
        writeOff = TotalLoss.Steps(s, wrecked);
        store.Log(s, "maintenance",
            $"Unit {wrecked.Ref} written off in {created.Number} — {wrecked.DamagePct:0.#}%. Dispatch held until it is replaced.",
            wrecked.Unit);
    }

    // What follows from the damage, said here rather than left to be discovered two loads later. The shop
    // already works this out; Safety just was not passing it on, so a driver who reported 11% on the
    // trailer was told what it meant for their RECORD and nothing about what it meant for their week.
    var assessed = Shop.Assess(s, truck, box);
    var equipmentNext = assessed.Kind == "None"
        ? new List<string>()
        : new[] { assessed.Headline }.Concat(assessed.Instructions).Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
    foreach (var line in equipmentNext) store.Log(s, "safety", line, created.Number);

    // What it did to a running probation, said HERE — where they reported it — rather than left to be
    // discovered at the next home time from a duration figure that had quietly grown. Same reasoning as
    // equipmentNext above. It was only ever going into the event feed and the incident's own notes.
    return new { incident = created, action, writeOff, equipmentNext, probation = probationOutcome,
                 snapshot = Snapshot(s) };
})));

app.MapPost("/api/incidents/{number}/forgive", (string number, ForgiveRequest req) => Results.Ok(store.Mutate(s =>
{
    var inc = SafetyService.Forgive(s, number, req.Reason ?? "", req.Force);
    store.Log(s, "safety", $"{inc.Number} cleared by Safety: {inc.ForgivenReason}", inc.Number);
    return Snapshot(s);
})));

app.MapPost("/api/discipline/{number}/acknowledge", (string number) => Results.Ok(store.Mutate(s =>
{
    var a = SafetyService.Acknowledge(s, number);
    store.Log(s, "safety", $"{a.Number} acknowledged by the driver.", a.Number);
    return Snapshot(s);
})));

// Management override. The normal path is /api/incidents deciding for itself; this exists because the
// player is also roleplaying the safety manager and may want to overrule. Logged as an override.
app.MapPost("/api/discipline", (DisciplineRequest req) => Results.Ok(store.Mutate(s =>
{
    var action = SafetyService.Issue(s, req.Level, req.Reason, req.CorrectiveAction, req.IncidentNumber, req.ExpiresAfterLoads);
    action.IssuedBy = "Management override";
    store.Log(s, "safety", $"OVERRIDE: {action.Number} {action.Level} issued manually: {action.Reason}", action.Number);
    return new { action, snapshot = Snapshot(s) };
})));

app.MapPost("/api/discipline/reinstate", (NoteRequest req) => Results.Ok(store.Mutate(s =>
{
    SafetyService.Reinstate(s, req.Notes ?? "");
    store.Log(s, "safety", $"Driver reinstated: {req.Notes}");
    return Snapshot(s);
})));

// ---------------------------------------------------------------- payroll & money

// Payday is Friday and a job change settles up — there is no "run one now". Kept as an endpoint so an
// older UI gets a clear answer rather than a 404.
app.MapPost("/api/settlements/run", (NoteRequest _) =>
    Results.BadRequest(new { error = "Settlements run themselves. Payday is Friday, and changing employer settles the old one first." }));

app.MapPost("/api/settlements/legacy-run", (NoteRequest req) => Results.Ok(store.Mutate(s =>
{
    var settlement = PayEngine.RunSettlement(s, req.Notes);
    store.Log(s, "pay", $"{settlement.Number} issued — gross {Units.Money(settlement.Gross)} over {settlement.TripNumbers.Count} trip(s).", settlement.Number);
    return new { settlement, snapshot = Snapshot(s) };
})));

app.MapGet("/api/finance", () => Results.Ok(LedgerService.Summary(store.State)));

app.MapGet("/api/finance/position", () => Results.Ok(LedgerService.Position(store.State)));

// Setting the balance from the Finances tab, where the mismatch warning actually appears. Kept apart
// from /api/status so reporting a number here does not count as confirming the whole status report.
app.MapPost("/api/finance/balance", (BalanceRequest req) => Results.Ok(store.Mutate(s =>
{
    if (req.Balance == null)
    {
        // Explicitly forgetting it — back to "never reported" rather than a reported zero.
        s.Status.AtsBankBalance = 0;
        s.Status.AtsBalanceGameTime = "";
        store.Log(s, "ledger", "ATS bank balance cleared — treated as unreported.");
        return Snapshot(s);
    }

    s.Status.AtsBankBalance = req.Balance.Value;
    s.Status.AtsBalanceGameTime = string.IsNullOrWhiteSpace(req.GameTime) ? s.Status.GameTime : req.GameTime;
    store.Log(s, "ledger", $"ATS bank balance reported: {Units.Money(req.Balance.Value)}.");
    return Snapshot(s);
})));

// There is no true-up endpoint any more. The carrier's bank is not the driver's to square, and the app
// cannot see the transactions behind it — only the balance. Reporting the balance on /status is all the
// app needs, and it is used where it is actually useful: once, when the company is deciding whether it
// can afford something.

app.MapPost("/api/finance/entry", (LedgerEntry e) => Results.Ok(store.Mutate(s =>
{
    var posted = LedgerService.Post(s, e.AccountKey, e.Amount, e.Category, e.Memo, e.TripNumber);
    store.Log(s, "ledger", $"{posted.Category} {Units.Money(posted.Amount)} — {posted.Memo}");
    return new { entry = posted, snapshot = Snapshot(s) };
})));

app.MapGet("/api/ledger", (int? take) =>
{
    var s = store.State;
    return Results.Ok(s.Ledger.Take(take ?? 250).Select(e => new
    {
        e.GameTime, e.Category, e.Memo, e.TripNumber, e.Amount, e.IsAdjustment, e.PostedUtc,
        AccountName = s.Accounts.FirstOrDefault(a => a.Key == e.AccountKey)?.Name ?? e.AccountKey
    }).ToList());
});

app.MapGet("/api/finance/reconcile", () => Results.Ok(LedgerService.Reconcile(store.State)));

app.MapPost("/api/finance/reconcile/apply", (ReconcileRequest req) => Results.Ok(store.Mutate(s =>
{
    if (req.FixUnsettledPay.HasValue) s.Driver.UnsettledPay = req.FixUnsettledPay.Value;
    if (req.FixFreightCounter.HasValue) s.Counters.Freight = req.FixFreightCounter.Value;
    if (!string.IsNullOrWhiteSpace(req.Account) && req.Amount != 0)
        LedgerService.ApplyReconciliation(s, req.Account, req.Amount, req.Memo);
    store.Log(s, "ledger", $"Reconciliation applied: {req.Memo}");
    return new { reconciliation = LedgerService.Reconcile(s), snapshot = Snapshot(s) };
})));

// ---------------------------------------------------------------- career

app.MapGet("/api/career", () => Results.Ok(CareerService.Review(store.State)));

/// Marking the arrival briefing read. It stays on the Career tab until this is called, so missing the
/// modal is not the same as losing what it said.
app.MapPost("/api/career/arrival-read", () => Results.Ok(store.Mutate(s =>
{
    s.Driver.LastArrivalBriefRead = true;
    return Snapshot(s);
})));

app.MapPost("/api/career/clear-probation", (CareerActionRequest req) => Results.Ok(store.Mutate(s =>
{
    var message = CareerService.ClearProbation(s, req.Force, req.Note ?? "");
    store.Log(s, "career", message);
    return new { message, snapshot = Snapshot(s) };
})));

app.MapPost("/api/career/promote", (CareerActionRequest req) => Results.Ok(store.Mutate(s =>
{
    var message = CareerService.Promote(s, req.Rank, req.Note ?? "", req.Force);
    store.Log(s, "career", message);
    return new { message, snapshot = Snapshot(s) };
})));

// The driver asking to go home. Answered when the next load closes out, not now.
app.MapPost("/api/career/request-home", (AskHomeRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var r = Requests.SubmitHomeRequest(s, req.Reason ?? "");
    store.Log(s, "career", $"{r.Number}: home time requested after {r.DaysOutAtRequest:0.#} days out.", r.Number);
    return new { snapshot = Snapshot(s), request = r,
                 message = "Request is in. I will give you an answer when you close your next load out." };
})));

// Asking to be re-rigged onto a different trailer type. Off probation only.
app.MapPost("/api/career/request-trailer", (AskTrailerRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var r = Requests.SubmitTrailerRequest(s, req.TrailerType);
    store.Log(s, "career", $"{r.Number}: requested {r.RequestedType}.", r.Number);
    return new { snapshot = Snapshot(s), request = r,
                 message = $"Asked operations for {r.RequestedType.ToLowerInvariant()}. Answer comes with your next close-out." };
})));

// Recording a licence endorsement. The player telling the app about their own CDL.
app.MapPost("/api/career/endorsement", (EndorsementRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var message = Endorsements.Record(s, req.Kind, req.Has, req.GameTime ?? "");
    store.Log(s, "career", message);
    return new { snapshot = Snapshot(s), message };
})));

// The driver telling us what they have levelled up in the game. Nothing here is ever inferred — these
// numbers live in ATS where only the player can read them.
app.MapPost("/api/career/skills", (SkillsRequest req) => Results.Ok(store.Mutate(s =>
{
    static int Clamp(int? v, int now) => v is null ? now : Math.Clamp(v.Value, 0, DriverSkills.Max);

    var sk = s.Driver.Skills;
    var before = $"{sk.LongDistance}/{sk.HighValue}/{sk.Fragile}/{sk.JustInTime}";
    sk.LongDistance = Clamp(req.LongDistance, sk.LongDistance);
    sk.HighValue = Clamp(req.HighValue, sk.HighValue);
    sk.Fragile = Clamp(req.Fragile, sk.Fragile);
    sk.JustInTime = Clamp(req.JustInTime, sk.JustInTime);

    store.Log(s, "career", $"Skills updated: Long Distance {sk.LongDistance}, High Value {sk.HighValue}, " +
                           $"Fragile {sk.Fragile}, Just in Time {sk.JustInTime} (was {before}).");
    return Snapshot(s);
})));

// Taking the truck a Master Driver has earned. A choice, not an assignment — the app cannot buy anything
// in ATS, so what it raises is the usual equipment order.
app.MapPost("/api/career/showcase", (ShowcaseRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    if (!s.Driver.ShowcaseOffered || s.Driver.ShowcaseTaken)
        throw new InvalidOperationException("There is no truck on offer.");
    if (req.Index is null) throw new InvalidOperationException("Pick one.");

    var pick = Seed.ShowcaseChoice(s, req.Index.Value)
               ?? throw new InvalidOperationException("That is not one of the trucks on offer.");

    var yard = HomeTime.HomeTerminal(s);
    var label = yard != null ? DispatchEngine.Place(yard.City, yard.State) : "your home yard";

    var order = EquipmentService.IssuePurchasedUpgrade(s,
        $"{s.Driver.RankTitle} award — {s.Driver.Name} picked their truck.",
        label, yard?.Id ?? "", s.Driver.Name,
        s.Driver.AssignedTruckUnit, pick.Label);

    // The truck being stepped out of does not evaporate — it either goes down the list or it is sold.
    var stepping = DispatchEngine.AssignedTruck(s);
    var cascade = stepping == null ? null : EquipmentService.CascadeOldTruck(s, stepping);
    if (cascade != null && order != null) order.Instruction += " " + cascade;

    s.Driver.ShowcaseTaken = true;
    s.Driver.ShowcaseOffered = false;

    store.Log(s, "career", $"{s.Driver.RankTitle} award taken: {pick.Label}.", order?.Number ?? "");
    return new { order, picked = pick.Label, snapshot = Snapshot(s) };
})));

// What the driver wants to be running. Read live by load scoring, so it takes effect on the next board.
app.MapPost("/api/career/trip-length", (TripLengthRequest req) => Results.Ok(store.Mutate(s =>
{
    var pref = (req.Preference ?? "").Trim().ToLowerInvariant();
    if (pref is not ("short" or "medium" or "long" or "otr"))
        throw new InvalidOperationException("Trip length is short, medium, long or otr.");

    // Before the carrier's own gate, because this one is not about what they would sign. A driver on
    // probation is being measured against targets derived from this very setting, and changing it
    // moved the targets — see Probation.RefuseTermChange for the arithmetic.
    Probation.RefuseTermChange(s, "trip length");

    // Your employer decides what you run, the same as they did at hire — see the home-time endpoint for
    // why this is a refusal rather than a quiet substitution. A regional carrier has no long board to
    // put you on, and a big one holds its regional seats for drivers who have earned them, so this
    // opens up on its own as the years go in rather than by asking again.
    if (Carriers.Exists(s.Company.Code))
    {
        var (offered, note, _) = Carriers.TripLengthOffer(
            Carriers.SizeOf(s.Company.Code), Carriers.CreditedExperienceFor(s));
        if (offered.Count > 0 && !offered.Contains(pref, StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{s.Company.Name} does not run you {pref}. {note}");
    }

    s.Application ??= new DriverApplication();
    s.Application.PreferredTripLength = pref;

    // Probation asks for loads and miles in the shape the driver actually runs — many short deliveries
    // or fewer long ones — so changing the shape has to move the bar with it. Otherwise a driver who
    // switches to local work mid-period is held to an over-the-road mileage they are no longer running,
    // which is the app punishing them for a choice it offered.
    ProbationPlanner.Retarget(s);

    store.Log(s, "career", $"Trip-length preference changed to {pref}. Dispatch will weigh the board on it " +
                           "from the next load" +
                           (Probation.IsOn(s)
                               ? $", and your probation targets move with it — now {s.Driver.Probation.RequiredLoads} " +
                                 $"load(s) and {Units.Distance(s.Driver.Probation.RequiredMiles)}."
                               : "."));
    return Snapshot(s);
})));

app.MapPost("/api/career/home-time", (HomeTimeArrangementRequest req) => Results.Ok(store.Mutate(s =>
{
    var days = HomeTime.DaysFor(req.Preference);
    if (days <= 0 && !string.Equals(req.Preference, "none", StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("That is not a home-time arrangement I recognise.");

    Probation.RefuseTermChange(s, "home-time arrangement");

    // EU: a term of a salaried contract, changed only when it comes up for renegotiation, and only to a tour
    // the law allows.
    var eu = EuHomeContract.Applies(s);
    if (eu && !EuHomeContract.IsOption(req.Preference))
        throw new InvalidOperationException("On a European contract the tour is two, three or four weeks out.");
    EuHomeContract.RefuseChange(s);

    // Your employer has to agree to it, the same as they did at hire.
    //
    // Refused rather than quietly downgraded, because this one is a deliberate act: the driver is on
    // this screen changing their arrangement, and silently giving them something other than what they
    // pressed is worse than saying no. The hire path downgrades instead, because there the driver is
    // choosing a CARRIER and the arrangement is a preference attached to the application.
    //
    // Without this the gate at hire is decoration — take the job that will not sign weekly, then set
    // weekly from the career tab a minute later.
    //
    // Only a carrier we actually have a spec for. StandingFor returns zeroes for a code it does not
    // recognise — which is every generated carrier — and zero stars reads as "monthly at best", so an
    // invented outfit was refusing every arrangement shorter than a month. A carrier with no published
    // standing has nothing to hold the driver to.
    if (Carriers.Exists(s.Company.Code))
    {
        var (offered, note) = Carriers.HomeTimeOffer(s, Carriers.StandingFor(s.Company.Code).HomeTime);
        if (offered.Count > 0
            && !offered.Contains(req.Preference ?? "", StringComparer.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"{s.Company.Name} will not sign that. {note} It was on their card when you took the job — " +
                "a carrier that runs you home more often is a different job, not a different setting.");
    }

    s.Application ??= new DriverApplication();
    s.Application.HomeTimePreference = req.Preference;
    s.Driver.HomeTimeIntervalDays = days;
    if (string.IsNullOrWhiteSpace(s.Driver.LastHomeGameTime))
        s.Driver.LastHomeGameTime = string.IsNullOrWhiteSpace(s.Driver.HiredGameDate) ? s.Status.GameTime : s.Driver.HiredGameDate;

    if (eu)
    {
        EuHomeContract.Renewed(s);
        store.Log(s, "career", $"Home-time agreement renegotiated: {HomeTime.LabelFor(req.Preference)}, " +
                               $"{EuHomeContract.DaysOff(s)} days at home. It stands for a year.");
        return Snapshot(s);
    }

    store.Log(s, "career", $"Home-time arrangement changed to {HomeTime.LabelFor(req.Preference)}.");
    return Snapshot(s);
})));

/// EU: the renegotiation is on the table and the driver keeps the agreement they have. It stands another year.
app.MapPost("/api/career/home-time/keep", () => Results.Ok(store.Mutate(s =>
{
    if (!EuHomeContract.Applies(s) || !s.Driver.HomeContractRenewalOpen)
        throw new InvalidOperationException("There is no home-time agreement up for renegotiation.");
    EuHomeContract.Renewed(s);
    store.Log(s, "career", $"Home-time agreement kept: {HomeTime.LabelFor(s.Application?.HomeTimePreference)}, " +
                           $"{EuHomeContract.DaysOff(s)} days at home. It stands for a year.");
    return Snapshot(s);
})));

app.MapPost("/api/settings/facility-time", (FacilityTimeRequest req) => Results.Ok(store.Mutate(s =>
{
    FacilityLearning.SetManual(s, req.TrailerType, req.LoadingHours, req.UnloadingHours, req.Manual);
    return Snapshot(s);
})));

/// Mod archives we can find, so nobody has to go hunting through folders for one.
///
/// Steam keeps workshop mods under app 270880, and people put games on a second drive — so the Steam
/// libraries are read out of libraryfolders.vdf rather than assumed to be under Program Files.
app.MapGet("/api/mod/scan", () => Results.Ok(new
{
    candidates = ModCompanyNames.Scan(),
    current = store.State.Settings.CompanyNameModPath,
    known = store.State.Settings.ModCompanyNames.Count,
}));

/// Reading the company names out of one.
///
/// Only def/company is touched — a few hundred kilobytes of text out of a file that is mostly models.
/// A mod that cannot be opened says so and changes nothing: the stock names still work, and failing to
/// a wrong name silently is the one outcome worth engineering against.
app.MapPost("/api/mod/read", (ModReadRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var reading = ModCompanyNames.Read(req.Path ?? "");
    if (!reading.Ok) return new { reading, message = reading.Error, snapshot = Snapshot(s) };

    s.Settings.ModCompanyNames = reading.Names;
    s.Settings.CompanyNameModPath = req.Path ?? "";
    s.Settings.RenamesCompanies = "yes";

    var said = $"Read {reading.Names.Count} company name(s) out of your mod, off {reading.Definitions} " +
               "definitions. Dedicated accounts will use what your game calls them.";
    store.Log(s, "system", said);
    return new { reading, message = said, snapshot = Snapshot(s) };
})));

/// The dedicated accounts this driver could be put on, and why they cannot be if they cannot.
///
/// Filtered by the map they have driven and the divisions their carrier hauls. An empty list is a real
/// answer — an account with a company they can never reach would produce no freight at all.
app.MapGet("/api/career/dedicated/offers", () => Results.Ok(new
{
    blocked = DropHook.DedicatedBlockedBecause(store.State),
    offers = Dedicated.Offers(store.State),
    renamesCompanies = store.State.Settings.RenamesCompanies,
    reachedStates = AtsCompanies.ReachedStates(store.State).OrderBy(x => x).ToList(),
}));

/// Putting the driver on one of those accounts.
///
/// `AsTheGameCallsIt` is what a renaming mod shows for the company. Asked at exactly this moment and
/// nowhere else — it is the only time a company name has to match what the player is reading off job
/// listings, and nobody running ordinary freight should be asked about a mod.
app.MapPost("/api/career/dedicated/assign", (AssignAccountRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    if (DropHook.DedicatedBlockedBecause(s) is { } no) throw new InvalidOperationException(no);

    if (req.RenamesCompanies is "yes" or "no") s.Settings.RenamesCompanies = req.RenamesCompanies;

    var message = Dedicated.AssignAccount(s, req.Company, req.AsTheGameCallsIt);

    // Putting somebody on the account also puts them on the arrangement — through an equipment order,
    // like every other change of trailer. The app cannot hook anything in ATS, so the driver reports to
    // the yard and swaps, and nothing on the books moves until they say it happened.
    DropHook.Ensure(s);
    var order = EquipmentService.IssueTrailerReassignment(s, DropHook.TrailerType,
        $"Dedicated drop and hook — {s.Driver.DedicatedAccount}.");
    if (order != null)
        message += $" {order.Number} raised: report to the yard, drop what you are pulling and go " +
                   "freight-market from there.";

    store.Log(s, "career", message);
    return new { message, order, snapshot = Snapshot(s) };
})));

/// Giving up a trailer the driver asked for and going back on the roster.
app.MapPost("/api/career/trailer-arrangement/release", () => Results.Ok(store.Mutate<object>(s =>
{
    var message = Requests.ReleaseTrailerArrangement(s);
    store.Log(s, "career", message);
    return new { message, snapshot = Snapshot(s) };
})));

/// <summary>Puts in for a dedicated account, and gets an answer on the record.</summary>
app.MapPost("/api/career/dedicated/request", () => Results.Ok(store.Mutate<object>(s =>
{
    var req = Dedicated.Submit(s);
    // Answered on the spot. There is nothing for operations to go away and find out — the record it is
    // judging is already in front of it, and a pause would be theatre rather than deliberation.
    var answered = Dedicated.Answer(s) ?? req;
    store.Log(s, "career",
        $"{answered.Number} — asked for a dedicated account. {answered.Status}: {answered.Answer}");
    return new { request = answered, snapshot = Snapshot(s) };
})));

app.MapPost("/api/career/dedicated", (DedicatedRequest req) => Results.Ok(store.Mutate<object>(s =>
{
    var message = Dedicated.SetAccount(s, req.OnDedicated, req.Account ?? "");
    store.Log(s, "career", message);
    return new { snapshot = Snapshot(s), message };
})));

// ---------------------------------------------------------------- AI

app.MapGet("/api/ai/status", () => Results.Ok(new
{
    configured = AiService.Configured(store.State.Settings),
    model = store.State.Settings.AnthropicModel,
    hasKey = !string.IsNullOrWhiteSpace(store.State.Settings.AnthropicApiKey)
}));

// ---------------------------------------------------------------- markets

app.MapGet("/api/markets", (string? state, bool? resetOnly, string? q) =>
{
    var list = Markets.Effective(store.State).AsEnumerable();
    if (!string.IsNullOrWhiteSpace(state)) list = list.Where(c => c.State.Equals(state, StringComparison.OrdinalIgnoreCase));
    if (resetOnly == true) list = list.Where(c => c.ResetFriendly);
    if (!string.IsNullOrWhiteSpace(q)) list = list.Where(c => c.City.Contains(q, StringComparison.OrdinalIgnoreCase));
    return Results.Ok(list.Take(500).ToList());
});

app.MapPost("/api/markets", (MarketCity c) => Results.Ok(store.Mutate(s =>
{
    s.MarketExtras.RemoveAll(x => x.City.Equals(c.City, StringComparison.OrdinalIgnoreCase)
                                  && x.State.Equals(c.State, StringComparison.OrdinalIgnoreCase));
    c.State = Ets2Data.Region(s, c.State);
    c.Source = "Custom";
    s.MarketExtras.Add(c);
    return c;
})));

// ---------------------------------------------------------------- backup / data

app.MapGet("/api/backups", () => Results.Ok(new
{
    dataDir = store.DataDirectory,
    stateFile = store.StateFile,
    files = store.ListBackups(),
    // The build that last wrote this career, so an update can be told apart from a fresh file.
    careerVersion = store.State.AppVersion,
    appVersion = Build.Version,
    // Careers left behind by an older copy of the app, so an update never looks like a lost save.
    otherCareers = store.OtherCareerFiles()
}));
app.MapPost("/api/data/adopt", (AdoptRequest r) =>
{
    store.AdoptFile(r.Path);
    return Results.Ok(Snapshot());
});

// ---------------------------------------------------------------- careers
//
// More than one career, switched from inside the app. The one being played stays at career.json and the
// idle ones sit in data/careers, so nothing here changes where a live career lives — see StateStore.
//
// Every one of these returns a full snapshot, because switching career changes literally every screen
// and a partial answer would leave the browser showing one career's numbers under another's name.

app.MapGet("/api/careers", () => Results.Ok(new { careers = store.ListCareers() }));

// Switch first, then list. An anonymous object initialises its members in source order, so listing on
// the same line as the switch listed the careers as they were BEFORE it — the browser got the new
// career's numbers under the old career's name, which is the one thing a switcher must never do.
app.MapPost("/api/careers/switch", (CareerSwitchRequest r) =>
{
    var switched = Snapshot(store.SwitchTo(r.Slug));
    return Results.Ok(new { careers = store.ListCareers(), snapshot = switched });
});

// Same ordering trap as the switch above: create, then list.
app.MapPost("/api/careers/new", (CareerNewRequest r) =>
{
    var created = Snapshot(store.CreateCareer(r.Name, r.InheritSettings ?? true, r.Game));
    return Results.Ok(new { careers = store.ListCareers(), snapshot = created });
});

app.MapPost("/api/careers/rename", (CareerRenameRequest r) =>
{
    store.RenameCareer(r.Slug, r.Name);
    return Results.Ok(new { careers = store.ListCareers(), snapshot = Snapshot() });
});

// Typed confirmation, like the reset. This is the only button in the app that throws a career away, and
// a mis-click on a list of similar-looking names is exactly how somebody loses the wrong one.
app.MapPost("/api/careers/delete", (CareerDeleteRequest r) =>
{
    if (r.Confirm != "DELETE")
        return Results.BadRequest(new { error = "Type DELETE to confirm. A copy is kept in backups either way." });
    var kept = store.DeleteCareer(r.Slug);
    return Results.Ok(new { keptAt = kept, careers = store.ListCareers(), snapshot = Snapshot() });
});
app.MapPost("/api/backups/snapshot", (NoteRequest r) => Results.Ok(new { path = store.Snapshot(r.Notes ?? "manual") }));
app.MapPost("/api/backups/restore", (RestoreRequest r) => { store.RestoreBackup(r.File); return Results.Ok(Snapshot()); });
app.MapGet("/api/export", () => Results.Text(store.ExportJson(), "application/json"));
app.MapPost("/api/import", async (HttpRequest http) =>
{
    using var reader = new StreamReader(http.Body);
    store.ImportJson(await reader.ReadToEndAsync());
    return Results.Ok(Snapshot());
});
app.MapPost("/api/reset", (ResetRequest r) =>
{
    if (r.Confirm != "RESET") return Results.BadRequest(new { error = "Type RESET to confirm. A snapshot is taken first either way." });
    // Settings describe the install, not the career — they survive unless explicitly wiped.
    store.ResetAll(keepSettings: r.ResetSettings != true);
    return Results.Ok(Snapshot());
});

app.MapGet("/api/events", (int? take) => Results.Ok(store.State.Events.Take(take ?? 200).ToList()));

// ---------------------------------------------------------------- run

var url = $"http://127.0.0.1:{port}/";
Console.WriteLine();
Console.WriteLine($"  TruckSim Dispatcher {Build.Display}");
Console.WriteLine("  ===================================");
Console.WriteLine($"  Console:   {url}");
Console.WriteLine($"  Data file: {store.StateFile}");
Console.WriteLine($"  Backups:   {Path.Combine(store.DataDirectory, "backups")}");
Console.WriteLine();
Console.WriteLine("  Leave this window open while you play. Press Ctrl+C to shut down.");
Console.WriteLine();

if (openBrowser)
{
    try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
    catch { Console.WriteLine($"  Could not open a browser automatically — open {url} yourself."); }
}

app.Run();

// ---------------------------------------------------------------- helpers

object Snapshot(AppState? given = null)
{
    var s = given ?? store.State;
    var truck = DispatchEngine.AssignedTruck(s);
    var trailer = DispatchEngine.AssignedTrailer(s);

    // Never send the API key to the browser.
    var safeSettings = JsonSerializer.Deserialize<AppSettings>(
        JsonSerializer.Serialize(s.Settings, StateStore.Json), StateStore.Json)!;
    safeSettings.AnthropicApiKey = string.IsNullOrWhiteSpace(s.Settings.AnthropicApiKey) ? "" : "********";

    return new
    {
        version = Build.Version,
        versionDisplay = Build.Display,
        onboarded = s.Onboarded,
        // What this career is called, for the header. The snapshot is a shaped object rather than the
        // raw state, so a new field on AppState does not reach the browser until it is named here —
        // which is how the switcher came to show the carrier's name over a career the player had
        // called something else.
        careerName = s.CareerName,
        // Which game this career is played in. Named here for the same reason as the career name: a new
        // field on AppState does not reach the browser until the snapshot says so. See GameProfile.
        game = new
        {
            id = GameProfile.For(s).Id, name = GameProfile.For(s).Name, shortName = GameProfile.For(s).ShortName,
            // For the help text that names folders: where mods and saves live for this game.
            steamAppId = GameProfile.For(s).SteamAppId, folder = GameProfile.For(s).GameFolder,
            // Fixed once hired; the application offers the choice until then.
            canChoose = !s.Onboarded,
        },
        // How figures are shown and typed, so the browser converts at its edges the same way. See Units.
        units = Units.View(s),
        // The terms your employer sets, so the Career tab can show what is actually on offer instead of
        // a free dropdown the endpoint then refuses. Reported from play: both pickers still read as the
        // driver's choice after the carrier became the one who decides.
        terms = new
        {
            homeTimeOffered = Carriers.Exists(s.Company.Code)
                ? Carriers.HomeTimeOffer(s, Carriers.StandingFor(s.Company.Code).HomeTime).Keys
                : HomeTime.OptionsFor(s).Select(o => o.Key).ToList(),
            homeTimeNote = Carriers.Exists(s.Company.Code)
                ? Carriers.HomeTimeOffer(s, Carriers.StandingFor(s.Company.Code).HomeTime).Note : "",
            tripLengthsOffered = Carriers.Exists(s.Company.Code)
                ? Carriers.TripLengthOffer(Carriers.SizeOf(s.Company.Code),
                    Carriers.CreditedExperienceFor(s)).Keys
                : new List<string> { "short", "medium", "long", "otr" },
            tripLengthNote = Carriers.Exists(s.Company.Code)
                ? Carriers.TripLengthOffer(Carriers.SizeOf(s.Company.Code),
                    Carriers.CreditedExperienceFor(s)).Note : "",
            limitsSpeed = Carriers.LimitsSpeed(s.Company.Code),
        },
        // Diagnostic: the shape this career file is in. 2 means day numbers match the game.
        schemaVersion = s.SchemaVersion,
        company = s.Company,
        driver = s.Driver,
        application = s.Application,
        settings = safeSettings,
        status = s.Status,
        hos = s.Hos,          // driver-reported clocks; views.hos is the derived projection
        trucks = s.Trucks,
        trailers = s.Trailers,
        trips = s.Trips.Take(120).ToList(),
        board = s.Board,
        settlements = s.Settlements,
        incidents = s.Incidents,
        discipline = s.Discipline,
        workOrders = s.WorkOrders,
        // Restart history, so a driver can see what they sat and when — including the ones that were
        // stood down because the cycle came back without needing them.
        restartOrders = s.RestartOrders,
        counters = s.Counters,
        discovered = s.Discovered,
        // The wider search for freight, where one is running from here. See LoadSearch.
        search = LoadSearch.View(s),
        events = s.Events.Take(80).ToList(),
        views = new
        {
            garageOpportunities = DiscoveryService.GarageOpportunityView(s),
            // Everywhere the truck has been, with what can be done about a yard there. The opportunity
            // list above is a hard-filtered subset and used to carry this heading, which made a career
            // with a dozen cities look like it had lost nine of them.
            reached = DiscoveryService.ReachedView(s),
            networkSummary = DiscoveryService.NetworkSummary(s),
            unacknowledged = SafetyService.Unacknowledged(s),
            facilityTimes = FacilityLearning.View(s),
            // How long getting to the shipper takes, learned from the driver's own pickups.
            pickupLearning = PickupLearning.View(s),
            // Road miles between places as actually driven, off the odometer.
            roadLegs = RoadLearning.View(s),
            // Empty moves worth offering when the board is rejected and home time is close: the run
            // to the yard, and markets on the way worth pulling a board from. Miles included, so the
            // driver never types a distance the app already knows.
            repositionOffers = HomeTime.RepositionOffers(s),
            payroll = new
            {
                // ETS2 is salaried: the month, the allowance and how the rate becomes a salary, so every
                // place the browser shows a rate can show the salary instead. Null on a per-mile career.
                salary = PayEngine.IsSalary(s) ? new
                {
                    monthly = PayEngine.MonthlySalary(s),
                    milesPerMonth = PayEngine.SalaryMilesPerMonth,
                    dailyAllowance = PayEngine.DailyAllowance(s),
                    periodDays = PayEngine.SalaryPeriodDays,
                    detentionPaid = s.Settings.SalaryDetentionPay,
                } : null,
                nextPaydayDay = PayEngine.NextPayday(s).Day,
                daysToPayday = PayEngine.NextPayday(s).DaysAway,
                s.Driver.UnsettledPay,
                healthPremium = s.Settings.HealthPremiumPerPeriod,
                stateCode = (HomeTime.HomeTerminal(s)?.State ?? s.Company.TerminalState ?? "").ToUpperInvariant(),
                stateRate = PayrollTax.StateRate(HomeTime.HomeTerminal(s)?.State ?? s.Company.TerminalState),
                ytdGross = PayrollTax.YtdGross(s),
                // The tax year the driver is actually in, and every W-2 closed off behind it.
                taxYear = W2Service.Standing(s),
                daysInYear = W2Service.DaysInYear,
                w2s = s.W2s
            },
            // The arrangement, when the driver is on it: which ATS market to pull from, and whether it
            // is tied to one account.
            dropHook = new
            {
                on = DropHook.Active(s),
                dedicated = DropHook.DedicatedActive(s),
                instruction = DropHook.Active(s) ? DropHook.Instruction(s) : "",
                premiumCpm = s.Driver.Pay.DedicatedDropHookCpm,
                dedicatedBlocked = DropHook.DedicatedBlockedBecause(s),
                rankAllows = DropHook.RankAllowsDedicated(s),
            },

            // A trailer the driver asked for is theirs until they ask to come off it.
            trailerArrangement = new
            {
                byRequest = s.Driver.TrailerByRequest,
                type = DispatchEngine.AssignedTrailer(s)?.Type ?? "",
            },

            // How long they have been on this box and what that does to the odds of being moved off it.
            // The chance used to be flat and invisible; a rising one nobody can see is the same thing.
            trailerTenure = HomeTime.TenureView(s),

            dedicated = new
            {
                carrierRuns = Dedicated.CarrierRunsDedicated(s),
                s.Driver.OnDedicated,
                s.Driver.DedicatedAccount,
                s.Driver.OffAccountLoads,
                awaitingAccount = Dedicated.AwaitingAccount(s),
                onAccountCount = Dedicated.Active(s) ? s.Board.Count(b => Dedicated.IsOnAccount(s, b)) : 0,
                note = Dedicated.BoardNote(s),
                // Whether they may ask at all, and where their ask stands. Going on an account is
                // operations' call — see Dedicated.BlockedBecause.
                blocked = Dedicated.BlockedBecause(s),
                mayAsk = Dedicated.BlockedBecause(s) == null && !s.Driver.OnDedicated
                         && Dedicated.OpenRequest(s) == null && Dedicated.Approved(s) == null,
                openRequest = Dedicated.OpenRequest(s),
                approved = Dedicated.Approved(s),
                lastAnswer = s.DedicatedAccountRequests.FirstOrDefault(r => r.Status != "Open"),
                requiredLoads = Dedicated.RequiredLoadsHere,
                requiredOnTimePct = Dedicated.RequiredOnTimePct,
                allowedFaults = Dedicated.AllowedFaults,
            },
            // Which incidents still bar the driver from carriers, and how close each is to clearing.
            faultStanding = s.Incidents
                .Where(i => i.FaultAttribution == "Driver" && i.Preventable)
                .Select(i => new
                {
                    i.Number, i.Kind, i.Severity, i.GameTime, i.Description,
                    forgiven = !string.IsNullOrWhiteSpace(i.ForgivenGameTime),
                    i.ForgivenReason,
                    i.AgesOffAfterLoads,
                    loadsToClear = SafetyService.LoadsToAgeOff(s, i),
                    counting = SafetyService.CountingFaults(s).Any(x => x.Number == i.Number)
                }).ToList(),
            countingFaults = SafetyService.CountingFaults(s).Count,
            homeTime = HomeTime.Status(s),
            // Standing notice that a periodic review is coming, so a driver who is not at the yard still
            // knows it is waiting for them. The popup covers the moment it happens; this covers before.
            reviewNotice = PeriodicReview.Notice(s),
            // Where the driver stands after being let go: which carriers will have them, and what the
            // run back to the ordinary market still needs.
            // Steps for a tractor that is finished, so they are in front of the driver rather than behind
            // a shop estimate nobody thinks to ask for.
            writeOff = TotalLoss.Pending(s) is { } wreck
                ? new { unit = wreck.Ref, damagePct = wreck.DamagePct, steps = TotalLoss.Steps(s, wreck) }
                : null,
            careerOver = s.Driver.CareerOver
                ? new { over = true, reason = s.Driver.CareerOverReason, at = s.Driver.CareerOverGameTime }
                : null,
            secondChance = new
            {
                applies = Carriers.NeedsSecondChance(s),
                terminatedFor = s.Driver.TerminationReason,
                progress = Redemption.Assess(s),
            },
            periodicReviews = s.PeriodicReviews.Take(10).ToList(),
            // EU: the contract — days at home by rank and tour, and when it is next renegotiated.
            euHomeContract = EuHomeContract.View(s),
            homeTimeOptions = HomeTime.OptionsFor(s).Select(o => new { key = o.Key, label = o.Label, days = o.Days, note = o.Note }).ToList(),
            backdrop = Backdrop(s),
            hos = HosEngine.Describe(s, truck),
            // Recap versus the 34, weighed for them. The decision drivers get wrong most often.
            // Recap is the US 70-hour cycle's; an ETS2 week resets on Monday, so there is none to show.
            recap = Restart.IsEu(s) ? null : Recap.Assess(s),
            // The restart on order, if any, plus where the app would send them.
            restart = Restart.Open(s) is { } ro
                ? new { order = (RestartOrder?)ro, instructions = Restart.Instructions(s, ro), needed = true }
                : Restart.Needed(s)
                    ? new { order = (RestartOrder?)null, instructions = new List<string>(), needed = true }
                    : null,
            // The driver's own rest: a daily one on order or running, the rests they can say they are taking, and a
            // jump in the clock that may have been one.
            rest = new
            {
                daily = Restart.OpenDaily(s) is { } dr ? new { order = dr, instructions = Restart.Instructions(s, dr) } : null,
                choices = Restart.Choices(s),
                gap = GameClock.TryParse(s.Status.RestGapFrom) is { } gf && GameClock.TryParse(s.Status.RestGapTo) is { } gt
                    ? new { from = s.Status.RestGapFrom, to = s.Status.RestGapTo, hours = Math.Round((gt - gf).TotalHours, 2) }
                    : null,
            },
            // Out of window on a customer's property: legal, not their fault, and they cannot move.
            stranded = Stranded.Assess(s),
            finance = LedgerService.Summary(s),
            career = CareerService.Review(s),
            // Things the driver has asked for, what they hold, and where probation stands.
            requests = new
            {
                home = Requests.OpenHomeRequest(s),
                trailer = Requests.OpenTrailerRequest(s),
                trailerTypes = Requests.RequestableTrailerTypes(s),
                canRequestTrailer = s.Driver.Rank != "probationary",
                recentHome = s.HomeTimeRequests.Take(4).ToList(),
                recentTrailer = s.TrailerTypeRequests.Take(4).ToList()
            },
            endorsements = new
            {
                held = Endorsements.Held(s),
                all = Endorsements.All
                    .Select(e => new { key = e.Key, label = e.Label, covers = e.Covers, examples = e.Examples })
                    .ToList(),
                // A career migrated off the old CDL model has hazmat on file but no classes chosen.
                needsChoosing = Endorsements.NeedsClassesChosen(s)
            },
            // What the current rung actually allows, and what the last change to it meant. A promotion
            // that announces a pay rate and nothing else leaves the driver to discover the rest by
            // bumping into it.
            rank = new
            {
                title = s.Driver.RankTitle,
                privileges = CareerService.Privileges(s),
                refusalsPerWeek = Rejections.WeeklyAllowance(s.Driver.Rank),
                lastChange = s.Driver.LastRankBriefing,
            },
            probation = new
            {
                on = Probation.IsOn(s),
                // The period, and when the verdict lands. A driver on no fixed home-time arrangement has
                // to know to ask for one or the review never happens at all.
                daysLeft = ProbationPlanner.DaysLeft(s),
                endsOn = ProbationPlanner.EndsOn(s) is { } e ? GameClock.Format(e) : "",
                reviewDue = ProbationPlanner.ReviewDue(s),
                notice = ProbationPlanner.Notice(s) ?? "",
                attempt = s.Driver.Probation.Attempt,
                durationDays = s.Driver.Probation.DurationDays,
                // Kept apart from the total so the screen can say "ninety plus thirty" rather than "a
                // hundred and twenty", which reads as a period nobody agreed to.
                extendedDays = s.Driver.Probation.ExtendedDays,
                workDone = ProbationPlanner.WorkDone(s).Shortfall,
                standing = Probation.Standing(s),
                // What is actually in force, not the constant. Your own arrangement stands while the
                // period is being served; the fortnight only applies once it is up and the company needs
                // you in for the review that closes it.
                intervalDays = Probation.EffectiveIntervalDays(s),
                passesNeeded = Probation.PassesFor(s),
                passesInARow = Probation.ConsecutivePasses(s),
                reviews = s.ProbationReviews.Take(6).ToList(),
                thresholds = Probation.MeetsCompanyThresholds(s).Shortfall
            },
            // The last arrival briefing, until the driver marks it read. It used to live and die inside
            // one modal on one response, so a dismissed or never-built one took the review and the
            // trailer instruction with it and left no way back.
            lastArrival = s.Driver.LastArrivalBriefRead ? null : s.Driver.LastArrivalBrief,
            lastArrivalGameTime = s.Driver.LastArrivalBriefGameTime,
            // Empty running with nothing dispatched against it. Visible whenever it is owed rather than
            // only in the arrival brief — the miles are owed either way, and a driver who missed the
            // brief should not lose them.
            unbookedEmpty = Repositioning.Unbooked(s),
            rerig = TrailerSwap.Open(s),
            maintenanceAlerts = MaintenanceService.FleetAlerts(s),
            dispatchBlockers = DispatchEngine.DispatchBlockers(s, truck, trailer),
            // Let go, and not finished: the carriers that would take the driver now, by name. The banner used to send a
            // fired driver to start a new career when the second-chance carriers were open to them. Reported from play.
            rehire = s.Driver.Status == "Terminated" && !s.Driver.CareerOver
                ? Carriers.Market(s).Where(l => l.WouldHire).Select(l => l.Name).ToList()
                : null,
            // How long the truck has been over the run-home line, so the squeeze on the board is
            // visible rather than mysterious. Null when there is no damage order.
            damageDaysOverdue = Shop.DamageDaysOverdue(s),
            // Refusals left this week, so the driver knows what a pick costs before they make it.
            refusals = Rejections.View(s),
            // And where operations patience stands, so the odds on an ask are visible before it is made.
            alternates = Alternates.View(s),
            // Where the driver's own tractor stands against the schedule in force. Empty off GDC.
            serviceSchedule = ServicePlan.GdcActive(s) && truck is { InGameGarage: true }
                ? new
                {
                    severe = s.Settings.Maintenance.SevereDuty,
                    unit = truck.Ref,
                    // The key, not the display name. A work order is filed against Unit, and a game ID
                    // in that field books the repair against nothing at all.
                    unitId = truck.Unit,
                    checkpoints = ServicePlan.Status(s, truck),
                    // What is owed right now, named, so the panel can offer to record it rather than
                    // listing eight rows and leaving the driver to work out what happens next.
                    due = ServicePlan.DueNow(s, truck).Select(d => d.Name).ToList(),
                    estimate = ServicePlan.EstimateFor(s, truck),
                }
                : null,
            pendingScheduleChange = s.Settings.Maintenance.PendingGdcSchedule,
            // The recovery on file, so the panel can show what it cost rather than offering to log it
            // a second time. Null when the truck drove itself in.
            tow = s.Tow,
            // Condition of the equipment and what the company wants done about it, quoted in hours.
            shopOrder = Shop.Assess(s, truck, trailer),
            // Where every unit stands on service, phrased by the schedule actually in force. One line
            // from one place, so the Fleet tab cannot quote a PM interval at a fleet running checkpoints.
            serviceLines = s.Trucks.Where(t => !t.Retired)
                .Select(t => new
                {
                    unit = t.Unit,
                    line = ServicePlan.StandingLine(s, t),
                    due = FleetMaintenance.NeedsService(s, t),
                    overrun = FleetMaintenance.DueBy(s, t) > 0,
                }).ToList(),
            // The write-off line for every unit we can actually read, since it moves with the odometer.
            writeOffLines = s.Trucks.Where(t => !t.Retired && t.InGameGarage)
                .Select(t => new
                {
                    unit = t.Unit,
                    miles = t.AtsOdometer > 0 ? t.AtsOdometer : t.ServiceMiles,
                    atPct = Shop.TotalLossPctFor(s, t),
                    explain = Shop.ExplainTotalLossLine(s, t)
                }).ToList(),
            infoNeeded = DispatchEngine.MissingContext(s),
            activeTrip = TripService.Active(s),
            // Whether the receiver will have the truck overnight. Said in the dispatch briefing and then
            // lost with the board, which is the one place it was no longer needed — it is planning
            // information for the run, not for the decision to take it.
            receiverParking = Facilities.ParkingFor(s, TripService.Active(s)),
            // The same shape for a site's working day, so a load already running picks up the rule
            // without its dispatch plan being rewritten underneath it.
            receiverSiteHours = FacilityProfile.SiteHoursFor(s, TripService.Active(s)),
            // And whether it is a site at all, which SiteHoursFor stays deliberately quiet about once the
            // game has stated a window. The hours are then the game's to state; the gate is still a gate.
            receiverIsSite = FacilityProfile.IsSiteTrip(TripService.Active(s)),
            // The states and provinces the driver runs, for the settings picker — and the note for when
            // the truck is standing in one they have switched off.
            mapCoverage = MapCoverage.View(s),
            // The truck's cabotage period and days off, on an EU career. Null on ATS.
            cabotage = Cabotage.View(s),
            // ETS2's crossings, for the port panel and the trip log. Null on ATS, which has none.
            ferries = GameProfile.For(s).Id == "ETS2" ? Ferries.View(s) : null,
            // What fuel costs where, so a route can be planned around it rather than paid for after.
            fuel = Fuel.PlanningView(s),
            // Said before the state line, which is the only time it is any use. Null when the run does
            // not cross into anywhere dearer than where the truck is standing.
            fuelCrossing = TripService.Active(s) is { } run
                ? Fuel.CrossingAdvice(s, s.Status.LocationState, run.DestState)
                : null,
            // The player's own tractor, when it has done its time. Asked here rather than only when a
            // fleet report is filed, because most careers never file one.
            ownTruckTrade = FleetOpsService.OwnTruckRetirement(s),
            // Services owed on tractors hired drivers run. Empty on a fleet with none due.
            fleetPm = FleetMaintenance.DueUnits(s)
                .Select(t => FleetMaintenance.Coming(s, t))
                .Where(x => x != null)
                .ToList(),
            // What close-out measures the run against. A trip that was already rolling before the app
            // captured one falls back to the last reading the driver reported.
            startOdometer = TripService.Active(s) is { StartOdometer: > 0 } at
                ? at.StartOdometer
                : TripService.LastReportedOdometer(s, TripService.Active(s)),
            // And the loaded miles it is measured against: the road either side of a crossing on the log.
            roadMiles = TripService.Active(s) is { } rt ? TripService.RoadMilesToMeasure(rt, out _) : 0,
            nextNumbers = new
            {
                freight = DispatchEngine.PeekNumber(s, "Freight"),
                emptyMove = DispatchEngine.PeekNumber(s, "EmptyMove"),
                maintenance = DispatchEngine.PeekNumber(s, "Maintenance"),
                cancelled = DispatchEngine.PeekNumber(s, "Cancelled")
            },
            truck,
            trailer,
            resetOptions = Markets.ResetOptions(s, s.Status.LocationState),
            fleetOps = FleetOpsService.Summary(s),
            equipmentOrder = EquipmentService.OpenOrder(s),
            pm = EquipmentService.PmCheck(s),
            breakEven = CostModel.Compute(s, CostModel.AverageLoadedMiles(s)),
            position = LedgerService.Position(s),
            privileges = CareerService.Privileges(s),
            atTerminal = Migrations.At(s),
            aiConfigured = AiService.Configured(s.Settings),

            // Sell, buy and drive-to-first, left over from a change of employer. Standing, because it is
            // work across several sessions in ATS rather than something to read once and lose.
            changeover = Changeover.View(s),
            // Setting the new company up, while the move is still being squared: the same guide a first job gets,
            // kept on the Career tab rather than shown once in the welcome. Reported from play.
            setup = s.Changeover is { Closed: false } ? Carriers.SetupChecklist(s) : null,

            // A drive figure that matches the break clock, which is what a break-capped HOS display looks
            // like. Computed off state rather than off a request, so hand entry, the screenshot reader and
            // the close-out all raise it, and so an unanswered question survives a reload.
            clockQuery = ClockCheck.Capped(s),

            showcase = new
            {
                offered = s.Driver.ShowcaseOffered && !s.Driver.ShowcaseTaken,
                taken = s.Driver.ShowcaseTaken,
                choices = s.Driver.ShowcaseOffered && !s.Driver.ShowcaseTaken
                    ? Seed.ShowcaseChoices(s)
                    : new List<object>()
            },


            // Paydays the driver has not actually been shown.
            //
            // Read off state rather than off whatever the last call returned, because settling happens on
            // whichever endpoint the clock crossed a Friday on — a status report, a close-out, a fuel-stop
            // log — and two of those had no UI for it. Money moved, the record was right, and nothing said
            // so. See Settlement.Announced.
            unannouncedPay = PayEngine.Unannounced(s)
        }
    };
}

/// <summary>
/// Evaluates the board and clears it when the driver is out of hours.
///
/// A board that failed purely on the clock is stale by definition — the driver is going to sleep, and
/// the jobs will have turned over by the time they are legal. Leaving it up invites authorizing a load
/// that no longer exists.
/// </summary>
BoardDecision EvaluateBoard(AppState s)
{
    var decision = DispatchEngine.EvaluateBoard(s);

    if (decision.OutOfHours && s.Board.Count > 0)
    {
        s.Board.Clear();
        store.Log(s, "dispatch", Restart.IsEu(s)
            ? decision.NeedsRestart
                ? "Board cleared — weekly rest required."
                : "Board cleared — out of hours, daily rest required."
            : decision.NeedsRestart
                ? "Board cleared — out of cycle, 34-hour restart required."
                : "Board cleared — out of hours, 10-hour reset required.");

        // Remember WHY it is empty. Clearing it is right — by the time the driver is legal these jobs
        // have turned over — but the reason used to die with the board: one read later the answer was
        // "No board submitted. Send me the jobs you can see and I will pick one", which is the app asking
        // for the thing it just deleted. Found in a QA sweep, and from the driver's seat it is a loop.
        s.Status.BoardClearedReason = decision.Rationale;
        s.Status.BoardClearedAtShiftHours = s.Hos.ShiftRemaining;
    }

    return decision;
}

/// <summary>Equipment and yards on the book that ATS knows nothing about, so the UI can offer a trim.</summary>
static object Backdrop(AppState s)
{
    var (trucks, trailers, yards) = Migrations.CountBackdrop(s);
    return new { trucks, trailers, yards, any = trucks + trailers + yards > 0 };
}

static string BuildFirstDispatch(AppState s, Truck? truck, Trailer? trailer)
{
    var terminal = DispatchEngine.Place(s.Company.TerminalCity, s.Company.TerminalState);
    return $"Welcome aboard, {s.Driver.Name}. You are {s.Driver.RankTitle} at {s.Company.Name}, employee {s.Driver.EmployeeId}, " +
           $"on a {s.Driver.Probation.DurationDays}-day probation at " +
           (PayEngine.IsSalary(s)
               ? $"{Units.Money0(PayEngine.MonthlySalary(s))} a month, with {Units.Money0(PayEngine.DailyAllowance(s))} a day on the road tax-free.\n\n"
               : $"{Units.Money(s.Driver.Pay.LoadedCpm, "0.000")} per loaded mile.\n\n") +
           $"Your equipment is unit {truck?.Ref} — {truck?.Year} {truck?.Make} {truck?.Model}, {truck?.Transmission} — " +
           $"pulling trailer {trailer?.Ref}, a {trailer?.Length} {trailer?.Type}. It is not the newest truck on the property; " +
           $"that is how probation works. Take care of it and we will talk about equipment again when your probation clears.\n\n" +
           $"You are sitting at our {terminal} yard. The terminal is not a shipper, so there is no freight to pull directly off it. " +
           $"Open ATS, look at the jobs available from shippers around {s.Company.TerminalCity}, and enter them on the Dispatch tab. " +
           $"Report your in-game date and time and your {(HosEngine.Eu(s) ? "clocks off your HOS app (B, D, W, 2W)" : "HOS clocks")} with them, and I will pick your first load — " +
           $"{DispatchEngine.PeekNumber(s, "Freight")}.";
}

static Dictionary<string, string> LoadEmbeddedUi()
{
    var asm = Assembly.GetExecutingAssembly();
    var map = new Dictionary<string, string>();
    foreach (var name in new[] { "ui/index.html", "ui/app.js", "ui/styles.css" })
    {
        using var stream = asm.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded UI asset missing: {name}");
        using var reader = new StreamReader(stream);
        map[name] = reader.ReadToEnd();
    }
    return map;
}

static int FindFreePort(int preferred)
{
    for (var candidate = preferred; candidate < preferred + 40; candidate++)
    {
        try
        {
            var listener = new TcpListener(IPAddress.Loopback, candidate);
            listener.Start();
            listener.Stop();
            return candidate;
        }
        catch (SocketException) { /* in use — try the next one */ }
    }
    return preferred;
}

// ---------------------------------------------------------------- request DTOs

record StatusUpdate(string? LocationCity, string? LocationState, string? LocationKind, string? LocationDetail,
    string? GameTime, double? FuelPct, double? TruckDamagePct, double? TrailerDamagePct, double? AtsOdometer,
    string? DutyStatus, string? Notes, decimal? AtsBankBalance);

record HireRequest(DriverApplication Application, bool Force, string? GameTime, string? Code);
record AuthorizeRequest(string LoadId, string? Rationale, bool OverrideTight);
record RejectRequest(string Reason, bool CityChecked = false);
record AlternateRequest(string LoadId, string Reason);
record PassRequest(string? Reason);
/// <param name="CostPaid">
/// What the expansion cost in ATS, where the tier actually changed. Booked to Property. Null or zero
/// means it was not asked or the yard did not move, and nothing is posted.
/// </param>
record LevelRequest(string Level, decimal? CostPaid = null);

/// <summary>A yard the employer already runs, in a city the driver has now reached.</summary>
record OpenNetworkYardRequest(string? City, string? State);
record TransferReq(string TerminalId, string Reason);
record CarrierApplication(string Code, string? Reason);
record SwapRequest(string TrailerUnit, bool Force);
record RelocateRequest(string Unit, string UnitKind, string TerminalId);
record EquipMoveRequest(string TrailerUnit, double Miles, string? Reason);
record ApplyCalibration(decimal? OverheadPerLoad, decimal? FuelPricePerGal, double? MarginGoal,
    double? PayMileMultiplier, double? RevenueFactor, bool? UseManualThresholds);
record MoveRequest(string Kind, string DestCity, string DestState, double Miles, string Reason);
record CancelRequest(string Reason, string Fault, bool ChargeCompany);
record NoteRequest(string? Notes, string? SafetyNotes, string? FaultAttribution);

/// Where a hired driver appears to be with the company's trailer. The direction is the honest part.
record WhereaboutsRequest(string? TrailerUnit, string Direction, string? City, string? State);
record AcknowledgePayRequest(List<string>? Numbers);
record AssignRequest(string? TruckUnit, string? TrailerUnit, bool Force);
record CompleteWoRequest(decimal Cost, double DamageAfter, string Vendor, string PaidBy, string Notes);
record WriteOffRequest(string Unit, bool DriverFault, decimal ScrapRecovery, string? Notes);
record LoadedReportRequest(double? WeightLbs, double? TrailerDamagePct, double? Odometer, string? PulledOutGameTime);
record DisciplineRequest(string Level, string Reason, string CorrectiveAction, string IncidentNumber, int ExpiresAfterLoads);
record ArrivedRequest(string? GameTime);
record FerryAtPortRequest(string? Route, bool FromA, string? GameTime);
record FerrySwitchRequest(string? Route, bool On);
record ReportTrailerRequest(string? TrailerUnit, string? Type, string? Subtype, string? GameId, string? Length);
record WhereaboutsBulkRequest(List<WhereaboutsRequest>? Trailers, int? HomeDays);
record ReconcileRequest(string? Account, decimal Amount, string Memo, decimal? FixUnsettledPay, int? FixFreightCounter);
record CareerActionRequest(string? Rank, string? Note, bool Force);
record AiRequest(string? Message);
record ExtractRequest(List<ScreenshotImage>? Images);
record RestoreRequest(string File);
record ResetRequest(string Confirm, bool? ResetSettings);
record DiscoverRequest(string City, string? State);
record TrimRequest(bool IncludeYards);
record BalanceRequest(decimal? Balance, string? GameTime);
record ForgiveRequest(string? Reason, bool Force);
record TerminateRequest(string DriverId, string? Reason);
record RetireRequest(string Unit, string? ReplacementUnit, decimal? SoldFor);
record TrailerBoughtRequest(string RequestId, string Unit, decimal PaidPrice, string? GameTime, string? GameId);
record YardBoughtRequest(string RequestId, decimal PaidPrice, string? GameTime);
record DeclineRequest(string RequestId);
record TrailerDeclineRequest(string RequestId, string? GameTime);
record RestartArrivedRequest(string? GameTime, string? City, string? State);
record RestartCompleteRequest(string? GameTime);
record RestTakeRequest(string? Kind);
record RestGapRequest(string? Kind, string? From, string? To);
record WindowReadRequest(string? Text, string? DestState);
record WindowFixRequest(double DeadlineHours, string? Note);
record AskHomeRequest(string? Reason);
record AskTrailerRequest(string TrailerType);
record RerigRequest(string? Number, string? Note);
record RerigMissingRequest(double HoursUntilBack, string? Note);
record EndorsementRequest(string Kind, bool Has, string? GameTime);
record DedicatedRequest(bool OnDedicated, string? Account);
record FacilityTimeRequest(string TrailerType, double LoadingHours, double UnloadingHours, bool Manual);
record StockRequest(string TerminalId, int Count, bool AlreadyBought, bool AddTrailers);
record AdoptRequest(string Path);
record DomicileRequest(string City, string State);
record CareerSwitchRequest(string Slug);
/// <summary>InheritSettings defaults to true where it is not sent — see StateStore.CreateCareer.</summary>
record CareerNewRequest(string? Name, bool? InheritSettings, string? Game = null);
record CareerGameRequest(string? Game);
/// <summary>A blank slug is the career being played; anything else names one sitting idle.</summary>
record CareerRenameRequest(string? Slug, string Name);
record CareerDeleteRequest(string Slug, string Confirm);
record HomeTimeArrangementRequest(string Preference);
record TripLengthRequest(string? Preference);
record TrueUpRequest(decimal? AtsBalance);
record ClockCheckRequest(bool? Uncap, bool? StopAsking);
record ChangeoverRequest(string? StepId);
record WeeklyRestRequest(bool Weekly);
record AmendEventRequest(string? GameTime, string? Detail, bool? Remove, string? EndGameTime = null);
record AssignAccountRequest(string? Company, string? AsTheGameCallsIt, string? RenamesCompanies);
record ModReadRequest(string? Path);
record ShowcaseRequest(int? Index);
record SkillsRequest(int? LongDistance, int? HighValue, int? Fragile, int? JustInTime);
