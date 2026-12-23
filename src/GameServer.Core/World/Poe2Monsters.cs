using System.Text.Json;
using GameServer.Core.Protocol.Instance;

namespace GameServer.Core.World;

/// <summary>
/// The PoE2 monster varieties the server can create (PORTING-POE2.md, wave 20): MonsterVarieties rows with their .ot
/// components, from data/poe2/monster-varieties.json, and the monsters an area's capture places.
/// </summary>
public static class Poe2Monsters
{
    /// <param name="Components">The variety's .ot components in deserialize order.</param>
    /// <param name="SharedStates">Its StateMachine's shared states, in .ot order.</param>
    /// <param name="LifeMultiplier">MonsterVarieties' multipliers of the level's base values, in percent; AttackSpeed is
    /// the attack time in ms, the distances and MaxAgroRange are in cells and MovementSpeed in cells per second, as PoE1's
    /// server reads them (wave 22).</param>
    /// <param name="DamageSpread">Its MonsterTypes DamageSpread, in percent either side.</param>
    /// <param name="ContactMs">When its swing reaches the target (ms into the attack: its melee trail's middle), 0 when
    /// not known.</param>
    /// <param name="AttackEffect">Its melee GrantedEffects row (its attack), and that effect's rows by level:
    /// [level, GrantedEffectsPerLevel row, GrantedEffectStatSetsPerLevel row, one GESSPL row per AdditionalStatSets
    /// entry] (wave 23).</param>
    /// <param name="AttackMinion">That effect has a GrantedEffects MinionType: its skill record carries the minion list.</param>
    /// <param name="Ranged">Its projectile skill, when it has one (wave 45).</param>
    /// <param name="ModelSizeMultiplier">MonsterVarieties ModelSizeMultiplier (percent, +0x74): the actor's scale, which the
    /// Monster component writes to the Positioned data (0x141da101e) and the melee range and swing offsets scale by
    /// (Poe2AnimationClock.MeleeRange). 100 when the file predates it.</param>
    public sealed record Variety(string Id, ushort Row, string[] Components, string[]? SharedStates = null,
        string? Name = null, int LifeMultiplier = 100, int DamageMultiplier = 100, int ExperienceMultiplier = 100,
        int AttackSpeed = 0, int MinimumAttackDistance = 0, int MaximumAttackDistance = 0, int MovementSpeed = 0,
        int ObjectSize = 0, int MaxAgroRange = 0, int DamageSpread = 20, int AttackEffect = -1, int[][]? AttackLevels = null,
        int ContactMs = 0, bool AttackMinion = false, RangedSkill? Ranged = null, int ModelSizeMultiplier = 100);

    /// <summary>A variety's monster projectile skill (ActiveSkills monster_projectile_*, wave 45), as
    /// monster_varieties.py writes it.</summary>
    /// <param name="Effect">Its GrantedEffects row; <paramref name="Levels"/> its rows by level, as AttackLevels.</param>
    /// <param name="Projectile">The Projectiles row its stat set's monster_projectile_variation names (through
    /// MonsterProjectileAttack / MonsterProjectileSpell), with that row's ProjectileSpeed (world units per second) and
    /// CollisionRadius.</param>
    /// <param name="ActionDistance">Its spell_maximum_action_distance_+% (the Vile Imp's sling: −40).</param>
    /// <param name="Minion">The effect has a MinionType.</param>
    /// <param name="ReleaseMs">When the shot leaves (ms into the attack: the "contact" event of the clip the client plays
    /// for the effect's Animation), 0 when not known.</param>
    /// <param name="UseTarget">The Projectiles row's UseTargetLocation (null in a file written before it).</param>
    public sealed record RangedSkill(int Effect, int[][] Levels, string Projectile, int Speed, int Radius,
        int ActionDistance = 0, bool Minion = false, int ReleaseMs = 0, bool? UseTarget = null);

