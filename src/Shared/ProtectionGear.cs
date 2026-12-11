using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class ProtectionGear(ResponseTasks tasks, Action<Character, Inventory?> inspect,
    Func<Character, bool> isResponding, Func<Character, Hull, bool> hasRadiation)
{
    private readonly Dictionary<Character, Loan> loans = new();
    private double nextCheck;

    internal bool Equip(Character npc, Item suit, IEnumerable<Item> hazards)
    {
        if (npc.HasEquippedItem(suit, InvSlotType.OuterClothes)) { return true; }
        var storage = suit.ParentInventory?.Owner as Item;
        inspect(npc, suit.ParentInventory);
        if (!npc.Inventory.TryPutItem(suit, npc, new[] { InvSlotType.OuterClothes })) { return false; }
        loans[npc] = new Loan(suit, storage, hazards.ToArray());
        return true;
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        if (loans.Count == 0 || now < nextCheck) { return; }
        nextCheck = now + 0.25;
        foreach (var (npc, loan) in loans.ToArray())
        {
            if (npc.Removed || npc.IsDead || loan.Suit.Removed ||
                !npc.HasEquippedItem(loan.Suit, InvSlotType.OuterClothes))
            {
                loans.Remove(npc);
                continue;
            }
            if (npc.IsIncapacitated || npc.IsHandcuffed || npc.CurrentHull is not { } room ||
                !ThreatAvoidance.IsSafeFor(npc, room) || npc.InWater || isResponding(npc) ||
                !tasks.CanStart(npc, ResponseTaskKind.ProtectionReturn) ||
                loan.Hazards.Any(rod => ExposedRod.IsExposed(rod) && ExposedRod.GetRoom(rod)?.Submarine == room.Submarine) ||
                hasRadiation(npc, room))
            {
                loan.SafeSince = null;
                continue;
            }
            loan.SafeSince ??= now;
            if (now - loan.SafeSince < 5) { continue; }

            if (!TryStore(loan.Storage))
            {
                bool stored = Item.ItemList.Where(item => item != loan.Storage && item.CurrentHull == room &&
                        (OutpostEquipment.StoragePriority(item) > 0 || item.HasTag("divingsuitcontainer".ToIdentifier())))
                    .OrderBy(item => Vector2.DistanceSquared(item.WorldPosition, npc.WorldPosition))
                    .Any(TryStore);
                if (!stored) { loan.Suit.Drop(npc); }
            }
            if (!npc.HasEquippedItem(loan.Suit, InvSlotType.OuterClothes)) { loans.Remove(npc); }

            bool TryStore(Item? storage)
            {
                if (storage is not { Removed: false, ParentInventory: null, CurrentHull: var hull } ||
                    hull != room || storage.GetComponent<ItemContainer>() is not { Locked: false } container ||
                    !OutpostEquipment.CanReachItem(npc, storage))
                {
                    return false;
                }
                inspect(npc, container.Inventory);
                return container.Inventory.TryPutItem(loan.Suit, npc);
            }
        }
    }

    internal void Reset()
    {
        loans.Clear();
        nextCheck = 0;
    }

    private sealed class Loan(Item suit, Item? storage, Item[] hazards)
    {
        internal Item Suit { get; } = suit;
        internal Item? Storage { get; } = storage;
        internal Item[] Hazards { get; } = hazards;
        internal double? SafeSince;
    }
}
