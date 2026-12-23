using System.Collections.Concurrent;
using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;
using static GameServer.Core.Protocol.Instance.InstanceSessionPoe2;

namespace GameServer.Core.World;

/// <summary>
/// The PoE2 endgame as the server runs it (PORTING-POE2.md wave 105), only with Game_POE2_ENDGAME=1: the hub (The Ziggurat
/// Refuge, G_Endgame_Town), each character's Atlas (<see cref="Poe2Atlas"/>), the map a waystone opened with its portals,
/// and a node's completion.
/// <list type="bullet">
/// <item>The hub: WorldAreas row 428 G_Endgame_Town (HASH16 6510, level 65, a town, RequiredFlags
/// DoryaniGoToZigguratEndgameSeen, FlagOnEntered Visited-G_Endgame_Town), EndgameMaps row 0 (the Atlas's start), and the
/// World panel's town button in the endgame (WorldMapQuickTravelButtons row 0 "Current Town", EndgameArea = 428). A
/// character reaches it once it has one of <see cref="UnlockFlags"/>.</item>
/// <item>The device's portals: the hub's room (Hideouts/Ziggurat_present/Rooms/town.arm) places six
/// Metadata/MiscellaneousObjects/TownPortal objects in a ring of about 32 cells around its waypoint: a map opens with
/// <see cref="Portals"/> portals; each entry takes one.</item>
/// </list>
/// </summary>
public static class Poe2Endgame
{
    /// <summary>Whether the endgame is served (Game_POE2_ENDGAME=1 and its tables read).</summary>
    public static bool Enabled { get; set; }

    /// <summary>The Atlas rules read from the game's tables; null until the Gateway loaded them.</summary>
    public static Poe2Atlas.Rules? Rules { get; set; }

    /// <summary>The waystone tiers' area levels (MapTiers).</summary>
    public static Poe2Waystones.Tiers Tiers { get; set; } = Poe2Waystones.Tiers.Default;

    /// <summary>Any character may go to the hub (Game_POE2_ENDGAME_OPEN=1: a test aid, the campaign need not be done).</summary>
    public static bool OpenToAll { get; set; }

    /// <summary>The portals a map device opens (the hub's six TownPortal objects).</summary>
    public const int Portals = 6;

    /// <summary>The quest flags that open the hub: the hub's WorldAreas RequiredFlags (DoryaniGoToZigguratEndgameSeen),
    /// QuestFlags rows 59/60 (EndGameAvailable, EndGameEnabled) and the hub's own visit flag.</summary>
    public static readonly string[] UnlockFlags =
        ["DoryaniGoToZigguratEndgameSeen", "EndGameAvailable", "EndGameEnabled", "Visited-G_Endgame_Town"];

    public static Poe2Areas.Area? Hub => Rules is null ? null : Poe2Areas.ById(Rules.Hub);

    public static bool IsHub(ushort hash) => Hub is { } hub && hub.Hash == hash;

    /// <summary>Whether a character with these flags may go to the hub.</summary>
    public static bool Unlocked(IEnumerable<string> flags) => OpenToAll || flags.Any(f => UnlockFlags.Contains(f, StringComparer.Ordinal));

    static readonly ConcurrentDictionary<uint, Poe2Atlas.Layout> Layouts = new();
    static readonly ConcurrentDictionary<string, Poe2Atlas.State> States = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The layout of a seed (made once per seed).</summary>
    public static Poe2Atlas.Layout? LayoutOf(uint seed) => Rules is { } rules ? Layouts.GetOrAdd(seed, s => Poe2Atlas.Generate(rules, s)) : null;

    /// <summary>The character's Atlas: this Gateway's copy, else its save, else a new one (seed from its name).</summary>
    public static Poe2Atlas.State? StateOf(string character, SavedAtlasPoe2? saved = null)
    {
        if (States.TryGetValue(character, out var known)) return known;
        uint seed = saved?.Seed is uint s and not 0 ? s : Poe2Atlas.SeedFor(character);
        if (LayoutOf(seed) is not { } layout) return null;
        return States.GetOrAdd(character, _ => new Poe2Atlas.State(layout, saved?.Completed));
    }