    /// <summary>The projectile a ranged attack flies: its Projectiles Id, speed in cells per second and how near its line
    /// the target must be to be struck (cells: the row's CollisionRadius plus <see cref="ShotSlack"/>; the earlier test,
    /// <c>Game_POE2_MONSTER_PROJECTILE_FLIGHT=0</c>). <paramref name="Volley"/> is how the client fires and flies it
    /// (<see cref="Poe2MonsterVolley"/>: the count, the release, the fan, the range, the cell steps and the touch with the
    /// row's CollisionRadius); null for a shot whose row is not known (a boss script's own).</summary>
    public sealed record ShotProjectile(string Id, double CellsPerSecond, double Width, Poe2MonsterVolley? Volley = null);

    /// <summary>Cells added to a projectile's CollisionRadius for the player's body and the estimates' error (the
    /// player's Chaos Bolt needed 4 in all, live 2026-11-29).</summary>
    public const double ShotSlack = 1.5;

    /// <summary>The maximum action distance (cells) of a monster projectile skill before its
    /// spell_maximum_action_distance_+%: ours, not the game's (the monster AI files, .ais, are not in the client's
    /// bundles). The Vile Imp's sling, −40 %, throws from 30 cells.</summary>
    public const int BaseShotCells = 50;

    /// <summary>A monster's attack: its damage per hit, attack time, reach (cells), the skill rows its Actor gets, and
    /// when the swing reaches the target (ms into the attack; 0 when not known). A ranged attack (<paramref
    /// name="Projectile"/> set) has its range as the reach and the shot's release as the contact.</summary>
    /// <param name="Minion">Its GrantedEffects row has a MinionType (the record's minion list).</param>
    /// <param name="SkillId">The Actor's id of the skill (the melee is the first, a ranged attack the next).</param>
    public sealed record Attack(int MinimumDamage, int MaximumDamage, int AttackMs, int Reach, uint EffectsPerLevelRow,
        uint StatSetsPerLevelRow, int ContactMs = 0, IReadOnlyList<uint>? AdditionalStatSetRows = null, bool Minion = false,
        ShotProjectile? Projectile = null, uint SkillId = ActorSkillsPoe2.FirstSkillId);

    /// <summary>A playability scale on monster hit damage (percent), not a rule from the game: the client's own
    /// formula is not known yet (see <see cref="AttackOf"/>). Env Game_POE2_MONSTER_DAMAGE overrides it.</summary>
    public static int DamageScalePercent { get; set; } =
        int.TryParse(Environment.GetEnvironmentVariable("Game_POE2_MONSTER_DAMAGE"), out int percent) && percent > 0 ? percent : 50;

    /// <summary>The attack time of varieties without one.</summary>
    public const int DefaultAttackMs = 1500;

    /// <summary>
    /// A variety's attack at a level, or null without an attack effect or level stats: the level's Damage ×
    /// DamageMultiplier, spread ± DamageSpread. PoE1's server (and Path of Building) also multiply by the attack time in
    /// seconds; for PoE2 that gave a level 2 Rotting Guard 25–37 per hit against a 58-life Warrior, so it is left out
    /// until PoE2's rule is known. Without it the three Rotting Guards by Clearfell's camp still killed the Warrior in
    /// four seconds (10–15 each every 2.5 s, live 2026-11-04), so <see cref="DamageScalePercent"/> scales it too.
    /// The skill rows are those of the highest level not above the monster's.
    /// </summary>
    public static Attack? AttackOf(Variety v, LevelStats? level) =>
        HitOf(v, level, v.AttackLevels, Math.Max(1, v.MaximumAttackDistance), v.ContactMs) is { } a ? a with { Minion = v.AttackMinion } : null;

