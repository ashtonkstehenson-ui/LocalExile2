using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>The character's quest flags and waypoints (PORTING-POE2.md, wave 27): kept per character by the Gateway
/// (Auth's account store), sent to the client (0x2f9 on the Player, 0x5a), and driving the NPCs' states and the travel
/// from the World panel (C→S 0x5b → 0x2f1).</summary>
public sealed partial class InstanceSessionPoe2
{
    /// <summary>How near (in cells) the walk estimate must come to the area's waypoint to activate it, PoE1's rule.</summary>
    public const int WaypointActivationReach = 25;

    public Poe2Quests.Stage? QuestStage(string id) { lock (_lock) return _quests.CurrentStage(id, _questFlags); }

    public bool RequireMiller { get; init; }
    private bool CampLocked => RequireMiller && _area?.Id == "G1_1" && !_questFlags.Contains("MillerDefeated");

    private bool HubLocked(ushort destination)
    {
        if (Poe2Endgame.IsHub(destination))
            return !EndgameOn || !Poe2Endgame.Unlocked(_questFlags);

        // The quest catalogue can still list a saved hub waypoint when that destination is no longer served.
        return _quests.WaypointOf(destination)?.Id == (Poe2Endgame.Rules?.Hub ?? "G_Endgame_Town");
    }

    private readonly HashSet<string> _questFlags = [];
    private readonly HashSet<string> _waypoints = [];
    private Poe2Quests _quests = Poe2Quests.Empty;
    private Poe2Areas.Area? _area;
    private Action<IReadOnlyCollection<string>>? _onQuestFlags, _onWaypoints;
    private ServerObjectPoe2[] _objects = [];
    private int _waypointObject = -1;
    private bool _waypointSettled;
    // Objects whose states changed while their dialogue was open: created again once it ends.
    private readonly HashSet<int> _staleObjects = [];

    /// <summary>The character's quest flags (QuestFlags Ids), the area's entry flag included.</summary>
    public IReadOnlySet<string> QuestFlags { get { lock (_lock) return new HashSet<string>(_questFlags); } }

    /// <summary>The character's activated waypoints (WorldAreas Ids).</summary>
    public IReadOnlySet<string> Waypoints { get { lock (_lock) return new HashSet<string>(_waypoints); } }

    /// <summary>The area the player is leaving for (its HASH16; the change area was sent), or null.</summary>
    public ushort? LeavingTo { get; private set; }

    /// <summary>Whether the player leaves by waypoint (it arrives by the destination's) rather than by an exit.</summary>
    public bool LeavingAtWaypoint { get; private set; }

    private void InitQuests(IReadOnlyList<ServerObjectPoe2>? objects, IEnumerable<string>? questFlags, IEnumerable<string>? waypoints,
        Poe2Quests? quests, Poe2Areas.Area? area, Action<IReadOnlyCollection<string>>? onQuestFlags, Action<IReadOnlyCollection<string>>? onWaypoints)
    {
        (_quests, _area, _onQuestFlags, _onWaypoints) = (quests ?? Poe2Quests.Empty, area, onQuestFlags, onWaypoints);
        _questFlags.UnionWith(questFlags ?? []);
        _waypoints.UnionWith(waypoints ?? []);
        if (area is not null)
        {
            // Entering the area sets its flags (WorldAreas FlagOnEntered: Visited-G1_2 ...) and grants the ones the game
            // expects there (Poe2Quests.GrantedFlags: Visited-G1_1 and MillerDefeated in the camp, which Auth enters
            // directly; live 2026-11-04 the World panel hid the camp's pin without them). A town's waypoint is active
            // from the first visit, as PoE1's server does.
            int entered = 0;
            // Wave 103 (Poe2LaterQuests.Granted): never NEVER_SET, and no Act 2/3 town grants a flag-gated connection's visit.
            foreach (string flag in _quests.EnteredFlags(area.Id).Concat(Poe2LaterQuests.Granted(_quests, area))) if (_questFlags.Add(flag)) entered++;
            // The opening cinematic is absent. Start the tracker on entry, including saves from before
            // the fix, but never backfill a later stage or grant the encounter or reward.
            if (area.Id == "G1_1" && _quests.FlagRow("SamuelDyingWords") is not null &&
                !_questFlags.Overlaps(["MillerSeen", "MillerDefeated", "MillerRewardSeen", "MillerRewardTaken", "Visited-G1_town"]) &&
                _questFlags.Add("SamuelDyingWords")) entered++;
            if (entered > 0) _onQuestFlags?.Invoke([.. _questFlags]);
            if (area.Town && _quests.WaypointBit(area.Hash) is not null && _waypoints.Add(area.Id)) _onWaypoints?.Invoke([.. _waypoints]);
        }
        // Wave 102: the obelisks the character has activated are created open.
        _objects = Poe2QuestObjects.Prepare([.. (objects ?? []).Select(o => o.ForFlags(_questFlags))], _questFlags);
        _waypointObject = Array.FindIndex(_objects, o => o.IsWaypoint);
    }

