using GameServer.Core.World;

namespace GameServer.Data.Terrain.Generation;

/// <summary>
/// The PoE2 endgame's tables as the Gateway serves them (PORTING-POE2.md wave 105, Game_POE2_ENDGAME=1), read from
/// Data/Balance of build 26744644 (offsets from data/schema, checked against the rows with scripts/re/poe2/dat.py):
/// <list type="bullet">
/// <item>WorldAreas (0x2e0-byte rows): Id +0, IsTown +0x14, AreaLevel +0x26, HASH16 +0x2a, Topologies +0x60,
/// Bosses_MonsterVarietiesKeys +0x9c (rows of MonsterVarieties, Id +0);</item>
/// <item>EndgameMaps (0xf1): WorldArea +0. 174 rows: row 0 is G_Endgame_Town, the hub; then the maps (MapBloomingField
/// ...), the quest and pinnacle maps, PlayerAtlasHideout;</item>
/// <item>EndgameMapLocations (0x48): Map +0 (EndgameMaps), Biomes +0x14 (EndgameMapBiomes), the weights +0x38 (i32 list
/// beside Biomes; empty: none given). 246 rows, 166 maps;</item>
/// <item>EndgameMapBiomes (0xa0): Id +0, WorldArea +0x30, BossWorldArea +0x40. Water, Mountain, Grass, Forest, Swamp,
/// Desert, the four cities, Ocean, Island, OriathCity;</item>
/// <item>MapTiers (0x10): Tier +0, Level +4 (1 → 65 ... 16 → 80).</item>
/// </list>
/// </summary>
public static class Poe2EndgameData
{
    /// <summary>What the Gateway needs: the Atlas rules, the tiers' levels and the areas to serve (the hub, a town, and
    /// every EndgameMaps area with a topology).</summary>
    public sealed record Endgame(Poe2Atlas.Rules Rules, Poe2Waystones.Tiers Tiers, IReadOnlyList<Poe2Areas.Area> Areas);

    /// <summary>Reads the tables through <paramref name="read"/>; null when WorldAreas or EndgameMaps is missing.</summary>
    public static Endgame? Load(Func<string, byte[]?> read)
    {
        byte[]? Table(string name) => read($"Data/Balance/{name}.datc64") ?? read($"Data/{name}.datc64");
        if (Table("WorldAreas") is not { } worldAreas || Table("EndgameMaps") is not { } endgameMaps) return null;
        return Build(worldAreas, endgameMaps, Table("EndgameMapLocations"), Table("EndgameMapBiomes"), Table("MapTiers"), Table("MonsterVarieties"));
    }

    /// <summary>Builds the endgame from the tables' bytes (the optional ones may be null).</summary>
    public static Endgame? Build(byte[] worldAreas, byte[] endgameMaps, byte[]? locations, byte[]? biomes, byte[]? mapTiers, byte[]? varieties)
    {
        var wa = new RawDat(worldAreas);
        var em = new RawDat(endgameMaps);
        if (wa.Count == 0 || em.Count == 0) return null;
        string? AreaId(int row) => row >= 0 && row < wa.Count ? wa.String(row, 0) : null;
        var mapAreas = Enumerable.Range(0, em.Count).Select(r => em.Ref(r, 0)).ToList();
        if (AreaId(mapAreas[0]) is not { } hub) return null;

        // Biomes: the land ones (a WorldArea, no BossWorldArea) fill the layout.
        var biomeIds = new List<string>();
        var landBiomes = new List<string>();
        if (biomes is not null)
        {
            var b = new RawDat(biomes);
            for (int r = 0; r < b.Count; r++)
            {
                string id = b.String(r, 0);
                biomeIds.Add(id);
                if (b.RowSize >= 0x50 && b.Ref(r, 0x30) >= 0 && b.Ref(r, 0x40) < 0) landBiomes.Add(id);
            }
        }

        // Each map's weight per biome.
        var weights = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        if (locations is not null)
        {
            var l = new RawDat(locations);
            for (int r = 0; r < l.Count; r++)
            {
                int map = l.Ref(r, 0);
                if (map < 0 || map >= mapAreas.Count || AreaId(mapAreas[map]) is not { } area) continue;
                var bs = l.RefList(r, 0x14);
                var ws = l.RowSize >= 0x48 ? l.I32List(r, 0x38) : [];
                var w = weights.TryGetValue(area, out var known) ? known : weights[area] = new(StringComparer.Ordinal);
                for (int i = 0; i < bs.Length; i++)
                {
                    if (bs[i] < 0 || bs[i] >= biomeIds.Count) continue;
                    // No weights at all: each biome 100; a shorter list leaves the rest at 0 (never spawned).
                    int weight = ws.Length == 0 ? 100 : i < ws.Length ? ws[i] : 0;
                    w[biomeIds[bs[i]]] = Math.Max(w.GetValueOrDefault(biomeIds[bs[i]]), weight);
                }
            }
        }

        var mv = varieties is null ? null : new RawDat(varieties);
        string[] varietyIds = mv is null ? [] : [.. Enumerable.Range(0, mv.Count).Select(r => mv.String(r, 0))];
        var bosses = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var areas = new List<Poe2Areas.Area>();
        foreach (int row in mapAreas.Distinct())
        {
            if (AreaId(row) is not { } id) continue;
            bool town = wa.Bool(row, 0x14);
            int topologies = wa.RefList(row, 0x60).Length;
            if (topologies == 0) continue;
            if (wa.RowSize >= 0xac)
            {
                var list = wa.RefList(row, 0x9c).Where(v => v >= 0 && v < varietyIds.Length).Select(v => varietyIds[v]).ToList();
                if (list.Count > 0) bosses[id] = list;
            }
            areas.Add(new Poe2Areas.Area(id, wa.U16(row, 0x2a), (byte)Math.Clamp(wa.I32(row, 0x26), 1, 255), [], town, 10));
        }

        var tiers = new Dictionary<int, int>();
        if (mapTiers is { Length: >= 12 })
        {
            var t = new RawDat(mapTiers);
            // Only keep tiers supported by MapRun and levels usable by the encounter. A bad duplicate must not
            // overwrite a working row. Missing rows still use Tiers.LevelOf's default for that tier.
            for (int r = 0; t.RowSize >= 8 && r < t.Count; r++)
            {
                int tier = t.I32(r, 0), level = t.I32(r, 4);
                if (tier is >= 1 and <= 16 && level is >= 1 and <= 100) tiers[tier] = level;
            }
        }

        var maps = weights.Where(kv => kv.Key != hub && areas.Any(a => a.Id == kv.Key))
            .Select(kv => new Poe2Atlas.MapChoice(kv.Key, kv.Value)).OrderBy(m => m.Area, StringComparer.Ordinal).ToList();
        var rules = new Poe2Atlas.Rules(hub, landBiomes.Count > 0 ? landBiomes : biomeIds, maps, bosses);
        return new Endgame(rules, tiers.Count > 0 ? new Poe2Waystones.Tiers(tiers) : Poe2Waystones.Tiers.Default, areas);
    }
}