    /// <summary>
    /// A variety's ranged attack at a level, or null without a projectile skill or level stats: the same hit as its
    /// melee (no PoE2 rule for a monster projectile's damage is known), its attack time, the skill's rows, its range
    /// (<see cref="BaseShotCells"/> × (1 + spell_maximum_action_distance_+% / 100)) and its shot's release and
    /// projectile. Its skill id is the one after the melee's (the first when the variety has none).
    /// </summary>
    public static Attack? RangedOf(Variety v, LevelStats? level)
    {
        if (v.Ranged is not { } r) return null;
        int range = Math.Max(1, (int)Math.Round(BaseShotCells * (100 + r.ActionDistance) / 100.0));
        if (HitOf(v, level, r.Levels, range, r.ReleaseMs) is not { } a) return null;
        // The record of a monster without a kit carries no stat set (Poe2SkillRecordStats is the kits' and bosses'), so
        // its volley is the plain one: one projectile, the default fan, no contact flags.
        var projectile = new ShotProjectile(r.Projectile, r.Speed / InstanceSessionPoe2.UnitsPerCell, Math.Max(0, r.Radius) + ShotSlack,
            Poe2MonsterVolley.Of(null, null, null, r.Speed, r.Radius, r.UseTarget));
        uint id = v.AttackLevels is { Length: > 0 } && level is not null ? ActorSkillsPoe2.FirstSkillId + 1 : ActorSkillsPoe2.FirstSkillId;
        return a with { Minion = r.Minion, Projectile = projectile, SkillId = id };
    }

    private static Attack? HitOf(Variety v, LevelStats? level, int[][]? rows, int reach, int contactMs)
    {
        if (level is null || rows is not { Length: > 0 }) return null;
        var row = rows.Where(r => r[0] <= level.Level).DefaultIfEmpty(rows[0]).MaxBy(r => r[0])!;
        double damage = level.Damage * v.DamageMultiplier / 100.0 * DamageScalePercent / 100.0, spread = v.DamageSpread / 100.0;
        int min = Math.Max(1, (int)Math.Round(damage * (1 - spread))), max = Math.Max(min, (int)Math.Round(damage * (1 + spread)));
        int attackMs = v.AttackSpeed > 0 ? v.AttackSpeed : DefaultAttackMs;
        return new(min, max, attackMs, reach, (uint)row[1], (uint)Math.Max(0, row[2]),
            contactMs > 0 && contactMs < attackMs ? contactMs : 0,
            row.Length > 3 ? [.. row.Skip(3).Select(r => (uint)Math.Max(0, r))] : null);
    }

    /// <summary>DefaultMonsterStats at a level: the base values a variety's multipliers scale.</summary>
    public sealed record LevelStats(int Level, int Life, double Damage, int Experience, int Accuracy, int Evasion, int Armour);

    public const string DefaultPath = "data/poe2/monster-varieties.json", DefaultLevelsPath = "data/poe2/default-monster-stats.json";

    /// <summary>The minion Unearth raises (MinionType SkeletalConstruct).</summary>
    public const string UnearthMinion = "Metadata/Monsters/SkeletalConstruct/BoneConstructPlayerSummoned";

    /// <summary>The life of monsters without level stats (no data/poe2/default-monster-stats.json).</summary>
    public const uint FallbackLife = 30;

    /// <summary>DefaultMonsterStats by level (index = level - 1), or empty without the file.</summary>
    public static IReadOnlyList<LevelStats> LoadLevels(string path = DefaultLevelsPath) =>
        File.Exists(path) ? JsonSerializer.Deserialize<LevelStats[]>(File.ReadAllText(path), JsonOptions) ?? [] : [];

    /// <summary>A variety's life at a level: the level's base life × LifeMultiplier, at least 1.</summary>
    public static uint Life(Variety v, LevelStats? level) =>
        level is null ? FallbackLife : (uint)Math.Max(1, (int)Math.Round(level.Life * v.LifeMultiplier / 100.0));

