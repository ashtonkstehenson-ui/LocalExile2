using GameServer.Core.Accounts;
using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// The endgame (PORTING-POE2.md wave 105, <see cref="Poe2Endgame"/>; only with Game_POE2_ENDGAME=1): the way to the hub,
/// a waystone run into a node's map, and the map's objective completing the node.
/// <para>The client's own Atlas panel is not driven: its S→C state (the node list with revealed and completed states)
/// is not decoded, and the client lays its Atlas out itself. The panel's C→S messages found statically
/// (WorldMapEndgamePage::SelectEndGamePin 0x140b96790: code 0x365 / wire 0x368 and 0x2f0 {u8 route, i32 x, i32 y}, the
/// pin's Location, and 0x18d with a list of Locations; WorldScreen::RequestMapDeviceTalk's lambda 0x140bf7310: 0xa0
/// {u8 route, u8, u32 device object}) name the client's Locations, which the server's layout does not share. So the
/// server's side is driven by chat commands until the panel is mapped live:</para>
/// <list type="bullet">
/// <item><c>/atlas</c>: the Atlas's state, the nodes a waystone can run, the open map;</item>
/// <item><c>/atlas hub</c>: to The Ziggurat Refuge (once the campaign opened it, <see cref="Poe2Endgame.UnlockFlags"/>);</item>
/// <item><c>/atlas run N</c> (in the hub): the first waystone of the main inventory opens node N's map, one portal taken;</item>
/// <item><c>/atlas enter</c> (in the hub): into the open map again while it has portals.</item>
/// </list>
/// A World panel pin of the hub (C→S 0x5b with its HASH16) travels there too, as the endgame's town button would.
/// </summary>
public sealed partial class InstanceSessionPoe2
{
    /// <summary>Whether the endgame's commands and travel work (Game_POE2_ENDGAME=1).</summary>
    public bool EndgameOn { get; init; }

    /// <summary>The key for the character's Atlas and open map. The Gateway uses the stable character ID.</summary>
    public string? EndgameCharacter { get; init; }

    /// <summary>The waystone run of the map this session serves (null outside a map run): its drops get the run's item
    /// quantity and rarity.</summary>
    public Poe2Waystones.MapRun? MapRun { get; init; }

    /// <summary>Positions of this visit's living monsters in the original map roll. Null for an unfiltered roll.</summary>
    public IReadOnlyList<int>? MapMonsterIndices { get; init; }

    /// <summary>Roll the actual encounter before any portal or inventory changes. Null in standalone simulations.</summary>
    public Func<Poe2Endgame.OpenMap, Poe2MapEncounter?>? PrepareMap { get; init; }

    /// <summary>Confirm the inventory debit before publishing a map. Standalone sessions use the ordinary item callback.</summary>
    public Func<IReadOnlyList<SavedItem>, bool>? CommitWaystone { get; init; }

    /// <summary>Called with the character's Atlas to save after a node is completed.</summary>
    public Action<SavedAtlasPoe2>? OnAtlas { get; init; }

    /// <summary>Endgame lines for the Gateway's log.</summary>
    public Action<string>? EndgameLog { get; set; }

    /// <summary>The map the player is leaving for through a portal (a new instance when its Instance is 0), set with the
    /// change area; null otherwise.</summary>
    public Poe2Endgame.OpenMap? EnteringMap { get; private set; }

    /// <summary>The map objective kinds of EndgameMapObjectives: row 0 MapBoss, row 3 RareMonsters.</summary>
    public enum MapObjective { None, MapBoss, RareMonsters }

    private MapObjective _objective;
    private bool _objectiveSet;

