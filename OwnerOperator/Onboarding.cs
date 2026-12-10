using TruckSimDispatcher.Models;
using TruckSimDispatcher.Services;

namespace TruckSimOwnerOperator;

/// <summary>What the first screen sends. See the plan, "The first screen".</summary>
public record StartRequest(
    string? Game,
    string? DriverName,
    string? HomeCity,
    string? HomeState,
    int Day,
    string? Time,
    int Level,
    int LongDistance,
    int HighValue,
    int Fragile,
    int JustInTime,
    List<string>? Adr,
    double Odometer,
    string? Preset,
    FamilyRequest? Family = null,
    int? EveryDays = null,
    int? StartMonth = null);

public record FamilyRequest(bool Partner, string? PartnerName, List<KidRequest>? Kids);
public record KidRequest(string? Name, string? Kind);

/// <summary>
/// The first screen: home, the clock, level and skills, the odometer and the preset. Everything Core needs to plan
/// the first load is built from it: a home garage, one truck there, power-only, and full clocks.
/// </summary>
public static class Onboarding
{
    public static readonly string[] Presets = { "Easy", "Normal", "Hard" };

    public static void Start(OoCareer c, StartRequest r)
    {
        if (c.Started) throw new InvalidOperationException("This career has already started. Reset it to begin again.");

        // Either game (ETS2 from 0.93). Choosing it activates that game's tables, which everything below reads: the
        // cities, the regions brokers are generated over, the units. A start refused part-way puts back the game the
        // career on file is in, so the server is not left reading the other one's tables.
        var game = GameSetup.Normalise(r.Game) ?? GameProfile.Ats.Id;
        try { StartIn(c, r, game); }
        catch
        {
            GameProfile.Activate(c.Game);
            Units.Activate(c.Game);
            throw;
        }
    }

