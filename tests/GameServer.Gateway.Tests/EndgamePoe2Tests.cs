using System.Buffers.Binary;
using System.Text;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

namespace GameServer.Gateway.Tests;

/// <summary>PoE2 wave 105 (Game_POE2_ENDGAME=1): the Gateway serves the hub and the maps from made-up WorldAreas and
/// EndgameMaps tables, and a character's open map gives its waystone run in the map's area only. Poe2Endgame and the served
/// areas are global: this class resets them when done.</summary>
[Collection(nameof(EndgamePoe2Tests))]
public class EndgamePoe2Tests : IDisposable
{
    static byte[] Dat(int rowSize, int count, Action<byte[][], List<byte>> fill)
    {
        var rows = Enumerable.Range(0, count).Select(_ => new byte[rowSize]).ToArray();
        var data = new List<byte>(Enumerable.Repeat((byte)0xbb, 8));
        fill(rows, data);
        return [.. BitConverter.GetBytes(count), .. rows.SelectMany(r => r), .. data];
    }

    static void List(byte[] row, int at, List<byte> data, int size, IEnumerable<int> values)
    {
        var list = values.ToList();
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(at), (ulong)list.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(at + 8), (ulong)data.Count);
        foreach (int i in list) data.AddRange(size == 4 ? BitConverter.GetBytes(i) : [.. BitConverter.GetBytes((ulong)i), .. new byte[size - 8]]);
    }

    static readonly (string Id, bool Town, ushort Hash)[] Areas = [("G_Endgame_Town", true, 6510), ("MapCrypt", false, 0x4444)];

    static byte[]? Read(string path) => path switch
    {
        "Data/Balance/WorldAreas.datc64" => Dat(0x2e0, Areas.Length, (rows, data) =>
        {
            for (int i = 0; i < Areas.Length; i++)
            {
                var r = rows[i];
                BinaryPrimitives.WriteUInt64LittleEndian(r, (ulong)data.Count);
                data.AddRange(Encoding.Unicode.GetBytes(Areas[i].Id + "\0"));
                r[0x14] = (byte)(Areas[i].Town ? 1 : 0);
                List(r, 0x16, data, 8, []);
                BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(0x26), 65);
                BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(0x2a), Areas[i].Hash);
                List(r, 0x60, data, 16, [0]);
                List(r, 0x9c, data, 16, []);
            }
        }),
        "Data/Balance/EndgameMaps.datc64" => Dat(0xf1, 2, (rows, _) =>
        {
            BinaryPrimitives.WriteUInt64LittleEndian(rows[0], 0);
            BinaryPrimitives.WriteUInt64LittleEndian(rows[1], 1);
        }),
        "Data/Balance/EndgameMapBiomes.datc64" => Dat(0xa0, 1, (rows, data) =>
        {
            BinaryPrimitives.WriteUInt64LittleEndian(rows[0], (ulong)data.Count);
            data.AddRange(Encoding.Unicode.GetBytes("Grass\0"));
            BinaryPrimitives.WriteUInt64LittleEndian(rows[0].AsSpan(0x30), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(rows[0].AsSpan(0x40), 0xfefefefefefefefe);
        }),
        "Data/Balance/EndgameMapLocations.datc64" => Dat(0x48, 1, (rows, data) =>
        {
            BinaryPrimitives.WriteUInt64LittleEndian(rows[0], 1);
            List(rows[0], 0x14, data, 16, [0]);
            List(rows[0], 0x24, data, 16, []);
            List(rows[0], 0x38, data, 4, [50]);
        }),
        _ => null,
    };

    public EndgamePoe2Tests() => Poe2Endgame.Reset();

    public void Dispose()
    {
        Poe2Endgame.Reset();
        Poe2Areas.ServeEndgame([]);
        (Poe2Endgame.Rules, Poe2Endgame.Enabled) = (null, false);
    }

    [Fact]
    public void The_checked_layout_and_monsters_are_reused_only_for_the_accepted_run()
    {
        Program.UsePoe2Endgame(Read);
        var state = Poe2Endgame.StateOf("Exile")!;
        var layout = new ServerLevelsPoe2.AreaData("generated", [1, 1], 2, 1, [], new Dictionary<string, int>());
        var rare = new Poe2Monster("Rare", 1, 65, new MonsterObjectPoe2(1, 0, 1, MonsterObjectPoe2.BaseComponents)
            { Rarity = MonsterRarity.Rare });
        var checkedMap = new Program.PreparedMap(layout, (0, 0), [rare]);
        var map = Poe2Endgame.Activate("Exile", state.Runnable[0].Id, Poe2Waystones.Run(1, []), _ => checkedMap).Map!;
        Assert.Same(checkedMap, Program.PreparedFor("Exile", map.Hash, map.Seed, 13));
        Assert.Null(Program.PreparedFor("Other", map.Hash, map.Seed, 13));
        Assert.Null(Program.PreparedFor("Exile", map.Hash, map.Seed + 1, 13));
        Assert.Null(Program.PreparedFor("Exile", 6510, map.Seed, 13));
        Poe2Endgame.Entered("Exile", map.Hash, 13);
        Assert.Same(checkedMap, Program.PreparedFor("Exile", map.Hash, map.Seed, 13));
        Assert.Null(Program.PreparedFor("Exile", map.Hash, map.Seed, 14));
    }

    [Fact]
    public void The_hub_and_the_maps_are_served_and_an_open_map_gives_its_run_in_its_area()
    {
        string line = Program.UsePoe2Endgame(Read);

        Assert.Contains("hub G_Endgame_Town, 2 endgame areas served, 1 maps", line);
        Assert.True(Poe2Areas.ById("G_Endgame_Town")!.Town);
        Assert.Equal("MapCrypt", Poe2Areas.ByHash(0x4444)!.Id);
        Assert.Null(Program.Poe2EndgameRun("test", "Exile", null, 0x4444, 7));   // no map open
        var state = Poe2Endgame.StateOf("Exile")!;
        Assert.All(state.Layout.Nodes.Skip(1), n => Assert.Equal("MapCrypt", n.Area));

        var (map, _) = Poe2Endgame.Activate("Exile", state.Runnable[0].Id, Poe2Waystones.Run(5, []));

        Assert.Equal(69, Program.Poe2EndgameRun("test", "Exile", null, 0x4444, 7)!.AreaLevel);
        Assert.Equal(7ul, Poe2Endgame.OpenOf("Exile")!.Instance);
        Assert.Null(Program.Poe2EndgameRun("test", "Exile", null, 6510, 1));      // not in the map
        Assert.Equal(map!.Seed, Poe2Endgame.OpenOf("Exile")!.Seed);
        Assert.Contains("no WorldAreas", Program.UsePoe2Endgame(_ => null));
    }
}
