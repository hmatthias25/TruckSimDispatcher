using TruckSimDispatcher.Models;
using TruckSimDispatcher.Services;

namespace TruckSimOwnerOperator;

/// <summary>
/// What a broker says, in their own voice, when there is no model to say it, and the draft the model rephrases when
/// there is. Every figure in here is the one the rules chose; nothing here decides anything.
/// </summary>
public static class Templates
{
    private static string M(decimal v) => Units.Money(v, "N0");

    private static string Pick(Personality p, params (string Id, string Line)[] options) =>
        options.FirstOrDefault(o => o.Id == p.Id).Line ?? options.First(o => o.Id == "").Line;

    private static string Lane(BoardLoad l) =>
        $"{l.Cargo} out of {l.OriginCity} to {l.DestCity}, {l.DestState}, {Units.Distance(l.LoadedMiles)}";

    public static string Hello(Broker b) => $"{b.Name}, this is {b.Rep}.";

    public static string GetsYouHome(string said) => $"And it gets you home: I hear {said}.";

    public static string AtTheDock(BoardLoad l) => $"It's out of {l.Shipper}, so you're right there: no empty {Units.DistWord}.";

    public static string ExpiryWarning(double hoursLeft) =>
        $"Heads up: that one comes off the board in {Hhmm.Of(hoursLeft)}. Can you get there in time?";

    public static string TooLateDrop() => "No problem, I'll give that one to somebody closer.";

    public static string TooLateNext(BoardLoad l, decimal offer) => $"How about {Lane(l)}? {M(offer)}.";

    public static string TooLateNothing() => "No problem. That was the last I had for you on this board, though.";

    public static string LaneNotTooLate(decimal offer) =>
        $"That one picks up after you're empty, and the window's planned off your clocks. {M(offer)}.";

    public static string CheckPosition(string city, double slack) =>
        $"Funny, my sheet had you making that with {Hhmm.Of(slack)} to spare from {city}. Might want to check where you've got yourself down as.";

    public static string Offer(Broker b, Personality p, BoardLoad l, decimal offer) => Hello(b) + " " + Pick(p,
        ("Grinder", $"I've got {Lane(l)}. {M(offer)}. That's the rate."),
        ("Friend", $"Good to hear from you. I can do {Lane(l)}, {M(offer)} all in. Nice easy one to get you rolling."),
        ("Corporate", $"I have {Lane(l)} available at {M(offer)}, per our standard rate."),
        ("Hustler", $"Got a great one for you. {Lane(l)}, {M(offer)}, and it's ready now. Won't last."),
        ("OldHand", $"{Lane(l)}. {M(offer)}. Fair money for the run."),
        ("Rookie", $"Um, let me see... I have {Lane(l)}? I can do {M(offer)}. I think."),
        ("", $"I've got {Lane(l)} at {M(offer)}."));

    public static string LaneOffer(Broker b, Personality p, Lane l, decimal offer) =>
        $"Hey, it's {b.Rep} at {b.Name.TrimEnd('.')}. Saw you're heading into {l.PickupCity}. I've got freight out of there from " +
        $"{GameClock.Pretty(l.PickupFromGameTime)}, " +
        (l.HomeFor.Length > 0 ? $"and it goes home to {l.HomeCity}: I hear {l.HomeFor}. "
         : l.LeanedFor.Length > 0 ? $"going into {Seasons.The(l.DestRegion)}, about {Units.Distance(l.MidMiles)}: {l.LeanedFor} is running out of there right now, so you'll land where the next one is. "
         : $"going into {Seasons.The(l.DestRegion)}, about {Units.Distance(l.MidMiles)}. ") +
        Pick(p,
            ("Grinder", $"{M(offer)}. That's the rate."),
            ("Friend", $"I can do {M(offer)} for you. Want it?"),
            ("Corporate", $"The rate is {M(offer)}."),
            ("Hustler", $"{M(offer)}, and it'll go fast."),
            ("OldHand", $"{M(offer)}. Fair money."),
            ("Rookie", $"Um, {M(offer)}? If that works?"),
            ("", $"{M(offer)}."));

