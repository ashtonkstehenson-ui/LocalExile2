using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>The character's skill gems (PORTING-POE2.md, wave 30): the gems socketed in the skill slots, kept per
/// character, each granting its skill; the gem window cuts an uncut gem from the inventory into a free slot. Wave 46: a
/// skill gem has <see cref="InstanceGemsPoe2.SupportSocketCount"/> support sockets, the socket panel's 0x38 / 0x39 put
/// a held support gem in and take it out, and the supports go in the skill's record and change its cost and hits.</summary>
public sealed partial class InstanceSessionPoe2
{
    // slot → the gem and its level.
    private readonly SortedDictionary<byte, (Poe2Gems.Gem Gem, int Level)> _gems = [];
    // slot → socket → the support gem in it and its level.
    private readonly Dictionary<byte, SortedDictionary<int, (Poe2Gems.Gem Gem, int Level)>> _supports = [];
    private Poe2Gems _gemTable = Poe2Gems.Empty;
    private Action<IReadOnlyCollection<int>>? _onGems;
    private readonly Poe2Inventory _skillSlots = new(InstanceGemsPoe2.SkillSlotsInventoryId, InstanceGemsPoe2.SkillSlotCount, 1);
    private readonly List<byte[]> _gemChanges = [];

    /// <summary>The socketed gems as the character record keeps them (<see cref="Poe2Gems.Encode"/>, and the supports
    /// <see cref="Poe2Gems.EncodeSupport"/>).</summary>
    public IReadOnlyCollection<int> Gems { get { lock (_lock) return EncodedGems(); } }

    /// <summary>The skill gems in the skill slots, as items.</summary>
    public IReadOnlyList<Poe2Inventory.Entry> SkillSlots { get { lock (_lock) return [.. _skillSlots.Items]; } }

    private IReadOnlyCollection<int> EncodedGems() =>
    [
        .. _gems.Select(g => Poe2Gems.Encode(g.Value.Gem.Row, g.Value.Level, g.Key)),
        .. _supports.Where(s => _gems.ContainsKey(s.Key))
            .SelectMany(s => s.Value.Select(x => Poe2Gems.EncodeSupport(x.Value.Gem.Row, x.Value.Level, s.Key, x.Key))),
    ];

    // The saved gems take their slots and become items (0xde on entering, after the starting weapon), with their saved
    // supports in their sockets. Outside campaign mode the gateway can seed an empty loadout
    // from Characters.StartSkillGem for testing; the test knob startingUncutGem puts an Uncut Skill Gem (Level
    // 1) in its inventory as well (once: not while one is there).
    // Called after InitLoot: the item types are needed.
    private void InitGems(IEnumerable<int>? gems, Poe2Gems? table, Action<IReadOnlyCollection<int>>? onGems, bool startingGem, bool startingUncutGem)
    {
        (_gemTable, _onGems) = (table ?? Poe2Gems.Empty, onGems);
        var saved = (gems ?? []).ToList();
        var supports = InstanceGemsPoe2.SavedSupports(_gemTable, saved);
        foreach (var (row, level, slot) in saved.Where(v => !Poe2Gems.IsSupport(v)).Select(Poe2Gems.Decode))
        {
            if (_gemTable.FindRow(row) is not { } gem || _gems.ContainsKey((byte)slot) || slot >= InstanceGemsPoe2.SkillSlotCount) continue;
            _gems[(byte)slot] = (gem, Math.Max(1, level));
            if (supports.TryGetValue(slot, out var sockets)) _supports[(byte)slot] = sockets;
            if (SocketItem((byte)slot) is { } change) _gemChanges.Add(change);
        }
        // InitEquipment runs before the saved gems and their supports are available. For a hand that adds
        // sword levels or nonphysical damage, rebuild those records with the restored sockets and hand.
        if (_gems.Count > 0 && (_handsWorn.SwordLevels != 0 || _handsWorn.Weapon?.DamageByType is not null))
        {
            var hand = InstanceGemsPoe2.HandOf(_player.Skills);
            var restored = _gems.Keys.Select(slot => GemSkill(InstanceGemsPoe2.FirstGemSkillId + slot, hand))
                .OfType<GrantedSkillPoe2>().ToDictionary(s => s.Id);
            _player = _player with { Skills = [.. (_player.Skills ?? []).Where(s => !restored.ContainsKey(s.Id)), .. restored.Values] };
            _clientSkills.UnionWith(restored.Keys);
        }
        if (startingGem && _gems.Count == 0 && _gemTable.StartingGem(_objectType) is { } first
            && InstanceGemsPoe2.Skill(first, EquippedLevel(first, 1), 0, InstanceGemsPoe2.HandOf(_player.Skills)) is { } skill)
        {
            _gems[0] = (first, 1);
            if (SocketItem(0) is { } change) _gemChanges.Add(change);
            _player = _player with { Skills = [.. (_player.Skills ?? []).Where(s => s.Id != skill.Id), skill] };
            _onGems?.Invoke(EncodedGems());
        }
        if (startingUncutGem && _gemTable.UncutFor(Poe2Gems.SkillKind, 1) is { } uncut
            && !_mainInventory.Items.Any(e => e.Item.TypeHash == uncut.Hash)
            && _itemTypesByHash.GetValueOrDefault(uncut.Hash) is { } type
            && _mainInventory.Add(Poe2Items.Create(type), type.Width, type.Height, type.MaxStack) is { } given)
            _gemChanges.Add(given);
    }