    /// <summary>The save of a character's Atlas.</summary>
    public static SavedAtlasPoe2 Save(Poe2Atlas.State state) => new(state.Seed, [.. state.Completed]);

    /// <summary>A map a waystone opened: the node, its area, the run's rewards, the seed of its instance, the instance
    /// once entered (0 before), the portals left, and whether its objective is done.</summary>
    public sealed record OpenMap(int Node, string Area, ushort Hash, Poe2Waystones.MapRun Run, uint Seed, ulong Instance = 0,
        int PortalsLeft = Portals, bool Completed = false)
    {
        public Poe2MapEncounter? Encounter { get; init; }

        // One set per activation, retained across portal reservations and visits. Only access it under state.Gate.
        internal (MapObjective Kind, HashSet<int> Targets)? Objective { get; init; }
    }

    static readonly ConcurrentDictionary<string, OpenMap> Open = new(StringComparer.OrdinalIgnoreCase);

    public static OpenMap? OpenOf(string character) => Open.GetValueOrDefault(character);

    /// <summary>The open map of the character in the area of <paramref name="hash"/>, or null.</summary>
    public static OpenMap? RunIn(string character, ushort hash) => OpenOf(character) is { } m && m.Hash == hash ? m : null;

    /// <summary>The seed of a node's map instance: from the Atlas seed and the node, never 0 (a 0 seed asks Auth for no
    /// new instance).</summary>
    public static uint MapSeed(uint atlasSeed, int node, int run = 0)
    {
        uint h = unchecked(atlasSeed * 0x9e3779b1u ^ (uint)node * 0x85ebca6bu ^ (uint)run * 0xc2b2ae35u);
        return h == 0 ? 1 : h;
    }

    static int _runs;

    /// <summary>Opens node <paramref name="node"/> of the character's Atlas with a waystone's run (replacing a map opened
    /// before), or null with the reason when the node cannot be run.</summary>
    public static (OpenMap? Map, string? Why) Activate(string character, int node, Poe2Waystones.MapRun run,
        Func<OpenMap, Poe2MapEncounter?>? prepare = null, Func<bool>? commitCost = null)
    {
        if (StateOf(character) is not { } state) return (null, "the Atlas is not loaded");
        var previous = OpenOf(character)?.Run;
        if (state.Layout.At(node) is not { } n) return (null, $"no node {node}");
        if (!state.CanRun(node)) return (null, state.IsCompleted(node) ? $"node {node} is completed" : $"node {node} is not revealed");
        if (Poe2Areas.ById(n.Area) is not { Town: false } area) return (null, $"{n.Area} is not a served map");
        // Sessions retain this exact run reference. Identical rolls on the very same node are distinct runs.
        var map = new OpenMap(node, n.Area, area.Hash, run with { }, MapSeed(state.Seed, node, Interlocked.Increment(ref _runs)));
        // Only publish a successful roll. A refusal cannot replace existing portals, spend a stone or mark the node.
        if (prepare is not null)
        {
            if (prepare(map) is not { } encounter) return (null, "the map could not be generated");
            var objective = Poe2MapEncounter.ObjectiveFor(n.Area, encounter.Monsters);
            if (encounter.Failure(objective.Targets) is { } why) return (null, why);
            map = map with { Encounter = encounter, Objective = objective };
        }
        lock (state.Gate)
        {
            // Do not hold the progress lock during generation, or let a late roll replace a newer run.
            if (!ReferenceEquals(previous, OpenOf(character)?.Run) || !state.CanRun(node))
                return (null, "the active map or node changed during preparation");
            // Only the winner may charge the inventory. Keep the old run visible until Auth acknowledges the write.
            if (commitCost is not null && !commitCost()) return (null, "waystone save unconfirmed");
            Open[character] = map;
            return (map, null);
        }
    }

