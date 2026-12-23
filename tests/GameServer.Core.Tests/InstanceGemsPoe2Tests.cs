using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

namespace GameServer.Core.Tests;

/// <summary>PoE2's skill gems: the gem table, the gem window's cut request, the Actor skill update and the session's
/// skill slots (PORTING-POE2.md, wave 30; written without a live test).</summary>
public class InstanceGemsPoe2Tests
{
    static readonly byte[] AreaGenerated = Convert.FromHexString("009A003533F5D53A64F181");
    static readonly IReadOnlyList<GrantedSkillPoe2> WarriorSkills = Poe2StartingSkills.For(Poe2Classes.Of(CharacterClass.Warrior));
    const uint Player = InstanceSessionPoe2.DefaultPlayerId;
    const uint MainInventory = 1, SkillSlots = 63;

    [Fact]
    public void A_skill_gem_writes_the_full_poe2_component_and_derives_the_variant_bit()
    {
        var gem = new Item(1, ["SkillGem"], 0) { GemExperience = 17, GemVariant = 3, GemFlags = 4 };
        const string header = "01000000" + "0000" + "11000000" + "00000000";
        Assert.Equal(header + "03000000" + "24000000", Convert.ToHexString(gem.Payload()));
        var regular = gem with { GemVariant = 0, GemFlags = 0x24 };
        Assert.Equal(header + "00000000" + "04000000", Convert.ToHexString(regular.Payload()));
    }

    // Rolling Slam (BaseItemTypes 589) at gem level 1: GEPL 6113, GESSPL 7797 and the two slams' 7837 / 7877; the Uncut
    // Skill Gem (Level 1) is BaseItemTypes 4902.
    static readonly Poe2Gems.Gem RollingSlam = new("Metadata/Items/Gems/SkillGemRollingSlam", 589, "Rolling Slam", 984173153, 440, 204, 1,
        Poe2Gems.SkillKind, 1, 100, 0, 0, new Poe2Gems.Effect(175, "RollingSlamPlayer", 840600159, "rolling_slam", "Rolling Slam"),
        [new Poe2Gems.Level(1, 6113, [7797, 7837, 7877]), new Poe2Gems.Level(2, 6114, [7798, 7838, 7878])]);
    static readonly Poe2Gems.Uncut UncutOne = new("Metadata/Items/Gems/SkillGemUncut1", 4902, "Uncut Skill Gem (Level 1)", 1279452488, 1, Poe2Gems.SkillKind);
    const string Warrior = "Metadata/Characters/Str/StrFourb";
    static readonly Poe2Gems Table = new([RollingSlam], [UncutOne], new Dictionary<string, int> { [Warrior] = 589 });

    static readonly Poe2Items.ItemType UncutType = new(UncutOne.Id, UncutOne.Row, UncutOne.Name, UncutOne.Hash, 1, 1, 1, 16301, ["Base", "Usable", "Stack"], 1);
    static readonly Poe2Items.ItemType GemType = new(RollingSlam.Id, RollingSlam.Row, RollingSlam.Name, RollingSlam.Hash, 1, 1, 1, 9450, ["Base", "SkillGem", "Quality", "Sockets"]);
    static readonly IReadOnlyDictionary<string, Poe2Items.ItemType> Types = new Dictionary<string, Poe2Items.ItemType> { [UncutType.Id] = UncutType, [GemType.Id] = GemType };