    // On entering the world: the player's flags (its creation blob sends none) and the character's waypoints, after the
    // area's objects.
    private IEnumerable<byte[]> QuestMessages()
    {
        if (_questFlags.Count > 0 && _quests.FlagCount > 0) yield return InstanceQuestsPoe2.PlayerQuestFlags(PlayerId, _quests.FlagRows(_questFlags));
        if (_quests.Waypoints.Count > 0) yield return WaypointsMessage();
    }

    private byte[] WaypointsMessage() =>
        InstanceWaypointsPoe2.Waypoints(_waypoints.Select(_quests.WaypointBit).Where(b => b is not null).Select(b => b!.Value));

    // Sets quest flags: the character's list (saved through the callback), the client's set (0x2f9), and the server
    // objects whose states the flags change, created again (0x2fa, 0x2f7). Nothing for flags already set.
    private IEnumerable<byte[]> SetQuestFlags(IEnumerable<string> flags)
    {
        var added = WithLaterImplied(flags).Where(_questFlags.Add).ToList();   // wave 103: Act 2/3's implied flags
        if (added.Count == 0) yield break;
        // A quest item handed over (wave 97: Una's lute for UnaLuteQuestDeliveredLute, the Runed Artifacts to Renly)
        // leaves the inventory with its held flag; using one from the inventory removed it already.
        var delivered = DeliverQuestItems(added);
        delivered.AddRange(HandOverLaterItems(added));   // wave 103: the Hammer of Kamasa to Oswald
        _onQuestFlags?.Invoke([.. _questFlags]);
        foreach (var m in delivered) yield return m;
        if (_quests.FlagCount > 0) yield return InstanceQuestsPoe2.PlayerQuestFlags(PlayerId, _quests.FlagRows(_questFlags));
        // A flag with a QuestStaticRewards row (a skill book used, a Spirit Draught ...): the tree again with the new
        // point totals, and the player's stats again with the reward's stats.
        var rewards = _quests.PassivePoints(added);
        if (rewards.Points != 0 || rewards.WeaponSetPoints != 0 || AscendancyPointsOf(added) != 0) yield return PassivesMessage();
        if (_quests.RewardStats(added).Any()) foreach (var m in PassiveStatsMessages()) yield return m;
        for (int i = 0; i < _objects.Length; i++)
        {
            // An ally not summoned yet has no object on the client (its point's click creates it).
            if (_objects[i].AwaitsSummon) continue;
            // An object sent only from a flag on (FarrowTreeOfSoulsSummon's serialisation_start_flag): created when its
            // flag comes, for the flags the character has then.
            if (_objects[i].AppearFlag is { } appear)
            {
                if (!_questFlags.Contains(appear)) continue;
                if (added.Contains(appear))
                {
                    _objects[i] = _objects[i].ForFlags(_questFlags);
                    yield return InstanceProtocolPoe2.CreateObject(ServerObjectId(i), InstanceEntities.ObjectTypeHash(_objects[i].CreationPath), _objects[i].Blob());
                    continue;
                }
            }
            // Only quest flag rules move a state here; the others (a lit checkpoint's) keep the server's value. A
            // transition flag (wave 97: Renly to the forge with Met-Renly) creates the object again too.
            if (!_objects[i].FollowsQuestFlags) continue;
            var updated = _objects[i].ForFlags(_questFlags);
            if (updated.SharedStates!.SequenceEqual(_objects[i].SharedStates ?? []) && updated.TransitionState == _objects[i].TransitionState) continue;
            if (_objects[i].UpdatesInPlace(updated, added))
            {
                // The Tree of Souls' release (Poe2QuestTriggers.PlayedInPlace), an option's DirtyStateMachine() /
                // DirtyTransition() (Una's lute, her song, Leitis' portal): the client plays it from the change.
                foreach (var m in InPlaceUpdates(i, _objects[i], updated)) yield return m;
                _objects[i] = updated;
                continue;
            }
            _objects[i] = updated;
            // The NPC whose dialogue is open keeps its object until the dialogue ends.
            if (ServerObjectId(i) == _talkingTo) _staleObjects.Add(i);
            else
            {
                _staleObjects.Remove(i);
                foreach (var m in ObjectAgain(i)) yield return m;
            }
        }
    }

