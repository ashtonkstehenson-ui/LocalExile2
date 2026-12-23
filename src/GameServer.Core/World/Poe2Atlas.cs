namespace GameServer.Core.World;

/// <summary>
/// The PoE2 endgame Atlas as the server keeps it (PORTING-POE2.md wave 105, Game_POE2_ENDGAME=1): a node layout made from
/// the game's tables, and each character's progress on it (the nodes completed; the revealed ones follow from them).
/// <para>What comes from the client's data (Data/Balance, build 26744644):</para>
/// <list type="bullet">
/// <item>EndgameMaps row 0 is the hub, G_Endgame_Town "The Ziggurat Refuge": the Atlas's start node.</item>
/// <item>EndgameMapLocations: which maps a biome holds, at what weight (Biomes and the i32 list beside them; a weight of 0
/// never spawns: the citadels, the quest maps).</item>
/// <item>EndgameMapBiomes: the biomes; the five land ones (a WorldArea and no BossWorldArea: Mountain, Grass, Forest,
/// Swamp, Desert) fill the layout here.</item>
/// </list>
/// <para>What is ours: the client builds its Atlas itself in blocks (WorldMapEndgamePage::CreateBlockUIElements,
/// Endgame::MapCellBlockKey, Terrain::Endgame::Generation::BiomeEdgesCache; EndgameMapConstants' CityRadius,
/// TowerMinRadius, HiddenMapChance ...) and its generator is not decoded. The layout here is a hexagonal grid around the
/// hub, biomes in patches, maps drawn by the biome's weights, each node linked to its grid neighbours. Its node ids and
/// cells are the server's, not the client's Location pairs.</para>
/// </summary>
public static class Poe2Atlas
{
    /// <summary>A map a biome can hold: the area (WorldAreas Id) and its weight there.</summary>
    public sealed record MapChoice(string Area, IReadOnlyDictionary<string, int> Weights);

    /// <param name="Hub">The start node's area (G_Endgame_Town).</param>
    /// <param name="Biomes">The biomes the layout uses (EndgameMapBiomes Ids).</param>
    /// <param name="Maps">The maps and their weight per biome (EndgameMapLocations).</param>
    /// <param name="Bosses">Each map area's bosses (WorldAreas Bosses, MonsterVarieties Ids): the map boss objective; a map
    /// without one has the rare monsters objective (EndgameMapObjectives rows 0 MapBoss and 3 RareMonsters).</param>
    public sealed record Rules(string Hub, IReadOnlyList<string> Biomes, IReadOnlyList<MapChoice> Maps,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Bosses)
    {
        public IReadOnlyList<string> BossesOf(string area) => Bosses.GetValueOrDefault(area) ?? [];
    }

    /// <summary>One Atlas node: its id (0 is the hub), its cell on the server's hexagonal grid (axial q, r), its map
    /// area, its biome and the nodes it links to.</summary>
    public sealed record Node(int Id, int Q, int R, string Area, string Biome, IReadOnlyList<int> Links);

    /// <summary>A generated layout: the nodes by id, made from <see cref="Seed"/>.</summary>
    public sealed record Layout(uint Seed, IReadOnlyList<Node> Nodes)
    {
        public Node? At(int id) => id >= 0 && id < Nodes.Count ? Nodes[id] : null;
    }

    /// <summary>The default number of rings around the hub (3 · r · (r + 1) + 1 cells: 331 for 10).</summary>
    public const int DefaultRings = 10;

    static readonly (int Q, int R)[] Directions = [(1, 0), (1, -1), (0, -1), (-1, 0), (-1, 1), (0, 1)];

    /// <summary>The hexagonal distance between two axial cells.</summary>
    public static int Distance(int q1, int r1, int q2, int r2) =>
        (Math.Abs(q1 - q2) + Math.Abs(q1 + r1 - q2 - r2) + Math.Abs(r1 - r2)) / 2;