    // A gem as an item: its .it components (Base, SkillGem, Quality, and Sockets for a skill gem).
    // The SkillGem component carries the level as the client reads it (Poe2Gems.Gem.ItemExperience): live 2026-11-29 an
    // Unearth upgraded to level 2 still showed level 1, with experience 0.
    private Item GemItem(Poe2Gems.Gem gem, int level, IReadOnlyList<string> fallback)
    {
        var type = _itemTypesByHash.GetValueOrDefault(gem.Hash);
        return new Item(gem.Hash, type?.Components ?? fallback, type?.VisualIdentity ?? 0) { GemExperience = gem.ItemExperience(level) };
    }

    // The gem of a slot as an item of the skill slots inventory, with its support sockets (white) and the supports in
    // them (each as its own item, the Sockets component's nested item data).
    private Item SlotItem(byte slot)
    {
        var item = GemItem(_gems[slot].Gem, _gems[slot].Level, ["Base", "SkillGem", "Quality", "Sockets"]);
        var sockets = _supports.GetValueOrDefault(slot);
        return item with
        {
            Sockets = [.. Enumerable.Range(0, InstanceGemsPoe2.SupportSocketCount).Select(i => new ItemSocket(SocketColour.White,
                sockets is not null && sockets.TryGetValue(i, out var s) ? GemItem(s.Gem, s.Level, ["Base", "SkillGem", "Quality"]) : null))],
        };
    }

    // The slot's gem goes to its own cell of the skill slots (x = slot), the first free one if that is taken.
    private byte[]? SocketItem(byte slot) =>
        _skillSlots.Restore(SlotItem(slot), 1, 1, slot, 0) ?? _skillSlots.Add(SlotItem(slot), 1, 1, 1);

    // Only sword-specific socketed skill gems get Echo's bonus. Preserve the item's level and experience,
    // the saved level, and the fixed level of Reflection granted by the weapon.
    private int EquippedLevel(Poe2Gems.Gem gem, int level) =>
        _handsWorn.SwordLevels != 0 && gem.Kind == Poe2Gems.SkillKind && gem.Weapons is { Count: > 0 } weapons
            && weapons.All(w => w is 3 or 8)
        ? gem.At(level + _handsWorn.SwordLevels)?.GemLevel ?? level : level;

