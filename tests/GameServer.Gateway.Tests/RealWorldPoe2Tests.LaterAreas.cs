using GameServer.Core.Protocol.Instance;
using GameServer.Core.World;
using GameServer.Data.Terrain.Generation;

namespace GameServer.Gateway.Tests;

public sealed partial class RealWorldPoe2Tests
{
    // Opt in with LE2_STAGE, Game_POE2_BUNDLES and LE2_LATER_SEEDS=1,2.
    // Use --filter FullyQualifiedName~Audit_later_areas --logger "console;verbosity=detailed".
    // Optional LE2_LATER_AREAS is a comma-separated subset for repeating individual failures.
    sealed class LaterAuditFactAttribute : FactAttribute
    {
        public LaterAuditFactAttribute() => Skip = SkipReason ??
            (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("LE2_LATER_SEEDS"))
                ? "Set LE2_LATER_SEEDS to opt into the serial later-area generation audit." : null);
    }

    [LaterAuditFact]
    public async Task Audit_later_areas_and_rescue_destinations()
    {
        using var manifest = OpenStage(out string stage);
        Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("Game_POE2_SPAWN")), "Unset Game_POE2_SPAWN for default arrivals.");
        Assert.True(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("Game_POE2_ARRIVE")), "Unset Game_POE2_ARRIVE for default arrivals.");
        static string[] Filter(string name) => (Environment.GetEnvironmentVariable(name) ?? "")
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var seeds = Filter("LE2_LATER_SEEDS").Select(uint.Parse).Distinct().ToArray();
        Assert.InRange(seeds.Length, 1, 8);
        var requested = Filter("LE2_LATER_AREAS").ToHashSet(StringComparer.Ordinal);
        bool allAreas = requested.Count == 0;
        var previous = (Areas: Poe2Areas.LaterActs.ToArray(), Poe2Travel.Current, Poe2Travel.Enabled);
        const string player = "LaterAreaAudit";
        const uint ticket = 0x714c0000;
        Assert.False(Poe2Areas.CameFrom.ContainsKey(ticket));
        Assert.False(Poe2Travel.Parked.ContainsKey(player));
        try
        {
            output.WriteLine(Program.UsePoe2LaterActs(bundles.Read));
            var worldAreas = bundles.Read("Data/Balance/WorldAreas.datc64") ?? bundles.Read("Data/WorldAreas.datc64");
            Assert.NotNull(worldAreas);
            var table = Poe2Campaign.WorldAreas(worldAreas);
            foreach (var id in new[] { "G2_7", "G3_12", "P3_1" })
            {
                var row = table.FirstOrDefault(a => a.Id == id);
                output.WriteLine($"HISTORICAL {id} served={Poe2Areas.ById(id) is not null} " +
                    (row is null ? "absent" : $"topologies={row.Topologies} campaign={Poe2Campaign.IsLaterCampaign(row)}"));
            }
            var areas = Poe2Areas.LaterActs.Where(a => allAreas || requested.Contains(a.Id))
                .OrderBy(a => a.Id, StringComparer.Ordinal).ToArray();
            Assert.Empty(requested.Except(areas.Select(a => a.Id)));
            Assert.NotEmpty(areas);
            var levels = Levels(stage);
            var rows = new Dictionary<(string Id, uint Seed), AreaAudit>();
            foreach (var area in areas)
                foreach (uint seed in seeds.Concat(seeds.Select(s => Poe2Areas.CampaignSeed(area.Hash, s))).Distinct())
                {
                    // Serial access to the shared terrain cache. Abort the audit if a generator hangs.
                    var layout = await levels.Load(area.Id, seed).WaitAsync(TimeSpan.FromSeconds(60));
                    Assert.NotEqual("capture", layout.Source);
                    Poe2Travel.Parked.TryRemove(player, out _);
                    var row = Inspect(area, layout, seed, player, ticket);
                    output.WriteLine($"AUDIT {seed} {area.Id} {row.Status} gates={row.Reachable}/{row.Gates} rescue={row.Rescue ?? "-"}");
                    rows.Add((area.Id, seed), row);
                }
            // Auth can replace a problematic configured seed before it reaches the Gateway.
            // Show both the generator's raw outcome and what an actual campaign ticket requests.
            foreach (uint seed in seeds)
            {
                var raw = areas.Select(a => rows[(a.Id, seed)]).ToArray();
                var campaign = areas.Select(a => rows[(a.Id, Poe2Areas.CampaignSeed(a.Hash, seed))]).ToArray();
                foreach (var area in areas.Where(a => Poe2Areas.CampaignSeed(a.Hash, seed) != seed))
                    output.WriteLine($"OVERRIDE {area.Id} configured={seed} effective={Poe2Areas.CampaignSeed(area.Hash, seed)}");
                Summary("raw", seed, raw);
                Summary("campaign", seed, campaign);
                if (allAreas) Assert.Contains(campaign, r => r.Walkable);
            }
        }
        finally
        {
            Poe2Travel.Parked.TryRemove(player, out _);
            Poe2Areas.ServeLaterActs(previous.Areas);
            Poe2Travel.Current = previous.Current;
            Poe2Travel.Enabled = previous.Enabled;
        }
    }

    void Summary(string mode, uint seed, AreaAudit[] results)
    {
        string counts = string.Join(" ", results.GroupBy(r => r.Status).Select(g => $"{g.Key}={g.Count()}"));
        output.WriteLine($"SUMMARY {mode} {seed} attempted={results.Length} walkable={results.Count(r => r.Walkable)} " +
            $"with-reachable-gate={results.Count(r => r.Reachable > 0)} {counts}");
    }

    internal sealed record AreaAudit(string Status, bool Walkable, int Reachable, int Gates, string? Rescue);

    // Default login with no previous transfer, quest progress or parked stop. Count cardinal paths on
    // the generated terrain only. Boats, town-panel travel, scripts and in-area stairs are not gates.
    internal static AreaAudit Inspect(Poe2Areas.Area area, ServerLevelsPoe2.AreaData layout, uint seed, string player, uint ticket)
    {
        var rescue = Program.Poe2LaterRescue("audit", area.Hash, layout);
        if (layout.Source == "none")
        {
            Assert.NotNull(rescue);
            Assert.NotEqual(area.Hash, rescue.Value);
            var town = Poe2Areas.ByHash(rescue.Value);
            Assert.NotNull(town);
            Assert.True(town.Town, $"{area.Id} has no town rescue");
            return new("missing-terrain", false, 0, 0, town.Id);
        }
        Assert.Null(rescue);
        Assert.Equal("generated", layout.Source);
        if (layout.Walkable is not { } walk || layout.Cells is null || !layout.Cells.Any(c => c != 0))
            return new("empty-terrain", false, 0, 0, null);
        var (exits, objects) = Program.Poe2Layout("audit", area.Hash, seed, layout);
        exits = Program.Poe2CaravanExits("audit", ticket, player, area.Hash, objects, exits);
        var spawn = Program.Poe2Spawn("audit", ticket, area.Hash, exits, objects, walk, layout.Points);
        var gates = exits.Where(e => e.InAreaTarget is null && e.DestinationHash16 != area.Hash).ToArray();
        if (!walk(spawn.X, spawn.Y) || !(walk(spawn.X + 1, spawn.Y) || walk(spawn.X - 1, spawn.Y)
            || walk(spawn.X, spawn.Y + 1) || walk(spawn.X, spawn.Y - 1)))
            return new("unreachable-arrival", false, 0, gates.Length, null);
        if (gates.Length == 0) return new("no-exit", true, 0, 0, null);
        var paths = new Routes(layout, spawn, [], []);
        int reachable = gates.Count(g => paths.CanReachGate(g, walk));
        return new(reachable == 0 ? "disconnected" : reachable < gates.Length ? "partial" : "connected",
            true, reachable, gates.Length, null);
    }
}
