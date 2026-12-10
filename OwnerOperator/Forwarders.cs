using TruckSimDispatcher.Services;

namespace TruckSimOwnerOperator;

/// <summary>
/// The ETS2 side of the broker roster: European forwarders, named in the language of the country they sit in, with
/// somebody from that country on the phone. Fictional, always, for the same reason as the US brokers: a firm that pays
/// late or goes under must not carry a real company's name. See the ETS2 plan, "Forwarders".
/// </summary>
public static class Forwarders
{
    /// <summary>The first half of a firm's name: coined words, no country's in particular.</summary>
    private static readonly string[] First =
    {
        "Aquila", "Baltis", "Corvana", "Danubia", "Estrel", "Falkner", "Grenzweg", "Helvo", "Istra", "Jadran",
        "Kestrel", "Lumen", "Meridia", "Nordlys", "Orkan", "Polaris", "Quadra", "Rivabella", "Silvan", "Terrano",
        "Ulmara", "Valdora", "Westwind", "Zefiro", "Alba Nova", "Carpatia", "Eiderland", "Montaro", "Septentrio",
        "Brava", "Castellum", "Duna", "Fjordline", "Galanta", "Hollandia", "Isarco", "Karst", "Lindgard", "Mistral",
        "Novaterra", "Oderland", "Pannon", "Rennweg", "Sorrento", "Tauern", "Vistra",
    };

    /// <summary>What a forwarder calls itself at home.</summary>
    private static string[] Second(string country) => Group(country) switch
    {
        "de" => new[] { "Spedition", "Logistik", "Transporte" },
        "fr" => new[] { "Transports", "Logistique", "Affrètement" },
        "nl" => new[] { "Expeditie", "Transport", "Logistiek" },
        "it" => new[] { "Spedizioni", "Trasporti", "Logistica" },
        "es" => new[] { "Transportes", "Logística" },
        "pt" => new[] { "Transportes", "Logística" },
        "pl" => new[] { "Spedycja", "Transport", "Logistyka" },
        "cz" => new[] { "Spedice", "Logistika" },
        "sk" => new[] { "Špedícia", "Logistika" },
        "hu" => new[] { "Szállítmányozás", "Logisztika" },
        "nordic" => new[] { "Spedition", "Frakt", "Logistik" },
        "fi" => new[] { "Kuljetus", "Logistiikka" },
        "uk" => new[] { "Freight Forwarding", "Logistics", "Haulage" },
        "tr" => new[] { "Lojistik", "Nakliyat" },
        _ => new[] { "Logistics", "Transport", "Cargo" },
    };

    /// <summary>First names by language, so the rep sounds like the city the forwarder is in.</summary>
    private static string[] Reps(string country) => Group(country) switch
    {
        "de" => new[] { "Jens", "Katrin", "Lukas", "Sabine", "Uwe", "Anke", "Florian", "Heike", "Tobias", "Birgit", "Stefan", "Jana",
                  "Markus", "Claudia", "Dirk", "Nadine", "Sven", "Monika", "Kai", "Petra" },
        "fr" => new[] { "Julien", "Camille", "Nicolas", "Élodie", "Mathieu", "Sandrine", "Olivier", "Aurélie", "Thierry", "Céline" },
        "nl" => new[] { "Joris", "Femke", "Bram", "Sanne", "Thijs", "Anouk", "Ruud", "Ilse" },
        "it" => new[] { "Marco", "Giulia", "Luca", "Francesca", "Davide", "Chiara", "Paolo", "Silvia", "Andrea", "Elena" },
        "es" => new[] { "Javier", "Lucía", "Sergio", "Marta", "Raúl", "Carmen", "Álvaro", "Pilar", "Diego", "Nuria" },
        "pt" => new[] { "João", "Inês", "Tiago", "Rita", "Rui", "Sofia", "Pedro", "Ana" },
        "pl" => new[] { "Tomasz", "Agnieszka", "Piotr", "Katarzyna", "Marcin", "Magda", "Paweł", "Ewa" },
        "cz" or "sk" => new[] { "Jakub", "Petra", "Martin", "Lenka", "Ondřej", "Zuzana", "Tomáš", "Jana" },
        "hu" => new[] { "Gábor", "Eszter", "Zoltán", "Katalin", "Bence", "Réka" },
        "nordic" => new[] { "Erik", "Ingrid", "Lars", "Sofie", "Mikkel", "Astrid", "Nils", "Karin", "Henrik", "Freja" },
        "fi" => new[] { "Mikko", "Aino", "Jukka", "Sanna", "Teemu", "Riikka" },
        "baltic" => new[] { "Andris", "Laura", "Tomas", "Ieva", "Mart", "Kadri", "Jonas", "Līga" },
        "ro" => new[] { "Andrei", "Ioana", "Mihai", "Elena", "Bogdan", "Raluca" },
        "bg" => new[] { "Georgi", "Desislava", "Ivan", "Mariya", "Dimitar", "Petya" },
        "gr" => new[] { "Nikos", "Eleni", "Giorgos", "Katerina", "Yannis", "Sofia" },
        "tr" => new[] { "Emre", "Ayşe", "Mehmet", "Zeynep", "Burak", "Elif" },
        "balkan" => new[] { "Luka", "Ivana", "Marko", "Maja", "Nikola", "Tea" },
        "uk" => new[] { "Gareth", "Siobhan", "Callum", "Fiona", "Darren", "Kirsty", "Liam", "Aoife", "Nigel", "Claire" },
        _ => new[] { "Alex", "Sam", "Daniel", "Nina", "Adam", "Eva" },
    };