    public static string Better(Broker b, Personality p, BoardLoad l, decimal offer) => Pick(p,
        ("Friend", $"For you? All right, there's {Lane(l)}. {M(offer)}."),
        ("Rookie", $"Oh, wait, there's {Lane(l)} too. {M(offer)}? Is that better?"),
        ("", $"There's {Lane(l)}. {M(offer)}, and that's the last of it."));

    /// <summary>Asked for a load going somewhere, and there is one.</summary>
    public static string Going(Broker b, Personality p, string words, BoardLoad l, decimal offer) => Pick(p,
        ("Corporate", $"We do have freight {words}: {Lane(l)}. {M(offer)}."),
        ("Friend", $"{Cap(words)}? Sure, I've got {Lane(l)}. {M(offer)}."),
        ("", $"{Cap(words)}, let me look. There's {Lane(l)}. {M(offer)}."));

    /// <summary>Asked for a load going somewhere, and nothing they have goes there.</summary>
    public static string NothingGoing(Broker b, Personality p, string words, decimal offer) => Pick(p,
        ("Corporate", $"We have no freight available {words} for your {Words.Authority} at this time. The offer stands at {M(offer)}."),
        ("Friend", $"Sorry, nothing on my board going {words}. The one I had is still there at {M(offer)}."),
        ("", $"Nothing going {words}. {M(offer)} on the one I gave you."));

    /// <summary>A lane, asked to go somewhere: the broker will look for it at the pickup, and says plainly it may not be there.</summary>
    public static string LaneGoing(Broker b, Personality p, string words, Lane lane, decimal offer) => Pick(p,
        ("Corporate", $"Noted: a load {words} out of {lane.PickupCity}, into {Seasons.The(lane.DestRegion)}. If the board there has none, " +
                      $"you may take any load that fits the lane. {M(offer)}."),
        ("", $"{Cap(words)}, got it. When you're in {lane.PickupCity}, I'll put you on one that goes {words} if the board has it, " +
             $"into {Seasons.The(lane.DestRegion)}. If it hasn't, it's whatever fits, and you can still run it. Same money: {M(offer)}."));

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    public static string NoBetter(Broker b, Personality p, decimal offer) => Pick(p,
        ("Grinder", $"That's what I've got. {M(offer)}, take it or leave it."),
        ("Corporate", $"That is the load available for your {Words.Authority} at this time. {M(offer)}."),
        ("Hustler", $"Nothing better, friend, trust me. {M(offer)}."),
        ("OldHand", $"{Cap(Words.NewAuthority)} gets what's left. That's how it works. {M(offer)}."),
        ("", $"That's all I have for you. {M(offer)}."));

    public static string Moved(Broker b, Personality p, decimal ask, decimal offer, bool argued) => Pick(p,
        ("Grinder", $"{M(ask)}? No. I can go {M(offer)}."),
        ("Friend", argued ? $"Yeah, fair point. I can do {M(offer)}." : $"{M(ask)} is a stretch. Meet me at {M(offer)}?"),
        ("Hustler", $"Whoa, {M(ask)}? Come on. {M(offer)}, and I'm doing you a favour."),
        ("OldHand", argued ? $"You're right about that. {M(offer)}." : $"Not {M(ask)}. {M(offer)}."),
        ("Rookie", $"Uh, {M(ask)} is a lot... my boss says {M(offer)}?"),
        ("", $"I can't do {M(ask)}. {M(offer)}."));

    public static string Final(Broker b, Personality p, decimal ask, decimal offer) => Pick(p,
        ("Grinder", $"Last time. {M(offer)}. Yes or no."),
        ("Hustler", $"Okay okay. {M(offer)}, final, I'm losing money here."),
        ("", $"{M(offer)} is my best. Final offer."));

    public static string AtCeiling(Broker b, Personality p, decimal ask, decimal offer) => Pick(p,
        ("Grinder", $"{M(ask)}'s more than the shipper's paying me. {M(offer)}, that's it."),
        ("Friend", $"I'd love to, but {M(offer)} is all there is in it."),
        ("", $"{M(offer)}. There's nothing more in this one."));

