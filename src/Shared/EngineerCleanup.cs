using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class EngineerCleanup
{
    private const double CrateOpenSeconds = 3;
    private const double CrateCloseSeconds = 2;
    private const double DeconstructorSeconds = 20;

    private readonly Character engineer;
    private readonly Submarine submarine;
    private readonly Item? destination;
    private readonly OutpostOceanDisposal? ocean;
    private readonly Item? suit;
    private readonly Item? tongs;
    private readonly Deconstructor? deconstructor;
    private readonly ItemContainer? crate;
    private readonly Controller? crateController;
    private readonly double gearDeadline;
    private readonly double deadline;
    private bool suppliesReady;
    private bool crateReady;
    private bool tongsRejected;
    private bool pickedUpWithTongs;
    private bool started;
    private bool selectedCrate;
    private double? crateOpenUntil;
    private double? crateCloseUntil;
    private double? processingUntil;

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
        if (destination?.Prefab.Identifier == OutpostEquipment.Crate)
        {
            crate = destination.GetComponent<ItemContainer>();
            crateController = destination.GetComponent<Controller>();
        }
        gearDeadline = now + (ocean == null ? 5 : 8);
        deadline = now + (ocean == null ? 40 : 75);
    }

    internal Item Rod { get; }
    internal Character Responder => engineer;
    internal bool Failed { get; private set; }
    internal bool Completed { get; private set; }
    internal Item? Reactor { get; }
    internal Item? FailedDestination { get; private set; }
    internal bool IsClosingCrate => crateCloseUntil.HasValue;
    internal bool IsConfirming => IsClosingCrate || processingUntil.HasValue;
    internal Item? Destination => destination;
    internal Item? Suit => suit;
    internal Item? Tongs => tongs;
    internal Hull? Airlock => ocean?.Airlock;
    internal ProtectionGear? Protection { get; set; }
    internal Action<Character, Inventory?>? Inspect { get; set; }
    internal bool UsesOcean => ocean != null;
    internal void MarkFailed()
    {
        if (Reactor != null) { FailedDestination = Reactor; }
        else { Failed = true; }
    }

    internal void MarkMovementFailed(ISpatialEntity target)
    {
        if (crate != null && destination != null && target == (destination.RootContainer ?? destination))
        {
            FailedDestination = destination;
        }
        else { MarkFailed(); }
    }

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
        if (IsConfirming) { return ConfirmTransfer(now); }
        if (Rod.Removed ||
            !OutpostEquipment.IsInSubmarine(Rod, submarine) ||
            !ExposedRod.IsExposed(Rod) ||
            Rod.GetRootInventoryOwner() is Character owner && owner != engineer &&
                !owner.IsIncapacitated && !owner.IsHandcuffed)
        {
            return false;
        }
        if (destination != null && (destination.Removed || !OutpostEquipment.IsInSubmarine(destination, submarine) ||
                !CanReceive(destination, Rod, engineer)))
        {
            if (crate != null) { return FailCrate(); }
            MarkFailed();
            return false;
        }
        if (now >= deadline || ocean != null && !ocean.CanUse(engineer))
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
                if (!OutpostEquipment.CanReachItem(engineer, Rod, allowDepleted: true))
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
        if (crate != null && !crateReady)
        {
            if (!StageCrate(destination, move)) { return FailedDestination == null; }
            crateReady = true;
        }

        if (Rod.GetRootInventoryOwner() != engineer &&
            !OutpostEquipment.CanReachItem(engineer, Rod, allowDepleted: true))
        {
            move(RodTarget);
            return true;
        }
        if (Rod.GetRootInventoryOwner() != engineer && !TakeRod())
        {
            return false;
        }
        if (crateOpenUntil is { } openUntil && now >= openUntil) { return FailCrate(); }
        if (!engineer.CanInteractWith(destination))
        {
            move(destination);
            return true;
        }
        if (crate != null) { return LoadCrate(now, destination, crate, stop); }
        stop();
        if (deconstructor != null)
        {
            if (deconstructor.InputContainer?.Inventory.TryPutItem(Rod, engineer) == true)
            {
                deconstructor.SetActive(true, engineer, createNetworkEvent: true);
                processingUntil = now + DeconstructorSeconds;
                return true;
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
        DeselectCrate();
        if (!Rod.Removed && Rod.GetRootInventoryOwner() == engineer)
        {
            // Leave the source recoverable if a transfer failed or the NPC was incapacitated.
            Rod.Drop(engineer);
        }
        if (destination is { Removed: false } && destination.GetRootInventoryOwner() == engineer)
        {
            destination.Drop(engineer);
        }
    }

    internal bool ConfirmTransfer(double now)
    {
        if (IsClosingCrate) { return ConfirmCrateClosed(now); }
        if (processingUntil is not { } limit) { return false; }
        if (destination is { Removed: false } && Rod.Removed)
        {
            Completed = true;
            return false;
        }
        if (now < limit && destination is { Removed: false } &&
            deconstructor?.InputContainer is { } input && Rod.ParentInventory == input.Inventory)
        {
            return true;
        }
        FailedDestination = destination;
        return false;
    }

    private bool LoadCrate(double now, Item destination, ItemContainer container, Action stop)
    {
        crateOpenUntil ??= now + CrateOpenSeconds;
        if (destination.ParentInventory != null || crateController == null)
        {
            return FailCrate();
        }
        stop();
        if (crateController.User == null)
        {
            if (!crateController.Select(engineer)) { return FailCrate(); }
            engineer.SelectedItem = destination;
            selectedCrate = true;
            return true;
        }
        if (crateController.User != engineer) { return FailCrate(); }
        // The native controller releases a lost selection on its next update.
        if (!engineer.IsAnySelectedItem(destination)) { return true; }
        selectedCrate = true;
        // A crate removed from a shelf can still be unlocked before the controller opens it.
        if (container.Locked || !container.CanBeSelected || !engineer.CanAccessInventory(container.Inventory)) { return true; }
        if (!container.Inventory.TryPutItem(Rod, engineer) || Rod.ParentInventory != container.Inventory)
        {
            return FailCrate();
        }

        DeselectCrate();
        crateCloseUntil = now + CrateCloseSeconds;
        return true;
    }

    private bool ConfirmCrateClosed(double now)
    {
        if (destination is not { Removed: false } || Rod.Removed ||
            !OutpostEquipment.IsInSubmarine(destination, submarine) || Rod.ParentInventory != crate?.Inventory)
        {
            return FailCrate();
        }
        // Enhanced Reactors restores the lock and shielding when its open status expires.
        if (crate is { Locked: true } && ExposedRod.IsShielding(destination))
        {
            Completed = true;
            return false;
        }
        if (now < crateCloseUntil) { return true; }
        return FailCrate();
    }

    private bool FailCrate()
    {
        FailedDestination = destination;
        return false;
    }

    private void DeselectCrate()
    {
        if (!selectedCrate) { return; }
        if (engineer.SelectedItem == destination) { engineer.SelectedItem = null; }
        if (engineer.SelectedSecondaryItem == destination) { engineer.SelectedSecondaryItem = null; }
        selectedCrate = false;
    }

    private bool StageCrate(Item destination, Action<ISpatialEntity> move)
    {
        if (destination.ParentInventory == null && IsNear(destination, Rod, 150)) { return true; }
        if (destination.GetRootInventoryOwner() != engineer)
        {
            if (OutpostEquipment.CanReachItem(engineer, destination))
            {
                if (destination.ParentInventory is { } storage && !engineer.CanAccessInventory(storage))
                {
                    return FailCrate();
                }
                Inspect?.Invoke(engineer, destination.ParentInventory);
                // The tongs can use one hand while the other carries the empty/openable crate.
                if (engineer.Inventory.TryPutItem(destination, engineer,
                    new[] { InvSlotType.RightHand, InvSlotType.LeftHand }))
                {
                    return false;
                }
                // Use a nearby crate in place if both hands are already occupied.
                if (destination.ParentInventory == null) { return true; }
                return FailCrate();
            }
            move(destination.RootContainer ?? destination);
            return false;
        }
        if (IsNear(engineer, Rod, 135) && engineer.CanSeeTarget(RodTarget))
        {
            destination.Drop(engineer);
            return destination.ParentInventory == null || FailCrate();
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
            Inspect?.Invoke(engineer, item.ParentInventory);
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
        Inspect?.Invoke(engineer, Rod.ParentInventory);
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
                destination.GetComponent<Controller>() is { } controller &&
                (controller.User == null || controller.User == engineer || controller.User.Removed) &&
                crate.Inventory.CanBePut(rod);
        }
        return destination.GetComponent<Deconstructor>()?.InputContainer is { ContainedItemCount: 0 } input &&
            input.Inventory.CanBePut(rod);
    }

    private static bool IsNear(ISpatialEntity first, ISpatialEntity second, float distance) =>
        Vector2.DistanceSquared(first.WorldPosition, second.WorldPosition) <= distance * distance;

    private ISpatialEntity RodTarget =>
        Rod.GetRootInventoryOwner() as Character ?? (ISpatialEntity)(Rod.RootContainer ?? Rod);
}
