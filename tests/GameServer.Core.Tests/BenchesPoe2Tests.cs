using GameServer.Core.Accounts;
using GameServer.Core.Protocol;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

namespace GameServer.Core.Tests;

/// <summary>Wave 106, the camp's crafting stations: the Salvage Bench's objects, window and rule, Renly's hand-in of the
/// smithing tools, the league quest flags in the Player, and the messages (Game_POE2_BENCHES).</summary>
public class BenchesPoe2Tests
{
    static readonly byte[] AreaGenerated = Convert.FromHexString("009A003533F5D53A64F181");
    static byte[] Option(int index) => Convert.FromHexString("00A100" + index.ToString("X2"));
    static byte[] Click(uint id) => Convert.FromHexString("01A5" + "00" + "2000C266" + "0400" + "FF" + "08" + id.ToString("X8") + "000000D2" + "000000C8");
    static byte[] SalvageMessage(uint inventory, uint item) => Convert.FromHexString("007A00" + inventory.ToString("X8") + item.ToString("X8"));
    // The window closed as the session sees it: code 0x36e (the client sends wire 0x371, Poe2WireIds.Client055f).
    static readonly byte[] CloseSalvage = Convert.FromHexString("036E0047");
    static readonly byte[] CloseSalvageWire = Convert.FromHexString("03710047");

    // Wire bytes through the real splitter (the client's numbering of build 26744644), each message then handled.
    static List<byte[]> HandleWire(InstanceSessionPoe2 session, byte[] wire, double now)
    {
        var messages = InstanceSessionPoe2.Split(wire, out int rest, Poe2WireIds.Client055f);
        Assert.Equal(wire.Length, rest);
        return [.. messages.SelectMany(m => session.Handle(m, now))];
    }

    const string Body = "Metadata/Items/Armours/BodyArmours/FourBodyStr1", Wand = "Metadata/Items/Weapons/OneHandWeapons/Wands/FourWand1",
        Sword = "Metadata/Items/Weapons/OneHandWeapons/OneHandSwords/FourOneHandSword1", Flask = "Metadata/Items/Flasks/FourFlaskLife1",
        Gem = "Metadata/Items/Gems/SkillGemFireball";

    static Poe2Items.ItemType Type(string id, uint hash, string[] components, int stack = 1, string[]? tags = null) =>
        new(id, (int)(hash & 0xffff), id[(id.LastIndexOf('/') + 1)..], hash, 1, 1, 1, 1, components, stack, Tags: tags);

    static readonly Dictionary<string, Poe2Items.ItemType> Types = new()
    {
        [Body] = Type(Body, 0x5000, ["Base", "Mods", "Armour", "Quality", "Sockets"]),   // Mods: its sockets are saved
        [Wand] = Type(Wand, 0x5001, ["Base", "Weapon", "Quality", "Sockets"], tags: ["wand", "weapon"]),
        [Sword] = Type(Sword, 0x5002, ["Base", "Weapon", "Quality", "Sockets"]),
        [Flask] = Type(Flask, 0x5003, ["Base", "Flask", "Quality"]),
        [Gem] = Type(Gem, 0x5004, ["Base", "SkillGem", "Quality", "Sockets"]),
        [Poe2Crafting.ArmourersScrap] = Type(Poe2Crafting.ArmourersScrap, 0x6000, ["Base", "Stack"], 20),
        [Poe2Benches.ArtificersShard] = Type(Poe2Benches.ArtificersShard, 0x6001, ["Base", "Stack"], 10),
        [InstanceSessionPoe2.CraftingBenchTools] = Type(InstanceSessionPoe2.CraftingBenchTools, 0x7000, ["Base", "Quest"]),
    };

    // A Random whose Next(max) always gives the same value (the quality left over between 5 % steps).
    sealed class Fixed(int value) : Random
    {
        public override int Next(int maxValue) => Math.Min(value, maxValue - 1);
    }

