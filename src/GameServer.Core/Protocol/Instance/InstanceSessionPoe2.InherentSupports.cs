using GameServer.Core.World;

namespace GameServer.Core.Protocol.Instance;

public sealed partial class InstanceSessionPoe2
{
    private IEnumerable<(Poe2Gems.Gem Gem, int Level)> InherentSupports(Item innate)
    {
        foreach (var socket in innate.Sockets)
            if (socket.Gem is { } nested && _gemTable.FindHash(nested.TypeHash) is { Kind: Poe2Gems.SupportKind } support)
                yield return (support, support.SupportLevel(nested.GemExperience));
    }

    // Index 0 is Echo's Reflection. Never fall back to the weapon's jewel sockets or grid moves
    // on an invalid index, wrong item, stale host id, or an unsupported grant.
    private IReadOnlyList<byte[]> SocketInherentSupport(InstanceGemsPoe2.SocketClick click)
    {
        var inventory = click.InventoryId == _mainInventory.InventoryId ? _mainInventory : EquipmentOf(click.InventoryId);
        if (click.InherentSkill != 0 || inventory?.Find(click.ItemId) is not { } host || !host.Item.Identified
            || host.Item.DeferredCraft is not null || !Poe2Uniques.IsReflectionWeapon(host.Item) || host.Item.InherentSkill is not { } innate
            || _gemTable.FindHash(innate.TypeHash) is not { Effect.Id: "ReflectionPlayer" } skill
            || click.Socket >= innate.Sockets.Count) return [];
        var slots = innate.Sockets.ToArray();
        int index = (int)click.Socket;
        byte[] cursor;
        if (click.Place)
        {
            if (slots[index].Gem is not null || _cursor.Items.FirstOrDefault() is not { } held
                || held.Item.StackSize != 1 || !held.Item.Components.Contains("SkillGem")
                || _gemTable.FindHash(held.Item.TypeHash) is not { Kind: Poe2Gems.SupportKind } support
                || slots.Any(s => s.Gem?.TypeHash == held.Item.TypeHash)) return [];
            int level = support.SupportLevel(held.Item.GemExperience);
            if (support.At(level) is not { StatSetRows.Count: > 0 }
                || !SupportsPoe2.Compatible(skill, [.. InherentSupports(innate), (support, level)]).Any(s => s.Gem.Row == support.Row)
                || _cursor.Remove(held.Id) is not { } removed) return [];
            cursor = removed;
            slots[index] = slots[index] with { Gem = held.Item };
        }
        else
        {
            if (slots[index].Gem is not { } support || _cursor.Items.Count != 0
                || _cursor.Add(support, 1, 1, 1) is not { } added) return [];
            cursor = added;
            slots[index] = slots[index] with { Gem = null };
        }
        var updated = host.Item with { InherentSkill = innate with { Sockets = slots } };
        var change = inventory.Replace(host.Id, updated)!;
        ItemsChanged();
        return inventory == MainHandInventory ? [cursor, change, .. EquipmentChanged()] : [cursor, change];
    }
}
