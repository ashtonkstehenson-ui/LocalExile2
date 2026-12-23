using GameServer.Core.Protocol.Login;

namespace GameServer.Core.Protocol.Instance;

/// <summary>Socket colours as the Sockets component stores them (u8 per socket, bits 1..7).</summary>
public enum SocketColour : byte { Red = 1, Green = 2, Blue = 3, White = 4, Abyss = 5, Delve = 6 }

/// <summary>A socket of an item, with the gem in it (if any).</summary>
public sealed record ItemSocket(SocketColour Colour, Item? Gem = null);

/// <summary>An item's rarity: bits 0-2 of the ObjectMagicProperties flags (0x142201d70 → +0x7c).</summary>
public enum ItemRarity : byte { Normal = 0, Magic = 1, Rare = 2, Unique = 3 }

/// <summary>
/// The mod lists of ObjectMagicProperties (0x142201d70), by the flag bit that announces each one. Every list is u8 count +
/// entries; <see cref="Explicit"/> is only read for identified items. The other lists are read whether identified or not.
/// Seen in the tooltip (2026-10-20): implicit under the item's properties, enchant above the implicits, explicit below,
/// scourge as orange lines among the explicits (Hellscape), hidden not shown at all.
/// </summary>
public enum ModSection : byte { Implicit = 4, Explicit = 5, Enchant = 6, Scourge = 10, Hidden = 11 }

/// <summary>A mod on an item: a Mods.dat row by its HASH16 and one value per stat of that row (StatsKey1..8 in order,
/// as many as the row has). The client counts the row's stats itself, so the count must match.</summary>
public sealed record ItemMod(ModSection Section, ushort Hash, IReadOnlyList<int> Values);

/// <summary>
/// An item as the client deserializes it (Agents/docs/protocol/05-inventories-and-ui.md §6). The type is a BaseItemTypes
/// row: <see cref="TypeHash"/> is its HASH32 (MurmurHash2 of the Id, <see cref="InstanceEntities.ObjectTypeHash"/>),
/// which the client looks up in Metadata/ItemTypeRegister; <see cref="Components"/> are the type's components from its
/// .it chain (`scripts/re/ot_components.py --items`), in order. Each one reads its own data (vtable slot 5, +0x28).
/// </summary>
public sealed record Item(uint TypeHash, IReadOnlyList<string> Components, ushort VisualIdentity)
{
    public byte ItemLevel { get; init; } = 1;
    public byte Quality { get; init; }
    public const byte MaximumDefenceBaseRoll = 31;
    public const byte SpecialDefenceBaseRoll = 32;
    byte defenceBaseRoll;

    /// <summary>The Armour component's shared base-defence roll: 0..31 interpolates each defence's native range.
    /// Wire value 32 preserves the client's special minimum-base flag; it is not the maximum roll.</summary>
    public byte DefenceBaseRoll
    {
        get => defenceBaseRoll;
        init => defenceBaseRoll = value <= SpecialDefenceBaseRoll ? value
            : throw new ArgumentOutOfRangeException(nameof(DefenceBaseRoll), value, "Defence base roll must be 0..32.");
    }
    public int Charges { get; init; }
    public ushort StackSize { get; init; } = 1;
    public IReadOnlyList<ItemSocket> Sockets { get; init; } = [];

    // A socket could not be resolved. Keep the original craft on the host across inventory
    // moves and id changes. Only resolved gems appear in Sockets, stats and the wire payload.
    internal Accounts.SavedCraft? DeferredCraft { get; init; }

    /// <summary>Link groups: the number of sockets in each, in socket order (null: every socket alone).</summary>
    public IReadOnlyList<byte>? Links { get; init; }
    public int GemExperience { get; init; }
    public Item? InherentSkill { get; init; }

    /// <summary>The GemEffects index of the SkillGem component.</summary>
    public int GemVariant { get; init; }

    /// <summary>The SkillGem flags. Payload derives bit 5 from GemVariant.</summary>
    public byte GemFlags { get; init; }

    public ItemRarity Rarity { get; init; }

    /// <summary>Unidentified items carry no <see cref="ModSection.Explicit"/> list (the client does not read it).</summary>
    public bool Identified { get; init; } = true;

    /// <summary>Corrupted (Vaal Orb): the Base component's u8 +0xc7 bit 0, which the client checks for corrupted-only
    /// and corrupted-refused crafting ("input_is_corrupted", 0x141d68e64).</summary>
    public bool Corrupted { get; init; }