    // The Actor skill of the gem behind a skill id (FirstGemSkillId + slot) with its supports, for a hand.
    private GrantedSkillPoe2? GemSkill(uint skillId, InstanceGemsPoe2.Hand hand)
    {
        uint slot = skillId - InstanceGemsPoe2.FirstGemSkillId;
        if (skillId < InstanceGemsPoe2.FirstGemSkillId || slot >= InstanceGemsPoe2.SkillSlotCount || !_gems.TryGetValue((byte)slot, out var g)) return null;
        return InstanceGemsPoe2.Skill(g.Gem, EquippedLevel(g.Gem, g.Level), (int)slot, hand, SupportsOf((byte)slot));
    }

    private IReadOnlyList<(Poe2Gems.Gem Gem, int Level)> SupportsOf(byte slot) =>
        slot == byte.MaxValue && MainHandInventory.Items.FirstOrDefault()?.Item.InherentSkill is { } innate
            ? [.. InherentSupports(innate)] :
        _supports.TryGetValue(slot, out var sockets) ? [.. sockets.Values] : [];

    private IEnumerable<byte[]> GemMessages() => _gemChanges;

    // C→S 0x5f / 0x60: the uncut gem named leaves its inventory, the chosen gem takes the first free slot (or the one
    // asked for) at the uncut gem's tier, and its skill goes to the client (Actor update, then the skill list: 0x66 in
    // full, as the skill is new to it, SkillListUpdate). A support gem cut from an uncut support gem goes to the main
    // inventory instead (wave 46), to be socketed. Nothing goes out when the request names no uncut gem of ours or no gem
    // of its kind, or there is no room: the client's window stays as it is.
    // The uncut gem may be in the main inventory or a stash tab (any inventory a click may name but the cursor): the
    // window keeps the inventory of the item it was opened on (+0x424) and sends it as is. Live 2026-11-30 an uncut gem
    // engraved in stash tab 0 sent 005F 00 900D0738 00000800 00000005, and the server, which took the main inventory
    // only, answered nothing; the same gem moved to the inventory (00000001 00000012) was cut.
    private IReadOnlyList<byte[]> CutGem(InstanceGemsPoe2.CutGem cut)
    {
        if (InventoryOf(cut.InventoryId) is not { } from || from == _cursor || from.Find(cut.ItemId) is not { } entry) return [];
        if (_gemTable.UncutByHash(entry.Item.TypeHash) is not { } uncut) return [];
        // 0x60 naming the skill slots and a gem item there is an upgrade, not a cut: live 2026-11-29 Gemcutting Unearth to
        // level 2 sent 0060 00 00000001 00000002 0000003F 00000001 FF (main inventory, the uncut gem, the skill slots'
        // inventory, Unearth's item), and reading the last u32 as the gem to cut made a Leap Slam.
        if (cut.Target == _skillSlots.InventoryId) return UpgradeGem(from, entry, uncut, cut.Key);
        if (_gemTable.Resolve(cut.Key) is not { } gem) return [];
        // A support cuts from an Uncut Support Gem of at least its SkillGems CraftingLevel (Level 1 in Act 1: the 84 of
        // level 1); one of level 0 (lineage supports) is never cut (wave 46 follow-up).
        if (gem.Kind == Poe2Gems.SupportKind && uncut.Kind == Poe2Gems.SupportKind)
            return gem.SupportData is { } data && (data.CraftingLevel == 0 || (uncut.Tier > 0 && data.CraftingLevel > uncut.Tier)) ? [] : CutSupport(from, entry, gem);
        // A skill gem from an uncut skill gem, a spirit gem (Demon Magus ...) from an uncut spirit gem (ReservationGemUncut);
        // the Spirit it reserves is the persistent skills' (InstanceSessionPoe2.Buffs.cs, wave 64).
        if (!(gem.Kind == Poe2Gems.SkillKind && uncut.Kind == Poe2Gems.SkillKind)
            && !(gem.Kind == Poe2Gems.SpiritKind && uncut.Kind == Poe2Gems.SpiritKind)) return [];
        byte? free = cut.Target is { } target && target < InstanceGemsPoe2.SkillSlotCount && !_gems.ContainsKey((byte)target)
            ? (byte)target
            : Enumerable.Range(0, InstanceGemsPoe2.SkillSlotCount).Select(s => (byte)s).FirstOrDefault(s => !_gems.ContainsKey(s), (byte)255) is var s && s != 255 ? s : null;
        if (free is not { } slot) return [];
        int level = Math.Max(1, uncut.Tier);
        if (InstanceGemsPoe2.Skill(gem, EquippedLevel(gem, level), slot, InstanceGemsPoe2.HandOf(_player.Skills)) is not { } skill) return [];
        var messages = new List<byte[]>();
        if (from.Take(entry.Id, 1) is { } taken) messages.Add(taken);
        _gems[slot] = (gem, level);
        _supports.Remove(slot);
        if (SocketItem(slot) is { } socketed) messages.Add(socketed);
        _player = _player with { Skills = [.. (_player.Skills ?? []).Where(s => s.Id != skill.Id), skill] };
        messages.Add(InstanceGemsPoe2.ActorSkills(PlayerId, [skill]));
        messages.Add(SkillListUpdate([skill.Id]));
        _onGems?.Invoke(EncodedGems());
        if (measure is not null) MeasureLoadout();
        ItemsChanged();
        return messages;
    }

