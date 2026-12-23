using System.Reflection;
using GameServer.Core.World;

// Separate process so the Gateway uses a private stage, without changing the cwd of a test runner.
// Only invoke the table loaders and map preparation. Never start the network host or access a save.
if (args.Length == 0 || args.Any(s => !uint.TryParse(s, out _)))
    throw new ArgumentException("Pass one or more unsigned Atlas seeds.");
foreach (var path in new[] { Poe2Monsters.DefaultPath, Poe2MonsterPacks.DefaultPath, "Tools/ooz/ooz_worker.mjs" })
    if (!File.Exists(path)) throw new FileNotFoundException("Missing private stage or decoder", path);

var gateway = Assembly.Load("GameServer.Gateway").GetType("Program", true)!;
T Method<T>(string name) where T : Delegate =>
    (gateway.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic)
        ?? throw new MissingMethodException(gateway.FullName, name)).CreateDelegate<T>();
Method<Action>("StartPoe2LaterActs")();
Method<Action>("StartPoe2Endgame")();
var prepare = Method<Func<string, Poe2Endgame.OpenMap, Poe2MapEncounter?>>("PreparePoe2Map");
if (!Poe2Endgame.Enabled || Poe2Endgame.OpenToAll)
    throw new InvalidOperationException("Enable the endgame without the open-to-all override.");

int attempted = 0, prepared = 0, entries = 0;
var run = Poe2Waystones.Run(1, [], Poe2Endgame.Tiers);
var refused = new List<(string Character, int Node, string Area)>();
bool Check(string character, int node, string area, int retry)
{
    var previous = Poe2Endgame.OpenOf(character);
    var (map, why) = Poe2Endgame.Activate(character, node, run, m => prepare("probe", m));
    Console.WriteLine($"NODE {character} {node} {area} retry={retry} result={why ?? "ready"}");
    if (map is null)
    {
        if (!ReferenceEquals(previous, Poe2Endgame.OpenOf(character)))
            throw new InvalidOperationException("A refused attempt replaced the previous run.");
        return false;
    }
    if (map.Node != node || map.Area != area || map.Encounter is null || map.Instance != 0)
        throw new InvalidOperationException("The recorded map differs from the request.");
    ulong instance = (ulong)prepared + 1;
    for (int left = Poe2Endgame.Portals; left > 0; left--)
    {
        var portal = Poe2Endgame.TakePortal(character, map.Run);
        if (portal is null || portal.PortalsLeft != left || !ReferenceEquals(portal.Encounter, map.Encounter)
            || portal.Instance != (left == Poe2Endgame.Portals ? 0UL : instance)
            || Poe2Endgame.Entered(character, map.Hash, map.Seed, instance)?.PortalsLeft != left - 1)
            throw new InvalidOperationException("Portal count, instance or encounter changed unexpectedly.");
        entries++;
    }
    if (Poe2Endgame.TakePortal(character, map.Run) is not null || Poe2Endgame.StateOf(character)!.IsCompleted(node))
        throw new InvalidOperationException("Portal exhaustion allowed another entry or granted completion.");
    prepared++;
    return true;
}

// Finish all first attempts before retries, so refusals cannot shift the other initial map seeds.
foreach (uint seed in args.Select(uint.Parse).Distinct())
{
    string character = $"Probe-{seed}";
    var state = Poe2Endgame.StateOf(character, new(seed, []))!;
    var nodes = state.Runnable.ToArray();
    if (nodes.Length == 0) throw new InvalidOperationException($"No initial nodes for Atlas {seed}.");
    foreach (var node in nodes)
    {
        attempted++;
        if (!Check(character, node.Id, node.Area, 0))
            refused.Add((character, node.Id, node.Area));
    }
}
Console.WriteLine($"FIRST prepared={prepared}/{attempted}");
foreach (var (character, node, area) in refused)
    for (int retry = 1; retry <= 3; retry++)
        if (Check(character, node, area, retry)) break;
Console.WriteLine($"TOTAL prepared={prepared}/{attempted} simulated portal entries={entries} seventh entries refused={prepared}");
Console.WriteLine("No campaign unlock, combat, client or persistent character was exercised.");
return attempted == prepared ? 0 : 2;