    /// <summary>Fracturing Orb: the first this many explicit mods are fractured (kept by every other currency). Sent as
    /// the magic properties' u8 +0x7a, right after their flags; the client shows those mods fractured.</summary>
    public byte FracturedCount { get; init; }

    /// <summary>Mirrored (a Mirror of Kalandra copy): no currency changes it and it cannot be mirrored again. Sent as the
    /// Mods component's flag bit 1 (+0x2df, a plain bool: the client refuses crafting on it, 0x141d68f9b).</summary>
    public bool Mirrored { get; init; }

    /// <summary>The indexes in <see cref="Mods"/> of the fractured explicit mods.</summary>
    public IReadOnlySet<int> FracturedIndexes() => Mods.Select((m, i) => (m, i)).Where(p => p.m.Section == ModSection.Explicit)
        .Take(FracturedCount).Select(p => p.i).ToHashSet();

    /// <summary>Implicit, explicit and other mods, written into the Mods component per <see cref="ModSection"/>.</summary>
    public IReadOnlyList<ItemMod> Mods { get; init; } = [];

    /// <summary>A rare item's name: Words.dat keys (ObjectMagicProperties bit 8), prefix then suffix; only sent for
    /// identified items.</summary>
    public IReadOnlyList<uint> NameWords { get; init; } = [];

    /// <summary>A vendor price: (item type hash, amount) entries, Base flag bit 7 (17-npcs.md §5). Empty for items not
    /// in a shop.</summary>
    public IReadOnlyList<(uint TypeHash, uint Amount)> Price { get; init; } = [];

    /// <summary>The item's note: a Merchant's tab listing's price as the client's price dialog writes it ("~b/o 5
    /// exalted", <see cref="InstanceAsyncTradePoe2.Note"/>). Base flag bit 4; null or empty for no note.</summary>
    public string? Note { get; init; }

    /// <summary>The four item types whose data ends with an extra u16 (0x1421ebe90; the writer sends 1).</summary>
    static readonly uint[] TrailingU16 = [0x192c7aab, 0x365f206a, 0x503da850, 0x9aff2df6];

    /// <summary>Components whose slot 5 reads nothing (their vtables' slot 5 is the bare `ret` 0x1400f0f00).
    /// PoE2's Spirit (sceptres), Belt and SoulCore (runes, soul cores, talismans) are taken as data-less too (wave 70, not
    /// seen live): their values are per type (ItemSpirit, SoulCores), and the component chain read statically on build
    /// 26744644 ends at a `ret 0` reader for each, as for Shield and Usable.</summary>
    public static readonly HashSet<string> NoData = ["LocalStats", "AttributeRequirements", "Weapon", "Usable", "Flask", "Quest", "Shield", "RenderItem", "Wieldable",
        "Spirit", "Belt", "SoulCore"];

    /// <summary>Components <see cref="Payload"/> can write.</summary>
    public static readonly HashSet<string> Supported = [.. NoData, "Base", "Mods", "Armour", "Quality", "Sockets", "Charges", "Stack", "SkillGem", "Map", "MapKey"];

    /// <summary>The character level the item requires, sent in the Mods component (+0x2bc). The client keeps the byte
    /// it receives (it only recomputes it, 0x1421e03d0, when an item's mods change on its side) and shows it in the
    /// tooltip and checks it before equipping, so the server must send it. The Gateway sets this from the type and the
    /// mods; without it 0 is sent. <see cref="RequiredLevel"/> overrides it for one item.</summary>
    public static Func<Item, int>? LevelRequirementOf { get; set; }

    /// <summary>This item's level requirement, instead of <see cref="LevelRequirementOf"/>.</summary>
    public int? RequiredLevel { get; init; }

    public static bool CanSerialize(IEnumerable<string> components) => components.All(Supported.Contains);

