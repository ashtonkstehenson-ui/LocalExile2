using System.Buffers.Binary;
using System.Text;
using GameServer.Core.World;
using GameServer.Data.Terrain.Generation;

namespace GameServer.Gateway.Tests;

/// <summary>PoE2 wave 90 (Game_POE2_LATER_ACTS=1): the Gateway's area data for a sample of Act 2, 3 and 4 areas, from
/// made-up WorldAreas and CaravanStops tables (the real ids, hashes, levels and connections of build 26744644) and
/// made-up generated levels: exits by entrance sets and entrance points, the caravan's way out, arrivals without an exit
/// back, and the way out of an area that did not generate. Served areas are global: this class serves Act 1 alone
/// again when done.</summary>
[Collection(nameof(LaterActsPoe2Tests))]
public class LaterActsPoe2Tests : IDisposable
{
    const string Animate = "Metadata/MiscellaneousObjects/AreaTransition_Animate", Waypoint = "Metadata/MiscellaneousObjects/Waypoint";

    // WorldAreas rows: id, act, town, level, hash, connections (row indexes); every one with a topology.
    static readonly (string Id, int Act, bool Town, int Level, ushort Hash, int[] Connections)[] Rows =
    [
        ("G1_town", 1, true, 15, 0x3f70, [1]),
        ("G2_1", 2, false, 16, 0xf9cf, [0, 2, 2]),
        ("G2_town", 2, true, 32, 0x6a61, [1, 3, 1, 3]),
        ("G2_2", 2, false, 19, 0x9539, [2, 4, 2]),
        ("G2_3", 2, false, 20, 0xfaaf, [3, 2]),
        ("G3_town", 3, true, 44, 0xf1ed, [6, 7]),
        ("G3_1", 3, false, 33, 0x7aec, [2, 5]),
        ("G3_3", 3, false, 34, 0x9639, [5]),
        ("G4_town", 4, true, 53, 0xd423, [5, 9]),
        ("G4_1_1", 4, false, 46, 0x47a7, [8]),
        ("G3_WorldMap", 3, false, 1, 0x2222, []),
    ];

    static byte[] Dat(int rowSize, int count, Action<byte[][], List<byte>> fill)
    {
        var rows = Enumerable.Range(0, count).Select(_ => new byte[rowSize]).ToArray();
        var data = new List<byte>(Enumerable.Repeat((byte)0xbb, 8));
        fill(rows, data);
        return [.. BitConverter.GetBytes(count), .. rows.SelectMany(r => r), .. data];
    }