    static Item Of(string id, byte quality = 0, int sockets = 0) => Poe2Items.Create(Types[id]) with
    {
        Quality = quality, Sockets = [.. Enumerable.Repeat(new ItemSocket(SocketColour.White), sockets)],
    };

    [Fact]
    public void Salvage_gives_one_quality_currency_per_5_percent_and_one_artificers_shard_per_socket()
    {
        Assert.Equal([(Poe2Crafting.ArmourersScrap, 4), (Poe2Benches.ArtificersShard, 2)],
            Poe2Benches.Salvage(Of(Body, 20, 2), Types[Body], new Fixed(4)));
        Assert.Equal([(Poe2Crafting.ArcanistsEtcher, 1)], Poe2Benches.Salvage(Of(Wand, 5), Types[Wand], new Fixed(4)));
        Assert.Equal([(Poe2Crafting.BlacksmithsWhetstone, 2)], Poe2Benches.Salvage(Of(Sword, 10), Types[Sword], new Fixed(4)));
        Assert.Equal([(Poe2Crafting.GlassblowersBauble, 1)], Poe2Benches.Salvage(Of(Flask, 5), Types[Flask], new Fixed(4)));
    }

    [Fact]
    public void The_quality_between_steps_is_a_chance_of_one_more()
    {
        // 13 %: two Scraps, and a third when the roll (0..4) is under the 3 % left over.
        Assert.Equal([(Poe2Crafting.ArmourersScrap, 3)], Poe2Benches.Salvage(Of(Body, 13), Types[Body], new Fixed(2)));
        Assert.Equal([(Poe2Crafting.ArmourersScrap, 2)], Poe2Benches.Salvage(Of(Body, 13), Types[Body], new Fixed(3)));
        // 3 %: nothing or one.
        Assert.Empty(Poe2Benches.Salvage(Of(Body, 3), Types[Body], new Fixed(4)));
        Assert.Equal([(Poe2Crafting.ArmourersScrap, 1)], Poe2Benches.Salvage(Of(Body, 3), Types[Body], new Fixed(0)));
    }

    [Fact]
    public void Gems_and_items_without_quality_or_sockets_give_nothing()
    {
        Assert.Empty(Poe2Benches.Salvage(Of(Gem, 20, 3), Types[Gem], new Fixed(0)));
        Assert.Empty(Poe2Benches.Salvage(Of(Body), Types[Body], new Fixed(0)));
    }

    [Fact]
    public void The_bench_types_are_written_with_the_components_of_their_ot_chains()
    {
        foreach (var t in Poe2Benches.Types) Assert.True(ServerObjectPoe2.CanSerialize(t.Id, t.Components), t.Id);
        var bench = Poe2ServerObjects.Of(Poe2Benches.Types[0], 0, 0);
        Assert.Equal(["Positioned", "BaseEvents", "Animated", "InteractionAction", "StateMachine", "Transitionable", "MinimapIcon"], bench.Components);
        // Positioned 17, BaseEvents 0, Animated 1 + WStr32, InteractionAction 1, StateMachine 2 (no states), Transitionable 1,
        // MinimapIcon 1, around the flags, base data and tasks bytes.
        string model = Poe2Benches.Types[0].Model!;
        Assert.Equal(2 + 17 + 1 + 4 + 2 * model.Length + 1 + 2 + 1 + 1 + 1, bench.Blob().Length);

        var helper = Poe2ServerObjects.Of(Poe2Benches.Types[1], 0, 0);
        Assert.Equal([0], helper.ForFlags(new HashSet<string>()).SharedStates);
        Assert.Equal([1], helper.ForFlags(new HashSet<string> { Poe2Benches.ToolsUsed }).SharedStates);
    }

