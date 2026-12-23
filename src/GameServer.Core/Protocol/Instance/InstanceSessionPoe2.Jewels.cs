using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

public sealed partial class InstanceSessionPoe2
{
    // 0x38 / 0x39 also have legacy grid handlers. A click on a Bejewelled item always names a socket,
    // even when refused. In particular, taking from an empty socket must never pick up the whole sword.
    private IReadOnlyList<byte[]>? SocketJewel(InstanceGemsPoe2.SocketClick click)
    {
        var worn = EquipmentOf(click.InventoryId);
        var inventory = worn ?? (click.InventoryId == _mainInventory.InventoryId ? _mainInventory : null);
        if (inventory?.Find(click.ItemId) is not { } host
            || !_itemTypesByHash.TryGetValue(host.Item.TypeHash, out var type) || !Poe2Items.IsBejewelled(type)) return null;
        if (host.Item.DeferredCraft is not null || click.Socket >= host.Item.Sockets.Count) return [];

        int index = (int)click.Socket;
        var sockets = host.Item.Sockets.ToArray();
        byte[] cursor;
        if (click.Place)
        {
            if (sockets[index].Gem is not null || _cursor.Items.FirstOrDefault() is not { } held
                || held.Item.StackSize != 1 || !_itemTypesByHash.TryGetValue(held.Item.TypeHash, out var jewel)
                || !Poe2Items.IsJewel(jewel) || _cursor.Remove(held.Id) is not { } gone) return [];
            sockets[index] = sockets[index] with { Gem = held.Item };
            cursor = gone;
        }
        else
        {
            if (_cursor.Items.Count > 0 || sockets[index].Gem is not { } gem
                || !_itemTypesByHash.TryGetValue(gem.TypeHash, out var jewel) || !Poe2Items.IsJewel(jewel)
                || _cursor.Add(gem, jewel.Width, jewel.Height, 1) is not { } added) return [];
            sockets[index] = sockets[index] with { Gem = null };
            cursor = added;
        }

        // Under the session lock the host is still in its cell. Replace gives it a fresh inventory id.
        var change = inventory.Replace(host.Id, host.Item with { Sockets = sockets })!;
        ItemsChanged();
        return worn is null ? [cursor, change] : [cursor, change, .. EquipmentChanged()];
    }
}
