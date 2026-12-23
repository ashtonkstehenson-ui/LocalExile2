using GameServer.Core.Accounts;
using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Data.Terrain.Generation;

// The PoE2 endgame (PORTING-POE2.md, wave 105): env Game_POE2_ENDGAME=1 serves The Ziggurat Refuge and the endgame maps
// (Poe2EndgameData from the game's WorldAreas, EndgameMaps, EndgameMapLocations, EndgameMapBiomes and MapTiers), each
// character's Atlas (Poe2Atlas, saved with "set_atlas"), the waystone runs and the map objectives (Poe2Endgame,
// InstanceSessionPoe2.Endgame.cs). Off by default: none of it has been seen live. Game_POE2_ENDGAME_OPEN=1 opens the hub to
// any character (a test aid; otherwise the campaign's flags open it).
partial class Program
{
    internal static readonly bool Poe2EndgameOn = Environment.GetEnvironmentVariable("Game_POE2_ENDGAME") == "1";

    static void StartPoe2Endgame()
    {
        if (!Poe2EndgameOn) return;
        try { Console.WriteLine($"[gateway] {UsePoe2Endgame(ServerLevelsPoe2.ReadGameFile)}"); }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException
                                   or System.ComponentModel.Win32Exception)
        {
            Console.WriteLine($"[gateway] Game_POE2_ENDGAME: the game's tables could not be read ({e.GetType().Name}: {e.Message.Split('\n')[0]}); no endgame");
        }
    }

    /// <summary>Serves the endgame read through <paramref name="read"/>; the line logged.</summary>
    internal static string UsePoe2Endgame(Func<string, byte[]?> read)
    {
        if (Poe2EndgameData.Load(read) is not { } endgame) return "Game_POE2_ENDGAME: no WorldAreas or EndgameMaps in the game files; no endgame";
        Poe2Areas.ServeEndgame(endgame.Areas);
        (Poe2Endgame.Rules, Poe2Endgame.Tiers, Poe2Endgame.Enabled) = (endgame.Rules, endgame.Tiers, true);
        Poe2Endgame.OpenToAll = Environment.GetEnvironmentVariable("Game_POE2_ENDGAME_OPEN") == "1";
        var layout = Poe2Endgame.LayoutOf(1);
        return $"Game_POE2_ENDGAME: hub {endgame.Rules.Hub}, {endgame.Areas.Count} endgame areas served, {endgame.Rules.Maps.Count} maps on " +
               $"{endgame.Rules.Biomes.Count} biomes ({string.Join(", ", endgame.Rules.Biomes)}); an Atlas has {layout?.Nodes.Count} nodes" +
               (Poe2Endgame.OpenToAll ? "; the hub is open to every character (Game_POE2_ENDGAME_OPEN)" : "");
    }

    /// <summary>The character's Atlas is loaded (its save, else a new one), and in the area of its open map the map's
    /// waystone run, the instance noted for the other portals; null elsewhere or with the endgame off.</summary>
    internal static Poe2Waystones.MapRun? Poe2EndgameRun(string remote, string character, SavedAtlasPoe2? saved, ushort hash, ulong instance)
    {
        if (!Poe2Endgame.Enabled) return null;
        var state = Poe2Endgame.StateOf(character, saved);
        if (Poe2Endgame.RunIn(character, hash) is not { } map) return null;
        Poe2Endgame.Entered(character, hash, instance);
        Console.WriteLine($"[gateway] {remote} endgame: {character} in node {map.Node} {map.Area} (instance {instance}), {map.Run.Describe()}; " +
                          $"{map.PortalsLeft} portals left, Atlas seed {state?.Seed}");
        return map.Run;
    }

    // Keep the accepted layout and roll together on the open map. Neither eviction from the level cache nor a second
    // random pack roll can turn a paid run into a map with no targets.
    internal sealed record PreparedMap(ServerLevelsPoe2.AreaData Layout, (int X, int Y) Entry, IReadOnlyList<Poe2Monster> Roll)
        : Poe2MapEncounter(Layout.Cells!, Layout.Width, Layout.Height, Entry, Roll);

    internal static PreparedMap? PreparedFor(string character, ushort hash, uint seed, ulong instance) =>
        Poe2Endgame.RunIn(character, hash) is { Encounter: PreparedMap prepared } map &&
            map.Seed == seed && (map.Instance == 0 || map.Instance == instance) ? prepared : null;

    static Poe2MapEncounter? PreparePoe2Map(string remote, Poe2Endgame.OpenMap map)
    {
        if (Poe2TourState.Value is not null) return null; // no monsters during a capture tour
        try
        {
            var layout = LoadPoe2Layout(map.Area, map.Seed).GetAwaiter().GetResult();
            if (layout.Source == "none" || layout.Cells is null || layout.Objects is null ||
                layout.Width <= 0 || layout.Height <= 0 || (long)layout.Width * layout.Height != layout.Cells.Length) return null;
            var (exits, objects) = Poe2Layout(remote, map.Hash, map.Seed, layout);
            var walkable = layout.Walkable!;
            var arrival = Poe2Areas.Arrival(Poe2Endgame.Hub!.Hash, exits, objects, walkable)
                ?? Poe2Travel.FallbackArrival(objects, exits, walkable);
            if (arrival is not { } spawn || !walkable(spawn.X, spawn.Y)) return null;
            var monsters = Poe2AreaMonsters(remote, map.Hash, map.Seed, objects, layout,
                [spawn, .. exits.Select(e => (e.GridX, e.GridY))], $"new-map|{map.Seed}", map.Run);
            return new PreparedMap(layout, spawn, monsters);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or InvalidDataException or UnauthorizedAccessException
                                   or System.ComponentModel.Win32Exception or ArgumentException or OverflowException
                                   or IndexOutOfRangeException or System.Text.Json.JsonException)
        {
            Console.WriteLine($"[gateway] {remote} could not prepare {map.Area} seed {map.Seed}: {e.GetType().Name}");
            return null;
        }
    }

    /// <summary>An endgame map the server could not generate sends the player back to the hub at once (wave 91 left 11 of
    /// the 154 maps failing); null elsewhere.</summary>
    internal static ushort? Poe2EndgameRescue(string remote, ushort hash, ServerLevelsPoe2.AreaData layout)
    {
        if (!Poe2Endgame.Enabled || layout.Source != "none" || Poe2Endgame.Hub is not { } hub || hub.Hash == hash
            || !Poe2Areas.EndgameAreas.Any(a => a.Hash == hash)) return null;
        Console.WriteLine($"[gateway] {remote} {Poe2AreaId(hash)} was not generated: back to {hub.Id}");
        return hub.Hash;
    }

    // The character's Atlas goes to Auth ("set_atlas") after each completed node.
    static async Task SavePoe2Atlas(string remote, uint ticket, SavedAtlasPoe2 atlas)
    {
        var saved = await InstanceControl.CallAsync(new ControlRequest { Op = "set_atlas", Ticket = ticket, Atlas = atlas });
        Console.WriteLine(saved.Ok ? $"[gateway] {remote} atlas saved ({atlas.Completed.Count} nodes completed)"
            : $"[gateway] {remote} atlas not saved: {saved.Error ?? "no answer"}");
    }
}