    static InstanceSessionPoe2 InWorld(IEnumerable<int>? gems = null, List<IReadOnlyCollection<int>>? saved = null, bool startingUncut = true,
        string objectType = InstanceSessionPoe2.DefaultObjectType, bool startingGem = false)
    {
        var player = new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Mana: 48, ClassRow: 6,
            Skills: [.. WarriorSkills, .. InstanceGemsPoe2.Skills(Table, gems ?? [])]);
        var session = new InstanceSessionPoe2(player, objectType: objectType, itemTypes: Types, gems: gems, onGems: saved is null ? null : saved.Add,
            gemTable: Table, startingGem: startingGem, startingUncutGem: startingUncut);
        session.Handle(AreaGenerated, 0);
        return session;
    }

    static byte[] Cut(uint key, uint inventory, uint item) =>
        Convert.FromHexString("005F00" + key.ToString("X8") + inventory.ToString("X8") + item.ToString("X8"));

    static IEnumerable<string> Ids(IEnumerable<byte[]> messages) => messages.Select(m => Convert.ToHexString(m, 0, 2));

    [Fact]
    public void The_cut_requests_are_read()
    {
        Assert.Equal(new InstanceGemsPoe2.CutGem(589, 1, 3, null), InstanceGemsPoe2.ReadCutGem(Cut(589, 1, 3)));
        Assert.Equal(new InstanceGemsPoe2.CutGem(589, 1, 3, 2),
            InstanceGemsPoe2.ReadCutGem(Convert.FromHexString("006000" + "00000001" + "00000003" + "00000002" + "0000024D" + "00")));
        Assert.Null(InstanceGemsPoe2.ReadCutGem(Convert.FromHexString("005E0001")));
    }

    [Fact]
    public void A_gem_skill_carries_its_additional_stat_sets()
    {
        var skill = InstanceGemsPoe2.Skill(RollingSlam, 1, 2)!;

        Assert.Equal(InstanceGemsPoe2.FirstGemSkillId + 2, skill.Id);
        Assert.Equal((6113u, 7797u), (skill.EffectsPerLevelRow, skill.StatSetsPerLevelRow));
        Assert.Equal([7837u, 7877u], skill.AdditionalStatSetRows);
        var w = new BlobWriter();
        ActorSkillsPoe2.WriteRecord(w, skill);
        var expected = new BlobWriter().U32(skill.Id).U8(0).U8(0).U32(6113).U8(0).U32(7797).U8(0).U32(7837).U8(0).U32(7877)
            .U8(0).U8(0).U32(0).U32(0).U32(0).U8(0).Stats(null).Stats(null).Stats(null).U8(0);
        Assert.Equal(expected.ToArray(), w.ToArray());
        Assert.Equal([InstanceGemsPoe2.FirstGemSkillId + 1], InstanceGemsPoe2.Skills(Table, [Poe2Gems.Encode(589, 1, 1), Poe2Gems.Encode(1, 1, 0)]).Select(s => s.Id));
    }

    // Unearth (the Witch's starting gem) has a MinionType: without its (empty) minion list the client stopped on
    // "Buffer Underflow" on entering (live 2026-11-29).
    [Fact]
    public void A_minion_gem_skill_carries_an_empty_minion_list()
    {
        var unearth = RollingSlam with
        {
            Effect = new Poe2Gems.Effect(332, "UnearthPlayer", 928848927, "unearth", "Unearth", Minion: true),
            Levels = [new Poe2Gems.Level(1, 10993, [13759])],
        };
        var skill = InstanceGemsPoe2.Skill(unearth, 1, 0)!;

        var w = new BlobWriter();
        ActorSkillsPoe2.WriteRecord(w, skill);

        var expected = new BlobWriter().U32(skill.Id).U8(0).U8(0).U32(10993).U8(0).U32(13759)
            .U8(0).U8(0).U32(0).U32(0).U32(0).U8(0).Stats(null).U8(0).U8(0);
        Assert.Equal(expected.ToArray(), w.ToArray());
    }

    // Each change of area is a new session: the bar is saved at each change and comes back on entering.
    [Fact]
    public void The_skill_bar_is_saved_and_restored()
    {
        IReadOnlyList<int> saved = [];
        var player = new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Mana: 48, ClassRow: 6, Skills: WarriorSkills);
        var first = new InstanceSessionPoe2(player, onSkillSlots: slots => saved = slots);
        first.Handle(AreaGenerated, 0);
        uint skill = WarriorSkills[0].Id;

        var echo = first.Handle(Convert.FromHexString("005C0002" + skill.ToString("X8")), 1);

        Assert.Equal([2 << 24 | (int)skill], saved);
        var second = new InstanceSessionPoe2(player, skillSlots: saved);
        Assert.Contains(second.Handle(AreaGenerated, 0), m => m.AsSpan().SequenceEqual(
            InstanceProtocolPoe2.SkillList([.. WarriorSkills.Select(s => (s.Id, s.Id == skill ? 1UL << 2 : 0UL)), (0x20002909, 0UL)])));
        Assert.Single(echo);
    }

    [Fact]
    public void The_actor_update_adds_and_removes_skills()
    {
        var skill = WarriorSkills[0];

        byte[] m = InstanceGemsPoe2.ActorSkills(Player, [skill], [0x113]);

        // Use a literal per build so routing a skill delta into the minion reader cannot pass.
        var change = new BlobWriter().U8(GameServer.Core.Protocol.Poe2Build.Is100 ? (byte)4 : (byte)8).U8(1).U8(1);
        ActorSkillsPoe2.WriteRecord(change, skill);
        change.U32(0x113).U8(0).U8(0).U8(0);   // three trailing bytes on build 26744644 (0x14219bbd0)
        Assert.Equal(InstanceProgressionPoe2.ComponentUpdate(Player, InstanceGemsPoe2.ActorComponent, change.ToArray()), m);
        Assert.Equal("02F9", Convert.ToHexString(m, 0, 2));
    }

    [Fact]
    public void A_new_character_starts_with_its_class_gem_socketed()
    {
        var saved = new List<IReadOnlyCollection<int>>();
        var session = InWorld(saved: saved, startingUncut: false, objectType: Warrior, startingGem: true);

        var entering = session.EnterWorld();

        Assert.Equal(RollingSlam.Hash, Assert.Single(session.SkillSlots).Item.TypeHash);
        Assert.Equal([Poe2Gems.Encode(589, 1, 0)], session.Gems);
        Assert.Equal([Poe2Gems.Encode(589, 1, 0)], Assert.Single(saved));
        Assert.Empty(session.MainInventory);
        var picker = entering.Single(m => Convert.ToHexString(m, 0, 2) == "0066");
        Assert.Contains(InstanceGemsPoe2.FirstGemSkillId.ToString("X8"), Convert.ToHexString(picker));
        Assert.Null(Table.StartingGem(InstanceSessionPoe2.DefaultObjectType));
        Assert.Empty(InWorld(startingUncut: false, startingGem: true).SkillSlots);   // a class without a starting gem
    }

    [Fact]
    public void A_character_without_gems_enters_with_an_uncut_gem()
    {
        var session = InWorld();

        var entry = Assert.Single(session.MainInventory);
        Assert.Equal(UncutOne.Hash, entry.Item.TypeHash);
        Assert.Empty(session.SkillSlots);
        Assert.Contains("00DE", Ids(session.EnterWorld()));
    }

    [Fact]
    public void Cutting_the_uncut_gem_sockets_the_gem_and_grants_its_skill()
    {
        var saved = new List<IReadOnlyCollection<int>>();
        var session = InWorld(saved: saved);
        uint item = session.MainInventory.Single().Id;

        var reply = session.Handle(Cut((uint)RollingSlam.Row, MainInventory, item), 0);

        Assert.Equal(["00DE", "00DE", "02F9", "0066"], Ids(reply));
        Assert.Equal(FullListWithGem(), reply[^1]);
        Assert.Empty(session.MainInventory);
        Assert.Equal(RollingSlam.Hash, Assert.Single(session.SkillSlots).Item.TypeHash);
        Assert.Equal([Poe2Gems.Encode(589, 1, 0)], session.Gems);
        Assert.Equal([Poe2Gems.Encode(589, 1, 0)], Assert.Single(saved));
    }

    // The skill list the client holds after the gem's skill joined it: the starting skills and the gem's, in full.
    static byte[] FullListWithGem() => InstanceProtocolPoe2.SkillList(
        [.. WarriorSkills.Select(s => s.Id).Append(InstanceGemsPoe2.FirstGemSkillId).Append(0x20002909u).Order().Select(id => (id, 0UL))]);

    // A 0x66 merge only updates entries the client's list has (0x142148430 on build 26744644): a learned skill needs the
    // full list, or it stays off the skill bar and the picker until the next area (live 2026-11-30). Once listed, its
    // changes (a bind, C→S 0x5c) are merges again.
    [Fact]
    public void A_learned_skill_reaches_the_skill_list_in_full_then_by_merges()
    {
        var session = InWorld();
        var entering = session.EnterWorld();
        Assert.Equal(InstanceProtocolPoe2.SkillList([.. WarriorSkills.Select(s => s.Id).Append(0x20002909u).Order().Select(id => (id, 0UL))]),
            entering.Single(m => Convert.ToHexString(m, 0, 2) == "0066"));

        var cut = session.Handle(Cut((uint)RollingSlam.Row, MainInventory, session.MainInventory.Single().Id), 0);
        var list = cut.Single(m => Convert.ToHexString(m, 0, 2) == "0066");
        Assert.Equal(0, list[3]);   // merge byte 0: the full list
        Assert.Equal(FullListWithGem(), list);

        uint gem = InstanceGemsPoe2.FirstGemSkillId;
        var bind = session.Handle(Convert.FromHexString("005C0003" + gem.ToString("X8")), 1);
        Assert.Equal(InstanceProtocolPoe2.SkillList([(gem, 1UL << 3)], merge: true), Assert.Single(bind));
    }

    // Engraving an uncut gem kept in the stash: the window sends the stash tab's inventory (live 2026-11-30:
    // 005F 00 900D0738 00000800 00000005, unanswered then). The gem leaves the tab, the stash is saved with the
    // inventory, and the skill is granted as from the main inventory.
    [Fact]
    public void An_uncut_gem_in_the_stash_is_cut()
    {
        const uint Tab0 = 0x800;
        var moves = new List<IReadOnlyList<SavedItem>>();
        var player = new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Mana: 48, ClassRow: 6, Skills: WarriorSkills);
        var saved = new List<IReadOnlyCollection<int>>();
        var session = new InstanceSessionPoe2(player, itemTypes: Types, gemTable: Table, onGems: saved.Add,
            stash: [new(Tab0, 2, 3, UncutOne.Hash, 1)], onStashMove: (_, stash) => moves.Add(stash));
        session.Handle(AreaGenerated, 0);
        uint item = session.StashTab(0).Single().Id;

        var reply = session.Handle(Cut((uint)RollingSlam.Row, Tab0, item), 0);

        Assert.Equal(["00DE", "00DE", "02F9", "0066"], Ids(reply));
        Assert.Equal(FullListWithGem(), reply[^1]);
        Assert.Empty(session.StashTab(0));
        Assert.Empty(session.SavedStash);
        Assert.Empty(Assert.Single(moves));
        Assert.Equal(RollingSlam.Hash, Assert.Single(session.SkillSlots).Item.TypeHash);
        Assert.Equal([Poe2Gems.Encode(589, 1, 0)], Assert.Single(saved));
        Assert.Contains(session.PlayerSkills, s => s.Id == InstanceGemsPoe2.FirstGemSkillId);
    }

    // Gemcutting a socketed gem sends 0x60 with the skill slots' inventory and the gem's item (live 2026-11-29: Unearth's
    // upgrade read as a cut of gem key 1 made a Leap Slam). It is an upgrade: never a new gem in another slot.
    [Fact]
    public void A_cut_naming_a_socketed_gem_upgrades_it_and_cuts_nothing_new()
    {
        var session = InWorld();
        session.Handle(Cut((uint)RollingSlam.Row, MainInventory, session.MainInventory.Single().Id), 0);
        uint gemItem = session.SkillSlots.Single().Id;

        // The uncut gem is gone (used above); a level-1 uncut gem cannot raise a level-1 gem: nothing changes.
        var reply = session.Handle(Convert.FromHexString("006000" + MainInventory.ToString("X8") + "00000002"
            + SkillSlots.ToString("X8") + gemItem.ToString("X8") + "FF"), 0);

        Assert.Empty(reply);
        Assert.Single(session.SkillSlots);
        Assert.Equal([Poe2Gems.Encode(589, 1, 0)], session.Gems);
    }

    [Fact]
    public void An_upgrade_needs_the_exact_base_level_even_when_a_sword_raises_the_effective_level()
    {
        var gem = RollingSlam with
        {
            Weapons = [8],
            Levels = [RollingSlam.Levels[0], new(3, 6115, [7799]), new(5, 6117, [7801])]
        };
        var support = new Poe2Gems.Gem("Support", 4100, "Support", 103, 4, 4, 1, Poe2Gems.SupportKind, 1, 0, 0, 0,
            new(4, "Support", 4, null, null), [new(1, 19917, [25133])]);
        var missing = UncutOne with { Tier = 2 };
        var valid = UncutOne with { Tier = 3, Hash = 104, Id = "Tier3", Row = 4903 };
        var table = new Poe2Gems([gem, support], [missing, valid]);
        var sword = new Poe2Items.ItemType("Sword", 2019, "Sword", 105, 2, 4, 1, 1,
            ["Base", "LocalStats", "Mods", "Wieldable", "Weapon"], ItemClass: 15, Wieldable: 8,
            Weapon: new(6, 10, 690, 13, 500), Attack: new(400, 400), ClassName: "Two Hand Sword");
        var mods = new Poe2ModTable([new("Levels", 41, "Levels", "prefix", 1, 1, [],
            [new("sword_skill_gem_level_+", 2, 2)], [])]);
        var types = new[] { sword, GemType, UncutType, UncutType with { Id = valid.Id, Hash = valid.Hash, Row = valid.Row } };
        int linked = Poe2Gems.EncodeSupport(support.Row, 1, 0, 0);
        int[] original = [Poe2Gems.Encode(gem.Row, 1, 0), linked];
        var saves = new List<IReadOnlyCollection<int>>();
        var inventorySaves = new List<IReadOnlyList<SavedItem>>();
        var session = new InstanceSessionPoe2(new PlayerObjectPoe2(200, 200, 58, Skills: InstanceGemsPoe2.Skills(table, original)),
            itemTypes: types.ToDictionary(t => t.Id), mods: mods, gemTable: table, gems: original,
            items: [new(3, 0, 0, sword.Hash, 1, Rarity: (byte)ItemRarity.Magic, Mods: [new(41, [2])]),
                new(MainInventory, 0, 0, missing.Hash, 1), new(MainInventory, 1, 0, valid.Hash, 1)],
            onGems: saves.Add, onItems: inventorySaves.Add);
        session.Handle(AreaGenerated, 0);
        uint ActiveRow() => session.PlayerSkills.Single(s => s.Id == InstanceGemsPoe2.FirstGemSkillId).EffectsPerLevelRow;
        var slot = Assert.Single(session.SkillSlots);
        var bag = session.MainInventory.ToArray();
        byte[] Upgrade(uint hash) => Convert.FromHexString(
            $"006000{MainInventory:X8}{bag.Single(e => e.Item.TypeHash == hash).Id:X8}{SkillSlots:X8}{slot.Id:X8}FF");

        Assert.Equal(6115u, ActiveRow());
        Assert.Empty(session.Handle(Upgrade(missing.Hash), 1));
        Assert.Equal(bag, session.MainInventory);
        Assert.Equal(slot, Assert.Single(session.SkillSlots));
        Assert.Equal(original, session.Gems);
        Assert.Empty(saves);
        Assert.Empty(inventorySaves);
        Assert.Equal(6115u, ActiveRow());

        Assert.NotEmpty(session.Handle(Upgrade(valid.Hash), 2));
        Assert.Equal(missing.Hash, Assert.Single(session.MainInventory).Item.TypeHash);
        Assert.Single(inventorySaves);
        Assert.Equal([Poe2Gems.Encode(gem.Row, 3, 0), linked], Assert.Single(saves));
        Assert.Equal(session.Gems, saves.Single());
        var upgraded = Assert.Single(session.SkillSlots).Item;
        Assert.Equal(gem.ItemExperience(3), upgraded.GemExperience);
        Assert.Equal(support.Hash, upgraded.Sockets![0].Gem!.TypeHash);
        Assert.Equal(6117u, ActiveRow());
    }

    // The gem item's SkillGem i32 is experience for a skill gem (the client derives the level), the level for a support.
    [Fact]
    public void A_gem_item_carries_its_levels_experience_and_a_support_its_level()
    {
        Assert.Equal([0, 768, 9702], new[] { 1, 2, 3 }.Select(RollingSlam.ItemExperience));
        Assert.Equal(2044364605, RollingSlam.ItemExperience(25));
        Assert.Equal(3, (RollingSlam with { Kind = Poe2Gems.SupportKind }).ItemExperience(3));
        Assert.Equal(4, (RollingSlam with { GemType = 1 }).ItemExperience(4));
        Assert.Equal(5, (RollingSlam with { Experience = [0, 1, 2, 3, 4, 5] }).ItemExperience(6));
    }

    [Fact]
    public void A_gem_skill_is_used_with_the_weapon_in_hand()
    {
        var club = new Poe2Items.ItemType("Metadata/Items/Weapons/OneHandWeapons/OneHandMaces/FourOneHandMace1", 2040, "Wooden Club",
            1886603766, 2, 3, 1, 52869, ["Base", "Mods", "Weapon", "Sockets"], ItemClass: 12, Weapon: new(6, 10, 690, 13, 500),
            Attack: new(400, 400), Wieldable: 5);
        var armed = Poe2StartingSkills.For(Poe2Classes.Of(CharacterClass.Warrior), club);
        var session = new InstanceSessionPoe2(new PlayerObjectPoe2(GridX: 200, GridY: 200, Life: 58, Mana: 48, ClassRow: 6, Skills: armed),
            itemTypes: Types, gemTable: Table, startingUncutGem: true);
        session.Handle(AreaGenerated, 0);

        var reply = session.Handle(Cut((uint)RollingSlam.Row, MainInventory, session.MainInventory.Single().Id), 0);

        // Live 2026-11-05: with source 0 the client greyed Rolling Slam as "[Not enough mana]" at full mana.
        var skill = InstanceGemsPoe2.Skill(RollingSlam, 1, 0, InstanceGemsPoe2.HandOf(armed))!;
        Assert.Equal(Poe2StartingSkills.WeaponSetOneSource, skill.Source);
        Assert.Equal(armed[0].Stats, skill.Stats);
        Assert.Equal(new AttackPoe2(6, 10, 690, 13), AttackPoe2.Of(skill));
        Assert.Contains(InstanceGemsPoe2.ActorSkills(Player, [skill]), reply);
        Assert.Equal((byte)0, InstanceGemsPoe2.HandOf(WarriorSkills).Source);   // unarmed: the Actor's own hands
        Assert.Equal([Poe2Gems.Encode(589, 1, 0)], session.Gems);
    }

    [Fact]
    public void A_cut_the_server_cannot_place_changes_nothing()
    {
        var session = InWorld();
        uint item = session.MainInventory.Single().Id;

        Assert.Empty(session.Handle(Cut(12345, MainInventory, item), 0));           // no such gem
        Assert.Empty(session.Handle(Cut((uint)RollingSlam.Row, MainInventory, item + 9), 0));   // no such item
        Assert.Empty(session.Handle(Cut((uint)RollingSlam.Row, SkillSlots, item), 0));     // not the inventory
        Assert.Single(session.MainInventory);
        Assert.Empty(session.Gems);
    }

    [Fact]
    public void Saved_gems_take_their_slots_on_entering()
    {
        var session = InWorld(gems: [Poe2Gems.Encode(589, 1, 3)], startingUncut: false);

        Assert.Equal([Poe2Gems.Encode(589, 1, 3)], session.Gems);
        Assert.Equal(RollingSlam.Hash, Assert.Single(session.SkillSlots).Item.TypeHash);
        Assert.Empty(session.MainInventory);
        Assert.Single(InWorld(gems: [Poe2Gems.Encode(589, 1, 3)], startingUncut: true).MainInventory);   // the knob gives one anyway
        Assert.Contains("00DE", Ids(session.EnterWorld()));
    }

    [Fact]
    public void The_gem_table_resolves_the_windows_key_and_encodes_sockets()
    {
        Assert.Same(RollingSlam, Table.Resolve(589));
        Assert.Same(RollingSlam, Table.Resolve(984173153));
        Assert.Same(RollingSlam, Table.Resolve(440));
        Assert.Same(RollingSlam, Table.Resolve(204));
        Assert.Null(Table.Resolve(7));
        Assert.Equal((589, 2, 5), Poe2Gems.Decode(Poe2Gems.Encode(589, 2, 5)));
        Assert.Equal(RollingSlam.Levels[1], RollingSlam.At(7));
        Assert.Equal(UncutOne, Table.UncutFor(Poe2Gems.SkillKind, 1));
        Assert.Null(Table.UncutFor(Poe2Gems.SupportKind, 1));
    }

    [Fact]
    public void The_gem_table_loads_from_its_file()
    {
        string path = Path.Combine(Path.GetTempPath(), $"gems-{Guid.NewGuid():N}.json");
        File.WriteAllText(path, """
            {"skills":[
             {"id":"Metadata/Items/Gems/SkillGemRollingSlam","row":589,"name":"Rolling Slam","hash":984173153,"skillGemsRow":440,"gemEffectsRow":204,"colour":1,"kind":"skill","gemType":0,"minLevel":1,"strength":100,"dexterity":0,"intelligence":0,"tags":[9,24],"effect":{"row":175,"id":"RollingSlamPlayer","hash":840600159,"activeSkill":"rolling_slam","skillName":"Rolling Slam"},"levels":[[1,6113,[7797,7837,7877]]]}
            ],"uncut":[
             {"id":"Metadata/Items/Gems/SkillGemUncut1","row":4902,"name":"Uncut Skill Gem (Level 1)","hash":1279452488,"tier":1,"kind":"skill"}
            ],"starting":[
             {"character":"Metadata/Characters/Str/StrFourb","gem":589,"gemId":"Metadata/Items/Gems/SkillGemRollingSlam"}
            ]}
            """);
        try
        {
            var table = Poe2Gems.Load(path);

            Assert.Equal(1, table.Count);
            var gem = table.FindRow(589)!;
            Assert.Equal(RollingSlam with { Levels = gem.Levels, GemType = 0 }, gem);   // the file's gemType (0, a skill gem)
            Assert.Equal([new Poe2Gems.Level(1, 6113, [7797u, 7837u, 7877u]) with { StatSetRows = gem.Levels[0].StatSetRows }], gem.Levels);
            Assert.Equal([7797u, 7837u, 7877u], gem.Levels[0].StatSetRows);
            Assert.Equal(UncutOne, Assert.Single(table.UncutGems));
            Assert.Equal(589, table.StartingGem(Warrior)!.Row);
        }
        finally { File.Delete(path); }
        Assert.Equal(0, Poe2Gems.Load(path).Count);
    }

    [Fact]
    public void A_kill_may_drop_an_uncut_gem_of_the_monsters_level()
    {
        var tables = new Poe2DropTables(Types, Table);
        var drops = Enumerable.Range(0, 400).SelectMany(seed => Poe2Drops.Roll(tables, new Poe2DropContext(2), new Random(seed))).ToList();

        // The uncut gem is the only kind with something to drop here (10 % a kill).
        Assert.InRange(drops.Count, 20, 70);
        Assert.All(drops, d => Assert.Equal(UncutOne.Hash, d.TypeHash));
        Assert.Equal(UncutOne, Poe2Drops.UncutFor(tables, Poe2Gems.SkillKind, 2));
        Assert.Null(Poe2Drops.UncutFor(tables with { Gems = Poe2Gems.Empty }, Poe2Gems.SkillKind, 2));
        Assert.Null(Poe2Drops.UncutFor(new Poe2DropTables(new Dictionary<string, Poe2Items.ItemType>(), Table), Poe2Gems.SkillKind, 2));
    }
}
