using TruckSimDispatcher.Models;
using TruckSimDispatcher.Services;

namespace TruckSimOwnerOperator;

/// <summary>The freight exchange in an ETS2 career: the subscription and every posting seen on it.</summary>
public class ExchangeState
{
    public bool Subscribed { get; set; }
    public string SinceGameTime { get; set; } = "";
    public List<Posting> Postings { get; set; } = new();
}

/// <summary>
/// One job off the game's board, as a forwarder posted it on the exchange, and the one bid the carrier may put on it.
/// <see cref="WinningPrice"/> is what the other carriers bid down to, and is never sent to the page.
/// </summary>
public class Posting
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    /// <summary>The job, whatever its listing's id: the same job read in again is the same posting, roll and all.</summary>
    public string Key { get; set; } = "";
    public string LoadId { get; set; } = "";
    public BoardLoad Load { get; set; } = new();
    public string BrokerId { get; set; } = "";
    public string BrokerName { get; set; } = "";
    public decimal Price { get; set; }
    public decimal GamePay { get; set; }
    public string PostedGameTime { get; set; } = "";
    /// <summary>Open, Waiting (bid, no answer yet), Won, Lost, Withdrawn.</summary>
    public string Status { get; set; } = "Open";
    public decimal? Bid { get; set; }
    public List<string> Arguments { get; set; } = new();
    public string BidGameTime { get; set; } = "";
    public string AnswerGameTime { get; set; } = "";
    public string AnsweredGameTime { get; set; } = "";
    public decimal WinningPrice { get; set; }
    /// <summary>What a true reason given with a bid over the posted price buys, as a share of the winning price.</summary>
    public decimal ReasonBoost { get; set; }
    public string BookingId { get; set; } = "";
    public string Said { get; set; } = "";
}

/// <summary>
/// A Timocom/Trans.eu-style exchange, ETS2 only. Every job the player reads off the game becomes a posting by a forwarder
/// who works where it loads, at the widest margin in the game. The carrier sends one price; the answer comes after some
/// game time, and other carriers bid too, against a winning price seeded on the job and the day so reading the board
/// again buys no new roll. A won bid books the load exactly as a phone booking does. See the ETS2 plan, "The freight
/// exchange"; decided with the project owner on 2026-12-10.
/// </summary>
public static class Exchange
{
    /// <summary>The monthly subscription: between what the two real services charge.</summary>
    public const decimal MonthlyFee = 180m;
    /// <summary>What a forwarder keeps on top of its phone margin when it posts to the open market.</summary>
    public const decimal ExtraMargin = 0.04m;

    public static bool Applies(OoCareer c) => c.Started && Seasons.IsEts2;
    public static bool Open(OoCareer c) => Applies(c) && c.Exchange.Subscribed;

    /// <summary>In ETS2 a starter forwarder only posts on the exchange: they do not take calls.</summary>
    public static bool OnlyOnExchange(Broker b) => Seasons.IsEts2 && b.Kind == "Broker" && b.Tier == BrokerTiers.Starter;

    /// <summary>The first subscription of an ETS2 career, at the start: a new operator lives on the exchange.</summary>
    public static void Begin(OoCareer c)
    {
        c.Exchange.Subscribed = true;
        c.Exchange.SinceGameTime = c.Game.Status.GameTime;
        c.Finance.Bills.Exchange = MonthlyFee;
    }

    public static string Subscribe(OoCareer c, bool on)
    {
        if (!Applies(c)) throw new InvalidOperationException("The freight exchange is for ETS2 careers.");
        if (c.Exchange.Subscribed == on) return on ? "Already subscribed." : "Not subscribed.";
        c.Exchange.Subscribed = on;
        c.Exchange.SinceGameTime = c.Game.Status.GameTime;
        c.Finance.Bills.Exchange = on ? MonthlyFee : 0;
        if (!on)
            foreach (var p in c.Exchange.Postings.Where(p => p.Status == "Open")) p.Status = "Withdrawn";
        var said = on
            ? $"Subscribed to the freight exchange: {Units.Money(MonthlyFee)} a month, paid with your other monthly bills."
            : "Exchange subscription cancelled. Bids already sent still get their answer; won loads stand.";
        OoStore.Log(c, "exchange", said);
        return said;
    }

    // ---------------------------------------------------------------- postings

