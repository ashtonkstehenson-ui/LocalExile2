// Opt in with LE2_STAGE pointing to an isolated generation from install_data.py.
// The test reads local data and drives an in-process session without launching the game.
using System.Buffers.Binary;
using System.Text.Json;
using GameServer.Core.Accounts;
using GameServer.Core.Protocol;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.Protocol.Login;
using GameServer.Core.World;
using GameServer.Data.Ggpk;
using GameServer.Data.Terrain.Generation;
using GgDump;
using Xunit;
using Xunit.Abstractions;
using Cell = (int X, int Y);

namespace GameServer.Gateway.Tests;

[CollectionDefinition("Private campaign", DisableParallelization = true)]
public sealed class PrivateCampaignCollection : ICollectionFixture<LocalStage> { }

/// <summary>The installed bundles, opened on the first use and kept for the class. The Gateway shares its terrain files
/// between areas and seeds in the same way.</summary>
public sealed class LocalBundles : IDisposable
{
    readonly Lazy<(NodeOodleDecoder Decoder, GameFileSystem Files, TerrainCache Terrain)> opened = new(() =>
    {
        string bundles = Environment.GetEnvironmentVariable("Game_POE2_BUNDLES")
            ?? @"C:\Program Files (x86)\Steam\steamapps\common\Path of Exile 2\Bundles2";
        string worker = Path.Combine(Directory.GetCurrentDirectory(), "Tools/ooz/ooz_worker.mjs");
        Assert.True(File.Exists(Path.Combine(bundles, "_.index.bin")), bundles);
        Assert.True(File.Exists(worker), worker);
        var decoder = new NodeOodleDecoder("node", worker);
        var files = GameFileSystem.OpenBundles(bundles, decoder);
        return (decoder, files, new TerrainCache(path => files.TryReadFile(path, out var data) ? data : null));
    });

    internal byte[]? Read(string path) => opened.Value.Files.TryReadFile(path, out var data) ? data : null;

    public Poe2Level Generate(string area, uint seed) => Poe2Level.Generate(opened.Value.Terrain, Read, area, seed);

    public void Dispose()
    {
        if (!opened.IsValueCreated) return;
        opened.Value.Files.Dispose();
        opened.Value.Decoder.Dispose();
    }
}

[Collection("Private campaign")]
public sealed partial class RealWorldPoe2Tests(ITestOutputHelper output, LocalBundles bundles) : IClassFixture<LocalBundles>
{
    static string? SkipReason =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LE2_STAGE"))
            ? "Requires a private PoE2 1.0 data stage. See Agents/docs/poe2-1.0.md."
            : Poe2Build.Is100 ? null : "The staged data is for the PoE2 1.0 profile.";

    sealed class LocalWorldFactAttribute : FactAttribute { public LocalWorldFactAttribute() => Skip = SkipReason; }
    sealed class LocalWorldTheoryAttribute : TheoryAttribute { public LocalWorldTheoryAttribute() => Skip = SkipReason; }