    [Fact]
    public void The_types_are_added_to_the_files_and_the_bench_follows_the_tools_flag()
    {
        var all = Poe2Benches.With(new Dictionary<string, Poe2ServerObjects.ObjectType>());
        Assert.Contains(Poe2Benches.SalvageBenchPath, all.Keys);
        Assert.Contains(Poe2Benches.EnableRenderingPath, all.Keys);
        var placed = Poe2Benches.WithTransitions([Poe2ServerObjects.Of(all[Poe2Benches.SalvageBenchPath], 1, 2)]);
        Assert.Equal(Poe2Benches.ToolsUsed, placed[0].TransitionFlag);
        Assert.Equal(2, placed[0].ForFlags(new HashSet<string> { Poe2Benches.ToolsUsed }).TransitionState);
        Assert.Equal(1, placed[0].ForFlags(new HashSet<string>()).TransitionState);
    }

    [Fact]
    public void League_quest_flags_are_the_clients_ids_less_one()
    {
        Assert.Equal([0xfb9], Poe2Benches.LeagueBits([Poe2Benches.ToolsUsed, "Met-Renly"]));
        Assert.Equal([0xfb9, 0xfee], Poe2Benches.LeagueBits([Poe2Benches.VaalHammerUsed, Poe2Benches.ToolsUsed]));
        Assert.Empty(Poe2Benches.LeagueBits(null));
    }

    [Fact]
    public void The_player_writes_its_league_quest_flags_as_the_second_flag_set()
    {
        var plain = new PlayerObjectPoe2(GridX: 1, GridY: 2, Life: 10);
        var league = (plain with { LeagueQuestFlags = [0xfb9] }).Blob();
        Assert.Equal(PlayerObjectPoe2.BlobLength, plain.Blob().Length);
        Assert.Equal(PlayerObjectPoe2.BlobLength + 9, league.Length);
        // u16 LE 1 block, block 0xfb9 >> 6 = 62, the bit 0xfb9 & 63 = 57 of a u64 LE.
        var set = InstanceQuestsPoe2.FlagSet([0xfb9]);
        Assert.Equal(Convert.FromHexString("01003E0000000000000002"), set);
        int at = Poe2Build.Is100 ? 209 : 187;
        Assert.Equal("0000", Convert.ToHexString(league, at - 2, 2));  // first set empty
        Assert.Equal(set, league[at..(at + set.Length)]);
        Assert.Equal(plain.Blob()[(at + 2)..], league[(at + set.Length)..]);
    }

    [Fact]
    public void The_messages_read_and_write_as_the_client_builds_them()
    {
        Assert.Equal(new InstanceBenchesPoe2.Salvage(1, 0x22), InstanceBenchesPoe2.ReadSalvage(SalvageMessage(1, 0x22)));
        Assert.Null(InstanceBenchesPoe2.ReadSalvage(Convert.FromHexString("007B000000000100000022")));
        Assert.Equal((byte)0x47, InstanceBenchesPoe2.ReadCloseUi(CloseSalvage));
        Assert.Equal(Convert.FromHexString("0098004700001001" + "000000000000000000000000"), InstanceBenchesPoe2.OpenSalvageBench(0x1001));
        Assert.Null(InstanceBenchesPoe2.ReadCloseUi(CloseSalvageWire));   // the wire id is not the code's
    }

    [Fact]
    public void The_split_frames_salvage_and_the_wire_close_and_goes_on_past_them()
    {
        Assert.True(InstanceSessionPoe2.CanFrame(InstanceBenchesPoe2.SalvageId));
        Assert.True(InstanceSessionPoe2.CanFrame(InstanceBenchesPoe2.CloseUiId));
        // Salvage, the close under its wire id 0x371, then a hint panel (wire 0x354, code 0x351): all three come out.
        byte[] wire = [.. SalvageMessage(1, 0x22), .. CloseSalvageWire, .. Convert.FromHexString("035400")];
        var messages = InstanceSessionPoe2.Split(wire, out int rest, Poe2WireIds.Client055f);
        Assert.Equal(wire.Length, rest);
        Assert.Equal(["007A00" + "00000001" + "00000022", "036E0047", "035100"], messages.Select(Convert.ToHexString));
        Assert.Equal((byte)0x47, InstanceBenchesPoe2.ReadCloseUi(messages[1]));
        // Cut off: the split waits for the rest.
        InstanceSessionPoe2.Split(wire.AsSpan(0, 8), out rest, Poe2WireIds.Client055f);
        Assert.Equal(0, rest);
    }