    private static void StartIn(OoCareer c, StartRequest r, string game)
    {
        var s = new AppState();
        GameSetup.Choose(s, game);
        s.Settings = GameSetup.DefaultsFor(s, null);
        var ets2 = game == GameProfile.Ets2.Id;
        var gameName = GameProfile.For(s).ShortName;
        // The screenshot reader and the phone both run on the player's key once there is one. A career started from
        // another one already has it, carried across (OoStore.CreateCareer).
        s.Settings.AiEnabled = true;
        s.Settings.AnthropicApiKey = c.Game.Settings.AnthropicApiKey;
        if (!string.IsNullOrWhiteSpace(c.Game.Settings.AnthropicModel)) s.Settings.AnthropicModel = c.Game.Settings.AnthropicModel;

        var city = (r.HomeCity ?? "").Trim();
        var state = (r.HomeState ?? "").Trim().ToUpperInvariant();
        if (city.Length == 0 || state.Length == 0)
            throw new InvalidOperationException($"Where is home? The city and {(ets2 ? "country" : "state")} of the truck's home garage.");
        var market = Markets.Find(s, city, state);
        if (market == null && !Geo.Knows(city, state))
            throw new InvalidOperationException($"{city}, {state} is not a city I know in {gameName}. Pick it from the list.");
        if (market != null) { city = market.City; state = market.State; }

        if (r.Day < 1) throw new InvalidOperationException("The game's day number, off the clock in the game (Day 1 on a new profile).");
        var at = GameClock.FromDayTime(r.Day, r.Time)
                 ?? throw new InvalidOperationException("The game's time of day, as HH:MM.");
        if (r.Odometer < 0) throw new InvalidOperationException("The odometer cannot be negative.");
        // In miles, as every figure the API takes: the page converts what the player typed in the game's own unit.
        var odometer = r.Odometer;

        var preset = Presets.FirstOrDefault(p => p.Equals(r.Preset ?? "", StringComparison.OrdinalIgnoreCase)) ?? "Normal";
        var name = string.IsNullOrWhiteSpace(r.DriverName) ? "Owner-Operator" : r.DriverName.Trim();

        // A name given when the career was created stands; otherwise it is the driver's.
        s.CareerName = string.IsNullOrWhiteSpace(c.Game.CareerName) ? name : c.Game.CareerName.Trim();
        s.Onboarded = true;
        s.CreatedUtc = DateTime.UtcNow.ToString("o");

        // The home garage, as a yard of one. Core finds "home" through the terminal list.
        var home = new Terminal
        {
            Name = $"Home garage — {city}, {state}",
            City = city,
            State = state,
            Level = "Small",
            TruckCapacity = 1,
            IsHeadquarters = true,
            HasParking = true,
            HasFuel = market?.HasFuel ?? true,
        };
        s.Company.Name = name;
        s.Company.Terminals = new() { home };

        var truck = ets2 ? StartingTruckEts2(preset, odometer) : StartingTruck(preset, odometer);
        s.Trucks = new() { truck };

        s.Driver.Name = name;
        // Core's shipper and receiver rolls are seeded off the driver's id.
        s.Driver.EmployeeId = $"OO-{BrokerBook.Stable($"{name}|{city}|{state}|{s.Status.GameTime}") % 100000:00000}";
        s.Driver.HomeTerminalId = home.Id;
        s.Driver.AssignedTruckUnit = truck.Unit;
        s.Driver.Skills = new DriverSkills
        {
            LongDistance = Math.Clamp(r.LongDistance, 0, OoSkills.Max),
            HighValue = Math.Clamp(r.HighValue, 0, OoSkills.Max),
            Fragile = Math.Clamp(r.Fragile, 0, OoSkills.Max),
            JustInTime = Math.Clamp(r.JustInTime, 0, OoSkills.Max),
        };
        // Company home time is not how this app sends a driver home; home life is (see the plan, "Home time").
        s.Driver.HomeTimeIntervalDays = 0;

        s.Status.LocationCity = city;
        s.Status.LocationState = state;
        s.Status.LocationKind = "Garage";
        s.Status.LocationDetail = "Home garage";
        s.Status.GameTime = GameClock.Format(at);
        s.Status.AtsOdometer = odometer;
        s.Status.FuelPct = 100;
        s.Status.DutyStatus = "OffDuty";
        s.Status.Confirmed = true;

        // No trailer: freight-market jobs on the shipper's trailer, which Core models as drop and hook.
        var power = DropHook.Ensure(s);
        s.Driver.AssignedTrailerUnit = power.Unit;

        // A fresh profile starts rested, on the rules its game plans on: 561/2006 in ETS2 (9 hours, a 13-hour spread,
        // 4:30 to a break, 56 a week), as the planner reads them. The first status report then works out the 10-hour
        // days left this week (EuCounters.Derive).
        var rules = GameProfile.For(s).HosRuleset == "EU561"
            ? (s.Settings.EuHos ?? new EuHosRules()).AsPlanningRules(s.Settings.Hos)
            : s.Settings.Hos;
        s.Hos.DriveRemaining = rules.DriveLimit;
        s.Hos.ShiftRemaining = rules.ShiftLimit;
        s.Hos.BreakRemaining = rules.DrivingBeforeBreak;
        s.Hos.CycleRemaining = rules.CycleLimit;
        s.Hos.AsOfGameTime = s.Status.GameTime;
        s.Hos.Source = "Fresh start";
        s.Hos.Confirmed = true;

        // Home is the one city a fresh profile has discovered, and so the only place the first board can come from.
        s.Discovered.Add(new DiscoveredCity
        {
            City = city, State = state, DiscoveredGameTime = s.Status.GameTime,
            GarageAvailable = true, GarageOwned = true, Notified = true,
        });

        c.Game = s;
        c.Settings = new OoSettings
        {
            LongDistanceLimits = OoSettings.DefaultLongDistanceFor(s),
            CostPerMile = StartingCostPerMile(preset, ets2),
        };
        c.Profile = new OoProfile
        {
            DriverName = name,
            HomeCity = city,
            HomeState = state,
            Preset = preset,
            Level = Math.Max(0, r.Level),
            Skills = new OoSkills
            {
                LongDistance = s.Driver.Skills.LongDistance,
                HighValue = s.Driver.Skills.HighValue,
                Fragile = s.Driver.Skills.Fragile,
                JustInTime = s.Driver.Skills.JustInTime,
                Adr = (r.Adr ?? new()).Where(a => !string.IsNullOrWhiteSpace(a)).Select(a => a.Trim()).Distinct().ToList(),
            },
            StartedGameTime = s.Status.GameTime,
            StartOdometer = odometer,
        };
        c.Started = true;
        Finance.Ensure(c);

        // The broker roster, fixed for the career, and the directory: the brokers who work home.
        c.Brokers = BrokerBook.Generate(c);
        BrokerBook.Refresh(c);
        // ETS2: a new operator starts on the freight exchange, subscribed. See Exchange.
        if (Seasons.IsEts2) Exchange.Begin(c);
        // The month Day 1 falls in, before anything is scheduled off the calendar.
        c.StartMonth = r.StartMonth is >= 1 and <= 12 ? r.StartMonth.Value : 1;
        HomeLife.Begin(c);
        var family = new Family
        {
            Partner = r.Family?.Partner == true,
            PartnerName = r.Family?.PartnerName ?? "",
            Kids = (r.Family?.Kids ?? new()).Select(k => new Kid { Name = k.Name ?? "", Kind = k.Kind ?? "Daughter" }).ToList(),
        };
        HomeLife.SetFamily(c, family);
        c.HomeLife.EveryDays = r.EveryDays is >= 5 and <= 42 ? r.EveryDays.Value : HomeLife.SuggestedEveryDays(family);
        // ETS2: never past the Mobility Package's four weeks.
        c.HomeLife.EveryDays = MobilityPackage.CapInterval(s, c.HomeLife.EveryDays);

        OoStore.Log(c, "career", $"{name} starts out of {city}, {state}: {preset} preset, power-only, Long Distance {c.Profile.Skills.LongDistance}.");
    }