    // An uncut skill gem used on a socketed skill gem: the gem goes to the uncut gem's level (only upward), the uncut gem
    // is spent, and the gem item, the skill (an Actor update adding the same id replaces it) and the save follow.
    private IReadOnlyList<byte[]> UpgradeGem(Poe2Inventory from, Poe2Inventory.Entry uncutEntry, Poe2Gems.Uncut uncut, uint gemItemId)
    {
        if (uncut.Kind != Poe2Gems.SkillKind || _skillSlots.Find(gemItemId) is not { } target
            || !_gems.TryGetValue(target.X, out var socketed)) return [];
        byte slot = target.X;
        int level = uncut.Tier;
        // At() can fall back for a temporary equipment bonus. An upgrade must save a real base level.
        if (level <= socketed.Level || !socketed.Gem.Levels.Any(row => row.GemLevel == level)) return [];
        var messages = new List<byte[]>();
        if (from.Take(uncutEntry.Id, 1) is not { } taken) return [];
        messages.Add(taken);
        _gems[slot] = (socketed.Gem, level);
        if (_skillSlots.Replace(target.Id, SlotItem(slot)) is { } renewed) messages.Add(renewed);
        if (GemSkill(InstanceGemsPoe2.FirstGemSkillId + slot, InstanceGemsPoe2.HandOf(_player.Skills)) is { } skill)
        {
            _player = _player with { Skills = [.. (_player.Skills ?? []).Where(s => s.Id != skill.Id), skill] };
            messages.Add(InstanceGemsPoe2.ActorSkills(PlayerId, [skill]));
        }
        _onGems?.Invoke(EncodedGems());
        if (measure is not null) MeasureLoadout();
        ItemsChanged();
        return messages;
    }

    // A support gem cut: the uncut gem's stack loses one, the support gem joins the main inventory (where the room is
    // checked first: nothing is spent without it; the cell of a last uncut gem of the main inventory is room).
    private IReadOnlyList<byte[]> CutSupport(Poe2Inventory from, Poe2Inventory.Entry uncut, Poe2Gems.Gem gem)
    {
        if (_mainInventory.FreeCell(1, 1) is null && (from != _mainInventory || uncut.Item.StackSize > 1)) return [];
        var messages = new List<byte[]>();
        if (from.Take(uncut.Id, 1) is not { } taken) return [];
        messages.Add(taken);
        if (_mainInventory.Add(GemItem(gem, 1, ["Base", "SkillGem", "Quality"]), 1, 1, 1) is { } added) messages.Add(added);
        ItemsChanged();
        return messages;
    }