    static void List(byte[] row, int at, List<byte> data, int size, IEnumerable<int> indexes)
    {
        var list = indexes.ToList();
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(at), (ulong)list.Count);
        BinaryPrimitives.WriteUInt64LittleEndian(row.AsSpan(at + 8), (ulong)data.Count);
        foreach (int i in list) data.AddRange([.. BitConverter.GetBytes((ulong)i), .. new byte[size - 8]]);
    }

    static byte[] WorldAreas() => Dat(0x130, Rows.Length, (rows, data) =>
    {
        for (int i = 0; i < Rows.Length; i++)
        {
            var (id, act, town, level, hash, connections) = Rows[i];
            var r = rows[i];
            BinaryPrimitives.WriteUInt64LittleEndian(r, (ulong)data.Count);
            data.AddRange(Encoding.Unicode.GetBytes(id + "\0"));
            BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(0x10), act);
            r[0x14] = (byte)(town ? 1 : 0);
            List(r, 0x16, data, 8, connections);
            BinaryPrimitives.WriteInt32LittleEndian(r.AsSpan(0x26), level);
            BinaryPrimitives.WriteUInt16LittleEndian(r.AsSpan(0x2a), hash);
            List(r, 0x60, data, 16, [0]);
        }
    });

    // Two stops: by G2_1 (row 1) and by G2_2 (row 3), which reaches G3_1 (row 6) too.
    static byte[] CaravanStops() => Dat(0xa8, 2, (rows, data) =>
    {
        foreach (var (r, area, also) in new[] { (rows[0], 1, Array.Empty<int>()), (rows[1], 3, new[] { 6 }) })
        {
            BinaryPrimitives.WriteUInt64LittleEndian(r, (ulong)area);
            BinaryPrimitives.WriteUInt64LittleEndian(r.AsSpan(0x28), 0xfefefefefefefefe);
            List(r, 0x68, data, 16, also);
        }
    });

    static byte[]? Read(string path) => path switch
    {
        "Data/Balance/WorldAreas.datc64" => WorldAreas(),
        "Data/Balance/CaravanStops.datc64" => CaravanStops(),
        _ => null,
    };

    public LaterActsPoe2Tests() => Program.UsePoe2LaterActs(Read);

    public void Dispose()
    {
        Poe2Areas.ServeLaterActs([]);
        Poe2Travel.Current = null;
        Poe2Travel.Enabled = false;
    }

    static ushort Hash(string id) => Poe2Areas.ById(id)!.Hash;
    static string Id(ushort hash) => Poe2Areas.ByHash(hash)?.Id ?? $"0x{hash:x4}";

    // A 40 x 40 level, every cell walkable, of the given objects, entrance sets and points.
    static ServerLevelsPoe2.AreaData Generated(string area, Poe2PlacedObject[] objects, Dictionary<string, Poe2EntranceSet>? sets = null,
        Poe2RoomPoint[]? points = null, Dictionary<string, Poe2Entrance>? entrances = null) =>
        ServerLevelsPoe2.From(new Poe2Level(area, 1, 2000, 2000, Enumerable.Repeat((byte)1, 2000 * 2000).ToArray(), objects, [],
            entrances ?? [], 0, 0, [])
        { EntranceSets = sets ?? [], Points = points ?? [] });

    [Fact]
    public void The_later_acts_are_served_from_world_areas_with_the_caravan()
    {
        Assert.Equal(["G2_1", "G2_town", "G2_2", "G2_3", "G3_town", "G3_1", "G3_3", "G4_town", "G4_1_1"],
            Poe2Areas.LaterActs.Select(a => a.Id).OrderBy(id => Array.FindIndex(Rows, r => r.Id == id)));
        Assert.Null(Poe2Areas.ById("G3_WorldMap"));
        Assert.Equal(((byte)19, false), (Poe2Areas.ById("G2_2")!.Level, Poe2Areas.ById("G2_2")!.Town));
        Assert.Equal("G2_town", Poe2Travel.Current!.Town);
        Assert.True(Poe2Travel.Enabled);
    }

    [Fact]
    public void An_act_two_area_leads_back_to_the_caravan_by_its_entrance_set()
    {
        // The Traitor's Passage, seed 1: entrance_01.arm names entrance1 and entrance3 (both G2_town), exit_outro_02.arm entrance2.
        const string entry = "2_2/Rooms/Unique/entrance_01.arm", outro = "2_2/Rooms/Unique/exit_outro_02.arm";
        var layout = Generated("G2_2", [new(Animate, "c.ao", entry, 1084, 280, 0), new(Animate, "c.ao", outro, 230, 1635, 0),
                new("Metadata/MiscellaneousObjects/AreaTransition_Auto", null, entry, 1087, 322, 0)],
            new() { [entry] = new([1, 3], []), [outro] = new([2], []) }, entrances: new() { [outro] = new(2) });

        var (exits, _) = Program.Poe2Layout("test", Hash("G2_2"), 1, layout);

        Assert.Equal([("G2_town", 1084, 280), ("G2_3", 230, 1635)], exits.Select(e => (Id(e.DestinationHash16), e.GridX, e.GridY)));
        Assert.Equal("G2_town", layout.RoomDestinations[entry]);
        // Coming from the caravan the player appears by its exit (the marker, 42 cells off, is beyond Act 1's reach).
        var (x, y) = Poe2Areas.Arrival(Hash("G2_town"), exits, layout.Objects!, layout.Walkable)!.Value;
        Assert.InRange(Math.Max(Math.Abs(x - 1084), Math.Abs(y - 280)), 8, 20);
    }

    [Fact]
    public void The_act_three_camp_names_its_exits_by_the_rooms_entrance_points()
    {
        const string town = "3_town/Rooms/town_01.arm";
        var layout = Generated("G3_town", [new(Animate, "g.ao", town, 255, 803, 0)],
            points: [new("entrance1", 287, 805, 0, town), new("entrance2", 495, 964, 0, town), new("mapboss", 260, 800, 0, town)]);

        var (exits, _) = Program.Poe2Layout("test", Hash("G3_town"), 1, layout);

        Assert.Equal(("G3_1", 0), exits.Select(e => (Id(e.DestinationHash16), e.Index ?? -1)).Single());
        // Act 1 keeps its rules: no entrance points for its areas.
        Assert.Null(Program.Poe2LaterEntrancePoints(Poe2Areas.ById("G1_town")!, layout));
    }

    [Fact]
    public void The_caravan_has_one_way_out_to_where_it_is_parked()
    {
        var objects = new Poe2PlacedObject[]
        {
            new(Poe2Travel.CaravanExitType, "generic_cylinder_red_1.ao", "town_Worship.arm", 563, 297, 0),
            new(Poe2Travel.CaravanExitType, "generic_cylinder_red_1.ao", "town_Worship.arm", 386, 349, 0),
            new(Waypoint, "w.ao", "town_Worship.arm", 345, 172, 0),
        };
        var layout = Generated("G2_town", objects);
        var (none, placed) = Program.Poe2Layout("test", Hash("G2_town"), 1, layout);
        Assert.Empty(none);   // ExitTransition is not a plain exit

        // Coming from G3_1, an area of stop 1: the way out leads back there, and the caravan is parked at stop 1.
        Poe2Areas.CameFrom[0xc0ffee01] = new(Hash("G3_1"));
        var exits = Program.Poe2CaravanExits("test", 0xc0ffee01, "Wave90Tester", Hash("G2_town"), placed, none);
        Assert.Equal(("G3_1", 563, 297, 0), exits.Select(e => (Id(e.DestinationHash16), e.GridX, e.GridY, e.Index ?? -1)).Single());
        Assert.Equal(1, Poe2Travel.Parked["Wave90Tester"]);
        Poe2Areas.CameFrom.TryRemove(0xc0ffee01, out _);

        // A login: where the character's caravan was parked (stop 1, by G2_2).
        exits = Program.Poe2CaravanExits("test", 0xc0ffee02, "Wave90Tester", Hash("G2_town"), placed, none);
        Assert.Equal("G2_2", Id(exits.Single().DestinationHash16));
        // Another area keeps its exits.
        Assert.Same(none, Program.Poe2CaravanExits("test", 0xc0ffee02, "Wave90Tester", Hash("G2_2"), placed, none));
    }

    [Fact]
    public void An_act_four_island_without_an_exit_back_arrives_by_its_marker_and_the_port_by_its_waypoint()
    {
        var island = Generated("G4_1_1", [new("Metadata/MiscellaneousObjects/AreaTransition_Auto", null, "exit_01.arm", 1826, 1160, 0)]);
        var (islandExits, islandObjects) = Program.Poe2Layout("test", Hash("G4_1_1"), 1, island);
        Assert.Equal((1826, 1160), Program.Poe2Spawn("test", 0xc0ffee03, Hash("G4_1_1"), islandExits, islandObjects, island.Walkable));

        var port = Generated("G4_town", [new(Waypoint, "w.ao", "town.arm", 1114, 1611, 0)]);
        var (portExits, portObjects) = Program.Poe2Layout("test", Hash("G4_town"), 1, port);
        var (x, y) = Program.Poe2Spawn("test", 0xc0ffee04, Hash("G4_town"), portExits, portObjects, port.Walkable);
        Assert.InRange(Math.Max(Math.Abs(x - 1114), Math.Abs(y - 1611)), 8, 20);
    }

    [Fact]
    public void A_walkable_arrival_without_an_external_exit_does_not_trigger_a_terrain_rescue()
    {
        // Reduce the G2_10_2 observation to a synthetic marker on open ground, without a gate.
        var area = Poe2Areas.ById("G2_2")!;
        var layout = Generated(area.Id, [new("Metadata/MiscellaneousObjects/AreaTransition_Auto", null, "entry", 20, 20, 0)]);
        var check = RealWorldPoe2Tests.Inspect(area, layout, 1, "TestArrival", 0xc0ffee05);
        Assert.Equal("no-exit", check.Status);
        Assert.True(check.Walkable);
        Assert.Equal(0, check.Gates);
        Assert.Null(check.Rescue);
    }

    [Fact]
    public void A_blocked_arrival_and_a_gate_cut_off_by_terrain_are_distinct()
    {
        var area = Poe2Areas.ById("G2_1")!;
        byte[] cells = new byte[40 * 40];
        cells[20 * 40 + 4] = 1;
        var layout = new ServerLevelsPoe2.AreaData("generated", cells, 40, 40,
            [new("Metadata/MiscellaneousObjects/AreaTransition_Auto", null, "start", 4, 20, 0),
             new(Animate, null, "door", 36, 20, 0)], new Dictionary<string, int> { ["door"] = 2 });
        RealWorldPoe2Tests.AreaAudit Check() => RealWorldPoe2Tests.Inspect(area, layout, 1, "TestGate", 0xc0ffee07);
        Assert.Equal("unreachable-arrival", Check().Status);
        cells[20 * 40 + 5] = cells[20 * 40 + 36] = 1;
        Assert.Equal("disconnected", Check().Status);
        // Two gates lead to the same destination, but only one has a terrain path from entry.
        layout = layout with { Objects = [.. layout.Objects!, new(Animate, null, "door", 14, 20, 0)] };
        Array.Fill(cells, (byte)1, 20 * 40 + 6, 9);
        var partial = Check();
        Assert.Equal(("partial", 1, 2), (partial.Status, partial.Reachable, partial.Gates));
        Array.Fill(cells, (byte)1, 20 * 40 + 6, 30);
        Assert.Equal("connected", Check().Status);
    }

    [Fact]
    public async Task A_failed_generation_and_a_failed_rescue_town_never_send_the_player_back_to_themselves()
    {
        // G4_12 on the 1.0 audit generated on seed 1 and failed on seed 2. Simulate the
        // generator boundary, including a failure at the fallback destination itself.
        var source = new Poe2Areas.Area("G4_12", 0x9090, 1, [], Act: 4);
        var town = Poe2Areas.ById("G4_town")!;
        // Include a self-reference in both the connection list and same-act town lookup.
        Poe2Areas.ServeLaterActs([source, town with { Connections = [town.Id] }]);
        var levels = new ServerLevelsPoe2(ServerLevelsPoe2.Mode.Prefer, Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString()),
            (id, seed) => seed == 1 ? new Poe2Level(id, seed, 2, 2, [1, 1, 1, 1], [], [], new Dictionary<string, Poe2Entrance>(), 0, 0, [])
                : throw new InvalidOperationException("synthetic overlap failure"), _ => { });
        var good = await levels.Load(source.Id, 1);
        Assert.Equal("generated", good.Source);
        Assert.Null(Program.Poe2LaterRescue("test", source.Hash, good));
        foreach (var (area, expected) in new[] { (source, town.Id), (town, "G1_town") })
        {
            var layout = await levels.Load(area.Id, 2);
            var check = RealWorldPoe2Tests.Inspect(area, layout, 2, "TestRescue", 0xc0ffee06);
            Assert.Equal("missing-terrain", check.Status);
            Assert.False(check.Walkable);
            Assert.Equal(expected, check.Rescue);
            Assert.NotEqual(area.Id, check.Rescue);
        }
    }

    [Fact]
    public void An_area_that_did_not_generate_sends_the_player_to_a_town()
    {
        var none = new ServerLevelsPoe2.AreaData("none", null, 0, 0, null, new Dictionary<string, int>());

        Assert.Equal(Hash("G2_town"), Program.Poe2LaterRescue("test", Hash("G3_1"), none));      // its connection that is a town
        Assert.Equal(Hash("G3_town"), Program.Poe2LaterRescue("test", Hash("G3_3"), none));
        Assert.Null(Program.Poe2LaterRescue("test", Hash("G1_town"), none));                     // Act 1: as before
        Assert.Null(Program.Poe2LaterRescue("test", Hash("G3_3"), Generated("G3_3", [])));       // generated
    }
}