    // LE2_STAGE, checked to be a complete 1.0 generation.
    JsonDocument OpenStage(out string stage)
    {
        Assert.True(Poe2Build.Is100, "Set Game_POE2_BUILD=1.0 before starting the test host.");
        stage = Path.GetFullPath(Environment.GetEnvironmentVariable("LE2_STAGE")!);
        var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(stage, "manifest.json")));
        Assert.False(manifest.RootElement.GetProperty("partial").GetBoolean());
        Assert.Equal("1.0", manifest.RootElement.GetProperty("profile").GetString());
        output.WriteLine($"Local server data for Steam build {manifest.RootElement.GetProperty("steamBuild")}");
        return manifest;
    }

    ServerLevelsPoe2 Levels(string stage) =>
        new(ServerLevelsPoe2.Mode.Prefer, Path.Combine(stage, "data/walkability"), bundles.Generate, line => output.WriteLine(line));

    static ushort Code(byte[] m) => BinaryPrimitives.ReadUInt16BigEndian(m);
    static int Distance(Cell a, Cell b) => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);

    [LocalWorldFact]
    public async Task Walk_from_camp_to_Clearfell_and_back_against_local_bundles()
    {
        using var manifest = OpenStage(out string stage);
        var quests = Poe2Quests.Load(Path.Combine(stage, Poe2Quests.DefaultPath));
        var types = Poe2ServerObjects.Load(Path.Combine(stage, Poe2ServerObjects.DefaultPath));
        var varieties = Poe2Monsters.Load(Path.Combine(stage, Poe2Monsters.DefaultPath));
        var stats = Poe2Monsters.LoadLevels(Path.Combine(stage, Poe2Monsters.DefaultLevelsPath));
        var packs = Poe2MonsterPacks.Load(Path.Combine(stage, Poe2MonsterPacks.DefaultPath));
        var itemTypes = Poe2Items.Load(Path.Combine(stage, Poe2Items.DefaultPath));
        var gems = Poe2Gems.Load(Path.Combine(stage, Poe2Gems.DefaultPath));
        if (manifest.RootElement.GetProperty("steps").EnumerateArray().Any(x => x.GetString() == "client_tables"))
        {
            var catalog = gems.ClientTables;
            Assert.Equal(catalog.Counts["Quest"], quests.Definitions.Count);
            Assert.Equal(catalog.Counts["QuestStates"], quests.Definitions.Values.Sum(q => q.States.Length));
            Assert.Equal(catalog.Counts["QuestFlags"], quests.FlagCount);
            Assert.Equal(catalog.Counts["SkillGems"], gems.Count);
            using var skills = catalog.Read("SkillGems");
            using var effects = catalog.Read("GemEffects");
            foreach (var gem in gems.Gems)
            {
                var skill = skills.RootElement[gem.SkillGemsRow];
                Assert.Equal(gem.Row, skill.GetProperty("BaseItemType").GetInt32());
                Assert.Equal(gem.GemEffectsRow, skill.GetProperty("GemEffects")[0].GetInt32());
                Assert.Equal(gem.Effect.Row, effects.RootElement[gem.GemEffectsRow].GetProperty("GrantedEffect").GetInt32());
                Assert.Equal(gem.Effect.ActiveSkill, catalog.ActiveSkillFor(gem.Effect.Id));
            }
            using var offers = catalog.Read("QuestRewardOffers");
            foreach (var offer in offers.RootElement.EnumerateArray())
            {
                var loaded = quests.Offer(offer.GetProperty("Id").GetString());
                Assert.NotNull(loaded);
                Assert.All(loaded.Rewards, r => Assert.True(itemTypes.ContainsKey(r.Item), r.Item));
            }
            Assert.Equal(0, quests.CurrentStage("TheMiller", new HashSet<string> { "MillerRewardTaken" })?.Order);
            Assert.Equal(5, quests.CurrentStage("TheMiller", new HashSet<string> { "MillerSeen" })?.Order);
            Assert.NotEmpty(Poe2QuestObjects.Load(Path.Combine(stage, Poe2QuestObjects.DefaultPath)));
        }
        if (manifest.RootElement.GetProperty("steps").EnumerateArray().Any(x => x.GetString() == "server_objects_later"))
        {
            var laterTypes = Poe2ServerObjects.WithLater(types,
                Poe2ServerObjects.LoadLater(Path.Combine(stage, Poe2ServerObjects.LaterPath)), false, []);
            Assert.True(laterTypes.Count > types.Count);
            Assert.NotEmpty(Poe2Monsters.Load(Path.Combine(stage, Poe2Monsters.LaterPath)));
            Assert.NotEmpty(Poe2MonsterPacks.Load(Path.Combine(stage, Poe2MonsterPacks.LaterPath)));
        }
        if (manifest.RootElement.GetProperty("steps").EnumerateArray().Any(x => x.GetString() == "monster_varieties_endgame"))
        {
            var mapTypes = Program.Poe2EndgameVarieties(varieties, Path.Combine(stage, Poe2Monsters.EndgamePath), on: true);
            var mapPacks = Program.Poe2EndgamePacks(packs, Path.Combine(stage, Poe2MonsterPacks.EndgamePath), on: true);
            Assert.True(mapTypes.Count > varieties.Count);
            Assert.Contains(mapPacks, area => !packs.ContainsKey(area.Key) && area.Key.StartsWith("Map", StringComparison.Ordinal)
                && area.Value.Any(pack => pack.Entries.Any(e => e.Weight > 0 && mapTypes.ContainsKey(e.Variety))));
        }
        var warrior = Poe2Classes.Of(CharacterClass.Warrior);
        var club = Poe2Items.StartingWeapon(itemTypes, warrior.Index)!;
        CheckMillerGem(warrior, club, itemTypes, gems, quests, types);
        Assert.Equal((byte)3, club.Stance);
        var clips = Poe2PlayerClips.Load(Path.Combine(stage, Poe2PlayerClips.DefaultPath));
        var equipped = new InstanceSessionPoe2(new(200, 200, 100, ClassRow: warrior.Index,
            Skills: Poe2StartingSkills.For(warrior, club), Visible: [Poe2Items.Visible(club)]),
            itemTypes: itemTypes, weapon: club) { PlayerClips = clips };
        var hands = Assert.Single(equipped.Handle(Convert.FromHexString("009A000000000000000000"), 0),
            m => Code(m) == InstanceSkillsPoe2.WeaponRecordsId);
        var record = new LoginReader(hands.AsSpan(13));
        Assert.Equal(1, record.U8());
        Assert.Equal(13, record.U8());
        Assert.Equal(InstanceSkillsPoe2.NoWeaponType, record.U8());
        Assert.Equal("OneHandSword", record.WStr());
        var slam = gems.Gems.Single(g => g.Effect.Id == "RollingSlamPlayer");
        double seconds = AttacksPoe2.AttackSeconds(club.Weapon!.AttackMs, slam.At(1)!.Combat);
        var (timing, gap) = clips.Contact(warrior.ObjectType, slam.Effect.Id, club.Stance, null, seconds);
        Assert.True(timing is not null, gap);
        Assert.True(timing.Contacts.Length >= 2);

        // Melee alternates between clips with different contacts. Check every variant
        // in the actual stance instead of assuming a common timestamp.
        using var clipFile = JsonDocument.Parse(File.ReadAllText(Path.Combine(stage, Poe2PlayerClips.DefaultPath)));
        var data = clipFile.RootElement;
        var act = data.GetProperty("classes").GetProperty(warrior.ObjectType).GetString()!;
        var stance = data.GetProperty("characters").GetProperty(act).GetProperty("OneHandSword");
        foreach (var effect in new[] { "MeleePlayer", "Melee1HMacePlayer" })
        {
            var key = clips.KeyOf(effect)!.Value.Key;
            var chain = data.GetProperty("chains")[stance.GetProperty(key).GetInt32()];
            Assert.NotEmpty(chain.EnumerateArray());
            foreach (var part in chain.EnumerateArray())
            {
                Assert.NotEmpty(part.EnumerateArray());
                foreach (var variant in part.EnumerateArray())
                    Assert.NotEmpty(data.GetProperty("clips").GetProperty(variant.GetProperty("clip").GetString()!).GetProperty("contact").EnumerateArray());
            }
        }
        Assert.True(quests.FlagCount > 0 && types.Count > 0 && varieties.Count > 0 && stats.Count >= 2);

        // Same generator as ServerLevelsPoe2.Shared with explicit absolute paths for the test host.
        var levels = Levels(stage);
        const uint seed = 1;
        var town = Poe2Areas.ById("G1_town")!;
        var clearfell = Poe2Areas.ById("G1_2")!;
        ushort? from = null;
        InstanceSessionPoe2? previous = null;
        var bank = Poe2Areas.ById("G1_1")!;
        var bankLayout = await levels.Load(bank.Id, seed);
        var (bankExits, bankObjects) = Program.Poe2Layout("local-test", bank.Hash, seed, bankLayout);
        IReadOnlyList<ServerObjectPoe2> guides = [];
        if (File.Exists(Path.Combine(stage, Poe2ServerObjects.LaterPath)))
        {
            var guide = Program.RiverbankGuide(bankLayout, bankObjects, new HashSet<string>());
            Assert.NotNull(guide);
            Assert.Null(Program.RiverbankGuide(bankLayout, bankObjects, new HashSet<string> { "SamuelZombieAttackSeen" }));
            var catalog = Poe2ServerObjects.WithLater(types, Poe2ServerObjects.LoadLater(Path.Combine(stage, Poe2ServerObjects.LaterPath)), false, []);
            guides = Poe2ServerObjects.InArea([guide], catalog, []);
            var npc = Assert.Single(guides);
            Assert.Equal([0, 0, 0], npc.SharedStates);
            Assert.Equal([1, 1, 0], npc.ForFlags(new HashSet<string> { "SamuelZombieAttackSeen" }).SharedStates);
        }
        var bankGate = Assert.Single(bankExits, e => e.DestinationHash16 == town.Hash);
        var intro = Assert.Single(bankLayout.Points, p => p.Name == "default1" && p.Room.EndsWith("/entrance_intro.arm"));
        var start = Program.Poe2Spawn("local-test", 0x714affff, bank.Hash, bankExits, bankObjects, bankLayout.Walkable, bankLayout.Points);
        Assert.Equal((intro.X, intro.Y), start);
        Assert.True(bankLayout.Walkable!(start.X, start.Y));
        var boss = Assert.Single(bankLayout.Points, p => p.Name == "mapboss");
        var paths = new Routes(bankLayout, start, [], []);
        Assert.True(paths.CanReach((boss.X, boss.Y), 10));
        Assert.True(paths.CanReach((bankGate.GridX, bankGate.GridY), InstanceSessionPoe2.MaxExitTriggerShift));
        // Replay a ground click along the real opening route with the Gateway's collision grid.
        var here = paths.To((boss.X, boss.Y), 10)[15];
        var walker = new InstanceSessionPoe2(new(start.X, start.Y, 100), walkable: bankLayout.Walkable)
        {
            WalkArea = Poe2Pathfinder.Area.FromGrid(bankLayout.Cells!, bankLayout.Width, bankLayout.Height)
        };
        walker.Handle(Convert.FromHexString("009A000000000000000000"), 0);
        var move = Convert.FromHexString($"01A500200029090400FF00{here.X - start.X:X8}{here.Y - start.Y:X8}");
        Assert.Equal(InstanceMovementPoe2.DirectionMoveEchoId, Code(Assert.Single(walker.Handle(move, 0))));
        walker.Handle(Convert.FromHexString("01AD002000290900"), .01);
        for (int frame = 1; frame <= 60; frame++) walker.Tick(frame / 30.0);
        Assert.Equal(here, walker.Walk.Cell(2));
        Assert.False(walker.Walk.Walking);

        var bosses = Poe2Bosses.Load(Path.Combine(stage, Poe2Bosses.DefaultPath));
        var miller = Assert.Single(bosses.InArea(bank.Id));
        // Campaign mode enables the boss serializer, including the Miller's Preload component.
        var previousExtras = MonsterObjectPoe2.AllowNoDataExtras;
        IReadOnlyList<Poe2Monster> encounter;
        try
        {
            MonsterObjectPoe2.AllowNoDataExtras = true;
            encounter = Poe2Monsters.InArea([new(miller.Id, null, null, boss.X, boss.Y, boss.Angle)],
                varieties, bank.Level, stats, []);
            Assert.Equal(Act1BossScripts.Miller, Assert.Single(encounter).VarietyId);
            var opening = new InstanceSessionPoe2(new(start.X, start.Y, 100), quests: quests, area: bank, monsters: encounter, serverObjects: guides)
                { BossTable = bosses, RequireMiller = true };
            var initial = opening.Handle(Convert.FromHexString("009A000000000000000000"), 0);
            Assert.Equal(6, opening.QuestStage("TheMiller")?.Order);
            Assert.Contains("SamuelDyingWords", opening.QuestFlags);
            Assert.Contains(initial, m => m.SequenceEqual(InstanceQuestsPoe2.PlayerQuestFlags(opening.PlayerId, quests.FlagRows(opening.QuestFlags))));
            Assert.True(opening.BossPhase(0) >= 0);
            Assert.Contains("Visited-G1_1", opening.QuestFlags);
            Assert.DoesNotContain("MillerDefeated", opening.QuestFlags);
            if (guides.Count > 0)
            {
                var man = guides[0];
                uint id = opening.ServerObjectId(0);
                Assert.True(paths.CanReach((man.GridX, man.GridY), InstanceSessionPoe2.TalkReach));
                opening.Handle(Convert.FromHexString($"01A5002000C2660400FF08{id:X8}{man.GridX:X8}{man.GridY:X8}"), 0);
                Assert.Contains(opening.Tick(2), m => m.SequenceEqual(InstanceNpcsPoe2.Talk(id)));
                opening.Handle(Convert.FromHexString("00A10000"), 2.1);
                opening.Handle(Convert.FromHexString("00A400"), 2.2);
                Assert.Contains("SamuelZombieAttackSeen", opening.QuestFlags);
                Assert.Equal(6, opening.QuestStage("TheMiller")?.Order);
            }
        }
        finally { MonsterObjectPoe2.AllowNoDataExtras = previousExtras; }

        byte[]? townGrid = null;
        uint ticket = 0x714b0000;
        foreach (var area in new[] { town, clearfell, town })
        {
            var layout = await levels.Load(area.Id, seed);
            Assert.Equal("generated", layout.Source);
            Assert.NotNull(layout.Cells);
            Assert.Equal(layout.Width * layout.Height, layout.Cells.Length);
            var walkable = layout.Walkable!;
            var (exits, objects) = Program.Poe2Layout("local-test", area.Hash, seed, layout);
            var destination = area.Town ? clearfell : town;
            var gate = Assert.Single(exits, e => e.DestinationHash16 == destination.Hash);
            foreach (var id in area.Town ? new[] { "G1_1" } : new[] { "G1_3", "G1_4" })
                Assert.Contains(exits, e => e.DestinationHash16 == Poe2Areas.ById(id)!.Hash);

            ticket++;
            if (from.HasValue) Assert.True(Poe2Areas.CameFrom.TryAdd(ticket, new(from.Value)));
            Cell spawn = Program.Poe2Spawn("local-test", ticket, area.Hash, exits, objects, walkable);
            Assert.False(Poe2Areas.CameFrom.ContainsKey(ticket));
            if (from.HasValue)
                Assert.Equal(spawn, Poe2Areas.Arrival(from.Value, exits, objects, walkable)!.Value);
            else Assert.Equal(InstanceSessionPoe2.G1TownSpawn, spawn);
            Assert.True(walkable(spawn.X, spawn.Y), $"{area.Id} spawn {spawn} is blocked");

            var notes = new List<string>();
            var npcs = Poe2ServerObjects.InArea(Poe2Areas.WithTileNpcs(objects, layout.TileNpcs), types, notes, area.Level, stats);
            if (area.Town && townGrid is null)
            {
                var back = Assert.Single(exits, e => e.DestinationHash16 == bank.Hash);
                Assert.False(walkable(back.GridX, back.GridY));
                Assert.True(Poe2Areas.CameFrom.TryAdd(++ticket, new(bank.Hash)));
                var landed = Program.Poe2Spawn("post-miller", ticket, area.Hash, exits, objects, walkable, layout.Points);
                var marker = Assert.Single(layout.Points, p => p.Name == "entrance1");
                Assert.Equal((marker.X, marker.Y), landed);
                Assert.True(walkable(landed.X, landed.Y));
                var blacksmith = Assert.Single(npcs, o => o.TypePath.EndsWith("/RenlyIntro"));
                var toForge = new Routes(layout, landed, npcs, exits)
                    .To((blacksmith.GridX, blacksmith.GridY), InstanceSessionPoe2.TalkReach);
                var arrival = new InstanceSessionPoe2(new(landed.X, landed.Y, 100), area: town, walkable: walkable,
                    exits: exits, questFlags: ["MillerDefeated"], serverObjects: npcs);
                arrival.Handle(Convert.FromHexString("009A000000000000000000"), 0);
                arrival.Tick(0);
                double time = 0;
                Walk(arrival, toForge, ref time);
                Assert.Null(arrival.LeavingTo);
                Assert.Equal(toForge[^1], arrival.Walk.Cell(time));
                Assert.True(Poe2Areas.CameFrom.TryAdd(++ticket, new(bank.Hash)));
                var fallback = Program.Poe2Spawn("no-markers", ticket, area.Hash, exits, objects, walkable);
                Assert.True(walkable(fallback.X, fallback.Y));
            }
            var rng = new Random(100);
            IReadOnlyList<Poe2Monster> monsters = [];
            if (!area.Town)
            {
                var members = Poe2MonsterPacks.Place(packs[area.Id], walkable, layout.Width, layout.Height,
                    layout.Cells.Count(c => c >= 1), [spawn, .. exits.Select(e => (e.GridX, e.GridY))], rng);
                Assert.NotEmpty(members);
                Assert.All(members, o => Assert.True(walkable(o.X, o.Y)));
                monsters = Poe2Monsters.InArea([.. objects, .. members], varieties, area.Level, stats, notes);
                Assert.Contains(monsters, m => m.Attack is not null && m.LevelStats?.Level == 2 && m.Object.Life > 0);
                output.WriteLine($"{members.Count} pack members, {monsters.Count} serialized monsters, " +
                    $"{monsters.Select(m => m.VarietyId).Distinct().Count()} varieties");
            }
            foreach (string note in notes.Select(n => n.Split(" at (")[0]).Distinct().Take(8))
                output.WriteLine($"Skipped object type {note}");
            var session = new InstanceSessionPoe2(new(spawn.X, spawn.Y, 100, Name: "Local", ClassRow: warrior.Index,
                Skills: Poe2StartingSkills.For(warrior), Experience: previous?.Experience ?? 0), walkable: walkable, itemTypes: itemTypes,
                exits: exits, monsters: monsters, serverObjects: npcs, random: rng, quests: quests, area: area,
                items: previous?.SavedItems, gold: previous?.Gold ?? 0,
                questFlags: previous?.QuestFlags, waypoints: previous?.Waypoints);
            // A simulated, already-decoded area-ready message. No client, network or hash comparison.
            var enter = session.Handle(Convert.FromHexString("009A000000000000000000"), 0);
            Assert.True(session.InWorld);
            var created = enter.Where(m => Code(m) == InstanceProtocolPoe2.CreateObjectId)
                .Select(m => BinaryPrimitives.ReadUInt32BigEndian(m.AsSpan(2))).ToHashSet();
            Assert.Contains(session.PlayerId, created);
            for (int i = 0; i < exits.Count; i++) Assert.Contains(session.ExitId(i), created);
            var visible = Enumerable.Range(0, npcs.Count).Where(i => created.Contains(session.ServerObjectId(i))).ToList();
            output.WriteLine($"{area.Id} spawn {spawn}, {visible.Count} visible server objects, " +
                $"exits {string.Join(", ", exits.Select(e => Poe2Areas.ByHash(e.DestinationHash16)?.Id))}");
            if (area.Town)
            {
                Assert.Contains(visible, i => npcs[i].IsStash);
                Assert.Contains(visible, i => npcs[i].IsWaypoint);
                Assert.Contains(area.Id, session.Waypoints);
                if (townGrid is not null) Assert.Same(townGrid, layout.Cells);
                townGrid = layout.Cells;
            }
            else
            {
                Assert.Contains(enter, m => Code(m) == InstanceProtocolPoe2.MonsterTypesId);
                for (int i = 0; i < monsters.Count; i++) Assert.Contains(session.MonsterId(i), created);
            }
            double now = 0;
            session.Tick(now);
            Assert.Null(session.LeavingTo);
            output.WriteLine($"Return gate at {gate.GridX}, {gate.GridY} walkable={walkable(gate.GridX, gate.GridY)}");
            var routes = new Routes(layout, spawn, npcs, exits);
            if (area.Town && from.HasValue)
            {
                // Re-enter the original generated town and walk back to its centre.
                Walk(session, routes.To(InstanceSessionPoe2.G1TownSpawn, 0), ref now);
                Assert.Null(session.LeavingTo);
                Assert.Equal(InstanceSessionPoe2.G1TownSpawn, session.Walk.Cell(now));
                Assert.True(session.Experience > 0);
                Assert.True(session.Gold > 0 || session.SavedItems.Count > 0);
                Assert.Equal(previous!.Gold, session.Gold);
                Assert.Equal(previous.SavedItems.ToArray(), session.SavedItems.ToArray());
                output.WriteLine("Return to camp and walk to the original spawn succeeded.");
                return;
            }
            List<Cell> excursion;
            if (area.Town)
            {
                var candidates = visible.Where(i => npcs[i].IsNpc && npcs[i].Talks.Count > 0 &&
                    npcs[i].TypePath.StartsWith("Metadata/NPC/Four_Act1/") &&
                    routes.CanReach((npcs[i].GridX, npcs[i].GridY), InstanceSessionPoe2.TalkReach)).ToList();
                Assert.NotEmpty(candidates);
                int index = candidates.OrderByDescending(i => npcs[i].Talks.Count).First();
                var npc = npcs[index];
                uint id = session.ServerObjectId(index);
                excursion = routes.To((npc.GridX, npc.GridY), InstanceSessionPoe2.TalkReach);
                Walk(session, excursion, ref now);
                var click = Convert.FromHexString($"01A5002000C2660400FF08{id:X8}{npc.GridX:X8}{npc.GridY:X8}");
                session.Handle(click, now);
                Assert.Contains(session.Tick(now += 0.2), m => m.SequenceEqual(InstanceNpcsPoe2.Talk(id)));
                Assert.Equal(id, session.TalkingTo);
                session.Handle(Convert.FromHexString("00A400"), now += 0.1);
                Assert.Equal(0u, session.TalkingTo);
                output.WriteLine($"Opened and closed dialogue with {npc.TypePath} ({npc.Talks.Count} options).");
            }
            else
            {
                var targets = monsters.Where(m => m.Attack is not null)
                    .Select(m => (X: m.Object.GridX, Y: m.Object.GridY))
                    .Where(p => Distance(spawn, p) >= 40 * 40 && routes.CanReach(p, 0)).OrderBy(p => Distance(spawn, p)).ToList();
                Assert.NotEmpty(targets);
                excursion = routes.To(targets[0], 0);
                Walk(session, excursion, ref now);
                Assert.Equal(targets[0], session.Walk.Cell(now));
                output.WriteLine($"Reached a monster spawn at {targets[0]} via {excursion.Count - 1} walkable steps.");
                var victim = Enumerable.Range(0, monsters.Count).Where(i => monsters[i].Attack is not null && session.MonsterLife(i) > 0)
                    .MinBy(i => Distance(targets[0], session.MonsterCell(i, now)));
                int hp = session.MonsterLife(victim), swings = Fight(session, victim, ref now);
                output.WriteLine($"Fight against {monsters[victim].VarietyId} ({swings} swings): monster HP {hp} to {session.MonsterLife(victim)}, player HP {session.PlayerLife}, experience {session.Experience}, ground items {session.GroundItems.Count}");
                Assert.Equal(0, session.MonsterLife(victim));
                Assert.True(session.PlayerLife > 0 && session.Experience > 0);
                var (id, loot) = Assert.Single(session.GroundItems);
                var dropped = itemTypes.Values.First(x => x.Hash == loot.Item.TypeHash);
                Assert.Empty(session.MainInventory);
                Assert.Equal(0u, session.Gold);
                session.Handle(Convert.FromHexString($"01A5002000C2660400FF08{id:X8}{loot.GridX:X8}{loot.GridY:X8}"), now);
                for (int step = 0; step < 40 && session.GroundItems.Count > 0; ++step) session.Tick(now += 0.033);
                Assert.Empty(session.GroundItems);
                if (dropped.Id == Poe2Items.GoldCoin) Assert.Equal(loot.Item.StackSize, session.Gold);
                else Assert.Equal(dropped.Hash, Assert.Single(session.MainInventory).Item.TypeHash);
                output.WriteLine($"Manually picked up {loot.Item.StackSize}x {dropped.Id}. Position after combat and pickup {session.Walk.Cell(now)}.");
                // Attacking and interacting can move the character away from the first encounter cell.
                excursion = routes.To(session.Walk.Cell(now), 0);
            }
            Assert.Null(session.LeavingTo);
            excursion.Reverse();
            Walk(session, excursion, ref now);
            if (session.LeavingTo is null)
                Walk(session, new Routes(layout, spawn, npcs, []).To((gate.GridX, gate.GridY), InstanceSessionPoe2.MaxExitTriggerShift), ref now);
            Assert.Equal(destination.Hash, session.LeavingTo);
            Assert.Equal(gate, session.LeavingBy);
            session.Handle(Convert.FromHexString("0355"), now += 0.1);
            Assert.True(session.LeaveAcknowledged);
            output.WriteLine($"Walked through {area.Id} -> {destination.Id} and acknowledged the area change.");
            from = area.Hash;
            previous = session;
        }
        Assert.Fail("Did not re-enter camp.");
    }

    // The camp has seed 1 and the wilds take any (InstanceRegistry). Another seed's wilds are generated at the far
    // end of the trip, so the way back shows whether each area is still the one its own seed made.
    [LocalWorldTheory]
    [InlineData(1u, 2u)]
    [InlineData(2u, 1234567890u)]
    [InlineData(1234567890u, 1u)]
    public async Task Walk_from_camp_through_Clearfell_to_the_Tree_of_Souls_and_back(uint seed, uint other)
    {
        using var manifest = OpenStage(out string stage);
        var trip = new Trip(stage);
        var levels = Levels(stage);
        Poe2Areas.Area town = Poe2Areas.ById("G1_town")!, clearfell = Poe2Areas.ById("G1_2")!, grelwood = Poe2Areas.ById("G1_4")!;
        Poe2Areas.Area[] route = [town, clearfell, grelwood, clearfell, town];
        var seen = new Dictionary<string, ServerLevelsPoe2.AreaData>();
        for (int leg = 0; leg < route.Length; leg++)
        {
            var area = route[leg];
            uint own = area.Town ? 1 : seed;
            try
            {
                var layout = await levels.Load(area.Id, own);
                Assert.True(layout.Source == "generated", "The level was not generated.");
                if (seen.TryGetValue(area.Id, out var first))
                {
                    AssertSameLayout(first, layout);
                    // As after the level left the cache: generated again with the other seed's files already read.
                    AssertSameLayout(first, await Levels(stage).Load(area.Id, own));
                }
                else seen[area.Id] = layout;
                output.WriteLine(trip.Visit(area, own, layout, leg + 1 < route.Length ? route[leg + 1] : null));
                if (area != grelwood) continue;
                foreach (var wild in new[] { clearfell, grelwood })
                {
                    var theirs = await levels.Load(wild.Id, other);
                    Assert.Equal("generated", theirs.Source);
                    Assert.False(seen[wild.Id].Cells.AsSpan().SequenceEqual(theirs.Cells), $"{wild.Id} is the same for seeds {seed} and {other}.");
                }
            }
            catch (Exception e) { throw new Xunit.Sdk.XunitException($"{area.Id} seed {own}, stop {leg + 1} of {route.Length}: {e.Message}", e); }
        }
    }

    static void AssertSameLayout(ServerLevelsPoe2.AreaData first, ServerLevelsPoe2.AreaData again)
    {
        Assert.Equal((first.Width, first.Height), (again.Width, again.Height));
        Assert.True(first.Cells.AsSpan().SequenceEqual(again.Cells), "The walkable cells changed between visits.");
        Assert.Equal(first.Objects, again.Objects);
        Assert.Equal(first.Points, again.Points);
        Assert.Equal(first.Entrances, again.Entrances);
    }

    // One character's way through the areas, kept from one session to the next as the Gateway keeps it.
    sealed class Trip(string stage)
    {
        const string Una = "Metadata/NPC/Four_Act1/UnaTreeSummonKneeling";
        static readonly byte[] Ready = Convert.FromHexString("009A000000000000000000");

        // The people the character can meet on this trip, and each area's exits to other areas.
        static readonly Dictionary<string, string[]> People = new()
        {
            ["G1_town"] = ["Metadata/NPC/Four_Act1/Renly", "Metadata/NPC/Four_Act1/Una"], ["G1_2"] = [],
            ["G1_4"] = ["Metadata/NPC/Four_Act1/HoodedMentorOldForestInTree", Una],
        };
        static readonly Dictionary<string, string[]> Ways = new()
        {
            ["G1_town"] = ["G1_1", "G1_2"], ["G1_2"] = ["G1_3", "G1_4", "G1_town"], ["G1_4"] = ["G1_2", "G1_5", "G1_6"],
        };

        readonly Poe2Quests quests = Poe2Quests.Load(Path.Combine(stage, Poe2Quests.DefaultPath));
        readonly IReadOnlyDictionary<string, Poe2ServerObjects.ObjectType> types = Poe2ServerObjects.Load(Path.Combine(stage, Poe2ServerObjects.DefaultPath));
        readonly IReadOnlyDictionary<string, Poe2Monsters.Variety> varieties = Poe2Monsters.Load(Path.Combine(stage, Poe2Monsters.DefaultPath));
        readonly IReadOnlyList<Poe2Monsters.LevelStats> stats = Poe2Monsters.LoadLevels(Path.Combine(stage, Poe2Monsters.DefaultLevelsPath));
        readonly IReadOnlyDictionary<string, IReadOnlyList<Poe2MonsterPacks.Pack>> packs = Poe2MonsterPacks.Load(Path.Combine(stage, Poe2MonsterPacks.DefaultPath));
        readonly IReadOnlyDictionary<string, Poe2Items.ItemType> items = Poe2Items.Load(Path.Combine(stage, Poe2Items.DefaultPath));
        static readonly Poe2Classes.Row Warrior = Poe2Classes.Of(CharacterClass.Warrior);
        Poe2Items.ItemType Club => Poe2Items.StartingWeapon(items, Warrior.Index)!;
        InstanceSessionPoe2? previous;
        Poe2Areas.Area? from;
        uint ticket = 0x71500000;

        public string Visit(Poe2Areas.Area area, uint seed, ServerLevelsPoe2.AreaData layout, Poe2Areas.Area? next)
        {
            var walkable = layout.Walkable!;
            var (exits, objects) = Program.Poe2Layout("local-test", area.Hash, seed, layout);
            Assert.Equal(Ways[area.Id], exits.Where(e => e.InAreaTarget is null).Select(e => Poe2Areas.ByHash(e.DestinationHash16)!.Id).Order(StringComparer.Ordinal));

            // The level graph numbers the wilds' exit rooms by the area's connections. That checks the hand-written rules.
            if (!area.Town)
                foreach (var exit in exits.Where(e => e.InAreaTarget is null))
                {
                    string room = objects.First(o => (o.X, o.Y) == (exit.GridX, exit.GridY) && o.Model == exit.Model).Room!;
                    Assert.True(layout.Entrances.TryGetValue(room, out int number), $"The level graph has no entrance number for {room}.");
                    Assert.Equal(area.Connections[number - 1], Poe2Areas.ByHash(exit.DestinationHash16)!.Id);
                }

            // In by the exit that leads back to where the character came from.
            ticket++;
            if (from is not null) Assert.True(Poe2Areas.CameFrom.TryAdd(ticket, new(from.Hash)));
            Cell spawn = Program.Poe2Spawn("local-test", ticket, area.Hash, exits, objects, walkable, layout.Points);
            Assert.True(walkable(spawn.X, spawn.Y), $"The arrival {spawn} is blocked.");
            if (from is not null) Assert.Equal(from.Hash, exits.MinBy(e => Distance(spawn, (e.GridX, e.GridY)))!.DestinationHash16);

            var npcs = Poe2ServerObjects.InArea(Poe2Areas.WithTileNpcs(objects, layout.TileNpcs), types, [], area.Level, stats);
            var open = new Routes(layout, spawn, npcs, []);
            foreach (var exit in exits.Where(e => e.InAreaTarget is null))
                Assert.True(open.CanReach((exit.GridX, exit.GridY), InstanceSessionPoe2.MaxExitTriggerShift),
                    $"No way from {spawn} to {Poe2Areas.ByHash(exit.DestinationHash16)!.Id} at ({exit.GridX}, {exit.GridY}).");
            foreach (var person in People[area.Id]) Assert.Contains(npcs, o => o.TypePath == person);
            // Two notices are left out: the camp's ClearfellPosting1 and the Grelwood's OldForestGlyph1 hang 9 cells from
            // the walkable ground, more than TalkReach.
            var meet = npcs.Where(o => o.IsWaypoint || o.IsNpc && !o.Talks.Values.Any(t => t.Category == "Glyph")).ToList();
            Assert.Contains(meet, o => o.IsWaypoint);
            foreach (var o in meet)
                Assert.True(open.CanReach((o.GridX, o.GridY), InstanceSessionPoe2.TalkReach), $"No way from {spawn} to {o.TypePath} at ({o.GridX}, {o.GridY}).");

            var gate = next is null ? null : Assert.Single(exits, e => e.DestinationHash16 == next.Hash);
            var routes = new Routes(layout, spawn, npcs, [.. exits.Where(e => e != gate)]);
            // One monster near the first way through Clearfell. A whole area of them would end the walk.
            var monsters = area.Id == "G1_2" && previous!.Experience == 0 ? NearestMonster(area, layout, exits, spawn, routes) : [];
            var session = new InstanceSessionPoe2(new(spawn.X, spawn.Y, 100, Name: "Local", ClassRow: Warrior.Index,
                Skills: Poe2StartingSkills.For(Warrior), Experience: previous?.Experience ?? 0), walkable: walkable, itemTypes: items,
                exits: exits, monsters: monsters, serverObjects: npcs, random: new Random(100), quests: quests, area: area,
                items: previous?.SavedItems ?? StartingItems(), gold: previous?.Gold ?? 25,
                questFlags: previous?.QuestFlags ?? new HashSet<string> { "MillerDefeated", "MillerRewardTaken", "TreeOfSoulsQuestReceived" }, waypoints: previous?.Waypoints);
            session.Handle(Ready, 0);
            Assert.True(session.InWorld);
            if (previous is not null)
            {
                Assert.Equal((previous.Experience, previous.Gold), (session.Experience, session.Gold));
                Assert.Equal(Json(previous.SavedItems), Json(session.SavedItems));
                Assert.Subset(session.QuestFlags.ToHashSet(), previous.QuestFlags.ToHashSet());
            }
            // The items the character set out with, as they were: a comparison with the last session alone would miss a save that is always wrong.
            Assert.Equal([(items[Poe2Crafting.ArmourersScrap].Hash, 7, 0, 0), (Club.Hash, 1, 10, 1)],
                session.SavedItems.Select(i => (i.TypeHash, i.Stack, (int)(i.Craft?.Quality ?? 0), i.Craft?.Sockets?.Count ?? 0)));
            Assert.Equal(25u, session.Gold);

            double now = 0;
            session.Tick(now);
            var here = spawn;
            if (monsters.Count > 0)
            {
                here = (monsters[0].Object.GridX, monsters[0].Object.GridY);
                Walk(session, routes.To(here, 0), ref now);
                Fight(session, 0, ref now);
                Assert.True(session.MonsterLife(0) <= 0 && session.PlayerLife > 0 && session.Experience > 0, "The fight in Clearfell gave no experience.");
                here = session.Walk.Cell(now);
            }
            if (area.Id == "G1_4") here = AskUna(session, npcs, routes, ref now);
            Assert.Null(session.LeavingTo);
            if (gate is not null)
            {
                var way = new Routes(layout, here, npcs, [.. exits.Where(e => e != gate)]).To((gate.GridX, gate.GridY), InstanceSessionPoe2.MaxExitTriggerShift);
                Walk(session, way, ref now);
                Assert.Equal(next!.Hash, session.LeavingTo);
                Assert.Equal(gate, session.LeavingBy);
                session.Handle(Convert.FromHexString("0355"), now + 0.1);
                Assert.True(session.LeaveAcknowledged);
            }
            else
            {
                Assert.True(session.Experience > 0);
                Assert.Contains("UnaTreeQuestGiveSeen", session.QuestFlags);
            }
            (previous, from) = (session, area);
            return $"{area.Id} seed {seed}: in at {spawn}, {meet.Count} NPCs and waypoints and {Ways[area.Id].Length} exits reachable, " +
                $"out at {session.Walk.Cell(now)} to {next?.Id ?? "nowhere"}, {session.Experience} XP, {session.Gold} gold";
        }

        // The objective of "Secrets in the Dark" here: Una, kneeling at the Tree of Souls, sends the character to the Red Vale.
        Cell AskUna(InstanceSessionPoe2 session, IReadOnlyList<ServerObjectPoe2> npcs, Routes routes, ref double now)
        {
            Assert.Equal("Search the Grelwood", session.QuestStage("TreeOfSouls")?.Message);
            int index = npcs.ToList().FindIndex(o => o.TypePath == Una);
            Assert.True(index >= 0, "Una is not at the Tree of Souls.");
            var una = npcs[index];
            var path = routes.To((una.GridX, una.GridY), InstanceSessionPoe2.TalkReach);
            Walk(session, path, ref now);
            uint id = session.ServerObjectId(index);
            session.Handle(Convert.FromHexString($"01A5002000C2660400FF08{id:X8}{una.GridX:X8}{una.GridY:X8}"), now);
            Assert.Contains(session.Tick(now += 0.2), m => m.SequenceEqual(InstanceNpcsPoe2.Talk(id)));
            session.Handle(Convert.FromHexString("00A10001"), now += 0.1);
            session.Handle(Convert.FromHexString("00A400"), now += 0.1);
            Assert.Contains("UnaTreeQuestGiveSeen", session.QuestFlags);
            Assert.Equal("Find the Red Vale", session.QuestStage("TreeOfSouls")?.Message);
            return session.Walk.Cell(now);
        }

        IReadOnlyList<Poe2Monster> NearestMonster(Poe2Areas.Area area, ServerLevelsPoe2.AreaData layout, IReadOnlyList<AreaTransitionObjectPoe2> exits,
            Cell spawn, Routes routes)
        {
            var members = Poe2MonsterPacks.Place(packs[area.Id], layout.Walkable!, layout.Width, layout.Height,
                layout.Cells!.Count(c => c >= 1), [spawn, .. exits.Select(e => (e.GridX, e.GridY))], new Random(100));
            return [Poe2Monsters.InArea(members, varieties, area.Level, stats, []).Where(m => m.Attack is not null)
                .Where(m => Distance(spawn, (m.Object.GridX, m.Object.GridY)) >= 40 * 40 && routes.CanReach((m.Object.GridX, m.Object.GridY), 0))
                .MinBy(m => Distance(spawn, (m.Object.GridX, m.Object.GridY)))!];
        }

        // Two items to carry along: a stack and a piece of gear with quality and a socket.
        IReadOnlyList<SavedItem> StartingItems()
        {
            uint main = InstanceInventoriesPoe2.InventoryId(InstanceSessionPoe2.MainInventoryRow);
            return [new(main, 0, 0, items[Poe2Crafting.ArmourersScrap].Hash, 7),
                new(main, 5, 1, Club.Hash, 1, ItemLevel: 3, Craft: new SavedCraft(Quality: 10, Sockets: [0]))];
        }

        static string Json(IReadOnlyList<SavedItem> saved) => JsonSerializer.Serialize(saved);
    }

    // Punches a monster until one of the two is down, and returns the punches.
    static int Fight(InstanceSessionPoe2 session, int victim, ref double now)
    {
        int swings = 0;
        while (session.MonsterLife(victim) > 0 && session.PlayerLife > 0 && swings < 24)
        {
            var pos = session.MonsterCell(victim, now);
            session.Handle(Convert.FromHexString($"01A500{Poe2StartingSkills.PunchId:X8}0400FF08{session.MonsterId(victim):X8}{pos.X:X8}{pos.Y:X8}"), now);
            session.Handle(Convert.FromHexString("01AC00"), now);
            for (int tick = 0; tick < 31; tick++) session.Tick(now += 0.033);
            swings++;
        }
        return swings;
    }

    static void Walk(InstanceSessionPoe2 session, List<Cell> route, ref double now)
    {
        Assert.Equal(route[0], session.Walk.Cell(now));
        void Move(int dx, int dy, double time)
        {
            var w = new LoginWriter().U16(InstanceMovementPoe2.DirectionMoveId).U8(0);
            InstanceProtocol.CompactInt(w, dx * 180);
            InstanceProtocol.CompactInt(w, dy * 180);
            var replies = session.Handle(w.U8(0).U8(0).U8(0).ToArray(), time);
            Assert.Contains(replies, m => Code(m) == InstanceMovementPoe2.DirectionMoveEchoId);
        }
        for (int i = 1; i < route.Count; i++)
        {
            var (x, y) = route[i];
            Move(x - route[i - 1].X, y - route[i - 1].Y, now);
            now += 1 / session.Walk.Speed;
            var sent = session.Tick(now);
            Assert.Equal(route[i], session.Walk.Cell(now));
            if (session.LeavingTo is ushort destination)
            {
                Assert.Contains(sent, m => m.SequenceEqual(InstanceProtocolPoe2.ChangeArea(destination)));
                return;
            }
        }
        Move(0, 0, now);
    }

    static void CheckMillerGem(Poe2Classes.Row warrior, Poe2Items.ItemType club,
        IReadOnlyDictionary<string, Poe2Items.ItemType> items, Poe2Gems gems, Poe2Quests quests,
        IReadOnlyDictionary<string, Poe2ServerObjects.ObjectType> types)
    {
        var renly = Poe2ServerObjects.Of(types["Metadata/NPC/Four_Act1/RenlyIntro"], 210, 200);
        var saved = new List<int>();
        var grants = Program.LoginGemGrants(campaign: true, gems: true, testUncut: true);
        Assert.Equal((false, false), grants);
        Assert.Equal((true, false), Program.LoginGemGrants(campaign: false, gems: true, testUncut: false));
        InstanceSessionPoe2 Join(string[] flags)
        {
            var basic = Poe2StartingSkills.For(warrior, club);
            var s = new InstanceSessionPoe2(new(200, 200, 100, ClassRow: warrior.Index,
                Skills: [.. basic, .. InstanceGemsPoe2.Skills(gems, saved, InstanceGemsPoe2.HandOf(basic))]),
                objectType: warrior.ObjectType, itemTypes: items, weapon: club, quests: quests, questFlags: flags,
                serverObjects: [renly], gemTable: gems, gems: saved,
                startingGem: grants.Socketed, startingUncutGem: grants.Uncut, onGems: values => saved = [.. values])
                { RewardWindow = true };
            s.Handle(Convert.FromHexString("009A000000000000000000"), 0);
            return s;
        }
        void Ask(InstanceSessionPoe2 s)
        {
            s.Handle(Convert.FromHexString($"01A5002000C2660400FF08{s.ServerObjectId(0):X8}000000D2000000C8"), 0);
            s.Tick(3);
            s.Handle(Convert.FromHexString("00A10001"), 4);
        }
        var fresh = Join([]);
        Assert.Empty(fresh.SkillSlots);
        Assert.DoesNotContain(fresh.PlayerSkills, s => s.Id == InstanceGemsPoe2.FirstGemSkillId);
        Ask(fresh);
        Assert.Empty(fresh.RewardChoices);
        Assert.Empty(saved);
        var winner = Join(["MillerDefeated"]);
        Ask(winner);
        uint reward = Assert.Single(winner.RewardChoices);
        uint inv = InstanceInventoriesPoe2.InventoryId(InstanceSessionPoe2.MainInventoryRow);
        winner.Handle(Convert.FromHexString($"00A900{reward:X8}{inv:X8}0302000000"), 5);
        Assert.Contains("MillerRewardTaken", winner.QuestFlags);
        var uncut = Assert.Single(winner.MainInventory);
        Assert.Equal(items["Metadata/Items/Gems/SkillGemUncutQuest1"].Hash, uncut.Item.TypeHash);
        Assert.Empty(winner.SkillSlots);
        var chosen = gems.StartingGem(warrior.ObjectType)!;
        winner.Handle(Convert.FromHexString($"005F00{chosen.Row:X8}{inv:X8}{uncut.Id:X8}"), 6);
        Assert.Equal(chosen.Hash, Assert.Single(winner.SkillSlots).Item.TypeHash);
        var rejoined = Join([.. winner.QuestFlags]);
        Assert.Equal(chosen.Hash, Assert.Single(rejoined.SkillSlots).Item.TypeHash);
        Ask(rejoined);
        Assert.Empty(rejoined.RewardChoices);
    }

    // Search cardinal neighbours of the real grid, avoiding the same checkpoint footprint as the server.
    sealed class Routes
    {
        readonly int width, height;
        readonly int[] parent;
        public Routes(ServerLevelsPoe2.AreaData layout, Cell spawn, IReadOnlyList<ServerObjectPoe2> objects, IReadOnlyList<AreaTransitionObjectPoe2> avoid)
        {
            (width, height) = (layout.Width, layout.Height);
            var walk = layout.Walkable!;
            parent = new int[width * height];
            Array.Fill(parent, -1);
            // The shortest path to a monster can cut across the gate back to camp.
            foreach (var gate in avoid)
            {
                int radius = InstanceSessionPoe2.ExitReach;
                var target = Trigger(gate, walk);
                if (Math.Max(Math.Abs(target.X - spawn.X), Math.Abs(target.Y - spawn.Y)) <= radius) continue;
                for (int y = target.Y - radius; y <= target.Y + radius; ++y)
                    for (int x = target.X - radius; x <= target.X + radius; ++x)
                        if (walk(x, y)) parent[y * width + x] = -2;
            }
            if (InstanceSessionPoe2.CheckpointsBlockWalk)
                foreach (var obj in objects.Where(o => o.IsCheckpoint))
                {
                    int r = InstanceSessionPoe2.CheckpointFootprint;
                    for (int y = obj.GridY - r; y <= obj.GridY + r; y++)
                        for (int x = obj.GridX - r; x <= obj.GridX + r; x++)
                            if (walk(x, y)) parent[y * width + x] = -2;
                }
            int start = spawn.Y * width + spawn.X;
            var todo = new Queue<int>();
            parent[start] = start;
            todo.Enqueue(start);
            while (todo.TryDequeue(out int at))
            {
                int x = at % width, y = at / width;
                void Visit(int cx, int cy)
                {
                    if (!walk(cx, cy)) return;
                    int next = cy * width + cx;
                    if (parent[next] != -1) return;
                    parent[next] = at;
                    todo.Enqueue(next);
                }
                Visit(x + 1, y); Visit(x - 1, y); Visit(x, y + 1); Visit(x, y - 1);
            }
        }
        // A blocked gate moves to its nearest walkable ring. Match ExitTrigger's tie order.
        static Cell Trigger(AreaTransitionObjectPoe2 gate, Func<int, int, bool> walk)
        {
            int range = InstanceSessionPoe2.MaxExitTriggerShift;
            return (from dy in Enumerable.Range(-range, 2 * range + 1)
                    from dx in Enumerable.Range(-range, 2 * range + 1)
                    where walk(gate.GridX + dx, gate.GridY + dy)
                    orderby Math.Max(Math.Abs(dx), Math.Abs(dy)), dx * dx + dy * dy
                    select (X: gate.GridX + dx, Y: gate.GridY + dy)).FirstOrDefault((X: gate.GridX, Y: gate.GridY));
        }
        public bool CanReachGate(AreaTransitionObjectPoe2 gate, Func<int, int, bool> walk)
        {
            var target = Trigger(gate, walk);
            int r = InstanceSessionPoe2.ExitReach;
            for (int y = Math.Max(0, target.Y - r); y <= Math.Min(height - 1, target.Y + r); y++)
                for (int x = Math.Max(0, target.X - r); x <= Math.Min(width - 1, target.X + r); x++)
                    if (parent[y * width + x] >= 0) return true;
            return false;
        }
        IEnumerable<Cell> Reachable(Cell target, int r)
        {
            for (int y = Math.Max(0, target.Y - r); y <= Math.Min(height - 1, target.Y + r); y++)
                for (int x = Math.Max(0, target.X - r); x <= Math.Min(width - 1, target.X + r); x++)
                    if (parent[y * width + x] >= 0 && Distance((x, y), target) <= r * r) yield return (x, y);
        }
        public bool CanReach(Cell target, int r) => Reachable(target, r).Any();
        public List<Cell> To(Cell target, int r)
        {
            Assert.True(CanReach(target, r), $"No reachable cell within {r} of {target}.");
            var end = Reachable(target, r).MinBy(p => Distance(p, target));
            var path = new List<Cell>();
            for (int at = end.Y * width + end.X; ; at = parent[at])
            {
                path.Add((at % width, at / width));
                if (at == parent[at]) break;
            }
            path.Reverse();
            return path;
        }
    }
}
