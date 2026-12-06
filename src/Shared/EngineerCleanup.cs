using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class EngineerCleanup
{
    private readonly Character engineer;
    private readonly Submarine submarine;
    private readonly Item? destination;
    private readonly OutpostOceanDisposal? ocean;
    private readonly Item? suit;
    private readonly Item? tongs;
    private readonly Deconstructor? deconstructor;
    private readonly double gearDeadline;
    private readonly double deadline;
    private bool suppliesReady;
    private bool crateReady;
    private bool tongsRejected;
    private bool pickedUpWithTongs;
    private bool started;

    private EngineerCleanup(Character engineer, Item rod, Submarine submarine,
        Item? destination, OutpostOceanDisposal? ocean, Item? suit, Item? tongs, double now)
    {
        this.engineer = engineer;
        Rod = rod;
        this.submarine = submarine;
        this.destination = destination;
        Reactor = destination?.GetComponent<Reactor>() != null ? destination : null;
        this.ocean = ocean;
        this.suit = suit;
        this.tongs = tongs;
        deconstructor = destination?.GetComponent<Deconstructor>();
        gearDeadline = now + (ocean == null ? 5 : 8);
        deadline = now + (ocean == null ? 40 : 75);
    }

    internal Item Rod { get; }
    internal Character Responder => engineer;
    internal bool Failed { get; private set; }
    internal bool Completed { get; private set; }
    internal Item? Reactor { get; }
    internal bool ReactorFailed { get; private set; }
    internal ProtectionGear? Protection { get; set; }
    internal bool UsesOcean => ocean != null;
    internal bool ReservesSuit(Item item) => suit == item;
    internal void MarkFailed() { if (Reactor != null) { ReactorFailed = true; } else { Failed = true; } }

    internal static bool IsTechnician(Character npc) => npc.HasJob("engineer") || npc.HasJob("mechanic");

    internal static EngineerCleanup? TryCreate(Character engineer, Item rod, Submarine submarine,
        Item[] items, IEnumerable<EngineerCleanup> existing, double now, bool allowOcean = false,
        bool reactorOnly = false)
    {
        var reserved = existing.SelectMany(job => new[] { job.destination, job.suit, job.tongs }).ToHashSet();
        Item[] available = items.Where(item => !reserved.Contains(item) &&
            OutpostEquipment.IsAvailableTo(item, engineer)).ToArray();
        var destination = available.Where(item => (item.GetComponent<Reactor>() != null) == reactorOnly &&
                CanReceive(item, rod, engineer))
            .OrderBy(item => item.Prefab.Identifier != OutpostEquipment.Crate)
            .ThenBy(item => Vector2.DistanceSquared(item.WorldPosition, rod.WorldPosition) +
                Vector2.DistanceSquared(engineer.WorldPosition, item.WorldPosition) * 0.25f)
            .FirstOrDefault();
        var ocean = destination == null && allowOcean
            ? OutpostOceanDisposal.Find(engineer, submarine, rod, existing.Select(job => job.ocean?.Airlock).OfType<Hull>())
            : null;
        if (destination == null && ocean == null) { return null; }
        bool hasPressureSuit = engineer.GetEquippedItem(OutpostEquipment.PressureSuit) is { } worn &&
            OutpostEquipment.IsUsableSuit(worn);
        Item? suit = ocean == null && OutpostEquipment.HasSuit(engineer) || hasPressureSuit
            ? null
            : OutpostEquipment.FindSuits(available, engineer)
                .Where(item => ocean == null || item.Prefab.Identifier == OutpostEquipment.PressureSuit ||
                    !OutpostEquipment.HasSuit(engineer))
                .OrderBy(item => ocean != null && item.Prefab.Identifier != OutpostEquipment.PressureSuit)
                .FirstOrDefault(item => IsNear(engineer, item, ocean == null ? 500 : 900) &&
                    (!IsNear(rod, item, 350) || ocean != null && item.Prefab.Identifier == OutpostEquipment.PressureSuit));
        var tongs = available.Where(item => item.Prefab.Identifier == OutpostEquipment.Tongs &&
                item.OwnInventory?.CanBePut(rod) == true &&
                (item.GetRootInventoryOwner() == engineer || IsNear(engineer, item, 700)))
            .OrderBy(item => Vector2.DistanceSquared(engineer.WorldPosition, item.WorldPosition))
            .FirstOrDefault();
        return new EngineerCleanup(engineer, rod, submarine, destination, ocean, suit, tongs, now);
    }

    internal bool Continue(double now, Action<ISpatialEntity> move, Action stop, Action onStart)
    {
        if (Rod.Removed ||
            !OutpostEquipment.IsInSubmarine(Rod, submarine) ||
            !ExposedRod.IsExposed(Rod) ||
            Rod.GetRootInventoryOwner() is Character owner && owner != engineer &&
                !owner.IsIncapacitated && !owner.IsHandcuffed)
        {
            return false;
        }
        if (now >= deadline || destination != null && (destination.Removed || !OutpostEquipment.IsInSubmarine(destination, submarine) ||
                !CanReceive(destination, Rod, engineer)) || ocean != null && !ocean.CanUse(engineer))
        {
            MarkFailed();
            return false;
        }
        if (!started)
        {
            started = true;
            onStart();
        }
        if (!suppliesReady)
        {
            if (now < gearDeadline && suit != null &&
                (ocean != null || !OutpostEquipment.HasSuit(engineer)) &&
                OutpostEquipment.IsUsableSuit(suit) &&
                !TryGetEquipment(suit, move, InvSlotType.OuterClothes))
            {
                return true;
            }
            if (now < gearDeadline + 4 && tongs != null && tongs.OwnInventory?.CanBePut(Rod) == true &&
                OutpostEquipment.IsAvailableTo(tongs, engineer) &&
                !TryGetEquipment(tongs, move, InvSlotType.LeftHand, InvSlotType.RightHand))
            {
                return true;
            }
            suppliesReady = true;
        }
        if (ocean != null)
        {
            if (Rod.GetRootInventoryOwner() != engineer)
            {
                if (!OutpostEquipment.CanReachItem(engineer, Rod))
                {
                    move(RodTarget);
                    return true;
                }
                if (!TakeRod()) { return false; }
            }
            bool continuing = ocean.Continue(engineer, Rod, move, stop, out bool released);
            Completed = released;
            return continuing;
        }
        if (destination == null) { return false; }
        if (deconstructor == null && Reactor == null && !crateReady)
        {
            if (!StageCrate(destination, move)) { return true; }
            crateReady = true;
        }

        if (deconstructor == null && Reactor == null && engineer.CanInteractWith(destination) &&
            destination.GetComponent<ItemContainer>() is { Locked: true })
        {
            stop();
            var controller = destination.GetComponent<Controller>();
            if (controller is { User: null } && controller.Select(engineer))
            {
                engineer.SelectedItem = destination;
            }
            return true;
        }
        if (Rod.GetRootInventoryOwner() != engineer &&
            !OutpostEquipment.CanReachItem(engineer, Rod))
        {
            move(RodTarget);
            return true;
        }
        if (Rod.GetRootInventoryOwner() != engineer && !TakeRod())
        {
            return false;
        }
        if (!engineer.CanInteractWith(destination))
        {
            move(destination);
            return true;
        }
        stop();
        if (deconstructor != null)
        {
            if (deconstructor.InputContainer?.Inventory.TryPutItem(Rod, engineer) == true)
            {
                deconstructor.SetActive(true, engineer, createNetworkEvent: true);
                Completed = true;
            }
            else { MarkFailed(); }
            return false;
        }
        var container = destination.GetComponent<ItemContainer>();
        if (container is { Locked: false } && container.Inventory.TryPutItem(Rod, engineer) &&
            Rod.ParentInventory == container.Inventory)
        {
            Completed = true;
        }
        else { MarkFailed(); }
        return false;
    }

    internal void Release()
    {
        ocean?.CloseExit();
        if (engineer.Removed) { return; }
        if (engineer.SelectedItem == destination) { engineer.SelectedItem = null; }
        if (engineer.SelectedSecondaryItem == destination) { engineer.SelectedSecondaryItem = null; }
        if (!Rod.Removed && Rod.GetRootInventoryOwner() == engineer)
        {
            // Leave the source recoverable if a transfer failed or the NPC was incapacitated.
            (Rod.RootContainer ?? Rod).Drop(engineer);
        }
        if (destination is { Removed: false } && destination.GetRootInventoryOwner() == engineer)
        {
            destination.Drop(engineer);
        }
    }

    private bool StageCrate(Item destination, Action<ISpatialEntity> move)
    {
        if (destination.ParentInventory == null && IsNear(destination, Rod, 150)) { return true; }
        if (destination.GetRootInventoryOwner() != engineer)
        {
            if (OutpostEquipment.CanReachItem(engineer, destination))
            {
                // The tongs can use one hand while the other carries the empty/openable crate.
                if (engineer.Inventory.TryPutItem(destination, engineer,
                    new[] { InvSlotType.RightHand, InvSlotType.LeftHand }))
                {
                    return false;
                }
                // Use a nearby crate in place if both hands are already occupied.
                if (destination.ParentInventory == null) { return true; }
                return false;
            }
            move(destination.RootContainer ?? destination);
            return false;
        }
        if (IsNear(engineer, Rod, 135) && engineer.CanSeeTarget(RodTarget))
        {
            destination.Drop(engineer);
            return destination.ParentInventory == null;
        }
        move(RodTarget);
        return false;
    }

    private bool TryGetEquipment(Item item, Action<ISpatialEntity> move, params InvSlotType[] slots)
    {
        if (engineer.HasEquippedItem(item)) { return true; }
        if (!OutpostEquipment.IsAvailableTo(item, engineer)) { return true; }
        if (OutpostEquipment.CanReachItem(engineer, item))
        {
            if (!Equip() &&
                ocean != null && item == suit &&
                engineer.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes) is { } previousSuit)
            {
                previousSuit.Drop(engineer);
                if (!Equip())
                {
                    engineer.Inventory.TryPutItem(previousSuit, engineer, slots);
                }
            }
            return true;

            bool Equip() => item == suit && Protection is { } gear
                ? gear.Equip(engineer, item, new[] { Rod })
                : engineer.Inventory.TryPutItem(item, engineer, slots);
        }
        move(item.RootContainer ?? item);
        return false;
    }

    private bool TakeRod()
    {
        if (Rod.ParentInventory?.Owner is Character owner && owner != engineer &&
            !engineer.CanAccessInventory(owner.Inventory))
        {
            MarkFailed();
            return false;
        }
        if (!tongsRejected && tongs is { Removed: false, OwnInventory: { } grip } && engineer.HasEquippedItem(tongs))
        {
            // A second pickup means the rod escaped this grip during transport.
            if (!pickedUpWithTongs && grip.CanBePut(Rod) && grip.TryPutItem(Rod, engineer) &&
                Rod.ParentInventory == grip)
            {
                pickedUpWithTongs = true;
                return true;
            }
            tongsRejected = true;
            if (engineer.Inventory.GetItemInLimbSlot(InvSlotType.LeftHand) != null &&
                engineer.Inventory.GetItemInLimbSlot(InvSlotType.RightHand) != null)
            {
                tongs.Drop(engineer);
            }
        }
        // This uses the normal pickup interaction and therefore keeps the source mod's burns
        // and inventory restrictions when suitable tools are unavailable.
        bool pickedUp = Rod.GetComponent<Pickable>()?.Pick(engineer) == true && Rod.GetRootInventoryOwner() == engineer;
        if (!pickedUp) { MarkFailed(); }
        return pickedUp;
    }

    private static bool CanReceive(Item destination, Item rod, Character engineer)
    {
        if (!OutpostEquipment.IsAvailableTo(destination, engineer)) { return false; }
        if (destination.GetComponent<Reactor>() != null)
        {
            return ExposedRod.HasFuel(rod) && !RadiationSources.ReactorCanLeak(destination, rod) &&
                destination.CurrentHull is { FireSources.Count: 0 } room &&
                engineer.AIController is HumanAIController ai && !ai.UnreachableHulls.Contains(room) &&
                destination.GetComponent<ItemContainer>() is { Locked: false } container &&
                !container.Inventory.AllItems.Any(ExposedRod.HasFuel) && container.Inventory.CanBePut(rod);
        }
        if (destination.Prefab.Identifier == OutpostEquipment.Crate)
        {
            return destination.GetComponent<ItemContainer>() is { } crate &&
                crate.ContainedItemCount < crate.Inventory.Capacity && crate.CanBeContained(rod);
        }
        return destination.GetComponent<Deconstructor>()?.InputContainer is { ContainedItemCount: 0 } input &&
            input.Inventory.CanBePut(rod);
    }

    private static bool IsNear(ISpatialEntity first, ISpatialEntity second, float distance) =>
        Vector2.DistanceSquared(first.WorldPosition, second.WorldPosition) <= distance * distance;

    private ISpatialEntity RodTarget =>
        Rod.GetRootInventoryOwner() as Character ?? (ISpatialEntity)(Rod.RootContainer ?? Rod);
}
