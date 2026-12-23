using GameServer.Core.Accounts;
using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>Selling to a camp vendor (PORTING-POE2.md, wave 44): a SellItems option opens the sell window, PoE1's NPC
/// sale (Program.Npcs.cs OpenNpcSale / OfferForSale / CloseSale) with PoE2's ids: two manager-1 offer inventories
/// (S→C 0xdf), then S→C 0xd9 with no other party. Items go into "Your Offer" (C→S 0xd3, or a grid move onto it) and back
/// (0xd4); the vendor's offer is the gold <see cref="Poe2Shops.SellPrice"/> gives, as gold stacks in its grid. Accept
/// (C→S 0xd7) pays the gold (S→C 0x2db, saved with the items: OnTrade) and the items are gone; Cancel (0xd2) or the end of
/// the dialogue puts every offered item back in the inventory. Then S→C 0xda closes the window and the dialogue ends.</summary>
public sealed partial class InstanceSessionPoe2
{
    // The open sell window's two offers (null: none open). Offered items live in _saleMine; they are saved as main
    // inventory items, so a disconnect during a sale loses nothing.
    private Poe2Inventory? _saleMine, _saleTheirs;

    /// <summary>The items in "Your Offer" of the open sell window (empty when none is open).</summary>
    public IReadOnlyList<Poe2Inventory.Entry> SaleOffer { get { lock (_lock) return _saleMine?.Items ?? []; } }

    /// <summary>The gold the vendor offers for what is in "Your Offer" now.</summary>
    public int SaleGold { get { lock (_lock) return SaleTotal(); } }

    private int SaleTotal() => _saleDisenchant ? 0 : _saleMine?.Items.Sum(e =>
        _itemTypesByHash.GetValueOrDefault(e.Item.TypeHash) is { } type ? Poe2Shops.SellPrice(e.Item, type, _modTable) : 0) ?? 0;

    // Una's "Disenchant Items" (wave 71): the offer is paid in shards (Poe2Shops.Disenchant), not gold.
    private bool _saleDisenchant;

    /// <summary>Whether the open sell window is the Disenchant (shards for magic, rare and unique items).</summary>
    public bool Disenchanting { get { lock (_lock) return _saleMine is not null && _saleDisenchant; } }

    // The shards "Your Offer" disenchants into, by shard type: (type, count), only types the server knows.
    private List<(Poe2Items.ItemType Type, int Count)> DisenchantTotal() =>
        [.. (_saleMine?.Items ?? []).Select(e => Poe2Shops.Disenchant(e.Item)).Where(d => d.ShardId is not null && d.Count > 0)
            .GroupBy(d => d.ShardId!).Where(g => _itemTypes.ContainsKey(g.Key)).Select(g => (_itemTypes[g.Key], g.Sum(d => d.Count)))];

    private bool CanSell(Item item, Poe2Items.ItemType type) =>
        item.DeferredCraft is null && (_saleDisenchant
            ? Poe2Shops.Disenchant(item) is { ShardId: { } id, Count: > 0 } && _itemTypes.ContainsKey(id)
            : Poe2Shops.SellPrice(item, type, _modTable) > 0);

    // Each sale's offers get new inventory ids (a sale after an accepted one in the same window is a new trade).
    private uint _saleCount;