    private IReadOnlyList<byte[]>? HandleEndgame(ReadOnlySpan<byte> message)
    {
        if (!EndgameOn || InstanceShopPoe2.ReadChat(message) is not { } text) return null;
        string t = text.Trim();
        if (!t.StartsWith("/atlas", StringComparison.OrdinalIgnoreCase) || (t.Length > 6 && !char.IsWhiteSpace(t[6]))) return null;
        var args = t[6..].Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (args.FirstOrDefault()?.ToLowerInvariant()) switch
        {
            null => AtlasSummary(),
            "hub" => [.. ToHub()],
            "run" when args.Length > 1 && int.TryParse(args[1], out int node) => RunNode(node),
            "enter" => EnterOpenMap(),
            _ => [Say("/atlas: show the Atlas; /atlas hub; /atlas run <node> (a waystone in the inventory); /atlas enter")],
        };
    }

    private static byte[] Say(string line) => InstanceShopPoe2.ChatLine(line);

    private IReadOnlyList<byte[]> AtlasSummary()
    {
        if (EndgameCharacter is not { } who || Poe2Endgame.StateOf(who) is not { } state) return [Say("The Atlas is not loaded.")];
        var lines = new List<byte[]>
        {
            Say($"Atlas (seed {state.Seed}): {state.Completed.Count - 1} maps completed, {state.Runnable.Count} to run" +
                (Poe2Endgame.Unlocked(_questFlags) ? "" : "; the hub opens once the campaign is done")),
        };
        foreach (var n in state.Runnable.OrderBy(n => Poe2Atlas.Distance(n.Q, n.R, 0, 0)).ThenBy(n => n.Id).Take(12))
            lines.Add(Say($"  node {n.Id}: {n.Area} ({n.Biome}, {Poe2Atlas.Distance(n.Q, n.R, 0, 0)} from the hub)"));
        if (Poe2Endgame.OpenOf(who) is { } open)
            lines.Add(Say($"Open map: node {open.Node} {open.Area}, {open.Run.Describe()}; {open.PortalsLeft} portals left" +
                          (open.Completed ? ", completed" : "")));
        return lines;
    }

    // To the hub: the change area, arriving by its waypoint.
    private IEnumerable<byte[]> ToHub()
    {
        if (LeavingTo is not null) yield break;
        if (Poe2Endgame.Hub is not { } hub) { yield return Say("The endgame is not served."); yield break; }
        if (!Poe2Endgame.Unlocked(_questFlags)) { yield return Say("The Ziggurat Refuge opens once the campaign is done."); yield break; }
        if (_area?.Hash == hub.Hash) { yield return Say("You are in The Ziggurat Refuge."); yield break; }
        (LeavingTo, LeavingAtWaypoint) = (hub.Hash, true);
        EndgameLog?.Invoke($"to the hub {hub.Id}");
        yield return InstanceProtocolPoe2.ChangeArea(hub.Hash);
    }

    // C→S 0x5b of the hub's pin: the endgame's town button.
    private IReadOnlyList<byte[]>? EndgameTravel(InstanceWaypointsPoe2.Travel travel) =>
        EndgameOn && Poe2Endgame.IsHub(travel.AreaHash16) && Poe2Endgame.Unlocked(_questFlags) ? [.. ToHub()] : null;

    private IReadOnlyList<byte[]> RunNode(int node)
    {
        if (EndgameCharacter is not { } who) return [];
        if (LeavingTo is not null) return [];
        if (_area is null || !Poe2Endgame.IsHub(_area.Hash)) return [Say("Waystones are run from the map device in The Ziggurat Refuge (/atlas hub).")];
        var waystone = _mainInventory.Items.FirstOrDefault(e => _itemTypesByHash.TryGetValue(e.Item.TypeHash, out var t) && t.WaystoneTier is not null);
        if (waystone is null) return [Say("Put a waystone in your inventory first.")];
        int tier = _itemTypesByHash[waystone.Item.TypeHash].WaystoneTier!.Value;
        var run = Poe2Waystones.Run(tier, Poe2Waystones.StatsOf(waystone.Item.Mods, _modTable), Poe2Endgame.Tiers);
        bool unconfirmed = false;
        bool Pay()
        {
            if (CommitWaystone is null) return true;
            // Preview Take without changing the live grid, ids, revision or overflow on a rejected write.
            var rest = _mainInventory.Items.Where(e => e.Id != waystone.Id);
            if (waystone.Item.StackSize > 1)
                rest = rest.Append(waystone with { Item = waystone.Item with { StackSize = (ushort)(waystone.Item.StackSize - 1) } });
            unconfirmed = !CommitWaystone(SaveItems(rest));
            return !unconfirmed;
        }
        var (map, why) = Poe2Endgame.Activate(who, node, run, PrepareMap, Pay);
        if (unconfirmed) return [Say("Waystone save unconfirmed. Reconnect to check your inventory.")];
        if (map is null) return [Say($"Cannot run node {node}: {why}. You kept your waystone. Try again.")];
        var sent = new List<byte[]>();
        if (_mainInventory.Take(waystone.Id) is { } taken) sent.Add(taken);
        if (CommitWaystone is null) ItemsChanged();
        else if (measure is not null) MeasureLoadout();
        EndgameLog?.Invoke($"node {node} {map.Area} opened: {run.Describe()}, {map.PortalsLeft} portals");
        sent.Add(Say($"Node {node}: {map.Area} opened ({run.Describe()}), {map.PortalsLeft} portals."));
        sent.AddRange(EnterOpenMap(map.Run));
        return sent;
    }

