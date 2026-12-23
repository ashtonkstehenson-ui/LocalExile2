using System.Collections.Concurrent;

namespace GameServer.Core.World;

/// <summary>
/// The characters' open town portals (PORTING-POE2.md, "Town portal"): one per character, opened by the HUD's
/// "Create a Portal to Town" (C→S 0xd0) or a Portal Scroll. It stands in the area it was opened in (that instance) and
/// leads to the act's town; the town shows a portal back beside one of its TownPortal markers. Kept in the Gateway's
/// memory, as PoE1's OpenPortals: a Gateway restart drops the client to the login anyway.
/// </summary>
public static class Poe2TownPortals
{
    /// <summary>An open portal: where it stands (<paramref name="Area"/> HASH16, <paramref name="Instance"/>, the cell) and
    /// the town it leads to.</summary>
    public sealed record Open(ushort Area, ulong Instance, int X, int Y, ushort Town)
    {
        public MapCast? FromMap { get; init; }
    }

    // Each cast is distinct, even when a second one opens at the same cell of the same run. A stale click
    // must not close its replacement via the record equality check in Close.
    public sealed class MapCast(Poe2Waystones.MapRun run)
    {
        public Poe2Waystones.MapRun Run { get; } = run;
    }

    static readonly ConcurrentDictionary<string, Open> ByCharacter = new(StringComparer.Ordinal);

    /// <summary>The character's open portal, or null.</summary>
    public static Open? Of(string? character) => character is null ? null : ByCharacter.GetValueOrDefault(character);

    /// <summary>Opens the character's portal, replacing the one there was.</summary>
    public static void Set(string character, Open portal) => ByCharacter[character] = portal;

    /// <summary>Closes the character's portal (taken back from town, or its instance is gone). With
    /// <paramref name="only"/>, only while it is still that portal. Returns whether this call closed one.</summary>
    public static bool Close(string? character, Open? only = null)
    {
        if (character is null) return false;
        return only is null ? ByCharacter.TryRemove(character, out _) : ByCharacter.TryRemove(new KeyValuePair<string, Open>(character, only));
    }

    /// <summary>The town a portal opened in <paramref name="area"/> leads to: the town of the area's act (WorldAreas Act;
    /// Act 1's Clearfell Encampment, the endgame's Ziggurat Refuge), the one the character has a waypoint in first when
    /// the act has several; null in a town or where no town of the act is served.</summary>
    public static Poe2Areas.Area? TownFor(Poe2Areas.Area? area, IReadOnlySet<string>? waypoints = null)
    {
        if (area is null || area.Town) return null;
        var towns = Poe2Areas.Act1.Concat(Poe2Areas.LaterActs).Concat(Poe2Areas.EndgameAreas)
            .Where(a => a.Town && a.Act == area.Act).ToList();
        return towns.FirstOrDefault(t => waypoints?.Contains(t.Id) == true) ?? towns.FirstOrDefault();
    }

    /// <summary>The town's portal markers (<c>Metadata/MiscellaneousObjects/TownPortal</c>, server only: the camp's
    /// town_1.arm places 6 round the waypoint, the hub's town.arm 6 more), where the portals back stand.</summary>
    public const string MarkerType = "Metadata/MiscellaneousObjects/TownPortal";

    /// <summary>Where the portal back stands in a town: its first TownPortal marker (cell and rotation), null without one.</summary>
    public static (int X, int Y, float Rotation)? Spot(IReadOnlyList<Poe2Areas.PlacedObject> objects) =>
        objects.FirstOrDefault(o => o.Type == MarkerType) is { } m ? (m.X, m.Y, m.Rotation) : null;

    /// <summary>A walkable cell at <paramref name="at"/> or the nearest one within 10 cells (a portal's cell is walkable
    /// ground, object_size 1, not blocking); <paramref name="at"/> itself without a walk map.</summary>
    public static (int X, int Y) Beside((int X, int Y) at, Func<int, int, bool>? walkable)
    {
        if (walkable is null || walkable(at.X, at.Y)) return at;
        for (int r = 1; r <= 10; r++)
            for (int dy = -r; dy <= r; dy++)
                for (int dx = -r; dx <= r; dx++)
                    if (Math.Max(Math.Abs(dx), Math.Abs(dy)) == r && walkable(at.X + dx, at.Y + dy)) return (at.X + dx, at.Y + dy);
        return at;
    }
}