    /// <summary>
    /// A trailer the player bought in the game. It goes behind the truck: the Cargo Market opens, dock times follow it,
    /// and specialists for its trade will talk. Replaces any trailer owned before; power-only stays on the books.
    /// </summary>
    public static Trailer OwnTrailer(OoCareer c, string? type, string? gameId, int year)
    {
        if (Calls.ActiveBooking(c) is { } k) throw new InvalidOperationException($"Not while {k.Number} is on the truck. Deliver it first.");
        var t = Specialties.OwnableTrailers.FirstOrDefault(x => x.Equals((type ?? "").Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidOperationException($"Which kind of trailer: {string.Join(", ", Specialties.OwnableTrailers)}.");
        var s = c.Game;
        s.Trailers.RemoveAll(x => x.Unit == "T1");
        var trailer = new Trailer
        {
            Unit = "T1",
            GameId = (gameId ?? "").Trim(),
            Type = t,
            Division = t,
            Year = year > 1900 ? year : 0,
            Status = "InService",
            HomeTerminalId = s.Driver.HomeTerminalId,
            InGameGarage = true,
            IsCompanyOwned = true,
            AcquiredGameTime = s.Status.GameTime,
            Notes = "Your own trailer.",
        };
        s.Trailers.Add(trailer);
        s.Driver.AssignedTrailerUnit = trailer.Unit;
        OoStore.Log(c, "career", $"Bought a {t.ToLowerInvariant()} trailer. The Cargo Market is open, and specialists for its trade will talk.");
        return trailer;
    }

    /// <summary>Back to power-only: the shipper's trailer, off the Freight Market. An owned trailer stays on the books.</summary>
    public static void PowerOnly(OoCareer c)
    {
        if (Calls.ActiveBooking(c) is { } k) throw new InvalidOperationException($"Not while {k.Number} is on the truck. Deliver it first.");
        c.Game.Driver.AssignedTrailerUnit = DropHook.Ensure(c.Game).Unit;
        OoStore.Log(c, "career", "Running power-only: the shipper's trailer, off the Freight Market.");
    }

    /// <summary>
    /// The all-in running cost a preset starts with, per mile as every distance is kept. ATS: $1.55, $1.70 and $1.85 a
    /// mile. ETS2: about €1.10, €1.25 and €1.40 a kilometre, a first guess for a European owner-operator to be checked
    /// against the game's pay (the ETS2 plan, section 1). The player sets their own on the Settings tab.
    /// </summary>
    private static decimal StartingCostPerMile(string preset, bool ets2) => ets2
        ? (preset == "Easy" ? 1.77m : preset == "Hard" ? 2.25m : 2.01m)
        : (preset == "Easy" ? 1.55m : preset == "Hard" ? 1.85m : 1.70m);

    /// <summary>
    /// The ETS2 truck a preset starts with, off Core's European specs, on the same idea as ATS's: newer on Easy,
    /// older and thirstier otherwise. Fuel and economy are kept in US gallons and mpg like every figure, and read as
    /// litres and L/100 km on screen.
    /// </summary>
    private static Truck StartingTruckEts2(string preset, double odometer)
    {
        var spec = Ets2Data.TrucksAutomatic.First(t => preset == "Easy"
            ? t is { Make: "DAF", Model: "XF" }
            : t is { Make: "Mercedes-Benz", Model: "Actros" });
        return new Truck
        {
            Unit = "1",
            Make = spec.Make,
            Model = spec.Model,
            Year = spec.Year,
            Engine = spec.Engine,
            Horsepower = spec.Hp,
            Transmission = spec.Trans,
            TransmissionType = spec.TransType,
            CabConfig = spec.Cab,
            GovernedMph = spec.Governed,
            FuelCapacityGal = spec.Fuel,
            AvgMpg = spec.Mpg,
            InGameGarage = true,
            AtsOdometer = odometer,
            Status = "InService",
            Notes = "Your own truck. Match it to the one you bought in the game.",
        };
    }

    /// <summary>
    /// The truck a preset starts with. A placeholder until the Companion App supplies the real one; the player can
    /// edit it. Older is cheaper to buy and dearer to run, which the Companion App's costs will make bite.
    /// </summary>
    private static Truck StartingTruck(string preset, double odometer) => new()
    {
        Unit = "1",
        Make = preset == "Easy" ? "Freightliner" : "Peterbilt",
        Model = preset == "Easy" ? "Cascadia" : "579",
        Year = preset == "Easy" ? 2019 : 2013,
        CabConfig = "Sleeper",
        GovernedMph = 65,
        FuelCapacityGal = 240,
        AvgMpg = preset == "Easy" ? 6.8 : 6.0,
        InGameGarage = true,
        AtsOdometer = odometer,
        Status = "InService",
        Notes = "Your own truck. Match it to the one you bought in the game.",
    };
}