    // "Buy or Sell items" (after the buy window) and "Disenchant Items": the two empty offers, then 0xd9 (an NPC sale:
    // other party 0). The NPC's name is its type's (Una for .../Una and .../UnaHoodedOneInjured); its NPCs row is not
    // known to the server.
    private IEnumerable<byte[]> OpenSale(int npc, bool disenchant = false)
    {
        foreach (var m in CloseSale()) yield return m;
        _saleDisenchant = disenchant;
        uint mine = InstanceNpcsPoe2.SaleMineId + 2 * (_saleCount++ % 8), theirs = mine + 1;
        var slot = InstanceNpcsPoe2.SaleOfferSlot;
        _saleMine = new(mine, slot.Width, slot.Height, InstanceNpcsPoe2.ShopManager);
        _saleTheirs = new(theirs, slot.Width, slot.Height, InstanceNpcsPoe2.ShopManager);
        _saleNpc = npc;
        yield return InstanceInventoriesPoe2.AddInventory(mine, slot, InstanceNpcsPoe2.ShopManager);
        yield return InstanceInventoriesPoe2.AddInventory(theirs, slot, InstanceNpcsPoe2.ShopManager);
        yield return InstanceNpcsPoe2.TradeOpen(0, mine, theirs, InstanceNpcsPoe2.TradeActive | InstanceNpcsPoe2.TradeNoMouseOver,
            NpcName(_objects[npc].TypePath), _objects[npc].NpcRow is int row ? (uint)row : InstanceNpcsPoe2.NoNpcRow);
    }

    private int _saleNpc;

    /// <summary>The name an NPC type shows: the leading word of its last path segment ("UnaHoodedOneInjured": Una).</summary>
    public static string NpcName(string typePath)
    {
        string last = typePath[(typePath.LastIndexOf('/') + 1)..];
        int end = 1;
        while (end < last.Length && !char.IsUpper(last[end])) end++;
        return last[..end];
    }

    // C→S 0xd3: an item from the main inventory or the cursor into "Your Offer", at the cell given when it is free, else
    // the first free one (Ctrl + click sends 0xff, 0xff). Gold is not bought.
    private IReadOnlyList<byte[]> OfferForSale(uint fromInventory, uint itemId, byte x, byte y)
    {
        if (_saleMine is not { } mine) return [];
        Poe2Inventory? from = fromInventory == _mainInventory.InventoryId ? _mainInventory : fromInventory == _cursor.InventoryId ? _cursor : null;
        if (from?.Find(itemId) is not { } entry || mine.FreeCell(entry.Width, entry.Height) is null) return [];
        var type = _itemTypesByHash.GetValueOrDefault(entry.Item.TypeHash);
        if (type is null || !CanSell(entry.Item, type)) return [];
        var removed = from.Remove(itemId)!;
        var added = mine.Restore(entry.Item, entry.Width, entry.Height, x, y) ?? mine.Add(entry.Item, entry.Width, entry.Height, 1)!;
        ItemsChanged();
        return [removed, added, .. Quote()];
    }

    // C→S 0xd4 / 0xd6: an offered item back into the main inventory, or an inventory item into the offer (Shift + click).
    private IReadOnlyList<byte[]> MoveForSale(uint itemId, uint inventory)
    {
        if (_saleMine is not { } mine) return [];
        if (inventory != _mainInventory.InventoryId && inventory != _cursor.InventoryId && mine.Find(itemId) is { } offered)
        {
            // The offer's entry counts as a single item: a stack goes back by its type's limit, onto a stack with room too.
            if (_mainInventory.Add(offered.Item, offered.Width, offered.Height, ItemStack(offered)) is not { } back) return [];
            var gone = mine.Remove(itemId)!;
            ItemsChanged();
            return [gone, back, .. Quote()];
        }
        return OfferForSale(inventory, itemId, 0xff, 0xff);
    }

    // The vendor's offer again: the gold for "Your Offer" as stacks of gold (up to its stack size each) in its grid.
    private IEnumerable<byte[]> Quote()
    {
        if (_saleTheirs is not { } theirs) yield break;
        foreach (var e in theirs.Items.ToList()) yield return theirs.Remove(e.Id)!;
        if (_saleDisenchant)
        {
            // The Disenchant's offer: the shards, in stacks.
            foreach (var (type, count) in DisenchantTotal())
                for (int left = count, per = Math.Max(1, type.MaxStack); left > 0; left -= per)
                    if (theirs.Add(Poe2Items.Create(type, Math.Min(left, per)), type.Width, type.Height, type.MaxStack) is { } shard) yield return shard;
            yield break;
        }
        if (!_itemTypes.TryGetValue(Poe2Items.GoldCoin, out var gold)) yield break;
        int stack = Math.Max(1, gold.MaxStack);
        for (int left = SaleTotal(); left > 0; left -= stack)
            if (theirs.Add(Poe2Items.Create(gold, Math.Min(left, stack)), gold.Width, gold.Height, 1) is { } change) yield return change;
    }

