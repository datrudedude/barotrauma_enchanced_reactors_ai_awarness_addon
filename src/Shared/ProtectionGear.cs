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
    internal ResponseTasks Tasks => tasks;
    private readonly Dictionary<Character, Loan> loans = new();
    private double nextCheck;

    internal bool Equip(Character npc, Item suit, IEnumerable<Item> hazards)
    {
        if (npc.HasEquippedItem(suit, InvSlotType.OuterClothes)) { return true; }
        if (!OutpostEquipment.IsAvailableTo(suit, npc) || tasks.IsReservedForOther(suit, npc)) { return false; }
        bool personal = suit.GetRootInventoryOwner() == npc;
        var storage = suit.ParentInventory?.Owner as Item;
        inspect(npc, suit.ParentInventory);
        if (!(personal ? npc.Inventory.TryPutItem(suit, npc, new[] { InvSlotType.OuterClothes }) :
                OutpostEquipment.Acquire(npc, suit, wear: true)) ||
            !npc.HasEquippedItem(suit, InvSlotType.OuterClothes)) { return false; }
        if (personal) { return true; }
        loans[npc] = new Loan(suit, storage, hazards.ToArray());
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Log(npc, suit, "Equipped protection");
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        return true;
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        if (loans.Count == 0 || now < nextCheck) { return; }
        nextCheck = now + 0.25;
        foreach (var (npc, loan) in loans.ToArray())
        {
            if (npc.Removed || npc.IsDead || npc.IsPlayer || !npc.IsBot || loan.Suit.Removed ||
                !npc.HasEquippedItem(loan.Suit, InvSlotType.OuterClothes))
            {
                loans.Remove(npc);
                continue;
            }
            if (npc.IsIncapacitated || npc.IsHandcuffed || npc.CurrentHull is not { } room ||
                !ThreatAvoidance.IsSafeFor(npc, room) || npc.InWater || isResponding(npc) ||
                tasks.Retained(npc, loan.Suit) || tasks.IsReserved(loan.Suit) || ResponseTasks.HasPlayerOrder(npc) ||
                loan.Hazards.Any(rod => ExposedRod.IsExposed(rod) && ExposedRod.GetRoom(rod)?.Submarine == room.Submarine) ||
                hasRadiation(npc, room) || tasks.HasKnownThreat(npc))
            {
                loan.SafeSince = null;
                continue;
            }
            loan.SafeSince ??= now;
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Record("equipment.return.wait", npc, loan.Suit, new { safeSeconds = now - loan.SafeSince }, true);
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            if (now - loan.SafeSince < 5) { continue; }

            if (!TryStore(loan.Storage))
            {
                bool stored = Item.ItemList.Where(item => item != loan.Storage && item.CurrentHull == room &&
                        (OutpostEquipment.StoragePriority(item) > 0 || item.HasTag("divingsuitcontainer".ToIdentifier())))
                    .OrderBy(item => Vector2.DistanceSquared(item.WorldPosition, npc.WorldPosition))
                    .Any(TryStore);
                if (!stored) { loan.Suit.Drop(npc); }
            }
            if (!npc.HasEquippedItem(loan.Suit, InvSlotType.OuterClothes))
            {
                if (Diagnostics.Enabled)
                {
                    try
                    {
                        DebugTelemetry.Current?.Decisions.Remove(loan.Suit);
                        DebugTelemetry.Current?.Log(npc, loan.Suit, "Released protection");
                    }
                    catch (System.Exception error) { Diagnostics.Fault(error); }
                }
                loans.Remove(npc);
            }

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
