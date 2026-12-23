using System.Text.Json;
using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

namespace GameServer.Core.Tests;

public class JewelSocketsPoe2Tests
{
    const uint Main = 1, Hand = 3;
    static readonly Poe2Items.ItemType Blade = new("PrimordialBlade", 2019, "Primordial Blade", 168880640, 2, 4, 90, 4959,
        ["Base", "LocalStats", "Mods", "AttributeRequirements", "Wieldable", "Weapon", "Quality", "Sockets"],
        ItemClass: 15, Stance: 6, Weapon: new(64, 119, 800, 16, 700), Attack: new(280, 240), Wieldable: 8,
        ClassName: "Two Hand Sword", Tags: ["twohand", "sword"],
        Implicits: [new("SwordImplicitBejewelledDummyStat1", 28411, [new("dummy_display_stat_bejewelled_base", 1, 1)])], RuneSockets: 2);
    static readonly Poe2Items.ItemType Ruby = new("Metadata/Items/Jewels/JewelStr", 624, "Ruby", 1074674360, 1, 1, 20, 51176,
        ["Base", "LocalStats", "Mods"], ItemClass: 42, ClassName: "Jewel");
    static readonly Poe2Items.ItemType Sword = Blade with { Id = "Sword", Hash = 1012345, Implicits = null };
    static readonly Poe2Items.ItemType Rune = new("Rune", 3000, "Desert Rune", 123456, 1, 1, 1, 101, ["Base", "Stack", "SoulCore"], 10,
        Socketable: new(15, "Rune", true, [new("Martial Weapon", [], [new("local_minimum_added_fire_damage", 7),
            new("local_maximum_added_fire_damage", 11)])]));
    static readonly Dictionary<string, Poe2Items.ItemType> Types = new()
        { [Blade.Id] = Blade, [Ruby.Id] = Ruby, [Rune.Id] = Rune, [Sword.Id] = Sword };
    static readonly Poe2ModTable Mods = new([new("Life", 101, "Life", Poe2ModTable.Prefix, 1, 1, ["Life"],
        [new("base_maximum_life", 10, 20)], [("jewel", 1)], Domain: Poe2ModTable.JewelDomain)]);

