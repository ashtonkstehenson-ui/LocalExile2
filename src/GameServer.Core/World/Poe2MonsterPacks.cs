using System.Text.Json;

namespace GameServer.Core.World;

/// <summary>
/// The monster packs the server spreads over a PoE2 area (data/poe2/monster-packs.json, written by
/// scripts/re/poe2/monster_varieties.py from MonsterPacks and MonsterPackEntries). The level generation places only the
/// scripted monsters (Clearfell's capture has three zombies, Grelwood's none); the real server spawns the packs itself.
/// How many packs, and where, is ours: one per <see cref="CellsPerPack"/> walkable cells, on open ground, away from the
/// arrival and the exits and from each other. Which row each pack is, and what it is made of, is the data's
/// (PORTING-POE2.md, wave 66): a row by its weight in the area, MinCount–MaxCount members by entry weight, its leader
/// (BossMonsters) at BossMonsterSpawnChance percent, and its AdditionalMonsters.
/// </summary>
public static class Poe2MonsterPacks
{
    public const string DefaultPath = "data/poe2/monster-packs.json";

    /// <summary>A pack row's leader: <see cref="Count"/> of <see cref="Varieties"/> (each picked evenly) at
    /// <see cref="Chance"/> percent (MonsterPacks BossMonsterSpawnChance, BossCount, BossMonsters).</summary>
    public sealed record Leader(int Chance, int Count, IReadOnlyList<string> Varieties);

    /// <summary>A MonsterPacks row: between Min and Max members, each a variety picked by weight; its weight among the
    /// area's rows, its leader, the members every pack of it has (AdditionalMonsters × AdditionalCounts), and whether
    /// it can be magic or rare (<see cref="Upgrade"/>: the row's bool at +0xa6, false on big single monsters, patrols
    /// and formations).</summary>
    public sealed record Pack(string Id, int Min, int Max, IReadOnlyList<(string Variety, int Weight)> Entries,
        int Weight = 1, Leader? Leader = null, IReadOnlyList<(string Variety, int Count)>? Additional = null, bool Upgrade = true);

    /// <summary>Walkable cells per pack, and the bounds of the count (ours; Clearfell gets about 20).</summary>
    public const int CellsPerPack = 12000, MinimumPacks = 4, MaximumPacks = 40;

    /// <summary>How far a pack starts from the arrival and the exits, from another pack, and how far its members
    /// stand from its centre (cells).</summary>
    public const int ClearOfArrival = 60, ClearOfPacks = 35, PackRadius = 6;

    /// <summary>Whether packs get their leaders and additional members (<c>Game_POE2_PACK_EXTRAS=0</c>: only the
    /// MinCount–MaxCount entries, as before wave 66).</summary>
    public static bool Extras { get; set; } = Environment.GetEnvironmentVariable("Game_POE2_PACK_EXTRAS") != "0";

    /// <summary>The packs by WorldAreas id; empty without the file.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<Pack>> Load(string path = DefaultPath)
    {
        if (!File.Exists(path)) return new Dictionary<string, IReadOnlyList<Pack>>();
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var areas = new Dictionary<string, IReadOnlyList<Pack>>();
        foreach (var area in doc.RootElement.EnumerateObject())
            areas[area.Name] = [.. area.Value.EnumerateArray().Select(Read)];
        return areas;
    }

    /// <summary>The later acts' packs (wave 99: `POE2_LATER_ACTS=1 monster_varieties.py` writes them apart), read only
    /// with Game_POE2_LATER_ACTS=1.</summary>
    public const string LaterPath = "data/poe2/monster-packs-later.json";

    /// <summary>Optional map packs. The Gateway loads them only with Game_POE2_ENDGAME=1.</summary>
    public const string EndgamePath = "data/poe2/monster-packs-endgame.json";

    /// <summary>Act 1's packs with the later file's areas added; an area both have keeps Act 1's.</summary>
    public static IReadOnlyDictionary<string, IReadOnlyList<Pack>> WithLater(IReadOnlyDictionary<string, IReadOnlyList<Pack>> act1,
        IReadOnlyDictionary<string, IReadOnlyList<Pack>> later)
    {
        var merged = new Dictionary<string, IReadOnlyList<Pack>>(act1);
        foreach (var (area, packs) in later) merged.TryAdd(area, packs);
        return merged;
    }

    static Pack Read(JsonElement p)
    {
        static string MemberId(JsonElement value)
        {
            string? id = value.GetString();
            return !string.IsNullOrWhiteSpace(id) ? id : throw new JsonException("A pack member needs a variety id.");
        }

        var entries = p.GetProperty("entries");
        if (entries.GetArrayLength() == 0) throw new JsonException("A monster pack needs at least one entry.");
        Leader? leader = p.TryGetProperty("leader", out var l)
            ? new(l.GetProperty("chance").GetInt32(), l.GetProperty("count").GetInt32(),
                [.. l.GetProperty("varieties").EnumerateArray().Select(MemberId)])
            : null;
        IReadOnlyList<(string, int)>? additional = p.TryGetProperty("additional", out var a)
            ? [.. a.EnumerateArray().Select(e => (MemberId(e[0]), e[1].GetInt32()))]
            : null;
        return new(p.GetProperty("id").GetString()!, p.GetProperty("min").GetInt32(), p.GetProperty("max").GetInt32(),
            [.. entries.EnumerateArray().Select(e => (MemberId(e[0]), e[1].GetInt32()))],
            p.TryGetProperty("weight", out var w) ? w.GetInt32() : 1, leader, additional,
            !p.TryGetProperty("upgrade", out var u) || u.GetBoolean());
    }