    /// <summary>The same job, whatever id the board gave it this time: what it is, where it goes, its pay, and the day.</summary>
    public static string KeyOf(OoCareer c, BoardLoad l) =>
        $"{l.Cargo}|{l.OriginCity}|{l.DestCity}|{l.DestState}|{l.GameRevenue:0}|{Day(c)}".ToLowerInvariant();

    private static int Day(OoCareer c) => GameClock.TryParse(c.Game.Status.GameTime) is { } t ? (int)(t - DateTime.MinValue).TotalDays : 0;

    /// <summary>
    /// The board, posted: every job on it gets a posting, a job read in again keeps the one it had, and an open posting
    /// whose job has left the board goes with it. Bids out and answers stay.
    /// </summary>
    public static void Sync(OoCareer c)
    {
        if (!Open(c)) return;
        var board = c.Game.Board;
        foreach (var l in board)
        {
            var key = KeyOf(c, l);
            var had = c.Exchange.Postings.FirstOrDefault(p => p.Key == key);
            if (had != null)
            {
                if (had.Status is "Open" or "Waiting") { had.LoadId = l.Id; had.Load = l; }
                continue;
            }
            if (Post(c, l, key) is { } p) c.Exchange.Postings.Add(p);
        }
        var ids = board.Select(l => l.Id).ToHashSet();
        c.Exchange.Postings.RemoveAll(p => p.Status == "Open" && !ids.Contains(p.LoadId));
        // History enough to read; the oldest answers drop off.
        var done = c.Exchange.Postings.Where(p => p.Status is "Won" or "Lost" or "Withdrawn").ToList();
        foreach (var old in done.Take(Math.Max(0, done.Count - 40))) c.Exchange.Postings.Remove(old);
    }

    /// <summary>A forwarder who works where the job loads, and deals in its trade, posts it at their exchange margin.</summary>
    private static Posting? Post(OoCareer c, BoardLoad l, string key)
    {
        var view = LoadDesk.View(c, l, DispatchEngine.AssignedTruck(c.Game), DispatchEngine.AssignedTrailer(c.Game));
        var region = Carriers.RegionOf(l.OriginState is { Length: > 0 } st ? st : c.Game.Status.LocationState);
        var forwarders = c.Brokers.Where(b => b.Kind == "Broker" && b.IsTrading() && Calls.Offers(c, b, l)).ToList();
        var here = forwarders.Where(b => b.Regions.Contains(region)).ToList();
        var pool = here.Count > 0 ? here : forwarders;
        if (pool.Count == 0 || view.GamePay <= 0) return null;
        var b = pool[BrokerBook.Stable("post|" + key) % pool.Count];

        var quiet = HomeLife.HolidayNow(c) != null ? 0.05m : 0m;
        var season = Seasons.MarginBack(Seasons.Of(c, l));
        var risk = Receivables.CreditPremium(b.Credit);
        var price = Calls.Round5(view.GamePay * (1 - b.TargetMargin - ExtraMargin - quiet + season + risk));
        price = Math.Max(5, Math.Min(price, Math.Floor(view.GamePay / 5m) * 5m));
        return new Posting
        {
            Key = key, LoadId = l.Id, Load = l, BrokerId = b.Id, BrokerName = b.Name,
            Price = price, GamePay = view.GamePay, PostedGameTime = c.Game.Status.GameTime,
            WinningPrice = Winning(c, l, key, price, view.GamePay),
        };
    }

    /// <summary>
    /// What the other carriers bid it down to, or up to: about the posted price, higher when the job is hard to fill (a
    /// thin market at the far end, a busy month, a pickup soon) and lower when trucks are standing about (a thin market
    /// where it loads, a slow month). A clean record lets a little more through; claims and lates take it away. Seeded on
    /// the job and the day. Never above what the game pays.
    /// </summary>
    public static decimal Winning(OoCareer c, BoardLoad l, string key, decimal price, decimal gamePay)
    {
        var rng = new Random(BrokerBook.Stable("win|" + key));
        var f = 0.98;
        var to = Markets.Find(c.Game, l.DestCity, l.DestState)?.Tier ?? 2;
        var from = Markets.Find(c.Game, l.OriginCity is { Length: > 0 } oc ? oc : c.Game.Status.LocationCity,
                                l.OriginState is { Length: > 0 } os ? os : c.Game.Status.LocationState)?.Tier ?? 2;
        f += to switch { 3 => 0.04, 1 => -0.02, _ => 0 };
        f += from switch { 1 => 0.02, 3 => -0.03, _ => 0 };
        f += (Seasons.Of(c, l) - 1) * 0.2;
        if (!BoardExpiry.AtTheDoor(l) && BoardExpiry.Remaining(c.Game, l) is { } left && left < 3) f += 0.03;
        var r = BrokerBook.Record(c);
        if (r.Loads > 0) f += Math.Min(0.03, r.Loads / 20.0 * 0.01) * (r.OnTimePct >= 95 ? 1 : 0) - (100 - r.OnTimePct) / 1000.0;
        f -= Math.Min(0.06, r.Claims * 0.02);
        f += rng.NextDouble() * 0.10 - 0.05;
        return Math.Min(Math.Floor(gamePay / 5m) * 5m, Calls.Round5(price * (decimal)f));
    }