    static InstanceSessionPoe2 Enter(IEnumerable<SavedItem> items, Action<IReadOnlyList<SavedItem>>? save = null,
        IReadOnlyDictionary<string, Poe2Items.ItemType>? types = null)
    {
        var session = new InstanceSessionPoe2(new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Mana: 48),
            itemTypes: types ?? Types, mods: Mods, items: items, onItems: save);
        session.Handle(Convert.FromHexString("009A003533F5D53A64F181"), 0);
        return session;
    }

    static byte[] Pick(uint inventory, uint id) => Convert.FromHexString($"002A00{inventory:X8}{id:X8}000000");
    static byte[] Place(uint inventory, uint x = 0) => Convert.FromHexString($"002C00{inventory:X8}{x:X8}00000000000000");
    static byte[] Put(uint inventory, uint id, uint socket) => Convert.FromHexString(GameServer.Core.Protocol.Poe2Build.Is100 ? $"003900{inventory:X8}{id:X8}{socket:X8}FF0000" : $"003800{inventory:X8}{id:X8}{socket:X8}00FF0000");
    static byte[] Take(uint inventory, uint id, uint socket) => Convert.FromHexString(GameServer.Core.Protocol.Poe2Build.Is100 ? $"003800{inventory:X8}{id:X8}{socket:X8}00FF0000" : $"003900{inventory:X8}{id:X8}{socket:X8}FF0000");

    [Theory]
    [InlineData("003E00000000030000000100000000FF7978", true)]
    [InlineData("003D0000000003000000010000000000FF7F7F", false)]
    public void Live_one_point_zero_jewel_clicks_match_the_server_direction(string hex, bool place)
    {
        if (!GameServer.Core.Protocol.Poe2Build.Is100) return;
        var bytes = Convert.FromHexString(hex);
        Assert.True(Poe2WireIds.Client100.TryFromWire(bytes[1], out var id));
        bytes[1] = checked((byte)id);
        Assert.Equal(new InstanceGemsPoe2.SocketClick(place, Hand, 1, 0), InstanceGemsPoe2.ReadSocketClick(bytes));
    }

    [Fact]
    public void A_rolled_jewel_round_trips_through_the_equipped_sword_and_the_save()
    {
        var saves = new List<IReadOnlyList<SavedItem>>();
        var first = Enter([new(Hand, 0, 0, Blade.Hash, 1), new(Main, 0, 0, Ruby.Hash, 1, ItemLevel: 75, Rarity: 2,
            RequiredLevel: 44, Mods: [new(101, [16])], Name: [9, 12], Craft: new(Corrupted: true))], saves.Add);
        var sword = first.Weapon1.Single();
        Assert.Equal(2, sword.Item.Sockets.Count);
        Assert.All(sword.Item.Sockets, socket => Assert.Equal(2, (int)socket.Colour));
        first.Handle(Pick(Main, first.MainInventory.Single().Id), 0);
        var original = first.Held!.Item;
        var reply = first.Handle(Put(Hand, sword.Id, 1), 0);
        Assert.Null(first.Held);
        var socketed = first.Weapon1.Single();
        Assert.NotEqual(sword.Id, socketed.Id);
        Assert.Null(socketed.Item.Sockets[0].Gem);
        Assert.Equal(original, socketed.Item.Sockets[1].Gem);
        Assert.Equal(InstanceInventoriesPoe2.InventoryChange(Hand, 2, [sword.Id], [new(socketed.Id, 0, 0, socketed.Item)]), reply[1]);
        Assert.True(reply.Count > 2); // equipped stats were refreshed
        Assert.Empty(first.Handle(Take(Hand, sword.Id, 1), 0)); // stale item
        var save = Assert.Single(saves[^1]);
        Assert.Equal([0u, Ruby.Hash], save.Craft!.Sockets);
        var next = Enter(JsonSerializer.Deserialize<SavedItem[]>(JsonSerializer.Serialize(saves[^1]))!);
        Assert.All(next.Weapon1.Single().Item.Sockets, socket => Assert.Equal(2, (int)socket.Colour));
        next.Handle(Take(Hand, next.Weapon1.Single().Id, 1), 0);
        Assert.Equal(original.Wire(), next.Held!.Item.Wire());
        Assert.All(next.Weapon1.Single().Item.Sockets, s => Assert.Null(s.Gem));
        Assert.Null(next.SavedItems.Single(i => i.InventoryId == Hand).Craft!.Jewels);
    }

    [Fact]
    public void A_missing_jewel_is_inactive_and_survives_an_unrelated_save_and_a_host_move()
    {
        var jewel = new SavedItem(0, 0, 0, Ruby.Hash, 1, ItemLevel: 75, Rarity: 2, RequiredLevel: 44,
            Mods: [new(101, [16])], Name: [9, 12], Craft: new(Quality: 11, Corrupted: true));
        var sword = new SavedItem(Hand, 0, 0, Blade.Hash, 1,
            Craft: new(Sockets: [0, Ruby.Hash], Jewels: new Dictionary<int, SavedItem> { [1] = jewel }));
        var replacement = Ruby with { Id = "OtherJewel", Hash = 7654321 };
        var partial = new Dictionary<string, Poe2Items.ItemType>(Types) { [replacement.Id] = replacement };
        partial.Remove(Ruby.Id);
        var saves = new List<IReadOnlyList<SavedItem>>();
        var first = Enter([sword, new(Main, 0, 0, replacement.Hash, 1)], saves.Add, partial);
        var equipped = Assert.Single(first.Weapon1);
        Assert.All(equipped.Item.Sockets, slot => Assert.Null(slot.Gem));
        Assert.Equal(0, first.CombatStats(0).GetValueOrDefault("base_maximum_life"));
        Assert.NotEmpty(first.Handle(Pick(Main, first.MainInventory.Single().Id), 0));
        Assert.Equal(JsonSerializer.Serialize(sword.Craft),
            JsonSerializer.Serialize(Assert.Single(saves).Single(i => i.InventoryId == Hand).Craft));
        Assert.Empty(first.Handle(Put(Hand, equipped.Id, 1), 0));
        Assert.Equal(replacement.Hash, first.Held!.Item.TypeHash);
        Assert.Single(saves);

        // A new inventory id and cell must not disconnect the saved socket from its host.
        Assert.NotEmpty(first.Handle(Place(Main), 0));
        Assert.NotEmpty(first.Handle(Pick(Hand, equipped.Id), 0));
        Assert.Empty(first.Handle(Convert.FromHexString("002B00"), 0));
        Assert.Empty(first.Handle([0, 0x17, 0, Poe2ClientMessages.DestroyCursorItemCommand, 0, 0], 0));
        Assert.NotEmpty(first.Handle(Place(Main, 2), 0));
        var moved = Assert.Single(saves[^1], i => i.TypeHash == Blade.Hash);
        Assert.Equal((Main, (byte)2), (moved.InventoryId, moved.X));
        var complete = new Dictionary<string, Poe2Items.ItemType>(partial) { [Ruby.Id] = Ruby };
        var next = Enter(JsonSerializer.Deserialize<SavedItem[]>(JsonSerializer.Serialize(saves[^1]))!, types: complete);
        var recovered = Assert.Single(next.MainInventory, e => e.Item.TypeHash == Blade.Hash);
        Assert.Null(recovered.Item.Sockets[0].Gem);
        var ruby = Assert.IsType<Item>(recovered.Item.Sockets[1].Gem);
        Assert.Equal((Ruby.Hash, (byte)75, 44, (byte)11, true), (ruby.TypeHash, ruby.ItemLevel, ruby.RequiredLevel, ruby.Quality, ruby.Corrupted));
        Assert.Equal([9u, 12u], ruby.NameWords);
        Assert.Equal([16], Assert.Single(ruby.Mods).Values);
        Assert.NotEmpty(next.Handle(Pick(Main, recovered.Id), 0));
        Assert.NotEmpty(next.Handle(Place(Hand), 0));
        Assert.Equal(16, next.CombatStats(0).GetValueOrDefault("base_maximum_life"));
        Assert.NotEmpty(next.Handle(Take(Hand, next.Weapon1.Single().Id, 1), 0));
        Assert.Equal(ruby, next.Held!.Item);
        Assert.Single(next.SavedItems, i => i.TypeHash == Ruby.Hash);
        Assert.Null(next.SavedItems.Single(i => i.TypeHash == Blade.Hash).Craft!.Jewels);
    }

    [Fact]
    public void A_listed_host_with_one_unresolved_jewel_waits_in_the_stash_without_losing_either_jewel()
    {
        const uint tab = 0x804, missing = 666666;
        var valid = new SavedItem(0, 0, 0, Ruby.Hash, 1, Rarity: 1, Mods: [new(101, [12])]);
        var other = valid with { TypeHash = missing, Mods = [new(101, [19])] };
        var listed = new SavedItem(tab, 0, 0, Blade.Hash, 1, Note: "~b/o 3 wisdom",
            Craft: new(Sockets: [Ruby.Hash, missing], Jewels: new Dictionary<int, SavedItem> { [0] = valid, [1] = other }));
        var wisdom = new Poe2Items.ItemType("Metadata/Items/Currency/CurrencyIdentification", 1, "Wisdom", 100, 1, 1, 1, 1, ["Base", "Stack"], 40);
        var types = new Dictionary<string, Poe2Items.ItemType>(Types) { [wisdom.Id] = wisdom };
        var session = new InstanceSessionPoe2(new PlayerObjectPoe2(200, 200, 58), itemTypes: types, mods: Mods,
            stash: [listed], stashTabs: [new(InstanceStashPoe2.TradeStash, "M")],
            stashLayouts: new([new(2, "TradeStash", 12, 12)], [], new Dictionary<byte, IReadOnlyList<Poe2StashLayouts.Slot>>()));
        session.Handle(Convert.FromHexString("009A003533F5D53A64F181"), 0);
        session.Tick(0);
        Assert.Empty(session.MerchantLedger.Sales);
        var host = Assert.Single(session.StashTab(4));
        Assert.Equal(Ruby.Hash, host.Item.Sockets[0].Gem!.TypeHash);
        Assert.Null(host.Item.Sockets[1].Gem);
        Assert.NotEmpty(session.Handle(Pick(tab, host.Id), 1));
        Assert.NotEmpty(session.Handle(Place(Hand), 1));
        Assert.Empty(session.SavedStash);
        Assert.Equal(12, session.CombatStats(1).GetValueOrDefault("base_maximum_life"));
        Assert.Empty(session.Handle(Take(Hand, session.Weapon1.Single().Id, 0), 1));
        types["OtherJewel"] = Ruby with { Id = "OtherJewel", Hash = missing };
        var next = Enter(session.SavedItems, types: types);
        Assert.Equal(31, next.CombatStats(0).GetValueOrDefault("base_maximum_life"));
        Assert.Equal([Ruby.Hash, missing], next.Weapon1.Single().Item.Sockets.Select(s => s.Gem!.TypeHash));
    }

    [Fact]
    public void An_unknown_legacy_socket_hash_cannot_be_overwritten_with_a_rune()
    {
        var missing = Rune with { Id = "OtherRune", Hash = 9876543 };
        var first = Enter([new(Hand, 0, 0, Sword.Hash, 1, Craft: new(Sockets: [missing.Hash, 0])), new(Main, 0, 0, Rune.Hash, 2)]);
        first.CraftingData = Poe2CraftingData.Empty;
        Assert.Empty(first.Handle(Convert.FromHexString($"008F00{Main:X8}{first.MainInventory.Single().Id:X8}{Hand:X8}{first.Weapon1.Single().Id:X8}"), 0));
        Assert.Equal(2, first.MainInventory.Single().Item.StackSize);
        var next = Enter(first.SavedItems, types: new Dictionary<string, Poe2Items.ItemType>(Types) { [missing.Id] = missing });
        var slots = next.Weapon1.Single().Item.Sockets;
        Assert.Equal(missing.Hash, slots[0].Gem!.TypeHash);
        Assert.Null(slots[1].Gem);
    }

    [Fact]
    public void A_refused_socket_click_never_takes_the_sword_or_loses_the_held_item()
    {
        var session = Enter([new(Hand, 0, 0, Blade.Hash, 1, Craft: new(Sockets: [Ruby.Hash, 0])), new(Main, 0, 0, Rune.Hash, 1)]);
        uint sword = session.Weapon1.Single().Id;
        Assert.Empty(session.Handle(Take(Hand, sword, 1), 0));
        Assert.Empty(session.Handle(Take(Hand, sword, uint.MaxValue), 0));
        Assert.Empty(session.Handle(Put(Hand, sword, 1), 0));
        session.Handle(Pick(Main, session.MainInventory.Single().Id), 0);
        Assert.Empty(session.Handle(Put(Hand, sword, 1), 0));
        Assert.Empty(session.Handle(Take(Hand, sword, 0), 0));
        Assert.Equal(Rune.Hash, session.Held!.Item.TypeHash);
        Assert.Equal(Ruby.Hash, session.Weapon1.Single().Item.Sockets[0].Gem!.TypeHash);
        Assert.Null(session.Weapon1.Single().Item.Sockets[1].Gem);
    }

    [Fact]
    public void A_sword_in_the_pack_takes_a_second_jewel_and_can_still_be_moved()
    {
        var session = Enter([new(Main, 0, 0, Blade.Hash, 1, Craft: new(Sockets: [0, Ruby.Hash])), new(Main, 2, 0, Ruby.Hash, 1)]);
        session.Handle(Pick(Main, session.MainInventory.Single(e => e.Item.TypeHash == Ruby.Hash).Id), 0);
        uint sword = session.MainInventory.Single().Id;
        Assert.Empty(session.Handle(Put(Main, sword, 1), 0));
        Assert.Empty(session.Handle(Put(Main, sword, 2), 0));
        Assert.Equal(2, session.Handle(Put(Main, sword, 0), 0).Count);
        session.Handle(Pick(Main, session.MainInventory.Single().Id), 0);
        Assert.Equal(Blade.Hash, session.Held!.Item.TypeHash);
        Assert.All(session.Held.Item.Sockets, s => Assert.Equal(Ruby.Hash, s.Gem!.TypeHash));
    }

    [Fact]
    public void A_rune_can_use_item_type_effects_when_the_crafting_table_is_missing()
    {
        var session = Enter([new(Hand, 0, 0, Sword.Hash, 1, Craft: new(Sockets: [0])), new(Main, 0, 0, Rune.Hash, 2)]);
        session.CraftingData = Poe2CraftingData.Empty;
        byte[] UseOn() => Convert.FromHexString($"008F00{Main:X8}{session.MainInventory.Single().Id:X8}{Hand:X8}{session.Weapon1.Single().Id:X8}");
        Assert.NotEmpty(session.Handle(UseOn(), 0));
        Assert.Equal(1, session.MainInventory.Single().Item.StackSize);
        Assert.Empty(session.Handle(UseOn(), 0)); // no free socket
        var restored = Enter(session.SavedItems);
        Assert.Equal(1, restored.MainInventory.Single().Item.StackSize);
        Assert.Equal(Rune.Hash, Assert.Single(restored.Weapon1.Single().Item.Sockets).Gem!.TypeHash);

        var context = new Poe2Crafting.Context(Mods, new Random(1)) { TypeOf = id => Types.GetValueOrDefault(id) };
        var unique = Poe2Items.Create(Sword) with { Rarity = ItemRarity.Unique, Sockets = [new(SocketColour.White)] };
        Assert.Null(Poe2Crafting.Apply(Rune.Id, unique, Sword, context));
        Assert.Null(Poe2Crafting.Apply(Rune.Id, Poe2Items.Create(Blade), Blade, context));
    }

    [Fact]
    public void Bejewelled_sockets_are_inherent_and_never_take_augments()
    {
        var sword = Poe2Items.Create(Blade);
        var core = new Poe2CraftingData.SoulCore(Rune.Id, "Rune", 1, true, true, [new("Martial Weapon", [], [])]);
        var context = new Poe2Crafting.Context(Mods, new Random(1)) { TypeOf = id => Types.GetValueOrDefault(id) };
        Assert.Equal(0, Poe2Crafting.MaximumSockets(Blade));
        Assert.Null(Poe2Crafting.Artificer(sword with { Sockets = [] }, Blade));
        Assert.Null(Poe2Crafting.Socket(core, Rune.Id, sword, Blade, context));
        for (int i = 0; i < 20; i++) Assert.Equal(2, Poe2Crafting.Vaal(sword, Blade, context)!.Item.Sockets.Count);
    }
}
