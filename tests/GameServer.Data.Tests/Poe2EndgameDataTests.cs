using System.Buffers.Binary;
using System.Text;
using GameServer.Core.World;
using GameServer.Data.Terrain.Generation;

namespace GameServer.Data.Tests;

/// <summary>The endgame read from the game's tables (PORTING-POE2.md wave 105, Poe2EndgameData): made-up WorldAreas,
/// EndgameMaps, EndgameMapLocations, EndgameMapBiomes, MapTiers and MonsterVarieties rows at the offsets the client reads.</summary>
public class Poe2EndgameDataTests
{
    /// <summary>A .datc64 writer with i32 lists (Poe2CampaignTests.Dat writes 8-byte entries).</summary>
    sealed class Dat(int rowSize)
    {
        readonly List<byte[]> _rows = [];
        readonly List<byte> _var = [0xbb, 0xbb, 0xbb, 0xbb, 0xbb, 0xbb, 0xbb, 0xbb];

        public byte[] Row()
        {
            var row = new byte[rowSize];
            _rows.Add(row);
            return row;
        }

        public void String(byte[] row, int at, string s)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(at), (ulong)_var.Count);
            _var.AddRange(Encoding.Unicode.GetBytes(s + "\0\0"));
        }

        public void Refs(byte[] row, int at, params int[] indexes) => List(row, at, indexes.Select(i =>
        {
            var e = new byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(e, (ulong)i);
            return e;
        }));

        public void I32s(byte[] row, int at, params int[] values) => List(row, at, values.Select(BitConverter.GetBytes));

        void List(byte[] row, int at, IEnumerable<byte[]> entries)
        {
            var list = entries.ToList();
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(at), (ulong)list.Count);
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(at + 8), (ulong)_var.Count);
            foreach (var e in list) _var.AddRange(e);
        }

        public static void Ref(byte[] row, int at, int? index) =>
            BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(at), index is int i ? (ulong)i : 0xfefefefefefefefe);

        public byte[] ToArray()
        {
            var data = new List<byte>(BitConverter.GetBytes(_rows.Count));
            foreach (var r in _rows) data.AddRange(r);
            data.AddRange(_var);
            return [.. data];
        }
    }

    // WorldAreas: 0 G_Endgame_Town (town, 6510), 1 MapBloomingField (boss), 2 MapSavanna, 3 MapNoTopology.
    static byte[] WorldAreas()
    {
        var dat = new Dat(0x2e0);
        void Area(string id, bool town, ushort hash, int topologies, params int[] bosses)
        {
            var r = dat.Row();
            dat.String(r, 0, id);
            dat.String(r, 8, id + " name");
            r[0x14] = (byte)(town ? 1 : 0);
            dat.Refs(r, 0x16);
            BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(0x26), 65);
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(0x2a), hash);
            dat.Refs(r, 0x60, [.. Enumerable.Range(0, topologies)]);
            dat.Refs(r, 0x9c, bosses);
        }
        Area("G_Endgame_Town", true, 6510, 1);
        Area("MapBloomingField", false, 0x1111, 2, 1);
        Area("MapSavanna", false, 0x2222, 1);
        Area("MapNoTopology", false, 0x3333, 0);
        return dat.ToArray();
    }

    static byte[] EndgameMaps()
    {
        var dat = new Dat(0xf1);
        foreach (int area in new[] { 0, 1, 2, 3 }) Dat.Ref(dat.Row(), 0, area);
        return dat.ToArray();
    }

    // Biomes: 0 Water (no area), 1 Grass (land), 2 Forest (land), 3 EzomyteCity (a boss area: not land).
    static byte[] Biomes()
    {
        var dat = new Dat(0xa0);
        void Biome(string id, int? area, int? boss)
        {
            var r = dat.Row();
            dat.String(r, 0, id);
            dat.String(r, 0x28, id);
            Dat.Ref(r, 0x30, area);
            Dat.Ref(r, 0x40, boss);
        }
        Biome("Water", null, null);
        Biome("Grass", 2, null);
        Biome("Forest", 1, null);
        Biome("EzomyteCity", 1, 1);
        return dat.ToArray();
    }

    static byte[] Locations()
    {
        var dat = new Dat(0x48);
        void Location(int map, int[] biomes, int[] weights)
        {
            var r = dat.Row();
            Dat.Ref(r, 0, map);
            dat.Refs(r, 0x14, biomes);
            dat.Refs(r, 0x24);
            dat.I32s(r, 0x38, weights);
        }
        Location(0, [1, 2], []);              // the hub: no weights
        Location(1, [1, 2], [25, 75]);
        Location(2, [1, 2, 0], [40]);         // a shorter list: Forest and Water 0
        Location(3, [1], [100]);              // no topology: not served
        return dat.ToArray();
    }

    static byte[] MapTiers()
    {
        var dat = new Dat(0x10);
        for (int t = 1; t <= 16; t++)
        {
            var r = dat.Row();
            BinaryPrimitives.WriteInt32LittleEndian(r, t);
            BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(4), 64 + t);
        }
        return dat.ToArray();
    }

    static byte[] Varieties()
    {
        var dat = new Dat(0x10);
        dat.String(dat.Row(), 0, "Metadata/Monsters/Zombies/Zombie");
        dat.String(dat.Row(), 0, "Metadata/Monsters/CrowBell/CrowBellBossMap_");
        return dat.ToArray();
    }

    [Fact]
    public void The_hub_maps_biomes_weights_bosses_and_tiers_are_read()
    {
        var endgame = Poe2EndgameData.Build(WorldAreas(), EndgameMaps(), Locations(), Biomes(), MapTiers(), Varieties())!;

        Assert.Equal("G_Endgame_Town", endgame.Rules.Hub);
        Assert.Equal(["Grass", "Forest"], endgame.Rules.Biomes);
        Assert.Equal(["G_Endgame_Town", "MapBloomingField", "MapSavanna"], endgame.Areas.Select(a => a.Id));
        Assert.Equal((true, (ushort)6510, (byte)65), (endgame.Areas[0].Town, endgame.Areas[0].Hash, endgame.Areas[0].Level));
        Assert.Equal(["MapBloomingField", "MapSavanna"], endgame.Rules.Maps.Select(m => m.Area));
        Assert.Equal((25, 75), (endgame.Rules.Maps[0].Weights["Grass"], endgame.Rules.Maps[0].Weights["Forest"]));
        Assert.Equal((40, 0, 0), (endgame.Rules.Maps[1].Weights["Grass"], endgame.Rules.Maps[1].Weights["Forest"], endgame.Rules.Maps[1].Weights["Water"]));
        Assert.Equal(["Metadata/Monsters/CrowBell/CrowBellBossMap_"], endgame.Rules.BossesOf("MapBloomingField"));
        Assert.Empty(endgame.Rules.BossesOf("MapSavanna"));
        Assert.Equal((65, 80), (endgame.Tiers.LevelOf(1), endgame.Tiers.LevelOf(16)));

        // The layout from these rules: Savanna only where grass is.
        var layout = Poe2Atlas.Generate(endgame.Rules, 3);
        Assert.All(layout.Nodes.Where(n => n.Area == "MapSavanna"), n => Assert.Equal("Grass", n.Biome));
    }

    static Poe2EndgameData.Endgame Sparse(int[] weights, byte[]? tiers = null)
    {
        var locations = new Dat(0x48);
        void Add(int map, int[] biomes, int[] values)
        {
            var row = locations.Row();
            Dat.Ref(row, 0, map);
            locations.Refs(row, 0x14, biomes);
            locations.I32s(row, 0x38, values);
        }
        Add(2, [1, 2], weights);
        Add(1, [99], [50]);  // bad biome
        Add(99, [1], [90]);  // bad map
        return Poe2EndgameData.Build(WorldAreas(), EndgameMaps(), locations.ToArray(), Biomes(), tiers, null)!;
    }

    [Fact]
    public void Missing_weights_default_to_one_hundred_but_a_short_list_leaves_the_remaining_weights_zero()
    {
        var absent = Sparse([]);
        var partial = Sparse([17]);
        var full = absent.Rules.Maps.Single(m => m.Area == "MapSavanna").Weights;
        var shortList = partial.Rules.Maps.Single(m => m.Area == "MapSavanna").Weights;
        Assert.Equal((100, 100), (full["Grass"], full["Forest"]));
        Assert.Equal((17, 0), (shortList["Grass"], shortList["Forest"]));
        // Forest has no positive candidate. Fallback still uses a served map with a positive weight elsewhere.
        var forestOnly = partial.Rules with { Biomes = ["Forest"] };
        var state = new Poe2Atlas.State(Poe2Atlas.Generate(forestOnly, 7, rings: 1));
        Assert.Equal(6, state.Runnable.Count);
        Assert.All(state.Runnable, n => Assert.Equal(("Forest", "MapSavanna"), (n.Biome, n.Area)));
        Assert.Equal(67, Poe2Waystones.Run(3, [], partial.Tiers).AreaLevel);
    }

    [Fact]
    public void No_positive_candidate_leaves_only_the_hub_with_no_runnable_nodes()
    {
        var state = new Poe2Atlas.State(Poe2Atlas.Generate(Sparse([0, -10]).Rules, 3));
        Assert.Equal("G_Endgame_Town", Assert.Single(state.Layout.Nodes).Area);
        Assert.Empty(state.Runnable);
        Assert.False(state.CanRun(1));
    }

    [Fact]
    public void Invalid_tier_rows_do_not_replace_good_levels_or_prevent_the_default()
    {
        var tiers = new Dat(0x10);
        foreach (var (tier, level) in new[] { (1, 71), (1, -1), (2, 0), (3, int.MaxValue), (19, 24) })
        {
            var row = tiers.Row();
            BinaryPrimitives.WriteInt32LittleEndian(row, tier);
            BinaryPrimitives.WriteInt32LittleEndian(row.AsSpan(4), level);
        }
        var table = Sparse([], tiers.ToArray()).Tiers;
        Assert.Equal(71, table.LevelOf(1));
        Assert.Equal(66, table.LevelOf(2));
        Assert.Equal(67, table.LevelOf(3));
        Assert.Equal(80, table.LevelOf(19));
        var shortRow = new Dat(4);
        shortRow.Row();
        Assert.Equal(66, Sparse([], shortRow.ToArray()).Tiers.LevelOf(2));
    }

    [Fact]
    public void Without_the_maps_table_there_is_no_endgame()
    {
        Assert.Null(Poe2EndgameData.Load(name => name.Contains("WorldAreas") ? WorldAreas() : null));
        Assert.NotNull(Poe2EndgameData.Load(name => name switch
        {
            "Data/Balance/WorldAreas.datc64" => WorldAreas(),
            "Data/Balance/EndgameMaps.datc64" => EndgameMaps(),
            _ => null,
        }));
    }
}