    private static string Group(string country) => (country ?? "").Trim().ToUpperInvariant() switch
    {
        "DE" or "AT" or "CH" or "LI" or "LU" => "de",
        "FR" or "MC" => "fr",
        // Belgium is both; the Dutch half has more of the freight.
        "NL" or "BE" => "nl",
        "IT" or "MT" => "it",
        "ES" or "AD" => "es",
        "PT" => "pt",
        "PL" => "pl",
        "CZ" => "cz",
        "SK" => "sk",
        "HU" => "hu",
        "DK" or "NO" or "SE" or "IS" => "nordic",
        "FI" => "fi",
        "EE" or "LV" or "LT" => "baltic",
        "RO" or "MD" => "ro",
        "BG" => "bg",
        "GR" or "CY" => "gr",
        "TR" => "tr",
        "SI" or "HR" or "BA" or "RS" or "ME" or "MK" or "AL" or "XK" => "balkan",
        "UK" or "IE" or "IM" or "JE" or "GG" => "uk",
        _ => "",
    };

    /// <summary>
    /// A name no forwarder in this career has yet, in the country's own words. A coined first half nobody uses yet
    /// where there is one, so two firms rarely share it; after that, any free pairing; after that, a number.
    /// </summary>
    public static string NewName(Random rng, string country, HashSet<string> taken)
    {
        var second = Second(country);
        var usedFirst = taken.Select(t => First.FirstOrDefault(f => t.StartsWith(f + " ", StringComparison.Ordinal))).OfType<string>().ToHashSet();
        var fresh = First.Where(f => !usedFirst.Contains(f)).ToList();
        if (fresh.Count > 0) return $"{fresh[rng.Next(fresh.Count)]} {second[rng.Next(second.Length)]}";
        var free = First.SelectMany(f => second.Select(s => $"{f} {s}")).Where(n => !taken.Contains(n)).ToList();
        if (free.Count > 0) return free[rng.Next(free.Count)];
        var baseName = $"{First[rng.Next(First.Length)]} {second[rng.Next(second.Length)]}";
        var n = 2;
        while (taken.Contains($"{baseName} {n}")) n++;
        return $"{baseName} {n}";
    }

    /// <summary>
    /// How long a European forwarder takes to pay, in game days, as the trade does: 30 to 60 days in the north and west,
    /// 45 to 60 in the east, 60 to 90 in the south. Starters are slowest, premium forwarders fastest; a starter's
    /// <paramref name="slower"/> is the same draw that picks net 30 or 45 for a US starter. Decided with the project owner on
    /// 2026-12-10: real terms, in game days, as ATS's are.
    /// </summary>
    public static int DaysToPay(string region, string tier, bool slower = false)
    {
        var (starter, slowStarter, established, premium) = Band(region) switch
        {
            "south" => (75, 90, 75, 60),
            "east" => (60, 60, 60, 45),
            _ => (45, 60, 45, 30),
        };
        return tier switch
        {
            BrokerTiers.Starter => slower ? slowStarter : starter,
            BrokerTiers.Established => established,
            _ => premium,
        };
    }

    /// <summary>The companies that hire directly pay on 30 days wherever they are: big firms, the trade's best payers.</summary>
    public const int ShipperDaysToPay = 30;

    private static string Band(string region) => region switch
    {
        "Iberia" or "Italy & Balkans" or "South-east" or "Middle East" => "south",
        "Eastern" or "Baltic" => "east",
        _ => "north",
    };

    /// <summary>Somebody from the forwarder's own country to answer the phone, not already on another desk if it can be helped.</summary>
    public static string NewRep(Random rng, string country, HashSet<string> taken)
    {
        var local = Reps(country);
        var free = local.Where(r => !taken.Contains(r)).ToList();
        if (free.Count > 0) return free[rng.Next(free.Count)];
        // A desk with every local name taken borrows a neighbour's: any name nobody has, then any local one.
        var anyFree = Reps("").Where(r => !taken.Contains(r)).ToList();
        return anyFree.Count > 0 ? anyFree[rng.Next(anyFree.Count)] : local[rng.Next(local.Length)];
    }
}

/// <summary>
/// The words that differ between the games on the phone and in the log: a US broker and a rate con, or a European
/// forwarder and a transport order. Everything the rules decide is the same in both.
/// </summary>
public static class Words
{
    private static bool Eu => Seasons.IsEts2;

    public static string Broker => Eu ? "forwarder" : "broker";
    public static string Brokers => Eu ? "forwarders" : "brokers";
    public static string BrokerCap => Eu ? "Forwarder" : "Broker";
    public static string BrokersCap => Eu ? "Forwarders" : "Brokers";
    /// <summary>The paper that confirms a booked load, as said on the phone.</summary>
    public static string RateCon => Eu ? "transport order" : "rate con";
    public static string RateConfirmation => Eu ? "transport order" : "rate confirmation";
    /// <summary>The place a driver wants to get out of.</summary>
    public static string State => Eu ? "country" : "state";
    /// <summary>The licence to haul for hire: a US authority, or an EU Community licence.</summary>
    public static string Authority => Eu ? "licence" : "authority";
    /// <summary>A carrier just starting out, as a broker says it.</summary>
    public static string NewAuthority => Eu ? "a new operator" : "a new authority";
    public static string NewAuthorities => Eu ? "new operators" : "new authorities";
    /// <summary>How a broker's payment arrives.</summary>
    public static string Payment => Eu ? "transfer" : "check";
}
