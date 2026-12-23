using GameServer.Core.Protocol.Instance;
using static GameServer.Core.Protocol.Instance.InstanceSessionPoe2;

namespace GameServer.Core.World;

/// <summary>The actual roll that will be served through the portals. The Gateway also retains its generated layout.</summary>
public record Poe2MapEncounter(byte[] Cells, int Width, int Height, (int X, int Y) Spawn, IReadOnlyList<Poe2Monster> Monsters)
{
    // Activation and kill credit must agree on every target. Dormant adds and dead entries cannot start an objective.
    internal static (MapObjective Kind, HashSet<int> Targets) ObjectiveFor(string area, IReadOnlyList<Poe2Monster> monsters)
    {
        if (Poe2Endgame.Rules is not { } rules) return (MapObjective.None, []);
        var bosses = rules.BossesOf(area);
        HashSet<int> named = [], rares = [];
        for (int i = 0; i < monsters.Count; i++)
        {
            var m = monsters[i];
            if (m.Dormant || m.Object.Life == 0) continue;
            if (bosses.Contains(m.VarietyId, StringComparer.OrdinalIgnoreCase)) named.Add(i);
            else if ((m.Rolled?.Rarity ?? m.Object.Rarity) is MonsterRarity.Rare or MonsterRarity.Unique) rares.Add(i);
        }
        return named.Count > 0 ? (MapObjective.MapBoss, named)
            : rares.Count > 0 ? (MapObjective.RareMonsters, rares) : (MapObjective.None, []);
    }

    /// <summary>Check every required target against the entry's connected walk grid before charging for the run.</summary>
    internal string? Failure(string area)
    {
        if (Width <= 0 || Height <= 0 || (long)Width * Height != Cells.Length) return "no usable map layout";
        var walkable = Walkable(Cells, Width, Height);
        if (!walkable(Spawn.X, Spawn.Y)) return "no walkable map entrance";
        var (_, targets) = ObjectiveFor(area, Monsters);
        if (targets.Count == 0) return "no map boss or rare monster was placed";

        // The movement search covers a small local window. Check connectivity once across the entire map instead.
        var reached = new bool[Cells.Length];
        var frontier = new Queue<int>();
        void Visit(int x, int y)
        {
            if (!walkable(x, y)) return;
            int cell = y * Width + x;
            if (reached[cell]) return;
            reached[cell] = true;
            frontier.Enqueue(cell);
        }
        Visit(Spawn.X, Spawn.Y);
        while (frontier.TryDequeue(out int next))
        {
            int x = next % Width, y = next / Width;
            Visit(x + 1, y);
            Visit(x - 1, y);
            Visit(x, y + 1);
            Visit(x, y - 1);
        }
        foreach (int i in targets)
        {
            var m = Monsters[i].Object;
            if (!walkable(m.GridX, m.GridY) || !reached[m.GridY * Width + m.GridX])
                return "a required monster is cut off from the entrance";
        }
        return null;
    }
}
