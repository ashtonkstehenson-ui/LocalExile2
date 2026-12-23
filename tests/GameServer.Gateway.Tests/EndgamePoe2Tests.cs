using System.Buffers.Binary;
using System.Text;
using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Data.Terrain.Generation;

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

    [Fact]
    public async Task A_late_Atlas_snapshot_cannot_undo_newer_completions_or_change_the_seed()
    {
        using var auth = new Poe2InventorySavesTestsOverlap();
        uint ticket = await auth.Login("Shared", 0);
        var loaded = auth.Ask(new() { Op = "resolve", Ticket = ticket });
        var request = new ControlRequest { Op = "set_atlas", Ticket = ticket, AtlasCharacterId = loaded.CharacterId, Atlas = new(777, [0, 1]) };
        uint other = await auth.Login("Shared", 1);
        Assert.False(auth.Ask(request with { Ticket = other }).Ok);
        Assert.Null(auth.Ask(new() { Op = "resolve", Ticket = other }).Atlas);
        Assert.True(auth.Ask(request).Ok);
        var merged = auth.Ask(request with { Atlas = new(777, [0, 2]) });
        Assert.Equal([0, 1, 2], merged.Atlas!.Completed);
        Assert.False(auth.Ask(request with { Atlas = new(888, [0, 3]) }).Ok);
        var saved = auth.Ask(new() { Op = "resolve", Ticket = ticket });
        Assert.Equal(777u, saved.Atlas!.Seed);
        Assert.Equal([0, 1, 2], saved.Atlas.Completed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lost_reply_retries_once_and_reloads_the_same_Atlas(bool committed)
    {
        Program.UsePoe2Endgame(Read);
        using var auth = new Poe2InventorySavesTestsOverlap();
        uint ticket = await auth.Login("Shared", 0);
        var loaded = auth.Ask(new() { Op = "resolve", Ticket = ticket });
        int calls = 0;
        var saves = new Poe2AtlasSaves(ticket, loaded.CharacterId!.Value, loaded.Character!, (request, _) =>
        {
            if (++calls == 1)
            {
                if (committed) auth.Ask(request);
                return Task.FromResult(new ControlResponse { Error = "reply lost" });
            }
            return Task.FromResult(auth.Ask(request));
        }, Assert.Fail);
        Assert.True(await saves.Reconnect(loaded.Atlas));
        var state = Poe2Endgame.StateOf(saves.Key)!;
        int node = state.Runnable[0].Id;
        Assert.NotNull(state.Complete(node));
        saves.Save(Poe2Endgame.Save(state));
        Assert.True(await saves.Drain());
        Assert.Equal(2, calls);

        Poe2Endgame.Reset(); // prove the second login does not depend on a cached layout or pending save
        var again = auth.Ask(new() { Op = "resolve", Ticket = await auth.Login("Shared", 0) });
        var restored = Poe2Endgame.StateOf(saves.Key, again.Atlas)!;
        Assert.Equal([0, node], again.Atlas!.Completed);
        Assert.Equal(state.Seed, restored.Seed);
        Assert.Equal(state.Revealed.Select(n => n.Id), restored.Revealed.Select(n => n.Id));
    }

    [Fact]
    public async Task A_persistent_failure_is_reported_and_only_the_same_character_retries_on_reconnect()
    {
        Program.UsePoe2Endgame(Read);
        using var auth = new Poe2InventorySavesTestsOverlap();
        var errors = new List<string>();
        int attempts = 0;
        async Task<Poe2AtlasSaves> Connect(uint index)
        {
            uint ticket = await auth.Login("Shared", index);
            var loaded = auth.Ask(new() { Op = "resolve", Ticket = ticket });
            var writes = new Poe2AtlasSaves(ticket, loaded.CharacterId!.Value, loaded.Character!, (request, _) =>
            {
                if (++attempts <= 2) throw new IOException("temporary failure");
                return Task.FromResult(auth.Ask(request));
            }, errors.Add);
            Assert.True(await writes.Reconnect(loaded.Atlas));
            return writes;
        }
        var first = await Connect(0);
        var state = Poe2Endgame.StateOf(first.Key)!;
        int node = state.Runnable[0].Id;
        Assert.NotNull(state.Complete(node));
        first.Save(Poe2Endgame.Save(state));
        Assert.False(await first.Drain());
        Assert.Contains("IOException", Assert.Single(errors));
        await Connect(1);
        Assert.Equal(2, attempts);
        Assert.Null(auth.Ask(new() { Op = "resolve", Ticket = await auth.Login("Shared", 1) }).Atlas);

        // A separate session saved another completion before the pending retry.
        uint freshTicket = await auth.Login("Shared", 0);
        int other = state.Runnable[0].Id;
        var fresh = new ControlRequest { Op = "set_atlas", Ticket = freshTicket, AtlasCharacterId = Guid.Parse(first.Key),
            Atlas = new(state.Seed, [0, other]) };
        Assert.True(auth.Ask(fresh).Ok);
        await Connect(0);
        Assert.Equal(3, attempts);
        var stored = auth.Ask(new() { Op = "resolve", Ticket = freshTicket }).Atlas!;
        Assert.Equal(state.Seed, stored.Seed);
        Assert.Equal(new[] { 0, node, other }.Order(), stored.Completed);
        Assert.Equal(stored.Completed, state.Completed);
    }

    public void Dispose()
    {
        Poe2Endgame.Reset();
        Poe2Areas.ServeEndgame([]);
        (Poe2Endgame.Rules, Poe2Endgame.Enabled) = (null, false);
    }

    [Theory]
    [InlineData("110", 2, 1, true)]   // one open neighbour joins the entrance
    [InlineData("100", 2, 2, false)]  // no open neighbour, never search across the wall
    [InlineData("101", 2, 2, false)]  // the boss already stands on an isolated walkable cell
    [InlineData("1001", 2, 3, false)] // the adjacent cell itself is isolated
    [InlineData("111", 1, 1, true)]   // a valid marker stays in place
    public void A_blocked_map_boss_marker_can_use_one_neighbour_but_still_requires_a_path(
        string row, int marker, int expected, bool ready)
    {
        Program.UsePoe2Endgame(Read);
        Poe2Endgame.Rules = Poe2Endgame.Rules! with
        {
            Bosses = new Dictionary<string, IReadOnlyList<string>> { ["MapCrypt"] = ["TestBoss"] },
        };
        var point = new Poe2RoomPoint("mapboss", marker, 0, 0.25f, "test");
        byte[] cells = [.. row.Select(c => (byte)(c - '0'))];
        var layout = new ServerLevelsPoe2.AreaData("generated", cells, cells.Length, 1, [], new Dictionary<string, int>());
        Assert.Equal((marker, 0, point.Angle), Program.Poe2BossSpot(point, null));  // campaign
        var spot = Program.Poe2BossSpot(point, layout);
        Assert.Equal((expected, 0, point.Angle), spot);
        var boss = new Poe2Monster("TestBoss", 1, 65, new MonsterObjectPoe2(spot.X, spot.Y, 1, MonsterObjectPoe2.BaseComponents));
        var state = Poe2Endgame.StateOf("Exile")!;
        var (map, why) = Poe2Endgame.Activate("Exile", state.Runnable[0].Id, Poe2Waystones.Run(1, []),
            _ => new Program.PreparedMap(layout, (0, 0), [boss]));
        Assert.Equal(ready, map is not null);
        if (!ready) Assert.Contains("cut off", why);
        Assert.Same(map, Poe2Endgame.OpenOf("Exile"));
        Assert.Equal(row, string.Concat(cells));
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
        Poe2Endgame.Entered("Exile", map.Hash, map.Seed, 13);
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
        Assert.Null(Program.Poe2EndgameRun("test", "Exile", null, 0x4444, 1, 7));   // no map open
        var state = Poe2Endgame.StateOf("Exile")!;
        Assert.All(state.Layout.Nodes.Skip(1), n => Assert.Equal("MapCrypt", n.Area));

        var (map, _) = Poe2Endgame.Activate("Exile", state.Runnable[0].Id, Poe2Waystones.Run(5, []));

        Assert.Null(Program.Poe2EndgameRun("test", "Exile", null, 0x4444, map!.Seed + 1, 7));
        Assert.Equal(69, Program.Poe2EndgameRun("test", "Exile", null, 0x4444, map.Seed, 7)!.AreaLevel);
        Assert.Equal(7ul, Poe2Endgame.OpenOf("Exile")!.Instance);
        Assert.Null(Program.Poe2EndgameRun("test", "Exile", null, 6510, map.Seed, 1));      // not in the map
        Assert.Null(Program.Poe2EndgameRun("test", "Exile", null, 0x4444, map.Seed, 8));
        Assert.Equal(map!.Seed, Poe2Endgame.OpenOf("Exile")!.Seed);
        Assert.Contains("no WorldAreas", Program.UsePoe2Endgame(_ => null));
    }

    [Fact]
    public async Task A_second_portal_uses_the_instance_pending_for_the_first_even_when_it_already_took_a_portal()
    {
        Program.UsePoe2Endgame(Read);
        int node = Poe2Endgame.StateOf("Exile")!.Runnable[0].Id;
        var map = Poe2Endgame.Activate("Exile", node, new(1, 65)).Map!;
        var pending = new TaskCompletionSource<ControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requests = new List<ControlRequest>();
        Task<ControlResponse> Send(ControlRequest request)
        {
            requests.Add(request);
            return pending.Task;
        }
        var first = Program.TransferPoe2Map("Exile", 1, Poe2Endgame.TakePortal("Exile")!, Send);
        var second = Program.TransferPoe2Map("Exile", 2, Poe2Endgame.TakePortal("Exile")!, Send);
        Assert.True(Assert.Single(requests).New);
        Assert.Equal(map.Seed, requests[0].Seed);
        Assert.False(second.IsCompleted);
        pending.SetResult(new() { Ok = true, Area = map.Hash, Seed = map.Seed, Instance = 42 });
        Assert.True((await first).Ok);
        Assert.True((await second).Ok);
        Assert.Equal(2, requests.Count);
        Assert.Equal((false, 42ul, 0u), (requests[1].New, requests[1].Instance, requests[1].Seed));
        Assert.Equal(4, Poe2Endgame.OpenOf("Exile")!.PortalsLeft);
    }

    [Fact]
    public async Task A_replaced_transfer_releases_the_unused_Auth_assignment()
    {
        Program.UsePoe2Endgame(Read);
        using var auth = new Poe2InventorySavesTestsOverlap();
        uint ticket = await auth.Login("Shared", 0);
        string character = auth.Ask(new() { Op = "resolve", Ticket = ticket }).Character!;
        int node = Poe2Endgame.StateOf(character)!.Runnable[0].Id;
        var old = Poe2Endgame.Activate(character, node, new(1, 65)).Map!;
        ControlInstance Assignment() => Assert.Single(auth.Ask(new() { Op = "list", Area = old.Hash, Ticket = ticket }).Instances!);
        uint discarded = 0;
        Task<ControlResponse> Send(ControlRequest request)
        {
            var response = auth.Ask(request);
            Assert.True(response.Ok, response.Error);
            if (request.Op == "transfer")
            {
                Assert.Contains(character, Assignment().Players);
                discarded = response.Ticket;
                Assert.NotNull(Poe2Endgame.Activate(character, node, new(2, 66)).Map);
            }
            else
            {
                Assert.Equal("leave", request.Op);
                Assert.Equal(discarded, request.Ticket);
            }
            return Task.FromResult(response);
        }
        var result = await Program.TransferPoe2Map(character, ticket, Poe2Endgame.TakePortal(character)!, Send);
        Assert.False(result.Ok);
        Assert.NotEqual(0u, discarded);
        Assert.Empty(Assignment().Players);
        Assert.Equal(Poe2Endgame.Portals, Poe2Endgame.OpenOf(character)!.PortalsLeft);
    }

    [Fact]
    public async Task An_old_assignment_cannot_bind_a_new_run_or_grant_its_rewards()
    {
        Program.UsePoe2Endgame(Read);
        int node = Poe2Endgame.StateOf("Exile")!.Runnable[0].Id;
        var old = Poe2Endgame.Activate("Exile", node, new(1, 65)).Map!;
        var pending = new TaskCompletionSource<ControlResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Program.TransferPoe2Map("Exile", 1, Poe2Endgame.TakePortal("Exile")!, _ => pending.Task);
        var waiting = Program.TransferPoe2Map("Exile", 2, Poe2Endgame.TakePortal("Exile")!, _ => throw new InvalidOperationException());
        var replacement = Poe2Endgame.Activate("Exile", node, new(5, 69, ItemQuantity: 30)).Map!;
        pending.SetResult(new() { Ok = true, Area = old.Hash, Seed = old.Seed, Instance = 42 });
        Assert.False((await first).Ok);
        Assert.False((await waiting).Ok);
        Assert.Null(Program.Poe2EndgameRun("test", "Exile", null, old.Hash, old.Seed, 42));
        Assert.Same(replacement, Poe2Endgame.OpenOf("Exile"));
        Assert.Equal(6, replacement.PortalsLeft);
    }
}
