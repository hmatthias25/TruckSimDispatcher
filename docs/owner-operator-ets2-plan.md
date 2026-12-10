# Owner-Operator on Euro Truck Simulator 2: plan

Status: **plan only, nothing built.** Written 2026-12-10 against Owner-Operator 0.92 and Dispatcher 0.89 (`296d522`). It ships as **Owner-Operator 0.93**. File and symbol names were read from the code that day; re-check them before relying on them.

The original [Owner-Operator plan](owner-operator-plan.md) always meant both games (its examples are Groningen and € per km). The [Dispatcher's ETS2 plan](ets2-plan.md) built the European half of Core: hours of service, units, ferries, cabotage, the Mobility Package and the map. This plan covers what is left: the owner-operator's business, which today is American.

## Decisions

Taken in the interview on 2026-12-10.

| Question | Decision |
|---|---|
| Version | **0.93**, a minor step, as the Dispatcher added ETS2 at 0.80 |
| How freight is found | **Both**: a freight exchange, and forwarders who phone as US brokers do now |
| Where exchange postings come from | **The player's screenshots.** Each job read off the game becomes a posting by a forwarder, so every posting is a job the game will actually give |
| Bidding | **One bid, answered later.** The forwarder answers after some game time, and may take a cheaper bid from another carrier |
| Exchange cost | **A monthly subscription**, billed with the other running costs, and cancellable |
| Exchange against calls | **Exchange first, calls earned.** A new owner-operator lives on the exchange; forwarders start ringing as the record builds |
| Payment terms | **Longer, by region**: about 30 to 60 days in the north and west, 60 to 90 in Iberia, Italy and the south-east |
| Cabotage and returning the truck | **Enforced, as in the Dispatcher**: loads that break them are refused on the board, with the reason |

Decided without asking, as sensible defaults, and open to change:

- **Holidays**: Christmas, New Year and Easter (the western date) take the place of Thanksgiving, Christmas and New Year.
- **ATS is unchanged.** The exchange is ETS2-only in 0.93. Whether ATS gets a load board (as DAT and Truckstop are in real life) is an open question.

## What already works

The game profile already does most of the switching. When a career is loaded, `OoStore` calls `GameProfile.Activate`. From then on, these follow the career's game with no change to Owner-Operator:

- **Cities and market tiers:** `Markets.BuiltIn` is the active profile's table.
- **The game's companies:** `AtsCompanies.All` and `Find` read `GameProfile.Current.Companies`. The name is historical; under ETS2 it holds ETS2's firms.
- **Planning a load:** `LoadDesk.Evaluate` goes through `DispatchEngine.Evaluate`. That brings the EU driving and rest rules, weekend bans, ferries and crossings, the Mobility Package's home ceiling, and the cabotage refusal (`Cabotage.Check`).
- **Money and distance as text:** where Owner-Operator already uses `Units` (84 places), it shows € and km in an ETS2 career.
- **The cabotage home country:** `Cabotage.HomeCountry` reads the headquarters terminal, and onboarding already sets that to the home base.

So the work is the parts Owner-Operator wrote for itself, which assume the US.

## What has to change

### 1. Lifting the gate (small)

- `Onboarding.Start` refuses any game but ATS ("ETS2 is coming"). Accept ETS2.
- The setup screen's game dropdown is disabled with ATS as its only option. Offer both.
- Starting figures by game:
  - **cost per km** in place of cost per mile (`CostPerMile`, 1.55 to 1.85 $/mi by preset). Roughly €1.10, €1.25 and €1.40 per km, to be checked against the game's pay;
  - **the starting truck** from Core's ETS2 truck specs, not the US placeholder in `StartingTruck`;
  - **the starting balance**: the hard preset starts at the EU financial-standing minimum of €9,000, as the original plan says.

  *Built 2026-12-10.* Two things differed from the above:
  - **No starting balance was set.** Owner-Operator sets none in either game: the player reports the game bank.
  - **Fresh ETS2 clocks are 561/2006's.** A new career started on the US 11 and 14 hours until its first status report. It now starts on the EU limits as the planner reads them (`EuHosRules.AsPlanningRules`).

  Also done in this step:
  - The home-city list takes the game (`/api/cities?game=ETS2`). It used to switch the running career's tables to ATS to read the list.
  - A start refused part-way puts the server back on the career's own game.
  - The opening odometer is typed in the game's unit and kept in miles. That is the convention for every figure the units sweep (step 2) touches.

### 2. Regions (medium, mechanical)

Owner-Operator calls `Carriers.AtsRegionOf` directly in 33 places across 7 files: `Brokers`, `BrokerMarket`, `Calls`, `Lanes`, `LoadDesk`, `Program` and `Seasons`. It also lists the six ATS regions by hand in `Brokers.Generate` and `Seasons.Regions`.

- Replace every call with the game-aware `Carriers.RegionOf`.
- Read the region list from the profile, not from hand-written arrays.

That brings Core's ten ETS2 regions across: British Isles, Benelux & France, Central, Nordic, Baltic, Eastern, Iberia, Italy & Balkans, South-east and Middle East.

Check the Middle East region, which ETS2 reaches only by ferry. It may be better merged into South-east for brokers and seasons than given its own forwarders.

### 3. Forwarders (medium)

The phone game stays as it is: the same tiers, personalities, negotiation rules, rate confirmations and relationships. In ETS2, the callers are forwarders.

- **Names**: fictional European forwarding firms, never real ones (the same rule as US brokers: a firm that pays late must not carry a real name). New name lists replace `First`, `Second` and `Reps` for ETS2.
  - Reps' first names should come from the forwarder's own country.
- **Where they are**: in the cities of the region they work, as now, from `Markets.BuiltIn`.
- **Voice**: `Templates` and the model's prompt in `PhoneAi` are written as a US broker on the phone.
  - ETS2 needs a European forwarder's voice: € per km, "the load", "Spedition"/"forwarder", no "rate con".
  - Every figure still comes from the rules, so only the wording changes, not the negotiation.
- **Who rings when**: "exchange first, calls earned" means the US starter tier of phoning brokers is not where an ETS2 career begins.
  - In ETS2, forwarders start ringing at the **Established** tier, once the record meets its bar.
  - The Starter tier lives on the exchange (section 4).

*Built 2026-12-10, except who rings when.* As built:
- **Names** (`OwnerOperator/Forwarders.cs`): a coined first half (Aquila, Tauern, Pannon…) and a second half in the forwarder's own language, from its city's country.
  - Examples: Spedition, Logistik or Transporte in Germany, Austria and Switzerland; Spedycja in Poland; Transportes in Spain and Portugal; Freight Forwarding or Haulage in the UK.
  - A first half nobody has is used first, so names rarely look alike.
  - Forwarders who open mid-career (`BrokerMarket.Open`) are named the same way.
- **Reps** come from a first-name list for the country's language group. One name to a desk; a desk whose local names are all taken borrows a general European one.
- **ATS is unchanged:** its lists, and the order the random numbers are drawn in, are the same, so an ATS career's brokers are the same as before.
- **Direct shippers in ETS2:** IKA Bohag and SellPlan (general), Sanbuilders and Trameri (construction), EuroAcres and Low Field Family Plant Farm (agriculture), NS Oil and CNP (fuel). These are the firms with depots in the most countries, two to a trade, as in ATS.
- **Wording:**
  - A `Words` helper gives broker or forwarder, rate con or transport order, state or country, authority or licence, and check or transfer.
  - It's used in the call templates, the log and money lines, the season notes and both phone prompts.
  - In ETS2 the voice prompt also tells the model it works in European road freight, uses kilometres, and avoids American trucking slang.
  - On the page, every "broker" the player reads (tab, headings, hints, buttons, confirmations) reads "forwarder" in ETS2.
  - The credit table's hard-coded dollar figures now use the career's currency.
- **Kept as is:**
  - **"Broker holding":** it's the name of the account in the Companion App, not a word on the phone.
  - **"Detention" and "quick pay":** both are understood in European English. Changing them would touch the money screens for no gain.
- **Who rings when is deferred to step 5.** Until the exchange exists, starter forwarders are the only freight a new ETS2 career has. Moving them off the phone now would leave a new career with nothing. Step 5 makes the switch: starter freight goes to the exchange, and forwarders ring from Established. *(Done in step 5: see the exchange's build notes.)*
- **Tests:** `oo-ets2-forwarders` (15 checks) covers:
  - names in the country's words, with no US ones;
  - German reps in Germany, one name to a desk;
  - ETS2 shippers only;
  - a call in € and km, "out of this country", and a booking sent as a transport order.

### 4. The freight exchange (large, new)

A Timocom/Trans.eu-style board where forwarders post jobs and carriers bid.

**Postings.** When the player reads in the game's job list, each job becomes a posting.

- A forwarder from the active roster posts it, chosen for the job's region and the forwarder's specialty and trailer.
- The posted price is the game's pay less that forwarder's margin. Exchange margins are the widest in the game: this is the open market, with no relationship behind it.
- The posting shows what a real exchange shows:
  - origin, destination, km, trailer;
  - loading and delivery windows;
  - the posted price;
  - the forwarder's **payment rating** (their credit, in words) and their **payment terms**.

**Bidding.**

1. The player sends one price per posting. It can be at the posted figure, under it, or above it, with a reason.
2. The answer comes back after some game time (first guess: 20 to 90 minutes, shorter on an urgent posting). It is shown when the clock next moves past that time, on any status report.
3. **Other carriers bid too.** The app works out a hidden winning price from:
   - the market tiers at both ends;
   - the season;
   - how close the pickup is.

   A bid above that price loses, and the posting is "taken by another carrier". A bid at or under it wins, at the price bid.
4. **The record counts.** A clean record on the exchange lets a slightly higher bid win. Late loads and damage push it down. This is where the record that unlocks the phone calls is built.
5. A won bid books the load exactly as a phone booking does: a booking, a rate confirmation and an invoice on delivery. Everything downstream (`Money`, `Receivables`, the two banks) is unchanged.

**Seeded, not re-rollable.** As with `Alternates`, the winning price and the answer delay are seeded on the posting and the day. Reading the board again does not buy a fresh roll.

**Subscription.**
- A monthly fee, billed with the other running costs. First guess: €180, between the two real services.
- Cancelling it closes the exchange. Bids already won stand.
- An owner-operator with steady forwarders can live without it, and the app's profit view shows whether it pays for itself.

**On screen.** An **Exchange** tab beside the board. It shows the postings, with Owner-Operator's own profit ranking for each (profit per day, the empty run included). It also lists open bids and their answers, won and lost.

**What it is not.** It never invents jobs the game is not showing. One board per load, as the original plan says, so the exchange is the board seen through forwarders, not a second source of freight.

*Built 2026-12-10* (`OwnerOperator/Exchange.cs`, Exchange tab). As built:
- **Postings:**
  - Each job on the board is posted by a trading forwarder who works the region it loads in and deals in its trade. The choice is seeded on the job.
  - The price is the game's pay less that forwarder's phone margin plus 4 more points, adjusted for the holiday, season and credit as a call is. It's always under the game's pay.
  - A job is keyed on what it is (cargo, origin, destination, pay) and the game day. Read in again, it gets the same price and the same hidden winning price. A job you've lost isn't posted to you again that day.
  - Open postings go when their job leaves the board. Bids out and answers stay.
- **The winning price:**
  - It starts at 0.98 of the posted price.
  - Destination market: 4% more for a thin one, 2% less for a strong one.
  - Origin market: 2% more for a strong one, 3% less for a thin one.
  - Season: up to 3% more in a busy month.
  - Pickup: 3% more if the listing goes within 3 hours.
  - Record: up to 3% more for a clean one; on-time misses and claims (2% each, up to 6%) take it down.
  - Seeded noise of plus or minus 5%.
  - It's capped at the game's pay and never sent to the page.
- **Bids:**
  - One bid per posting, with no load booked and home life not at the bottom.
  - The load must be within your skills and not infeasible, and no bid can go over the game's pay.
  - Over the posted price needs a reason, checked as on the phone: each true reason, up to two, lets the bid through at 2% more.
  - The answer comes in 20 to 90 minutes of game time, or 10 to 30 if the listing goes within 2 hours. It's seeded on the job.
- **Answers:**
  - `Exchange.Advance` runs in `OoStore.CatchUp`, so any report that moves the clock past an answer settles it.
  - A win books the load through `Calls.BookLoad`, now shared with the phone, as a phone booking would: board cleared, the forwarder's terms, detention, the run opened.
  - Any booking withdraws every other bid out.
- **Subscription:**
  - An ETS2 career starts subscribed (`Exchange.Begin`), with €180 a month as `Bills.Exchange`. It's part of the bills total, so the cost factor counts it, and the bills form can't overwrite it.
  - Cancelling withdraws open postings and leaves bids out and booked loads alone. You can subscribe again at any time.
- **Who rings when:**
  - In ETS2 a starter forwarder takes no calls. Ringing one gets "We put all our loads on the exchange…".
  - The directory says "Posts on the exchange; takes no calls", and a starter never rings with a lane, because `NotYet` gives a reason.
  - The phone opens at Established, on that tier's record bar.
- **On the page:**
  - An Exchange tab shows in ETS2 only. It lists the postings, ranked by your profit per day, with the forwarder, credit, terms, posted price, your profit at that price and the plan's verdict.
  - It also shows bids out with their answer times, the last answers, and subscribe and cancel buttons.
  - A bid opens a small form: the price, plus tick boxes for reasons.
  - The Brokers tab's guide in ETS2 points at the exchange.
  - The tab shows a count of bids out.
- **Tests:** `oo-ets2-exchange` (31 checks). The step 3 and 4 suites now phone established forwarders opened up for the test, with a new `standing` on `/api/test/broker` so they don't refuse at random.

### 5. Getting paid (small to medium)

- **Terms by region.** `Broker.DaysToPay` today depends on tier only (15 to 45 days). For ETS2 it also depends on the forwarder's region:

  | Regions | Typical terms |
  |---|---|
  | Nordic, Central, Benelux & France, British Isles | 30 to 60 days |
  | Eastern, Baltic | 45 to 60 days |
  | Iberia, Italy & Balkans, South-east | 60 to 90 days |

  Premium forwarders pay faster, as premium brokers do now.
- Longer terms make **factoring** matter more. Keep `Receivables.FactorFeePct` by credit. Check whether a 90-day invoice should cost more to factor than a 30-day one (it does in real life).
- The original plan's open question 3 (how long net 30 is in game time) applies here at twice the size. Settle the scaling before tuning these figures.
- **Authority wording.** Money and the UI talk about MC and DOT numbers (11 places). For ETS2 these become the EU **Community licence**.

*Built 2026-12-10.* Decided with the project owner first:
- **Real terms, counted in game days, as in ATS.** Net 90 means 90 game days. Factoring and quick pay are the way out of a long wait.
- **Factoring by term.**

As built:
- **Terms** (`Forwarders.DaysToPay`), by region band and tier:

  | Band | Starter | Established | Premium |
  |---|---|---|---|
  | North and west (British Isles, Benelux & France, Central, Nordic) | 45 or 60 | 45 | 30 |
  | East (Eastern, Baltic) | 60 | 60 | 45 |
  | South (Iberia, Italy & Balkans, South-east) | 75 or 90 | 75 | 60 |

  - The starter's slow-or-fast draw is the same draw that gives a US starter net 30 or 45.
  - The companies that hire directly pay on 30 days everywhere.
  - Forwarders who open mid-career get their region's starter terms.
- **Factoring** (`Receivables.FactorFeePct(Invoice)`): the credit's fee plus one point for every full 30 days the invoice's terms run past 30. Net 60 costs one point more and net 90 two, so an A-credit net-90 invoice costs 4.5%.
  - ATS terms stop at 45 days, so ATS fees are unchanged.
  - The snapshot sends `factorFees` for each unpaid invoice, and the Factor button shows the percentage before you press it.
  - In ETS2 the credit table explains the European terms and the extra cost.
- **Licence wording:**
  - There were no MC or DOT numbers in the code after all.
  - The record reads "days with your licence", and the directory "Takes new operators" (`Words.Authority` and `Words.NewAuthorities`).
  - The Brokers tab's guide and record line say the same in ETS2.
  - The setup screen's heading ("Your truck, your authority") is left alone, because it shows before a game is chosen.
- **Tests:** `oo-ets2-terms` (15 checks) covers:
  - the south's and the north's terms by tier, and shippers on 30 days;
  - licence wording;
  - factoring the same load at net 30, 60 and 90: 2.5%, 3.5% and 4.5%, matching what the page showed.

### 6. Seasons (medium, data)

`Seasons` is built from US freight patterns. ETS2 needs its own table on the same five kinds of freight (retail, produce, grain, building, fuel), over the ETS2 regions. First guesses, to be tuned by playing:

- **Produce**:
  - Spain and Morocco north to the rest of Europe from November to May;
  - Italian and Spanish summer fruit from June to September.
- **Grain**: the harvest from July to September in the Eastern, Central and Benelux & France regions.
- **Building**: down in the Nordic and Baltic winter; steady elsewhere.
- **Retail**: the Christmas peak from October to December; soft in January and February.
- **The August shutdown**: factories in France, Italy and Spain close for much of August, so freight out of them is soft.
- **Fuel**: heating fuel in the northern winter.

### 7. Home life (small)

- `HomeLife` puts Thanksgiving, Christmas and New Year's Day on the calendar. For ETS2: Christmas, New Year and Easter, with Easter worked out per year on the app's own calendar.
- The original plan's rule stands: in ETS2 the law (the Mobility Package's home ceiling, already in Core) also sends the driver home, and where the two disagree the law wins.

*Sections 6 and 7 built 2026-12-10.* As built:
- **Seasons** (`Seasons.Ets2Index`): `Seasons.Index` now picks the career's game. ATS's table is unchanged (`AtsIndex`). The European curves on the five kinds:
  - **Retail:** a soft January and February (0.85); the Christmas peak, 1.15 in October and 1.2 in November and December.
  - **Produce:**
    - Iberia: 1.25 in December to February, easing to 1.1 by May, 1.05 to 1.1 through the summer fruit.
    - Italy & Balkans, South-east and the Middle East: summer fruit, 1.15 to 1.2 from June to September.
    - Elsewhere: close to flat.
  - **Grain:** the harvest in Eastern, Central and Benelux & France: 1.15 in July, 1.25 in August, 1.2 in September.
  - **Building:** the Nordic and Baltic winter, 0.7 in December to February; steady elsewhere.
  - **Fuel:** heating fuel in the northern winter (British Isles, Central, Nordic, Baltic, Eastern).
  - **The August shutdown:** in Benelux & France, Italy & Balkans and Iberia, retail, building and fuel drop to 0.85 or less. Produce and grain carry on.
- **Region names in sentences** (`Seasons.The`): ATS keeps "the Midwest". In ETS2 a region is said as "central Europe", "Iberia", "the Baltic states", "Benelux and France" and so on. This is used in the season notes, lane offers and lane messages, the where-to answers, and "my freight's in…".
- **Easter** (`HomeLife.EasterDay`):
  - The western date, from the Gregorian computus, moved to the nearest Sunday on the app's own weekdays, as Thanksgiving is kept on the app's Thursday.
  - With a family, Easter takes Thanksgiving's place on the calendar, beside Christmas and New Year's Day.
  - Freight is quiet from Good Friday to Easter Monday.
- **Not done here:** the Mobility Package's home ceiling in home life belongs with cabotage, so it's moved to step 7.
- **Tests:** `oo-ets2-seasons` (15 checks) covers:
  - August: the shutdown in Iberia and France, the harvest in central Europe, the European wording;
  - December: Spanish produce, the Nordic winter, the Christmas peak;
  - Easter on its Sunday, with freight quiet over it;
  - an ATS career keeping Thanksgiving and the US seasons.

### 8. Cabotage and returning the truck (small, if the check holds)

- Refusal on the board comes from `DispatchEngine.Evaluate` already.
- **Recording** does not. Core counts a cabotage operation in `TripService` at close-out (`Cabotage.Record`). Owner-Operator closes trips with its own `Run.Close`, so the count would never move and the 3-in-7 limit would never bite. `Run.Close` must call `Cabotage.Record`.
- Show the remaining cabotage on the Exchange tab and the board (`Cabotage.View`), as the Dispatcher does.
- The 8-week return-the-truck rule: the European Court annulled it on 4 October 2024 (see the Dispatcher plan's sources). Follow whatever Core does now; do not add it separately.

*Built 2026-12-10.* As built:
- **The check didn't hold.** Owner-Operator ranks the board through `LoadPlanner.Plan` in `LoadDesk.View`, not `DispatchEngine.Evaluate`, so cabotage was never checked.
  - `LoadDesk.View` now calls `Cabotage.Check`. A refusal goes in a new `LoadView.Refusals`; an allowed cabotage load gets the note "load 1 of 3…".
  - A new `LoadView.Runnable` (makeable, within the skills, lawful) replaces the four separate filters in `Calls.Pick` and `Lanes`. No forwarder offers a refused load, and `Exchange.Bid` refuses it with the law's words.
  - The board shows a red "cabotage: not allowed" badge. The exchange marks the posting and shows no Bid button.
- **Recording:** `Run.Close` calls `Cabotage.Record` after the trip is delivered, as `TripService` does. An international delivery abroad opens the period, each domestic load abroad spends one, and a delivery home ends it.
- **Shown:** the snapshot carries `cabotage` (`Cabotage.View`; null in ATS). The board and the Exchange tab show it in a line, with any countries on their four days off.
- **Returning the truck:** Core has no 8-week rule (it was annulled), so nothing was added.
- **The driver's four weeks** (moved here from section 7):
  - In ETS2 the home promise can't be set past `MobilityPackage.HomeCeilingDays` (28). A start asking for more is capped.
  - The page's field stops at 28 and says why.
  - ATS keeps 5 to 42.
- **Tests:** `oo-ets2-cabotage` (14 checks) covers:
  - a French domestic load refused before any international delivery, on the board and the exchange;
  - Dortmund to Paris opening the period;
  - three French loads counted, then the fourth refused while a load out is fine;
  - 28 days kept and 35 refused in ETS2, and both allowed in ATS with no cabotage.

### 9. Units and wording sweep (medium, mechanical)

- In the C#: about 30 places write `$`, "a mile", "/mi" or "per mile" directly. Route them through `Units`.
- In `ui/app.js`: about 22 "mi" and 23 "gal" in the text. Route them through the unit labels the server sends, as the Dispatcher's UI does.
- `Lanes` mentions IFTA, which is American. Remove it, or find a European equivalent.

*Built 2026-12-10.*
- **One rule for units, as in the Dispatcher.** The API stores and takes US figures everywhere: miles, gallons, pounds, money per mile. The page shows and reads the career's units, converting both ways. This reverses step 1's note: the opening odometer is converted by the page, not the server.
- **The snapshot** now carries `units` (`Units.View`) and `gameName`.
- **On the page**: about 75 places use the helpers (`dist`, `perDist`, `vol`, `fuelPrice`, `econ`, `wt`, and `toMi`/`toGal`/`toLb`/`toPerMile` for what is typed). "State" labels and headings read "Country", and "ATS" in running text names the career's game.
- **On the server**: every distance, rate and fuel figure written into text goes through `Units`. ATS wording is unchanged.
- **Found on the way: the phone AI's figure check knew only dollars.** In ETS2, a model that changed a euro figure would have passed. It now recognises €, £ and CHF too.
- **The phone AI's intent reader** gets a prompt per game, with countries and ETS2's regions in ETS2. Its fallback matches country names.
- Tolls: ETS2 charges at toll gates, and Owner-Operator's Monday game-bank check already catches money that went out unlogged (`Finance`). Nothing new is needed for 0.93. A per-country toll estimate in the profit ranking is an open question.

### 10. Manuals and tests

- The Owner-Operator manual gains an ETS2 section: forwarders, the exchange, payment terms and cabotage.
- New `oo-*` suites run an ETS2 career:
  - **`oo-ets2-start`**: an ETS2 career starts; € and km throughout; the ETS2 truck; no US word in any view.
  - **`oo-ets2-regions`**: forwarders are generated in ETS2 regions; seasons and the market report use them.
  - **`oo-exchange`**:
    - postings come from the board read in;
    - a bid under the winning price wins and books the load;
    - a bid over it loses;
    - the answer waits for the clock;
    - the answer cannot be re-rolled;
    - a cancelled subscription closes the exchange.
  - **`oo-exchange-ladder`**: a new career gets no forwarder calls; the record builds on the exchange; forwarders ring at Established.
  - **`oo-ets2-pay`**: payment terms by region; factoring a long invoice.
  - **`oo-ets2-cabotage`**: a 4th domestic load in 7 days abroad is refused; `Run.Close` records each operation.
- A **US-words check** over every ETS2 view, as the Dispatcher's ETS2 suite does: no "mi", "$", "gal", "MC", "DOT", "IFTA" or "Thanksgiving".
- Every existing ATS `oo-*` suite passes unchanged at every step.

*Built 2026-12-10.* As built:
- **The manual** has a new chapter 18, "Euro Truck Simulator 2": what changes on screen, forwarders, the exchange (with four screenshots, the first time the Exchange tab was seen in a browser), payment terms and factoring, cabotage, the four-week home rule, and Europe's freight year with Easter. Quick reference and Questions move to 19 and 20, and Quick reference gains five ETS2 rows. The cover says 0.93 and both games, and chapter 1 no longer says "ATS only". The screenshots come from a new ETS2 section in `docs/owner-operator/shoot.cjs`.
- **The suites** ended up named by step, not as listed above: `oo-ets2-start` (with the US-words check), `oo-ets2-forwarders`, `oo-ets2-terms`, `oo-ets2-exchange`, `oo-ets2-seasons` and `oo-ets2-cabotage`.
- **Found by the screenshots and fixed:**
  - The page showed times of day in 12-hour form in every career. In ETS2 it now uses the 24-hour clock, as the Dispatcher does, including the examples in the boxes and the setup screen's starting time.
  - Eight leftover "broker" words on the page now follow the game: the directory's column heading and hint, the earnings table, the dock note, the credit grades, home life and the trailer hint.
  - The directory's region picker read "Work DE's region". In ETS2 it now names the region ("Work Central").
- **Final run:** 5,916 checks across 254 suites, 0 failed. Packaged as `TruckSimOwnerOperator-v0.93-alpha.zip` in Downloads.

## Build order

1. **Regions and the gate.** Route all region calls through `Carriers.RegionOf` and the profile's list; prove ATS is unchanged. Then lift the gate and the dropdown, with the ETS2 starting figures.
2. **Units and wording sweep** (section 9), with the US-words check.
3. **Forwarders**: names, reps, voice in `Templates` and `PhoneAi`, and calls starting at Established in ETS2.
4. **Getting paid**: terms by region, factoring on long terms, the Community licence wording.
5. **The exchange**: postings, bids, the winning price, the answer delay, the subscription and the Exchange tab. The biggest step.
6. **Seasons and home life**: the European tables and Easter.
7. **Cabotage**: `Run.Close` records operations, and the remaining count is shown.
8. **Manual and finishing**: the ETS2 manual section, then the full suite, then package to Downloads as **Owner-Operator 0.93**.

## Open questions

1. **Exchange answer delay and winning price.** The 20 to 90 minutes and the margins above are first guesses. Tune by playing.
2. **Does ATS get the exchange too?** US owner-operators use load boards (DAT, Truckstop) heavily. It would be a small step once the ETS2 one works, but it changes how an ATS career starts.
3. **The Middle East region**: its own forwarders, or merged into South-east?
4. **Factoring long invoices**: one fee by credit, as now, or more for longer terms?
5. **Tolls in the profit ranking**: leave them to the Monday bank check, or estimate them per country per km?
6. **The subscription figure**: €180 a month is a guess between the two real services. Check what they charge and how the game's pay compares.
7. **Net 30 in game time**: settled 2026-12-10 for ETS2. Terms are real and counted in game days, as in ATS, and long terms cost more to factor (step 4).