    private IEnumerable<byte[]> RefreshStaleObjects()
    {
        foreach (int i in _staleObjects.Where(i => ServerObjectId(i) != _talkingTo).ToList())
        {
            _staleObjects.Remove(i);
            foreach (var m in ObjectAgain(i)) yield return m;
        }
    }

    // A server object's quest flag change in place (S→C 0x2f9): its StateMachine's states (the layout of the creation
    // blob, as a checkpoint's) and its Transitionable's target state (u8, as an emerging monster's), each only when it
    // changed. The client runs the on_state_* and on_transition events.
    internal static IEnumerable<byte[]> InPlaceUpdates(uint objectId, ServerObjectPoe2 before, ServerObjectPoe2 after)
    {
        if (!(after.SharedStates ?? []).SequenceEqual(before.SharedStates ?? []) && after.ComponentIndex("StateMachine") is int machine and >= 0)
            yield return InstanceProgressionPoe2.ComponentUpdate(objectId, (byte)machine, after.StateMachineData());
        if (after.TransitionState != before.TransitionState && after.ComponentIndex("Transitionable") is int transitionable and >= 0)
            yield return InstanceProgressionPoe2.ComponentUpdate(objectId, (byte)transitionable, [after.TransitionState]);
    }

    private IEnumerable<byte[]> InPlaceUpdates(int i, ServerObjectPoe2 before, ServerObjectPoe2 after) =>
        InPlaceUpdates(ServerObjectId(i), before, after);

    private IEnumerable<byte[]> ObjectAgain(int i)
    {
        yield return InstanceProtocolPoe2.RemoveObject(ServerObjectId(i));
        yield return InstanceProtocolPoe2.CreateObject(ServerObjectId(i), InstanceEntities.ObjectTypeHash(_objects[i].CreationPath), _objects[i].Blob());
        // A new object has no GEAL variables: its links again (the fallen Hooded One's controller).
        foreach (var m in ObjectLinks(i)) yield return m;
    }

    // Activates the area's waypoint for the character: its list (saved through the callback) and the client's bitset
    // again (0x5a; the client plays the activation when the area's bit turns on). Nothing when it is active already or
    // the area has no waypoint.
    private IEnumerable<byte[]> ActivateWaypoint()
    {
        _waypointSettled = true;
        if (_area is null || _quests.WaypointBit(_area.Hash) is null || !_waypoints.Add(_area.Id)) yield break;
        _onWaypoints?.Invoke([.. _waypoints]);
        yield return WaypointsMessage();
    }

    // Walking up to the area's waypoint activates it, as PoE1's server does.
    private IEnumerable<byte[]> WaypointTick(double now)
    {
        if (_waypointSettled || _waypointObject < 0) yield break;
        var (x, y) = Walk.Cell(now);
        var w = _objects[_waypointObject];
        if (Math.Abs(w.GridX - x) > WaypointActivationReach || Math.Abs(w.GridY - y) > WaypointActivationReach) yield break;
        foreach (var m in ActivateWaypoint()) yield return m;
    }

    // C→S 0x5b: a pin of the World panel. As PoE1's server: the destination's waypoint must be activated (and not this
    // area's); then the change area (0x2f1) as for an exit, and the transfer arrives by the destination's waypoint.
    // Ctrl (PoE1's instance chooser) travels too.
    private IReadOnlyList<byte[]> Travel(InstanceWaypointsPoe2.Travel travel)
    {
        if (LeavingTo is not null || HubLocked(travel.AreaHash16)) return [];
        if (_quests.WaypointOf(travel.AreaHash16) is not { } destination || !_waypoints.Contains(destination.Id)
            || destination.Hash == _area?.Hash) return EndgameTravel(travel) ?? TownTravel(travel) ?? [];   // waves 105, 90
        (LeavingTo, LeavingAtWaypoint) = (destination.Hash, true);
        return [InstanceProtocolPoe2.ChangeArea(destination.Hash)];
    }
}