    /// <summary>
    /// The item data the reader 0x1421ec390 takes (all little-endian: it reads with memcpy): u32 type hash, u16 flags
    /// (bits 0-8 → item +0x28..+0x2f, bit 4 also passed to the item ctor; bit 9 → a u64 follows), then each component's
    /// data in the type's order, then a u16 for four types.
    /// </summary>
    public byte[] Payload()
    {
        if (!CanSerialize(Components)) throw new ArgumentException($"unsupported item components: {string.Join(", ", Components.Where(c => !Supported.Contains(c)))}");
        var w = new BlobWriter().U32(TypeHash).U16(0);
        foreach (string c in Components)
        {
            switch (c)
            {
                // 0x1421e69c0: u16 ItemVisualIdentity HASH16 (null → "Attempt to set visual identity to NULL"), u8 +0xc0,
                // u8 +0xc7 flags, u16 flags (low: bit0 → u8 +0xc5, bit1 flavour text u16, bit2 wide string, bit3 u32,
                // bit4 wide string, bit5 u8 n × (u32, i32), bit6 nested item, bit7 u8 n × (u32 item type, compact);
                // high: bits 0-2 → +0xc4, bit4 → 2 × u32), u8 +0xc6.
                // Bit 7 (a vendor price): u8 n, then n × (u32 item type hash, compact uint amount; 0x141fa5290 looks the type
                // up, 0x141e61010 reads the amount); stored in the Base's +0xb8 item list.
                case "Base":
                    w.U16(VisualIdentity).U8(0).U8((byte)(Corrupted ? 1 : 0))
                        .U16((ushort)((Price.Count > 0 ? 0x80 : 0) | (string.IsNullOrEmpty(Note) ? 0 : 0x10))).U8(0);
                    // Bit 4: the item's note (PoE2 build 26744644, Base reader 0x1425b17b0 at 0x1425b1bf2: wide string
                    // reader 0x1421d08f0, u32 little-endian character count then UTF-16LE, into the Base's +0x60), the
                    // price a Merchant's tab lists the item at ("~b/o 5 exalted"; the price dialog 0x140c89bf0 reads it
                    // back from +0x60). Read before bit 7's price list.
                    if (!string.IsNullOrEmpty(Note))
                    {
                        w.U32((uint)Note.Length);
                        foreach (char ch in Note) w.U8((byte)ch).U8((byte)(ch >> 8));
                    }
                    if (Price.Count > 0)
                    {
                        // PoE2 (build 26744644, Base reader 0x1425b17b0 at 0x1425b1d01): bit 7 first reads a u8 (+5) and a
                        // u32 (+8) into a 0x28-byte record at the Base's +0xb8, then the same u8-counted list (its entry
                        // reader 0x1419a2c00 is the compact uint). Their meaning is unknown: 0 and 0.
                        w.U8(0).U32(0);
                        w.U8((byte)Price.Count);
                        foreach (var (type, amount) in Price)
                        {
                            w.U32(type);
                            var cw = new LoginWriter();
                            InstanceProtocol.CompactUInt(cw, amount);
                            foreach (byte b in cw.ToArray()) w.U8(b);
                        }
                    }
                    break;
                // Armour 0x1424affc0 reads u8 (0..0x20); it is stored in +0x28 (0x1424afc90 clamps to 0x1f,
                // 0x20 sets +0x2a and uses minimum bases instead of a percentile).
                case "Armour":
                    w.U8(DefenceBaseRoll);
                    break;
                case "Mods": Poe2Mods(w); break;
                case "Quality": w.U8(Quality); break;                 // 0x1424aec50
                case "Charges": w.CompactI(Charges); break;           // 0x14249d4b0: signed compact (0x141e490e0)
                case "Stack": w.U16(StackSize); break;                // 0x1423f4b30
                // 0x1423f3f10 (write 0x1423f3e60): u8 +0x19, u8 +0x18, u8 flag (1: a u32 HASH32 follows, looked up in a
                // table; stored at +0x20). Zeros: the map's tier and area come from Maps.dat by its type.
                case "Map": w.U8(0).U8(0).U8(0); break;
                // MapKey 0x1424ae7c0 reads a flag byte, then optional u32/u16/u8. The generic map base already names its
                // tier; 0 sends no overrides.
                case "MapKey": w.U8(0); break;
                // PoE2's SkillGem (build 26744644: vtable 0x14352bf60, read 0x1421f7690, write 0x1421f7590): i32 — a
                // GemType 1 (support) gem's level, otherwise experience the client derives the level from (0x1421f8730,
                // ItemExperiencePerLevel; -1 = the max level + 1) — u32 (+0x34), u32 the GemEffects index (+0x30), u8 flags
                // (+0x10), u8 (+0x38; the client's own default 7), u16 a support index (+0x12, 0x1421f88e0).
                case "SkillGem": w.I32(GemExperience).U32(0).U32((uint)GemVariant)
                    .U8((byte)((GemFlags & ~0x20) | (GemVariant > 0 ? 0x20 : 0))).U8(0).U16(0); break;
                // 0x1421e2e20: u8 = bit0/bit1 (special, nothing more) | socket count << 2 | link group count << 5; per socket
                // u8 colour << 1 | has gem, then the gem (item data without the length prefix); then a u8 per link group
                // (assumed: the group's socket count).
                case "Sockets":
                    int n = Math.Min(Sockets.Count, 6);
                    var links = Links ?? [.. Enumerable.Repeat((byte)1, n)];
                    w.U8((byte)(n << 2 | Math.Min(links.Count, 7) << 5));
                    foreach (var s in Sockets.Take(n))
                    {
                        w.U8((byte)((byte)s.Colour << 1 | (s.Gem is null ? 0 : 1)));
                        if (s.Gem is not null) w.Bytes(s.Gem.Payload());
                    }
                    foreach (byte g in links.Take(7)) w.U8(g);
                    break;
            }
        }
        if (Array.IndexOf(TrailingU16, TypeHash) >= 0) w.U16(1);
        return w.ToArray();
    }