    // ---------------------------------------------------------------- bidding

    /// <summary>
    /// One price on a posting. At the posted figure, under it, or over it with a reason: a true reason helps a bid over
    /// the posted price a little, a false one not at all. The answer comes in 20 to 90 minutes of game time, sooner on a
    /// listing about to come off the board.
    /// </summary>
    public static Posting Bid(OoCareer c, string postingId, decimal amount, List<string>? arguments)
    {
        if (!Open(c)) throw new InvalidOperationException("Subscribe to the freight exchange to bid on it.");
        var p = c.Exchange.Postings.FirstOrDefault(x => x.Id == postingId) ?? throw new InvalidOperationException("No such posting.");
        if (p.Status != "Open") throw new InvalidOperationException("One bid to a posting, and this one has had it.");
        if (Calls.ActiveBooking(c) != null) throw new InvalidOperationException("You are on a load. Bid for the next one when this one is delivered.");
        if (HomeLife.AtBottom(c))
            throw new InvalidOperationException($"You are needed at home. No freight until {GameClock.Pretty(c.HomeLife.BottomUntilGameTime)}.");
        var load = c.Game.Board.FirstOrDefault(l => l.Id == p.LoadId) ?? throw new InvalidOperationException("That job is no longer on the board.");
        var view = LoadDesk.View(c, load, DispatchEngine.AssignedTruck(c.Game), DispatchEngine.AssignedTrailer(c.Game));
        if (view.SkillNotes.Count > 0) throw new InvalidOperationException($"Not one for you: {string.Join("; ", view.SkillNotes)}.");
        if (view.Refusals.Count > 0) throw new InvalidOperationException(string.Join(" ", view.Refusals));
        if (view.Feasibility.Verdict == "Infeasible") throw new InvalidOperationException("The plan cannot make that one: it would not be delivered in time.");
        if (amount <= 0) throw new InvalidOperationException("A price, above nothing.");
        if (amount > Math.Floor(p.GamePay)) throw new InvalidOperationException($"More than the job pays: no forwarder takes {Units.Money(amount)} for it.");

        var args = (arguments ?? new()).Select(a => a.Trim()).Where(a => a.Length > 0).Distinct().ToList();
        p.ReasonBoost = 0;
        if (amount > p.Price)
        {
            if (args.Count == 0) throw new InvalidOperationException($"Over the posted {Units.Money(p.Price)}: give a reason with it.");
            var (trueCount, _) = Calls.CheckArguments(c, load, args);
            p.ReasonBoost = Math.Min(2, trueCount) * 0.02m;
        }
        var now = GameClock.TryParse(c.Game.Status.GameTime) ?? DateTime.MinValue;
        var rng = new Random(BrokerBook.Stable("answer|" + p.Key));
        var urgent = !BoardExpiry.AtTheDoor(load) && BoardExpiry.Remaining(c.Game, load) is { } left && left < 2;
        var minutes = urgent ? 10 + rng.Next(21) : 20 + rng.Next(71);
        p.Status = "Waiting";
        p.Bid = amount;
        p.Arguments = args;
        p.BidGameTime = c.Game.Status.GameTime;
        p.AnswerGameTime = GameClock.Format(now.AddMinutes(minutes));
        OoStore.Log(c, "exchange", $"Bid {Units.Money(amount)} to {p.BrokerName} for {load.Cargo} to {load.DestCity}, {load.DestState} " +
                                   $"(posted at {Units.Money(p.Price)}). Answer by {GameClock.Pretty(p.AnswerGameTime)}.");
        return p;
    }