    public static string Met(Broker b, Personality p, decimal ask) => Pick(p,
        ("Grinder", $"...Fine. {M(ask)}. Sending the {Words.RateCon}."),
        ("Friend", $"Done. {M(ask)}. {Cap(Words.RateCon)}'s on its way."),
        ("Hustler", $"You drive a hard bargain. {M(ask)}, done."),
        ("OldHand", $"{M(ask)}. Done. Drive safe."),
        ("Rookie", $"Oh, okay, {M(ask)}! I'll send it over. I think that's right."),
        ("", $"{M(ask)}. Done."));

    public static string Done(Broker b, Personality p, decimal rate) => Pick(p,
        ("Corporate", $"Confirmed at {M(rate)}. The {Words.RateConfirmation} will follow by email."),
        ("Friend", $"Great, {M(rate)} it is. {Cap(Words.RateCon)}'s on its way. Holler if anything comes up."),
        ("", $"{M(rate)}. Sending the {Words.RateCon}."));

    public static string NoRate(Broker b, Personality p, decimal offer) =>
        $"I'm not able to adjust the rate, it stays at {M(offer)}. I could look at quick pay, or detention terms.";

    /// <summary>Quick pay, asked about on the call: it is chosen on the invoice, after delivery.</summary>
    public static string QuickPayOnInvoice(Broker b) =>
        $"Quick pay you pick when you send the paperwork in: {b.QuickPayFeePct:0.#}% off, paid in two days.";

    /// <summary>Detention, asked about on the call: it is on every rate con.</summary>
    public static string DetentionStandard(decimal perHour) => $"Detention's on every {Words.RateCon}: {M(perHour)} an hour after two free.";

    public static string Stands(decimal offer) => $"{M(offer)} stands.";

    public static string Detention(Broker b, Personality p, decimal offer) => Pick(p,
        ("Corporate", $"Detention at {Units.Money0(40m)} an hour after two hours can be added. The rate remains {M(offer)}."),
        ("Hustler", $"Sure, sure, detention, forty after two. {M(offer)}."),
        ("", $"Detention at forty an hour after two. Rate's still {M(offer)}."));

    public static string NoTerms(Broker b, Personality p, decimal offer) =>
        $"No, that's not something I can do on this one. {M(offer)}.";

    public static string Caught(Broker b, Personality p, string lie, decimal offer) => Pick(p,
        ("OldHand", $"Come on, {lie}. Don't play me. {M(offer)}."),
        ("Grinder", $"No, {lie}. {M(offer)}."),
        ("Friend", $"Hey, {lie}, and you know it. {M(offer)}."),
        ("", $"That's not right, {lie}. {M(offer)}."));

    public static string HangUp(Broker b, Personality p) => Pick(p,
        ("Grinder", "I'll find another truck."),
        ("Friend", "Look, I can't do this today. I'll find someone else. Call me another time."),
        ("Corporate", "We will be offering this load to another carrier. Thank you for calling."),
        ("Hustler", "Forget it, I got ten guys who'll take it."),
        ("OldHand", "We're done here. Plenty of trucks out there."),
        ("Rookie", "Oh. Um. My boss says I have to give it to someone else. Sorry!"),
        ("", "I'll find another truck."));

    public static string Declined(Broker b, Personality p) => Pick(p,
        ("Friend", "No worries. Call me next time."),
        ("", "All right. Call if you change your mind."));

    public static string NotYet(Broker b, Personality p, string missing) => Hello(b) + " " + Pick(p,
        ("Corporate", $"Our carrier requirements are not met yet: {missing}. Please contact us again then."),
        ("Friend", $"I'd like to, but I can't put {Words.NewAuthority} on our freight yet. Call me when you've got {missing}."),
        ("", $"Call me when you've got some history. I need {missing}."));

