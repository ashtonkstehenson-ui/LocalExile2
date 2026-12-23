using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

/// <summary>
/// The Merchant's tabs' listings and their sale (PORTING-POE2.md "Wave 109"): the client's price dialog prices an item
/// (C→S 0x1bb, 0x1bc: <see cref="InstanceAsyncTradePoe2"/>), the server keeps the price as the item's note (saved with the
/// stash) and sends the item again with it. No other player can buy here, so a local buyer stands in for them: with
/// <see cref="MerchantSales"/> (Game_POE2_MERCHANT_SALES, on unless =0) it buys every listed item at its asking price when
/// the character next enters an area, and <c>/merchant sell</c> sells at once. That buyer is the server's own (the client
/// only shows a sale's result); a sale is told with the client's own message and texts (S→C 0x2e1: the notification
/// "Your {} has sold for {}." and the Sales History).
/// </summary>
public sealed partial class InstanceSessionPoe2
{
    /// <summary>The local buyer buys the listed items (Game_POE2_MERCHANT_SALES=0 turns it off; listing still works).</summary>
    public bool MerchantSales { get; init; } = true;

    /// <summary>The character's Sales History, kept by the Gateway across its area visits.</summary>
    public Poe2MerchantLedger MerchantLedger { get; init; } = new();

    /// <summary>The value a sale's record carries in its first u64 (read raw by the client, meaning not decoded): the
    /// Unix time in seconds by default.</summary>
    public Func<ulong> MerchantClock { get; init; } = () => (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private bool _merchantSalesDone;

    private bool IsMerchantTab(Poe2Inventory inventory) => StashTypeOf(inventory) == InstanceStashPoe2.TradeStash;

    // C→S 0x1bb: a price on an item of a Merchant's tab (it stays where it is), or on the held item before the client
    // places it into a tab. The item goes out again with its note (the same cell, a new id); a note-less 0x1bb unlists it.
    private IReadOnlyList<byte[]> SetItemPrice(InstanceAsyncTradePoe2.SetPrice price)
    {
        if (price.InventoryId == _cursor.InventoryId && _cursor.Find(price.ItemId) is { } held)
            return _cursor.Replace(held.Id, held.Item with { Note = price.Note }) is { } change ? [change] : [];
        if (StashTabOf(price.InventoryId) is not { } tab || !IsMerchantTab(tab) || tab.Find(price.ItemId) is not { } entry) return [];
        if (tab.Replace(entry.Id, entry.Item with { Note = price.Note }) is not { } replaced) return [];
        ItemsChanged();
        return [replaced];
    }

    // C→S 0x1bc: a main inventory item priced and moved into a Merchant's tab, at the cell named when it is free there,
    // else at the tab's first free cell; nothing moves when the tab has no room or is not a Merchant's tab.
    private IReadOnlyList<byte[]> PriceAndMoveItem(InstanceAsyncTradePoe2.PriceAndMove move)
    {
        if (StashTabOf(move.TabInventoryId) is not { } tab || !IsMerchantTab(tab) || _mainInventory.Find(move.ItemId) is not { } entry) return [];
        var item = entry.Item with { Note = move.Note };
        bool cellFree = move.X + entry.Width <= tab.Width && move.Y + entry.Height <= tab.Height
            && tab.Overlaps(move.X, move.Y, entry.Width, entry.Height).Count == 0;
        if (!cellFree && tab.FreeCell(entry.Width, entry.Height) is null) return [];
        if (_mainInventory.Remove(entry.Id) is not { } removed) return [];
        var added = (cellFree ? tab.Restore(item, entry.Width, entry.Height, move.X, move.Y) : null) ?? tab.Add(item, entry.Width, entry.Height, 1);
        if (added is null)   // unreachable after the room check
            return _mainInventory.Restore(entry.Item, entry.Width, entry.Height, entry.X, entry.Y) is { } back ? [removed, back] : [removed];
        ItemsChanged();
        return [removed, added];
    }

    // An item taken out of a Merchant's tab into any other inventory is no longer for sale: its note goes.
    private Item Unlisted(Poe2Inventory from, Item item) => IsMerchantTab(from) && item.Note is not null ? item with { Note = null } : item;

    /// <summary>
    /// The local buyer: every item of the Merchant's tabs whose note names a price (<see cref="InstanceAsyncTradePoe2.ParseNote"/>)
    /// is bought at that price. The item leaves its tab (0xde), the currency goes into the main inventory in stacks of the
    /// type's size (0xde; a sale whose currency does not fit waits, the item stays listed), the sale joins the Sales
    /// History and the client is told (S→C 0x2e1, new). The Earnings tab the client draws for the currency (the seller's
    /// currency stash, record type 0xcb) is not served: which inventory it shows is not decoded.
    /// </summary>
    private IReadOnlyList<byte[]> SellListed()
    {
        var messages = new List<byte[]>();
        var sales = new List<InstanceAsyncTradePoe2.Sale>();
        foreach (var tab in _stashTabs.Where(IsMerchantTab))
            foreach (var entry in tab.Items.ToList())
            {
                if (entry.Item.DeferredCraft is not null) continue;
                if (InstanceAsyncTradePoe2.ParseNote(entry.Item.Note) is not { } price || !_itemTypes.TryGetValue(price.TypeId, out var currency)) continue;
                int per = Math.Max(1, currency.MaxStack);
                var stacks = Enumerable.Repeat(((byte)currency.Width, (byte)currency.Height), (price.Amount + per - 1) / per).ToArray();
                if (!_mainInventory.CanHold(null, stacks) || tab.Remove(entry.Id) is not { } removed) continue;
                messages.Add(removed);
                for (int left = price.Amount; left > 0; left -= per)
                    if (_mainInventory.Add(Poe2Items.Create(currency, Math.Min(left, per)), currency.Width, currency.Height, currency.MaxStack) is { } paid)
                        messages.Add(paid);
                var sale = new InstanceAsyncTradePoe2.Sale(MerchantClock(), currency.Hash, (uint)price.Amount, entry.Item);
                sales.Add(sale);
                MerchantLedger.Add(sale);
            }
        if (sales.Count == 0) return messages;
        ItemsChanged();
        messages.Add(InstanceAsyncTradePoe2.SoldItems(sales, isNew: true));
        return messages;
    }

    // The offline sale: once per area visit, at the first tick in the area (the character was away while it sold).
    private IEnumerable<byte[]> MerchantSalesTick()
    {
        if (_merchantSalesDone || !MerchantSales) return [];
        _merchantSalesDone = true;
        return SellListed();
    }

    /// <summary>The Sales History as the client keeps it (S→C 0x2e1, not new), sent with the panel.</summary>
    private byte[] SalesHistory() => InstanceAsyncTradePoe2.SoldItems(MerchantLedger.Sales, isNew: false);

    private static bool IsMerchantSellCommand(string text) =>
        text.Trim().Equals("/merchant sell", StringComparison.OrdinalIgnoreCase);

    // /merchant sell: the local buyer buys now (also with Game_POE2_MERCHANT_SALES=0); a chat line when nothing sold.
    private IReadOnlyList<byte[]> MerchantSellNow()
    {
        var sold = SellListed();
        return sold.Count > 0 ? sold
            : [InstanceShopPoe2.ChatLine("Nothing sold: no Merchant's tab item has a price the buyer knows (\"~b/o <amount> <currency>\"), or the main inventory has no room for the currency.")];
    }
}
