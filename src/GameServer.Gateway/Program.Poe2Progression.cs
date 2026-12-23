using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;

// PoE2 progression rules (wave 107, Game_POE2_PROGRESSION_RULES=1): the area instance keeps its monsters across entries
// (Poe2InstanceMonsters), so a monster killed stays dead until the instance expires. The death penalty and the level 95+
// penalty are the session's (InstanceSessionPoe2.Experience.cs).
partial class Program
{
    static readonly Poe2InstanceMonsters Poe2InstanceMemory = new();

    /// <summary>The instance's monsters for this entry: rolled by <paramref name="roll"/> each time with the rules off;
    /// with them on, the instance's kept list without the ones killed (rolled on its first entry). The visit is null
    /// with the rules off, except that a prepared waystone encounter must preserve its kills across portals.</summary>
    static (IReadOnlyList<Poe2Monster> Monsters, Poe2InstanceMonsters.Visit? Visit) Poe2InstanceMonstersFor(string remote, string key,
        Func<IReadOnlyList<Poe2Monster>> roll, bool keepForMap = false)
    {
        if (!keepForMap && !Poe2ProgressionRules.Enabled) return (roll(), null);
        var visit = Poe2InstanceMemory.Enter(key, roll);
        if (!visit.Rolled)
            Console.WriteLine($"[gateway] {remote} instance {key}: {visit.Monsters.Count} monsters left, {Poe2InstanceMemory.Killed(key)} killed before");
        return (visit.Monsters, visit);
    }

    /// <summary>The connection leaves the instance: the monsters it killed stay dead in it.</summary>
    static void Poe2LeaveInstance(Poe2InstanceMonsters.Visit? visit, InstanceSessionPoe2 session)
    {
        if (visit is null) return;
        Poe2InstanceMemory.Leave(visit, i => session.MonsterLife(i) <= 0);
    }
}