    /// <summary>A broker above the starters giving today's freight to a carrier with more history. See BrokerMarket.RefusalPct.</summary>
    public static string Refused(Broker b, Personality p) => Hello(b) + " " + Pick(p,
        ("Corporate", $"We have allocated today's freight to carriers with a longer record with us. Please try another {Words.Broker}."),
        ("Friend", "Ah, I'm sorry. I gave out my loads to more experienced drivers today. Try one of the others, and call me again."),
        ("OldHand", "Sorry, I gave today's loads to drivers I've known for years. Try somebody else."),
        ("", $"Sorry, I gave out my loads to more experienced drivers. Try another {Words.Broker}."));

    /// <summary>ETS2: a starter forwarder, rung up. They post everything on the exchange.</summary>
    public static string OnTheExchange(Broker b) =>
        Hello(b) + " We put all our loads on the exchange. Send a price there, same as everyone. Once you've a record, ring the bigger firms.";

    public static string NoBoard(Broker b) => Hello(b) + " Send me what's on the board where you are and I'll see what I can do.";

    public static string NotMyRegion(Broker b, string city) =>
        Hello(b) + $" I don't have anything out of {city}. My freight's in {string.Join(" and ", b.Regions.Select(Seasons.The))}.";

    public static string NothingFits(Broker b) => Hello(b) + " Nothing on that board I can put you on. Try me after your next load.";

    /// <summary>Calling the broker you are booked on a lane with: they point you at the job for it, at the lane rate.</summary>
    public static string OnTheLane(Broker b, Lane lane, List<BoardLoad> jobs, bool close)
    {
        var rate = Units.PerDistance(lane.RatePerMile);
        if (jobs.Count == 0)
            return Hello(b) + $" You're on {lane.Number} with me, out of {lane.PickupCity}. Get me that board when you're there and " +
                   $"I'll find you the one at {rate}. If there's nothing, press Nothing fits and we'll settle up.";
        var j = jobs[0];
        var pay = Math.Min(j.GameRevenue, Math.Round(lane.RatePerMile * (decimal)j.LoadedMiles, 2));
        return Hello(b) + (close
            ? $" Nothing out of {lane.PickupCity} runs quite like we said, so here's the closest: {j.Cargo} to {j.DestCity}, {j.DestState}, " +
              $"{Units.Distance(j.LoadedMiles)}, at the lane's {rate}, {Units.Money(pay)}. Take it for the lane on your board, or press Nothing fits."
            : $" {lane.Number}'s right there: {j.Cargo} to {j.DestCity}, {j.DestState}, {Units.Distance(j.LoadedMiles)} at {rate}, {Units.Money(pay)}. " +
              "Take it for the lane on your board.");
    }

    public static string Unclear(Broker b) => "Sorry, what are you asking? Give me a number, or take it.";

    /// <summary>What the transcript says the player said, when they used the buttons rather than typing.</summary>
    public static string YouSaid(PlayerMove m) => (m.Kind ?? "").ToLowerInvariant() switch
    {
        "accept" => "I'll take it.",
        "decline" => "I'll pass.",
        "better" => "Anything better?",
        "where" => m.Where.Equals("out", StringComparison.OrdinalIgnoreCase) ? $"Anything that gets me out of this {Words.State}?"
                   : $"Anything going to {(m.Where.Length == 2 ? m.Where.ToUpperInvariant() : Seasons.The(m.Where))}?",
        "toolate" => "I can't get there in time.",
        "terms" => m.Term == "quickpay" ? "Can you do quick pay?" : "What about detention?",
        "counter" => $"I need {(m.Amount is { } a ? M(a) : "more")}." +
                     (m.Arguments.Contains("deadmarket") ? " That's a dead market, I'll leave empty." : "") +
                     (m.Arguments.Contains("tight") ? " The window's tight." : "") +
                     (m.Arguments.Contains("deadhead") ? " I'll be deadheading out." : "") +
                     (m.Arguments.Contains("record") ? " You've seen my record." : "") +
                     (m.Arguments.Contains("walk") ? " Or I walk." : ""),
        _ => "...",
    };
}