    // Whether a 0x38 / 0x39 names a socket of a gem in the skill slots: the item is one of them, and the inventory is
    // the skill slots or one the grid moves do not know (the panel's +0x318 is not seen live yet).
    private bool IsGemSocket(InstanceGemsPoe2.SocketClick click) =>
        _skillSlots.Find(click.ItemId) is not null
        && (click.InventoryId == _skillSlots.InventoryId || InventoryOf(click.InventoryId) is null);

    // Move a held support gem into an empty socket, or return the support to the empty cursor.
    // ReadSocketClick normalizes the direction for this build. The gem item is sent again with its sockets (0xde: a new id), the skill again with its supports
    // (an Actor update adding the same id replaces it) and the gems saved. Refused, with nothing sent: no gem there, a
    // socket out of range, a held item that is not a support gem, one of the same support already in the gem (PoE2
    // takes a support once per gem), an occupied socket, a taken-out support with the cursor full.
    private IReadOnlyList<byte[]> SocketGem(InstanceGemsPoe2.SocketClick click)
    {
        if (_skillSlots.Find(click.ItemId) is not { } entry || entry.X >= InstanceGemsPoe2.SkillSlotCount
            || !_gems.ContainsKey(entry.X) || click.Socket >= InstanceGemsPoe2.SupportSocketCount) return [];
        byte slot = entry.X;
        int socket = (int)click.Socket;
        var sockets = _supports.TryGetValue(slot, out var found) ? found : new SortedDictionary<int, (Poe2Gems.Gem Gem, int Level)>();
        var messages = new List<byte[]>();
        if (click.Place)
        {
            if (_cursor.Items.FirstOrDefault() is not { } held || _gemTable.FindHash(held.Item.TypeHash) is not { Kind: Poe2Gems.SupportKind } support
                || sockets.ContainsKey(socket) || sockets.Values.Any(s => s.Gem.Row == support.Row)) return [];
            // Wave 46 follow-up: the support's level is its item's SkillGem i32 (Poe2Gems.Gem.ItemExperience), and a support the
            // skill cannot take (its types, SupportsPoe2.Compatible) stays on the cursor, as the client refuses it.
            int level = support.SupportLevel(held.Item.GemExperience);
            var gem = _gems[slot].Gem;
            if (!SupportsPoe2.Compatible(gem, [.. sockets.Values, (support, level)]).Any(s => s.Gem.Row == support.Row)) return [];
            if (_cursor.Remove(held.Id) is not { } gone) return [];
            messages.Add(gone);
            sockets[socket] = (support, level);
            _supports[slot] = sockets;
        }
        else
        {
            if (!sockets.TryGetValue(socket, out var support) || _cursor.Items.Count > 0) return [];
            if (_cursor.Add(GemItem(support.Gem, support.Level, ["Base", "SkillGem", "Quality"]), 1, 1, 1) is not { } held) return [];
            messages.Add(held);
            sockets.Remove(socket);
        }
        if (_skillSlots.Replace(entry.Id, SlotItem(slot)) is { } renewed) messages.Add(renewed);
        if (GemSkill(InstanceGemsPoe2.FirstGemSkillId + slot, InstanceGemsPoe2.HandOf(_player.Skills)) is { } skill)
        {
            _player = _player with { Skills = [.. (_player.Skills ?? []).Where(s => s.Id != skill.Id), skill] };
            messages.Add(InstanceGemsPoe2.ActorSkills(PlayerId, [skill]));
        }
        _onGems?.Invoke(EncodedGems());
        if (measure is not null) MeasureLoadout();
        ItemsChanged();
        return messages;
    }
}