    // C→S 0xd7 (Accept, with the revision of the vendor's offer the client saw) or 0xd2 with a non-zero answer: the
    // offered items are sold for the gold quoted (a quote is sent on every change, so it is the one shown), S→C 0xda
    // ends the trade. With the buy window open the window stays and a new sale opens on it; otherwise the dialogue
    // ends (as PoE1's server: the client is still talking to the NPC). An empty offer is not sold. The revision is not
    // checked: the NPC's offer is only ever the current quote.
    private IReadOnlyList<byte[]> AcceptSale()
    {
        if (_saleMine is not { } mine || mine.Items.Count == 0) return [];
        // Revalidate every item on acceptance. The quote omits ineligible items, but accepting clears the entire grid.
        if (mine.Items.Any(e => _itemTypesByHash.GetValueOrDefault(e.Item.TypeHash) is not { } type || !CanSell(e.Item, type)))
            return [];
        if (_saleDisenchant)
        {
            // The shards go to the main inventory; without room for them nothing is disenchanted (wave 71).
            var shards = DisenchantTotal();
            var stacks = shards.SelectMany(s => Enumerable.Repeat(((byte)s.Type.Width, (byte)s.Type.Height),
                (s.Count + Math.Max(1, s.Type.MaxStack) - 1) / Math.Max(1, s.Type.MaxStack))).ToArray();
            if (!_mainInventory.CanHold(null, stacks)) return [];
            (_saleMine, _saleTheirs) = (null, null);
            var given = new List<byte[]>();
            foreach (var (type, count) in shards)
                for (int left = count, stack = Math.Max(1, type.MaxStack); left > 0; left -= stack)
                    if (_mainInventory.Add(Poe2Items.Create(type, Math.Min(left, stack)), type.Width, type.Height, type.MaxStack) is { } added) given.Add(added);
            ItemsChanged();
            return [.. given, InstanceNpcsPoe2.TradeClose(0, accepted: true), .. EndDialogue()];
        }
        int total = SaleTotal();
        _gold = (uint)Math.Min(uint.MaxValue, (ulong)_gold + (ulong)total);
        (_saleMine, _saleTheirs) = (null, null);
        TradeChanged();
        byte[][] sold = [GoldMessage(), InstanceNpcsPoe2.TradeClose(0, accepted: true)];
        return _shop.Count > 0 ? [.. sold, .. OpenSale(_saleNpc)] : [.. sold, .. EndDialogue()];
    }

    // Closes an open sell window unsold: every offered item goes back to the main inventory (to the cursor when the
    // inventory has no room and the hand is free; with neither it stays in the save, as offered items are saved in the
    // main inventory, and is placed again on the next entry), then S→C 0xda.
    private IEnumerable<byte[]> CloseSale()
    {
        if (_saleMine is not { } mine) yield break;
        (_saleMine, _saleTheirs) = (null, null);
        var kept = new List<Poe2Inventory.Entry>();
        foreach (var e in mine.Items)
        {
            var back = _mainInventory.Add(e.Item, e.Width, e.Height, ItemStack(e))
                ?? (_cursor.Items.Count == 0 ? _cursor.Add(e.Item, e.Width, e.Height, 1) : null);
            if (back is not null) yield return back;
            else kept.Add(e);
        }
        _unreturned.AddRange(kept);
        ItemsChanged();
        yield return InstanceNpcsPoe2.TradeClose(0, accepted: false);
    }

    // Offered items that found no room when the sale closed: still the character's (saved in the main inventory).
    private readonly List<Poe2Inventory.Entry> _unreturned = [];

    private IEnumerable<SavedItem> SaveOffered() =>
        (_saleMine?.Items ?? []).Concat(_unreturned).Select(e => Saved(_mainInventory.InventoryId, e));
}