    /// <summary>Makes the layout of <paramref name="seed"/>: every cell within <paramref name="rings"/> of the hub, a
    /// few left empty (one in eight, never next to the hub), biomes grown from a handful of seeds, each cell's map drawn
    /// by its biome's weights; cells are linked to their grid neighbours. The same seed and rules give the same layout.</summary>
    public static Layout Generate(Rules rules, uint seed, int rings = DefaultRings)
    {
        var random = new Random(unchecked((int)seed));
        var cells = new List<(int Q, int R)> { (0, 0) };
        // A missing or empty selection table cannot supply any ring. Never offer copies of the hub as map runs.
        if (!rules.Maps.Any(m => m.Area != rules.Hub && m.Weights.Values.Any(w => w > 0))) rings = 0;
        for (int ring = 1; ring <= rings; ring++)
        {
            // Walk the ring: start ring steps in direction 4, then ring steps in each direction.
            (int q, int r) = (Directions[4].Q * ring, Directions[4].R * ring);
            for (int side = 0; side < 6; side++)
                for (int step = 0; step < ring; step++)
                {
                    cells.Add((q, r));
                    (q, r) = (q + Directions[side].Q, r + Directions[side].R);
                }
        }
        // Holes: the Atlas is not a full grid. The hub's ring stays whole, so the hub always has neighbours.
        var kept = cells.Where(c => Distance(c.Q, c.R, 0, 0) <= 1 || random.Next(8) != 0).ToList();
        var biomes = rules.Biomes.Count == 0 ? ["Grass"] : rules.Biomes;
        // Biome seeds: one per biome per 40 cells, the nearest seed's biome wins.
        int seedCount = Math.Max(biomes.Count, kept.Count * biomes.Count / 40);
        var seeds = Enumerable.Range(0, seedCount)
            .Select(i => (Cell: kept[random.Next(kept.Count)], Biome: biomes[i % biomes.Count])).ToList();
        var index = kept.Select((c, i) => (c, i)).ToDictionary(t => t.c, t => t.i);
        var nodes = new List<Node>();
        for (int i = 0; i < kept.Count; i++)
        {
            var (q, r) = kept[i];
            string biome = seeds.MinBy(s => (Distance(q, r, s.Cell.Q, s.Cell.R), s.Biome, s.Cell.Q, s.Cell.R)).Biome;
            string area = i == 0 ? rules.Hub : Pick(rules, biome, random) ?? rules.Hub;
            var links = Directions.Select(d => (q + d.Q, r + d.R)).Where(index.ContainsKey).Select(c => index[c]).Order().ToList();
            nodes.Add(new Node(i, q, r, area, biome, links));
        }
        return new Layout(seed, nodes);
    }

    // A map of the biome by its weight (the hub never, nor a map of weight 0); null when the biome holds none.
    static string? Pick(Rules rules, string biome, Random random)
    {
        var choices = rules.Maps.Where(m => m.Area != rules.Hub && m.Weights.GetValueOrDefault(biome) > 0).ToList();
        if (choices.Count == 0) choices = [.. rules.Maps.Where(m => m.Area != rules.Hub && m.Weights.Values.Any(w => w > 0))];
        if (choices.Count == 0) return null;
        int total = choices.Sum(m => Math.Max(1, m.Weights.GetValueOrDefault(biome)));
        int roll = random.Next(total);
        foreach (var m in choices)
        {
            roll -= Math.Max(1, m.Weights.GetValueOrDefault(biome));
            if (roll < 0) return m.Area;
        }
        return choices[^1].Area;
    }

    /// <summary>A character's progress: the layout's seed and the nodes completed (the hub always is). A node is
    /// revealed when it links to a completed one; only a revealed node that is not completed can be run.</summary>
    public sealed class State
    {
        public State(Layout layout, IEnumerable<int>? completed = null)
        {
            Layout = layout;
            _completed.Add(0);
            foreach (int id in completed ?? []) if (layout.At(id) is not null) _completed.Add(id);
        }

        readonly SortedSet<int> _completed = [];
        internal object Gate { get; } = new();

        public Layout Layout { get; }
        public uint Seed => Layout.Seed;
        public IReadOnlyCollection<int> Completed { get { lock (Gate) return [.. _completed]; } }

        /// <summary>Merge a newer save without discarding any unacknowledged local completions.</summary>
        public bool Reconcile(uint seed, IEnumerable<int> completed)
        {
            if (seed != Seed) return false;
            lock (Gate)
                foreach (int id in completed) if (Layout.At(id) is not null) _completed.Add(id);
            return true;
        }

        public bool IsCompleted(int id) { lock (Gate) return _completed.Contains(id); }
        public bool IsRevealed(int id) { lock (Gate) return Visible(id); }
        bool Visible(int id) =>
            Layout.At(id) is { } n && (_completed.Contains(id) || n.Links.Any(_completed.Contains));

        /// <summary>The revealed nodes not yet completed: the ones a waystone can run.</summary>
        public IReadOnlyList<Node> Runnable { get { lock (Gate) return [.. Layout.Nodes.Where(n => !_completed.Contains(n.Id) && Visible(n.Id))]; } }

        public IReadOnlyList<Node> Revealed { get { lock (Gate) return [.. Layout.Nodes.Where(n => Visible(n.Id))]; } }

        public bool CanRun(int id) { lock (Gate) return !_completed.Contains(id) && Visible(id); }

        /// <summary>Completes a node (its map objective done): returns the nodes this reveals, or null when the node
        /// cannot be completed (unknown, hidden or done already).</summary>
        public IReadOnlyList<int>? Complete(int id)
        {
            lock (Gate)
            {
                if (!CanRun(id)) return null;
                var before = Layout.Nodes.Where(n => Visible(n.Id)).Select(n => n.Id).ToHashSet();
                _completed.Add(id);
                return [.. Layout.Nodes.Where(n => !before.Contains(n.Id) && Visible(n.Id)).Select(n => n.Id)];
            }
        }
    }

    /// <summary>A character's Atlas seed when the save has none: a stable hash of its name (FNV-1a), never 0.</summary>
    public static uint SeedFor(string character)
    {
        uint h = 2166136261;
        foreach (char c in character.ToLowerInvariant()) h = (h ^ c) * 16777619;
        return h == 0 ? 1 : h;
    }
}
