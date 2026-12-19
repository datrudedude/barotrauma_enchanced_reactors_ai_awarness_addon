using System;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

// Only called for the selected job at contact. A single two-handed tool occupies
// two slots, but must be stowed or dropped only once.
internal static class ResponseHands
{
    internal static readonly Identifier WeldingEquipment = "weldingequipment".ToIdentifier();
    private const InvSlotType Left = InvSlotType.LeftHand, Right = InvSlotType.RightHand;
    private const InvSlotType Both = Left | Right;

    internal static bool Equip(Character worker, Item target, Item? keep = null)
    {
        if (worker.IsPlayer || !worker.IsBot || !OutpostEquipment.CanReachItem(worker, target) ||
            target.ParentInventory is ItemInventory storage && (!worker.CanAccessInventory(storage) ||
                !storage.Container.HasRequiredItems(worker, addMessage: false))) { return false; }
        if (!Prepare(worker, target, keep, out var slots)) { return false; }
        return worker.Inventory.TryPutItem(target, worker, new[] { slots }) &&
            Ready(worker.Inventory, slots, target);
    }

    // Keep the native Pick operation for manual rod pickup, including ER contact effects.
    internal static bool Prepare(Character worker, Item target, Item? keep, out InvSlotType slots)
    {
        slots = InvSlotType.None;
        if (worker.BothHandsDisabled || !ResponseEligibility.CanWork(worker) ||
            target.Removed || target.IsStuckInHandSlot) { return false; }
        var inventory = worker.Inventory;
        var left = inventory.GetItemInLimbSlot(Left);
        var right = inventory.GetItemInLimbSlot(Right);
        int best = int.MaxValue;
        foreach (var mask in target.AllowedSlots)
        {
            if ((mask & Both) == 0 || (mask & ~Both) != 0) { continue; }
            bool useLeft = (mask & Left) != 0, useRight = (mask & Right) != 0;
            if (useLeft && !Usable(Left, LimbType.LeftHand, left) ||
                useRight && !Usable(Right, LimbType.RightHand, right)) { continue; }
            int cost = (useLeft ? Cost(left) : 0) + (useRight && (!useLeft || right != left) ? Cost(right) : 0);
            if (cost >= best) { continue; }
            slots = mask;
            best = cost;
            if (best == 0) { break; }
        }
        if (slots == InvSlotType.None)
        {
            Trace(worker, target, null, "no usable hand");
            return false;
        }
        if ((slots & Left) != 0 && !Clear(left)) { return false; }
        if ((slots & Right) != 0 && !Clear(inventory.GetItemInLimbSlot(Right))) { return false; }
        return Free(Left, slots) && Free(Right, slots);

        bool Usable(InvSlotType slot, LimbType type, Item? held) =>
            inventory.FindLimbSlot(slot) >= 0 && worker.AnimController.GetLimb(type) is { IsSevered: false } &&
            (held == null || held == target || worker.IsBot && !worker.IsPlayer && held != keep && !held.IsStuckInHandSlot &&
                held.IsInteractable(worker) && !ContainsRod(held));

        int Cost(Item? held) => held == null || held == target ? 0 :
            held.AllowedSlots.Contains(InvSlotType.Any) && inventory.IsAnySlotAvailable(held) ? 1 : 3;

        bool Free(InvSlotType hand, InvSlotType selected) => (selected & hand) == 0 ||
            inventory.GetItemInLimbSlot(hand) is not { } item || item == target;

        bool Clear(Item? held)
        {
            if (held == null || held == target) { return true; }
            if (held == keep || held.IsStuckInHandSlot || ContainsRod(held)) { return false; }
            if (held.AllowedSlots.Contains(InvSlotType.Any) && inventory.TryPutItem(held, worker, CharacterInventory.AnySlot)
                && !worker.HeldItems.Contains(held))
            {
                Trace(worker, target, held, "stowed");
                return true;
            }
            if (held.ParentInventory != inventory || !worker.HeldItems.Contains(held)) { return false; }
            held.Drop(worker);
            bool dropped = held.ParentInventory == null && !worker.HeldItems.Contains(held);
            Trace(worker, target, held, dropped ? "dropped" : "blocked");
            return dropped;
        }
    }

    private static bool ContainsRod(Item item) => ExposedRod.IsActive(item) ||
        item.OwnInventory?.AllItems.Any(ContainsRod) == true;

    private static bool Ready(CharacterInventory inventory, InvSlotType slots, Item item) =>
        ((slots & Left) == 0 || inventory.GetItemInLimbSlot(Left) == item) &&
        ((slots & Right) == 0 || inventory.GetItemInLimbSlot(Right) == item);

    private static void Trace(Character npc, Item target, Item? previous, string outcome)
    {
        if (!Diagnostics.Enabled) { return; }
        try
        {
            DebugTelemetry.Current?.Record("pickup.hands", npc, target, new
            {
                outcome, previous = previous?.ID, type = previous?.Prefab.Identifier.Value,
                left = npc.Inventory.GetItemInLimbSlot(Left)?.ID, right = npc.Inventory.GetItemInLimbSlot(Right)?.ID
            });
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }
}