    /// <summary>Takes a portal into the character's open map: the map as it was (its instance to enter, 0 for a new one),
    /// or null when no map is open or no portal is left.</summary>
    public static OpenMap? TakePortal(string character, Poe2Waystones.MapRun? expected = null,
        (string? Owner, Poe2TownPortals.Open Portal)? fromTown = null)
    {
        if (!States.TryGetValue(character, out var state)) return null;
        lock (state.Gate)
        {
            if (!Open.TryGetValue(character, out var map) || map.PortalsLeft <= 0
                || expected is not null && !ReferenceEquals(expected, map.Run)) return null;
            // A return click must win the original cast and one of this run's six entries together.
            if (fromTown is { } back && (!ReferenceEquals(back.Portal.FromMap?.Run, map.Run)
                || back.Portal.Area != map.Hash || map.Instance == 0 || back.Portal.Instance != map.Instance
                || !Poe2TownPortals.Close(back.Owner, back.Portal))) return null;
            Open[character] = map with { PortalsLeft = map.PortalsLeft - 1 };
            return map;
        }
    }

    /// <summary>The first entry made the map's instance: the other portals lead there.</summary>
    public static OpenMap? Entered(string character, ushort hash, uint seed, ulong instance)
    {
        if (instance == 0 || !States.TryGetValue(character, out var state)) return null;
        lock (state.Gate)
        {
            if (RunIn(character, hash) is not { } map || map.Seed != seed) return null;
            if (map.Instance != 0) return map.Instance == instance ? map : null;
            return Open[character] = map with { Instance = instance };
        }
    }

    /// <summary>Read the objective of the original roll, even when only a subset survived to this visit.</summary>
    internal static (MapObjective Kind, int Remaining) ObjectiveOf(string character, Poe2Waystones.MapRun expected,
        IReadOnlyList<Poe2Monster> monsters)
    {
        if (!States.TryGetValue(character, out var state)) return default;
        lock (state.Gate)
        {
            if (!Open.TryGetValue(character, out var map) || !ReferenceEquals(expected, map.Run)) return default;
            if (map.Objective is not { } objective)
            {
                // Standalone runs without a preparation callback supply the full roll on their first entry.
                objective = Poe2MapEncounter.ObjectiveFor(map.Area, monsters);
                Open[character] = map with { Objective = objective };
            }
            return (objective.Kind, objective.Targets.Count);
        }
    }

    /// <summary>Credit one original monster index and complete the node on the last distinct target. Only runs
    /// without an objective can be completed directly. Returns the nodes revealed, or null absent a new completion.</summary>
    public static IReadOnlyList<int>? Complete(string character, Poe2Waystones.MapRun expected, int? killedMonster = null)
    {
        if (!States.TryGetValue(character, out var state)) return null;
        lock (state.Gate)
        {
            if (!Open.TryGetValue(character, out var map) || !ReferenceEquals(expected, map.Run) || map.Completed)
                return null;
            if (map.Objective is { } objective)
            {
                if (killedMonster is not int index || !objective.Targets.Remove(index) || objective.Targets.Count != 0)
                    return null;
            }
            else if (killedMonster is not null) return null;
            var revealed = state.Complete(map.Node);
            Open[character] = map with { Completed = true };
            return revealed;
        }
    }

    /// <summary>Closes the character's open map (its portals are gone).</summary>
    public static void Close(string character)
    {
        if (States.TryGetValue(character, out var state))
            lock (state.Gate) Open.TryRemove(character, out _);
    }

    /// <summary>Forgets every character's state and open map (tests).</summary>
    public static void Reset()
    {
        States.Clear();
        Open.Clear();
        Layouts.Clear();
    }
}