    /// <summary>Mods +0x263. The value 7 lets the client use an equipped item's skills.</summary>
    public const byte Poe2Usable = 7;

    /// <summary>
    /// PoE2's Mods component (read 0x1421e3420, write 0x1421e3100; vtable 0x1435151f8): u8 item level (+0x240), u8 level
    /// requirement (+0x244), u8 usable (+0x263, <see cref="Poe2Usable"/>), u8 flags (bit 0 → +0x264, bit 1 +0x265, bit 2 +0x266, bit 3 → +0x268 and a u8
    /// +0x269, bit 4 +0x26a, bit 5 → u16, u16, u8, bit 6 +0x26c, bit 7 +0x24c), two u8-counted lists of nested items,
    /// the magic properties (0x1423c2ee0: u16 flags, u8 +0x7a, then lists by flag), then for unidentified items one u8
    /// (+0x248). Only items without mods are checked live; the mirrored flag is assumed to be bit 1. On build 26744644 the
    /// reader is 0x1421f3870 and the magic properties 0x1423d3830, whose mods carry an extra u8 (MagicProperties.Write;
    /// wave 39).
    /// </summary>
    void Poe2Mods(BlobWriter w)
    {
        w.U8(ItemLevel).U8((byte)Math.Clamp(RequiredLevel ?? LevelRequirementOf?.Invoke(this) ?? 0, 0, 255)).U8(Poe2Usable)
            .U8((byte)(Mirrored ? 0x2 : 0));
        if (InherentSkill is { } skill && Identified) w.U8(1).Bytes(skill.Payload());
        else w.U8(0);
        w.U8(0);
        MagicProperties.Write(w, (byte)Rarity, Identified, Mods, NameWords, u7a: FracturedCount);
        if (!Identified) w.U8(0);
    }

    /// <summary>The item as inventories and other messages carry it (0x1421ec1d0 / 0x1421ec2c0): u16 big-endian length,
    /// then <see cref="Payload"/>.</summary>
    public byte[] Wire() => new LoginWriter().Blob(Payload()).ToArray();
}

/// <summary>A visual slot for <see cref="CharacterPreviewPoe2.Record"/> and equipment updates.</summary>
public sealed record VisibleItem(byte Slot, ushort VisualIdentity, byte Stance = 0xff, byte Type = 1)
{
    /// <summary>
    /// A worn skin (the first reference, 0x1424f3fc0 → entry +0x18): the cosmetic's ItemVisualIdentity HASH16 and its
    /// MTXTypeGameSpecific HASH32, which the client also looks up for tiered cosmetics. 0 shows the item's own art.
    /// </summary>
    public ushort SkinVisual { get; init; }
    public uint SkinHash { get; init; }

    /// <summary>A worn effect (the second reference, 0x1424f4250 → entry +0x40): an ItemVisualEffect HASH16 (weapon
    /// effects) and its MTXTypeGameSpecific HASH32; 0 for none.</summary>
    public ushort EffectVisual { get; init; }
    public uint EffectHash { get; init; }

    /// <summary>An empty slot (tag 0): what clears an unequipped item from the model. A slot left out of the list keeps
    /// whatever the model showed before.</summary>
    public static VisibleItem Empty(byte slot) => new(slot, 0);
}

/// <summary>An item at a grid cell of an inventory. <see cref="Id"/> identifies it within the inventory (the client keeps
/// a map by id and drops duplicates).</summary>
public sealed record InventoryItem(uint Id, byte X, byte Y, Item Item);