    [Fact]
    public void Salvaging_and_closing_with_the_clients_wire_bytes()
    {
        var body = new SavedItem(Main, 0, 0, Types[Body].Hash, 1, Craft: new SavedCraft(Quality: 10, Sockets: [0]));
        var session = Session([Poe2Benches.ToolsUsed], [body]);
        uint id = Assert.Single(session.MainInventory).Id;
        ClickBench(session);
        Assert.True(session.SalvageBenchOpen);

        var sent = HandleWire(session, [.. SalvageMessage(Main, id), .. CloseSalvageWire], 2);

        Assert.Equal(3, sent.Count);                                   // the item gone, two currency stacks
        Assert.DoesNotContain(session.MainInventory, e => e.Item.TypeHash == Types[Body].Hash);
        Assert.False(session.SalvageBenchOpen);                         // the wire 0x371 closed it
    }

    static readonly uint Main = InstanceInventoriesPoe2.InventoryId(0);

    static InstanceSessionPoe2 Session(IEnumerable<string> flags, IEnumerable<SavedItem>? items = null, bool benches = true,
        params Poe2ServerObjects.ObjectType[] extra) => Session(Types, null, flags, items, benches, extra);

    static InstanceSessionPoe2 Session(IReadOnlyDictionary<string, Poe2Items.ItemType> types, Action<IReadOnlyList<SavedItem>>? onItems,
        IEnumerable<string> flags, IEnumerable<SavedItem>? items = null, bool benches = true, params Poe2ServerObjects.ObjectType[] extra)
    {
        var session = new InstanceSessionPoe2(new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 100, Mana: 30, ClassRow: 6), walkSpeed: 10,
            levelStarts: [0, 1, 2], itemTypes: types, items: items, onItems: onItems,
            serverObjects: Poe2Benches.WithTransitions([.. new[] { Poe2Benches.Types[0], Poe2Benches.Types[1] }.Concat(extra)
                .Select((t, i) => Poe2ServerObjects.Of(t, 210 + i, 200))]),
            questFlags: flags, quests: Poe2Quests.Empty, area: Poe2Areas.ById("G1_town"))
        { Benches = benches, SalvageRandom = new Fixed(4) };
        session.Handle(AreaGenerated, 0);
        return session;
    }

    static IReadOnlyList<byte[]> ClickBench(InstanceSessionPoe2 session)
    {
        session.Handle(Click(0x1001), 0);
        session.Handle(InstanceCombatPoe2Tests.Release, 0);
        return session.Tick(1);
    }

    [Fact]
    public void A_click_on_the_bench_opens_its_window_once_the_tools_are_back()
    {
        var locked = Session([]);
        Assert.DoesNotContain(InstanceBenchesPoe2.OpenSalvageBench(0x1001), ClickBench(locked));
        Assert.False(locked.SalvageBenchOpen);

        var session = Session([Poe2Benches.ToolsUsed]);
        Assert.Equal(2, session.ServerObjects[0].TransitionState);
        Assert.Contains(InstanceBenchesPoe2.OpenSalvageBench(0x1001), ClickBench(session));
        Assert.True(session.SalvageBenchOpen);
        Assert.Empty(session.Handle(CloseSalvage, 2));
        Assert.False(session.SalvageBenchOpen);
    }

    [Fact]
    public void Salvaging_an_item_replaces_it_with_its_currency()
    {
        var body = new SavedItem(Main, 0, 0, Types[Body].Hash, 1, Craft: new SavedCraft(Quality: 10, Sockets: [0]));
        var session = Session([Poe2Benches.ToolsUsed], [body]);
        uint id = Assert.Single(session.MainInventory).Id;
        Assert.Empty(session.Handle(SalvageMessage(Main, id), 1));   // the window is not open

        ClickBench(session);
        var sent = session.Handle(SalvageMessage(Main, id), 2);

        Assert.Equal(3, sent.Count);                                   // the item gone, two currency stacks
        Assert.All(sent, m => Assert.Equal(0xde, m[1]));
        Assert.Equal(2, session.MainInventory.Single(e => e.Item.TypeHash == Types[Poe2Crafting.ArmourersScrap].Hash).Item.StackSize);
        Assert.Equal(1, session.MainInventory.Single(e => e.Item.TypeHash == Types[Poe2Benches.ArtificersShard].Hash).Item.StackSize);
        Assert.DoesNotContain(session.MainInventory, e => e.Item.TypeHash == Types[Body].Hash);
    }

    // The item types without these, as an incomplete item_types.json loads.
    static Dictionary<string, Poe2Items.ItemType> Without(params string[] missing) =>
        Types.Where(t => !missing.Contains(t.Key)).ToDictionary(t => t.Key, t => t.Value);

    // 10 % quality and one socket: two Scraps and one Shard, with no roll (an exact multiple of 5 %).
    static readonly SavedItem Quality10Socket1 = new(Main, 3, 1, Types[Body].Hash, 1, Craft: new SavedCraft(Quality: 10, Sockets: [0]));

    static string Json(IEnumerable<SavedItem> items) => System.Text.Json.JsonSerializer.Serialize(items);

    [Fact]
    public void Salvage_refuses_gear_with_an_unresolved_socket()
    {
        var body = Quality10Socket1 with { Craft = new(Quality: 10, Sockets: [0xdead]) };
        var session = Session([Poe2Benches.ToolsUsed], [body]);
        ClickBench(session);
        Assert.Empty(session.Handle(SalvageMessage(Main, Assert.Single(session.MainInventory).Id), 2));
        Assert.Equal(body.Craft, Assert.Single(session.SavedItems).Craft);
    }

    [Fact]
    public void Quality_and_a_socket_are_both_paid_once_and_saved_together()
    {
        var saves = new List<IReadOnlyList<SavedItem>>();
        var session = Session(Types, saves.Add, [Poe2Benches.ToolsUsed], [Quality10Socket1]);
        uint id = Assert.Single(session.MainInventory).Id;
        ClickBench(session);
        saves.Clear();

        Assert.Equal(3, session.Handle(SalvageMessage(Main, id), 2).Count);
        Assert.Empty(session.Handle(SalvageMessage(Main, id), 3));      // the click again: the item is gone

        (uint, int)[] paid = [(Types[Poe2Crafting.ArmourersScrap].Hash, 2), (Types[Poe2Benches.ArtificersShard].Hash, 1)];
        Assert.Equal(paid, session.MainInventory.Select(e => (e.Item.TypeHash, (int)e.Item.StackSize)).Order());
        Assert.Equal(paid, Assert.Single(saves).Select(i => (i.TypeHash, i.Stack)).Order());
    }

    [Theory]
    [InlineData(Poe2Crafting.ArmourersScrap)]
    [InlineData(Poe2Benches.ArtificersShard)]
    [InlineData(Poe2Crafting.ArmourersScrap, Poe2Benches.ArtificersShard)]
    public void An_item_whose_reward_has_no_type_is_kept_whole_and_nothing_is_paid(params string[] missing)
    {
        var saves = new List<IReadOnlyList<SavedItem>>();
        var session = Session(Without(missing), saves.Add, [Poe2Benches.ToolsUsed], [Quality10Socket1]);
        uint id = Assert.Single(session.MainInventory).Id;
        string before = Json(session.SavedItems);
        ClickBench(session);
        saves.Clear();

        Assert.Empty(session.Handle(SalvageMessage(Main, id), 2));

        Assert.Equal(id, Assert.Single(session.MainInventory).Id);
        Assert.Equal(before, Json(session.SavedItems));
        Assert.Empty(saves);

        // The kept item pays in full once every type is loaded.
        var complete = Session([Poe2Benches.ToolsUsed], session.SavedItems);
        ClickBench(complete);
        Assert.Equal(3, complete.Handle(SalvageMessage(Main, Assert.Single(complete.MainInventory).Id), 2).Count);
    }

    [Theory]
    [InlineData(10, 0, Poe2Benches.ArtificersShard, Poe2Crafting.ArmourersScrap, 2)]
    [InlineData(0, 1, Poe2Crafting.ArmourersScrap, Poe2Benches.ArtificersShard, 1)]
    [InlineData(3, 1, Poe2Crafting.ArmourersScrap, Poe2Benches.ArtificersShard, 1)]   // the roll (4) gives no Scrap for 3 %
    public void A_missing_type_the_item_does_not_pay_in_holds_nothing_back(byte quality, int sockets, string missing, string paid, int count)
    {
        var body = Quality10Socket1 with { Craft = new SavedCraft(Quality: quality, Sockets: new uint[sockets]) };
        var session = Session(Without(missing), null, [Poe2Benches.ToolsUsed], [body]);
        ClickBench(session);

        Assert.Equal(2, session.Handle(SalvageMessage(Main, Assert.Single(session.MainInventory).Id), 2).Count);

        var given = Assert.Single(session.MainInventory).Item;
        Assert.Equal((Types[paid].Hash, count), (given.TypeHash, (int)given.StackSize));
    }

    [Fact]
    public void Nothing_is_salvaged_with_the_benches_off_or_for_an_item_that_gives_nothing()
    {
        var plain = new SavedItem(Main, 0, 0, Types[Body].Hash, 1);
        var session = Session([Poe2Benches.ToolsUsed], [plain]);
        ClickBench(session);
        uint id = Assert.Single(session.MainInventory).Id;
        Assert.Empty(session.Handle(SalvageMessage(Main, id), 2));
        Assert.Single(session.MainInventory);

        var off = Session([Poe2Benches.ToolsUsed], [plain with { Craft = new SavedCraft(Quality: 20) }], benches: false);
        Assert.DoesNotContain(InstanceBenchesPoe2.OpenSalvageBench(0x1001), ClickBench(off));
        Assert.Empty(off.Handle(SalvageMessage(Main, Assert.Single(off.MainInventory).Id), 2));
        Assert.Single(off.MainInventory);
    }

    static readonly Poe2ServerObjects.ObjectType Renly = new("Metadata/NPC/Four_Act1/Renly",
        ["Positioned", "Animated", "BaseEvents", "InteractionAction", "NPC", "MinimapIcon", "Transitionable", "StateMachine"],
        Talk: [new(24, "Quests", Requires: ["CraftingBenchToolsHeld"],
            Script: "globals.craftingbench.DirtyTransition(); globals.enabledisable.DirtyStateMachine();")], NpcRow: 275);

    [Fact]
    public void Renly_takes_the_tools_and_the_bench_comes_alive()
    {
        var tools = new SavedItem(Main, 0, 0, Types[InstanceSessionPoe2.CraftingBenchTools].Hash, 1);
        var session = Session(["CraftingBenchToolsHeld"], [tools], true, Renly);
        session.Handle(Click(0x1003), 0);
        session.Handle(InstanceCombatPoe2Tests.Release, 0);
        session.Tick(1);

        var sent = session.Handle(Option(24), 2);

        Assert.Contains(Poe2Benches.ToolsUsed, session.QuestFlags);
        Assert.DoesNotContain("CraftingBenchToolsHeld", session.QuestFlags);
        Assert.Empty(session.MainInventory);
        Assert.Equal(2, session.ServerObjects[0].TransitionState);              // the bench, tools on it
        Assert.Equal([1], session.ServerObjects[1].SharedStates);              // the forge's doodads swapped
        Assert.Contains(InstanceProtocolPoe2.RemoveObject(0x1001), sent);
    }

    [Fact]
    public void With_only_the_quest_objects_renly_takes_the_tools_once_and_the_bench_stays_unserved()
    {
        // Wave 102's Blacksmith's Chest gives the tools (Game_POE2_QUEST_OBJECTS=1); wave 106's hand-in takes them even
        // with the benches off, and sets the flag once.
        var tools = new SavedItem(Main, 0, 0, Types[InstanceSessionPoe2.CraftingBenchTools].Hash, 1);
        var session = new InstanceSessionPoe2(new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 100, Mana: 30, ClassRow: 6), walkSpeed: 10,
            levelStarts: [0, 1, 2], itemTypes: Types, items: [tools],
            serverObjects: [Poe2ServerObjects.Of(Renly, 210, 200)],
            questFlags: ["CraftingBenchToolsHeld"], quests: Poe2Quests.Empty, area: Poe2Areas.ById("G1_town"))
        { Benches = false, QuestObjectsOn = true };
        session.Handle(AreaGenerated, 0);
        session.Handle(Click(0x1001), 0);
        session.Handle(InstanceCombatPoe2Tests.Release, 0);
        session.Tick(1);

        session.Handle(Option(24), 2);

        Assert.Contains(Poe2Benches.ToolsUsed, session.QuestFlags);
        Assert.DoesNotContain("CraftingBenchToolsHeld", session.QuestFlags);
        Assert.Empty(session.MainInventory);
        Assert.Single(session.QuestFlags, f => f == Poe2Benches.ToolsUsed);
    }

    [Fact]
    public void The_quest_objects_leave_the_bench_to_the_benches_so_one_type_and_one_transition_serve_it()
    {
        var questRow = Poe2Benches.Types[0] with { Model = "quest-objects.json's model" };
        var obelisk = new Poe2ServerObjects.ObjectType(Poe2QuestObjects.Obelisk, ["Positioned"], null);
        var quest = new Dictionary<string, Poe2ServerObjects.ObjectType> { [questRow.Id] = questRow, [obelisk.Id] = obelisk };

        var questOnly = Poe2QuestObjects.Merge(new Dictionary<string, Poe2ServerObjects.ObjectType>(), quest);
        Assert.DoesNotContain(Poe2Benches.SalvageBenchPath, questOnly.Keys);   // Game_POE2_QUEST_OBJECTS alone: no bench
        Assert.Contains(Poe2QuestObjects.Obelisk, questOnly.Keys);

        var both = Poe2Benches.With(questOnly);                                  // the Gateway's order with both switches
        Assert.Same(Poe2Benches.Types[0], both[Poe2Benches.SalvageBenchPath]);
        Assert.False(Poe2QuestTriggers.TransitionFlags.ContainsKey(Poe2Benches.SalvageBenchPath));

        var placed = Poe2ServerObjects.InArea([new Poe2Areas.PlacedObject(Poe2Benches.SalvageBenchPath, null, null, 5, 6, 0)], both, []);
        var bench = Assert.Single(Poe2Benches.WithTransitions(placed));
        Assert.Equal(Poe2Benches.ToolsUsed, bench.TransitionFlag);
    }

    [Fact]
    public void Without_the_switch_renlys_option_takes_nothing()
    {
        var tools = new SavedItem(Main, 0, 0, Types[InstanceSessionPoe2.CraftingBenchTools].Hash, 1);
        var session = Session(["CraftingBenchToolsHeld"], [tools], false, Renly);
        session.Handle(Click(0x1003), 0);
        session.Handle(InstanceCombatPoe2Tests.Release, 0);
        session.Tick(1);
        session.Handle(Option(24), 2);
        Assert.DoesNotContain(Poe2Benches.ToolsUsed, session.QuestFlags);
        Assert.Single(session.MainInventory);
    }
}