    /// <summary>The packs' members as placed objects, which <see cref="Poe2Monsters.InArea"/> makes monsters of.</summary>
    /// <param name="walkableCells">The walk map's walkable cell count: the number of packs follows it.</param>
    /// <param name="clear">The arrival and the exits: no pack starts near them.</param>
    /// <param name="packOf">Filled, when given, with each placed member's pack (0, 1, ... in placing order).</param>
    /// <param name="rows">Filled, when given, with each pack's row (by pack index).</param>
    public static List<Poe2Areas.PlacedObject> Place(IReadOnlyList<Pack> packs, Func<int, int, bool> walkable, int width,
        int height, int walkableCells, IReadOnlyList<(int X, int Y)> clear, Random random, List<int>? packOf = null,
        List<Pack>? rows = null)
    {
        var placed = new List<Poe2Areas.PlacedObject>();
        if (packs.Count == 0 || width <= 0 || height <= 0) return placed;
        int count = Math.Clamp(walkableCells / CellsPerPack, MinimumPacks, MaximumPacks);
        var centres = new List<(int X, int Y)>();
        for (int tries = 0; centres.Count < count && tries < count * 400; tries++)
        {
            var c = (X: random.Next(width), Y: random.Next(height));
            if (!Open(walkable, c, 3) || clear.Any(p => Near(p, c, ClearOfArrival)) || centres.Any(p => Near(p, c, ClearOfPacks)))
                continue;
            centres.Add(c);
            var pack = PickRow(packs, random);
            rows?.Add(pack);
            var members = Members(pack, random);
            for (int m = 0, spots = 0; m < members.Count && spots < members.Count * 30; spots++)
            {
                var at = (X: c.X + random.Next(-PackRadius, PackRadius + 1), Y: c.Y + random.Next(-PackRadius, PackRadius + 1));
                if (!Open(walkable, at, 1) || placed.Any(o => o.X == at.X && o.Y == at.Y)) continue;
                placed.Add(new(members[m], null, null, at.X, at.Y, (float)(random.NextDouble() * Math.Tau)));
                packOf?.Add(centres.Count - 1);
                m++;
            }
        }
        return placed;
    }

    /// <summary>One pack's varieties: MinCount–MaxCount entries by weight, then (with <see cref="Extras"/>) its
    /// leader at its chance and its additional members.</summary>
    public static List<string> Members(Pack pack, Random random)
    {
        int n = random.Next(Math.Max(1, pack.Min), Math.Max(pack.Min, pack.Max) + 1);
        var members = new List<string>();
        for (int i = 0; i < n; i++) members.Add(Pick(pack.Entries, random));
        if (!Extras) return members;
        if (pack.Leader is { Varieties.Count: > 0 } leader && random.Next(100) < leader.Chance)
            for (int i = 0; i < leader.Count; i++) members.Add(leader.Varieties[random.Next(leader.Varieties.Count)]);
        foreach (var (variety, extra) in pack.Additional ?? [])
            for (int i = 0; i < extra; i++) members.Add(variety);
        return members;
    }

    static Pack PickRow(IReadOnlyList<Pack> packs, Random random)
    {
        int total = packs.Sum(p => Math.Max(0, p.Weight));
        if (total <= 0) return packs[random.Next(packs.Count)];
        int roll = random.Next(total);
        foreach (var p in packs)
            if ((roll -= Math.Max(0, p.Weight)) < 0) return p;
        return packs[^1];
    }

    // Walkable around the cell (radius r): not against a wall, where the client would push the monster out.
    static bool Open(Func<int, int, bool> walkable, (int X, int Y) c, int r)
    {
        for (int dy = -r; dy <= r; dy++)
            for (int dx = -r; dx <= r; dx++)
                if (!walkable(c.X + dx, c.Y + dy)) return false;
        return true;
    }

    static bool Near((int X, int Y) a, (int X, int Y) b, int distance) =>
        (long)(a.X - b.X) * (a.X - b.X) + (long)(a.Y - b.Y) * (a.Y - b.Y) < (long)distance * distance;

    static string Pick(IReadOnlyList<(string Variety, int Weight)> entries, Random random)
    {
        int roll = random.Next(entries.Sum(e => e.Weight));
        foreach (var (variety, weight) in entries)
            if ((roll -= weight) < 0) return variety;
        return entries[^1].Variety;
    }
}