    /// <summary>The varieties by Id, or an empty table without the file.</summary>
    public static IReadOnlyDictionary<string, Variety> Load(string path = DefaultPath)
    {
        if (!File.Exists(path)) return new Dictionary<string, Variety>();
        var rows = JsonSerializer.Deserialize<Variety[]>(File.ReadAllText(path), JsonOptions) ?? [];
        if (rows.Any(v => v is null || string.IsNullOrWhiteSpace(v.Id) || v.Components is null ||
                          v.Components.Any(string.IsNullOrWhiteSpace)))
            throw new JsonException("A monster variety needs an id and a valid component list.");
        return rows.ToDictionary(v => v.Id, StringComparer.OrdinalIgnoreCase);
    }

    static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>The later acts' varieties (wave 99: `POE2_LATER_ACTS=1 monster_varieties.py`, a superset of
    /// <see cref="DefaultPath"/> written apart), read only with Game_POE2_LATER_ACTS=1.</summary>
    public const string LaterPath = "data/poe2/monster-varieties-later.json";

    /// <summary>Optional varieties for maps. The Gateway loads them only with Game_POE2_ENDGAME=1.</summary>
    public const string EndgamePath = "data/poe2/monster-varieties-endgame.json";

    /// <summary>Act 1's varieties with the later file's added; Act 1's row wins for an Id both have.</summary>
    public static IReadOnlyDictionary<string, Variety> WithLater(IReadOnlyDictionary<string, Variety> act1, IReadOnlyDictionary<string, Variety> later)
    {
        var merged = new Dictionary<string, Variety>(act1, StringComparer.OrdinalIgnoreCase);
        foreach (var (id, v) in later) merged.TryAdd(id, v);
        return merged;
    }

    /// <summary>The captured objects that are monster varieties the server can write, at <paramref name="level"/>, with
    /// their life from <paramref name="levels"/>; one note per monster left out.</summary>
    public static IReadOnlyList<Poe2Monster> InArea(IReadOnlyList<Poe2Areas.PlacedObject> objects,
        IReadOnlyDictionary<string, Variety> varieties, byte level, IReadOnlyList<LevelStats> levels, List<string> notes)
    {
        var stats = level >= 1 && level <= levels.Count ? levels[level - 1] : null;
        var monsters = new List<Poe2Monster>();
        foreach (var o in objects.Where(o => o.Type.StartsWith("Metadata/Monsters/", StringComparison.OrdinalIgnoreCase)))
        {
            if (!varieties.TryGetValue(o.Type, out var v)) continue;    // not a variety: a marker or a controller
            if (!MonsterObjectPoe2.CanSerialize(v.Components))
            {
                notes.Add($"{v.Id} at ({o.X}, {o.Y}): components {string.Join(", ", v.Components)} not written");
                continue;
            }
            var attack = AttackOf(v, stats);
            var ranged = RangedOf(v, stats);
            IReadOnlyList<GrantedSkillPoe2>? skills = attack is null && ranged is null ? null
                : [.. new[] { attack, ranged }.OfType<Attack>().Select(Skill)];
            monsters.Add(new(v.Id, v.Row, level, new MonsterObjectPoe2(o.X, o.Y, Life(v, stats), v.Components, o.Rotation,
                o.Model, SharedStates: v.SharedStates, Skills: skills), v, stats, attack, ranged) { Placement = o.Placement });
        }
        return monsters;
    }

    /// <summary>An attack's skill record: its rows, one stat-set reference per AdditionalStatSets entry, the minion list
    /// when its effect has a MinionType (a record missing either stopped the client: wave 23's Vile Imp, Unearth), and
    /// the attack's final numbers as the main hand's.</summary>
    public static GrantedSkillPoe2 Skill(Attack a) =>
        new(a.SkillId, a.EffectsPerLevelRow, a.StatSetsPerLevelRow, AdditionalStatSetRows: a.AdditionalStatSetRows,
            Minion: a.Minion, Stats: Poe2StartingSkills.WeaponStats(a.MinimumDamage, a.MaximumDamage, a.AttackMs, a.Reach));
}