    /// <summary>
    /// The answers the clock has reached, oldest first. A won bid books the load, and withdraws every other bid out; a
    /// lost one went to another carrier. Bids out when a load is booked another way are withdrawn by <see cref="Booked"/>.
    /// </summary>
    public static void Advance(OoCareer c)
    {
        if (!Applies(c)) return;
        var now = GameClock.TryParse(c.Game.Status.GameTime);
        if (now == null) return;
        foreach (var p in c.Exchange.Postings.Where(p => p.Status == "Waiting").OrderBy(p => p.AnswerGameTime, StringComparer.Ordinal).ToList())
        {
            if (p.Status != "Waiting" || GameClock.TryParse(p.AnswerGameTime) is not { } due || due > now) continue;
            p.AnsweredGameTime = p.AnswerGameTime;
            var b = c.Brokers.FirstOrDefault(x => x.Id == p.BrokerId);
            var wins = b != null && b.IsTrading() && Calls.ActiveBooking(c) == null
                       && p.Bid is { } bid && bid <= Math.Floor(p.WinningPrice * (1 + p.ReasonBoost));
            if (!wins)
            {
                p.Status = "Lost";
                p.Said = Calls.ActiveBooking(c) != null && b != null
                    ? $"{p.BrokerName}: gone to another carrier while you were booked."
                    : $"{p.BrokerName}: taken by another carrier at a lower price.";
                OoStore.Log(c, "exchange", $"Lost: {p.Load.Cargo} to {p.Load.DestCity}, {p.Load.DestState}. {p.Said}");
                continue;
            }
            p.Status = "Won";
            var k = Calls.BookLoad(c, b!, p.Load, p.GamePay, p.Bid!.Value, "",
                $"won on the exchange from {b!.Name}: {p.Load.Cargo} to {p.Load.DestCity}, {p.Load.DestState} at {Units.Money(p.Bid!.Value)} (the game pays {Units.Money(p.GamePay)}). Take the job in the game.");
            p.BookingId = k.Id;
            p.Said = $"{p.BrokerName}: yours at {Units.Money(p.Bid!.Value)}. {Cap(Words.RateConfirmation)} on its way.";
        }
    }

    /// <summary>A load booked: every bid still out is withdrawn, because the truck is taken.</summary>
    public static void Booked(OoCareer c)
    {
        foreach (var p in c.Exchange.Postings.Where(p => p.Status == "Waiting"))
        {
            p.Status = "Withdrawn";
            p.Said = "Withdrawn: you booked another load.";
        }
    }

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>The exchange as the page sees it: never the winning price.</summary>
    public static object View(OoCareer c)
    {
        var views = LoadDesk.Evaluate(c).ToDictionary(v => v.Load.Id);
        object Row(Posting p)
        {
            var b = c.Brokers.FirstOrDefault(x => x.Id == p.BrokerId);
            views.TryGetValue(p.LoadId, out var v);
            var cost = v?.Cost ?? 0;
            var days = Math.Max(LoadDesk.MinimumDays, v?.Days ?? 1);
            var at = p.Bid ?? p.Price;
            return new
            {
                p.Id, p.LoadId, p.Load, p.BrokerId, p.BrokerName, p.Price, p.GamePay, p.Status, p.Bid, p.Arguments,
                p.BidGameTime, p.AnswerGameTime, p.AnsweredGameTime, p.BookingId, p.Said,
                credit = b?.Credit ?? "", payment = b == null ? "" : BrokerBook.CreditSays(b.Credit), daysToPay = b?.DaysToPay ?? 0,
                verdict = v?.Feasibility.Verdict ?? "", rank = v?.Rank ?? 0, miles = v?.Miles ?? p.Load.LoadedMiles,
                cost, net = at - cost, netPerDay = Math.Round((at - cost) / (decimal)days, 2), skillNotes = (v?.SkillNotes ?? new()).Concat(v?.Refusals ?? new()).ToList(),
            };
        }
        return new
        {
            applies = Applies(c),
            c.Exchange.Subscribed,
            fee = MonthlyFee,
            open = c.Exchange.Postings.Where(p => p.Status == "Open").OrderByDescending(p => views.TryGetValue(p.LoadId, out var v) ? v.NetPerDay : 0).Select(Row),
            waiting = c.Exchange.Postings.Where(p => p.Status == "Waiting").Select(Row),
            answered = c.Exchange.Postings.Where(p => p.Status is "Won" or "Lost" or "Withdrawn").Reverse().Take(15).Select(Row),
        };
    }
}