    private IReadOnlyList<byte[]> EnterOpenMap(Poe2Waystones.MapRun? expected = null)
    {
        if (EndgameCharacter is not { } who || LeavingTo is not null) return [];
        if (_area is null || !Poe2Endgame.IsHub(_area.Hash)) return [Say("The map's portals are in The Ziggurat Refuge.")];
        if (Poe2Endgame.TakePortal(who, expected) is not { } map) return [Say("No map is open, or its portals are spent.")];
        (LeavingTo, LeavingAtWaypoint, EnteringMap) = (map.Hash, false, map);
        EndgameLog?.Invoke($"through a portal into {map.Area} ({(map.Instance == 0 ? $"new instance, seed {map.Seed}" : $"instance {map.Instance}")}), " +
                           $"{map.PortalsLeft - 1} portals left");
        return [InstanceProtocolPoe2.ChangeArea(map.Hash)];
    }

    // The map's objective, set on the first kill: its boss (one of the area's bosses is placed) or else its rare
    // monsters; none when the map has neither (a map without packs: monster_varieties.py has no packs for it).
    private void SetObjective()
    {
        _objectiveSet = true;
        if (MapRun is null || _area is null || EndgameCharacter is not { } who) return;
        (_objective, int remaining) = Poe2Endgame.ObjectiveOf(who, MapRun, _monsters);
        EndgameLog?.Invoke(_objective == MapObjective.None
            ? $"{_area.Id}: no map boss and no rare monster placed, the node cannot be completed here"
            : $"{_area.Id}: objective {_objective}, {remaining} to defeat");
    }

    /// <summary>The map's objective (after the first kill; None outside a map run).</summary>
    public MapObjective Objective { get { lock (_lock) { if (!_objectiveSet) SetObjective(); return _objective; } } }

    // A monster died: when it was the objective's last, the node is completed and its neighbours revealed.
    private IEnumerable<byte[]> MapObjectiveKill(int i)
    {
        if (MapRun is null || EndgameCharacter is not { } who) yield break;
        if (!_objectiveSet) SetObjective();
        if (_objective == MapObjective.None) yield break;
        int originalIndex = MapMonsterIndices?[i] ?? i;
        var open = Poe2Endgame.OpenOf(who);
        if (Poe2Endgame.Complete(who, MapRun, originalIndex) is not { } revealed) yield break;
        EndgameLog?.Invoke($"map objective done: node {open?.Node} completed, revealed {string.Join(", ", revealed)}");
        if (Poe2Endgame.StateOf(who) is { } state) OnAtlas?.Invoke(Poe2Endgame.Save(state));
        yield return Say(_objective == MapObjective.MapBoss ? "Map Boss Defeated: the map is complete." : "All Rare Monsters Defeated: the map is complete.");
        if (revealed.Count > 0) yield return Say($"Revealed on the Atlas: nodes {string.Join(", ", revealed)}.");
    }
}
