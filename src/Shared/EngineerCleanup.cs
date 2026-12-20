using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed partial class EngineerCleanup
{
    private const double CrateOpenSeconds = 3;
    private const double CrateCloseSeconds = 2;
    private const double DeconstructorSeconds = 20;

    private readonly Character engineer;
    private readonly Submarine submarine;
    private Item? destination;
    private OutpostOceanDisposal? ocean;
    private RodRelocation? relocation;
    internal bool Relocated { get; private set; }
    internal bool Returning { get; set; }
    private WayPoint? DropPoint => Returning ? relocation?.ReturnPoint : relocation?.Point;
    internal bool AtDropPoint => DropPoint is { Removed: false } point && engineer.CurrentHull == point.CurrentHull &&
        !engineer.IsClimbing && engineer.AnimController.OnGround && IsNear(engineer, point, 55);
    private Item? tongs;
    private Deconstructor? deconstructor;
    private ItemContainer? crate;
    private Controller? crateController;
    private bool crateReady;
    private bool tongsRejected;
    private bool pickedUpWithTongs;
    private bool started;
    private bool selectedCrate;
    private double? crateOpenUntil;
    private double? crateCloseUntil;
    private double? processingUntil;

    internal EngineerCleanup(Character engineer, Item rod, Submarine submarine, Choice choice)
    {
        this.engineer = engineer;
        Rod = rod;
        this.submarine = submarine;
        ChangeChoice(choice);
    }

    internal Item Rod { get; }
    internal string DebugStep { get; private set; } = "Prepare cleanup";
    internal Character Responder => engineer;
    internal bool Failed { get; private set; }
    internal bool Completed { get; private set; }
    internal Item? Reactor => destination?.GetComponent<Reactor>() != null ? destination : null;
    internal bool ApproachFailed { get; private set; }
    internal bool CrateTripFailed { get; private set; }
    internal Item? FailedDestination { get; private set; }
    internal bool IsClosingCrate => crateCloseUntil.HasValue;
    internal bool IsConfirming => IsClosingCrate || processingUntil.HasValue;
    internal Item? Destination => destination;
    internal Item? Tongs => tongs;
    internal Hull? Airlock => ocean?.Airlock;
    internal ProtectionGear? Protection { get; set; }
    internal Action<Character, Inventory?>? Inspect { get; set; }
    internal bool UsesOcean => ocean != null;
    internal Choice CurrentChoice => new(destination, ocean) { Relocation = relocation };
    internal bool IsCarrying => Rod.GetRootInventoryOwner() == engineer;
    internal bool CanChangeChoice => !IsConfirming && crateOpenUntil == null;
    internal bool CanUseChoice => (destination == null || CanReceive(destination, Rod, engineer)) &&
        (PendingUnload == null || deconstructor is not { HasPower: false }) &&
        (ocean == null || ocean.CanUse(engineer));
    internal void MarkFailed()
    {
        if (Reactor != null) { FailedDestination = Reactor; }
        else { Failed = true; }
    }

    internal void MarkMovementFailed(ISpatialEntity target)
    {
        if (crate != null && !crateReady && target == RodTarget)
        {
            // The worker reached the crate, not the rod. This does not rule
            // out a different crate, a reactor, or a different worker.
            FailedDestination = destination;
            CrateTripFailed = true;
        }
        else if (destination != null && target == RadiationRoutePlanner.AccessPoint(destination))
        {
            FailedDestination = destination;
            ApproachFailed = true;
        }
        else { MarkFailed(); }
    }

    internal readonly record struct Choice(Item? Destination, OutpostOceanDisposal? Ocean)
    {
        internal RodRelocation? Relocation { get; init; }
        internal Entity?[] Resources => new Entity?[] { Destination, Ocean?.Airlock ?? (Entity?)Relocation?.Point };
    }

    internal void ChangeChoice(Choice choice)
    {
        if (ResponseTrace.Enabled)
        {
            ResponseTrace.Write(() => $"cleanup npc={engineer.ID} rod={Rod.ID} dest={choice.Destination?.ID} airlock={choice.Ocean?.Airlock.ID}");
        }
        if (ocean != choice.Ocean) { ocean?.CloseExit(); }
        if (destination != choice.Destination)
        {
            DeselectCrate();
            // Borrowed crates are released after scheduling the next attempt.
            crateReady = false;
        }
        relocation = choice.Relocation;
        Returning = false;
        destination = choice.Destination;
        ocean = choice.Ocean;
        deconstructor = destination?.GetComponent<Deconstructor>();
        crate = destination?.Prefab.Identifier == OutpostEquipment.Crate ? destination.GetComponent<ItemContainer>() : null;
        crateController = crate == null ? null : destination?.GetComponent<Controller>();
    }

    // Use nearby tongs only during an actual cleanup. Never put down the staged crate for them.
    private void TryTongs()
    {
        if (IsCarrying || tongsRejected || pickedUpWithTongs || tongs != null) { return; }
        tongs = engineer.GetEquippedItem(OutpostEquipment.Tongs);
        if (tongs != null || Protection == null) { return; }
        var tasks = Protection.Tasks;
        var grip = Item.ItemList.FirstOrDefault(item => item.Prefab.Identifier == OutpostEquipment.Tongs &&
            item.OwnInventory?.CanBePut(Rod) == true && !tasks.IsReservedForOther(item, engineer) &&
            OutpostEquipment.CanReachItem(engineer, item));
        if (grip == null || !tasks.Reserve(engineer, this, grip)) { return; }
        Inspect?.Invoke(engineer, grip.ParentInventory);
        if (tasks.EquipForJob(engineer, grip, destination)) { tongs = grip; }
        else { tasks.ReleaseItem(this, grip); tongsRejected = true; }
        DebugTelemetry.Received(engineer, grip, "tongs", tongs != null);
    }

    internal bool Continue(double now, Action<ISpatialEntity> move, Action stop, Action onStart)
    {
        if (IsConfirming)
        {
            DebugStep = IsClosingCrate ? "Close crate" : "Confirm transfer";
            return ConfirmTransfer(now);
        }
        if (Rod.Removed ||
            !OutpostEquipment.IsInSubmarine(Rod, submarine) ||
            !(PendingUnload?.Valid ?? ExposedRod.IsExposed(Rod)) ||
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
        if (ocean != null && !ocean.CanUse(engineer))
        {
            MarkFailed();
            return false;
        }
        if (!started)
        {
            started = true;
            onStart();
        }
        if (PendingUnload != null && !PrepareTool(suit: true, move)) { return true; }
        if (PendingUnload == null) { TryTongs(); }
        if (relocation != null)
        {
            if (!IsCarrying)
            {
                DebugStep = "Pick up rod for temporary move";
                if (!OutpostEquipment.CanReachItem(engineer, Rod, allowDepleted: true))
                {
                    move(RodTarget);
                    return true;
                }
                if (!TakeRod()) { return false; }
            }
            var point = DropPoint!;
            DebugStep = Returning ? "Return rod to pickup point" : "Relocate exposed rod";
            if (point.Removed || point.CurrentHull?.Submarine != submarine) { MarkFailed(); return false; }
            if (!AtDropPoint)
            {
                move(point);
                return true;
            }
            stop();
            Rod.Drop(engineer);
            Relocated = !Returning && Rod.ParentInventory == null;
            if (!Relocated) { MarkFailed(); }
            DebugTelemetry.Transfer(engineer, Rod, point, Returning ? "return" : "relocate", Rod.ParentInventory == null);
            return false;
        }
        if (ocean != null)
        {
            if (PendingUnload != null && !PrepareTool(suit: false, move)) { return true; }
            DebugStep = IsCarrying ? "Airlock disposal" : "Pick up rod";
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
            DebugStep = "Airlock disposal";
            Completed = released;
            DebugTelemetry.Transfer(engineer, Rod, null, "airlock", released);
            if (ResponseTrace.Enabled && released) { ResponseTrace.Write(() => $"released rod={Rod.ID} through airlock={ocean.Airlock.ID}"); }
            return continuing;
        }
        if (destination == null) { return false; }
        if (crate != null && !crateReady)
        {
            DebugStep = "Stage crate";
            if (!StageCrate(destination, move)) { return FailedDestination == null; }
            crateReady = true;
        }

        if (PendingUnload != null && !PrepareTool(suit: false, move)) { return true; }
        if (crate != null && !crate.Inventory.CanBePut(Rod))
        {
            DebugStep = "Make room in crate";
            return MakeSpace(now, destination, crate, move, stop);
        }
        DebugStep = "Pick up rod";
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
        DebugStep = "Deliver rod";
        if (crateOpenUntil is { } openUntil && now >= openUntil) { return FailCrate(); }
        if (!engineer.CanInteractWith(destination))
        {
            move(destination);
            return true;
        }
        DebugStep = crate != null ? "Load crate" : "Transfer rod";
        if (crate != null) { return LoadCrate(now, destination, crate, stop); }
        stop();
        if (deconstructor != null)
        {
            if (deconstructor.InputContainer?.Inventory.TryPutItem(Rod, engineer) == true)
            {
                DebugTelemetry.Transfer(engineer, Rod, destination, "deconstructor", true);
                deconstructor.SetActive(true, engineer, createNetworkEvent: true);
                if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"loaded rod={Rod.ID} deconstructor={destination.ID}"); }
                processingUntil = now + DeconstructorSeconds;
                return true;
            }
            else { DebugTelemetry.Transfer(engineer, Rod, destination, "deconstructor", false); MarkFailed(); }
            return false;
        }
        var container = destination.GetComponent<ItemContainer>();
        if (container is { Locked: false } && container.Inventory.TryPutItem(Rod, engineer) &&
            Rod.ParentInventory == container.Inventory)
        {
            Completed = true;
        }
        else { MarkFailed(); }
        DebugTelemetry.Transfer(engineer, Rod, destination, "container", Completed);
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
        // The end-of-update equipment pass handles borrowed gear after all new reservations.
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

    private bool LoadCrate(double now, Item destination, ItemContainer container, Action stop, bool freeingSlot = false)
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
        if (freeingSlot)
        {
            var spare = SpareRod(container.Inventory);
            if (spare == null) { return FailCrate(); }
            spare.Drop(engineer);
            bool ready = spare.ParentInventory == null && container.Inventory.CanBePut(Rod);
            DebugTelemetry.Transfer(engineer, spare, destination, "clear crate slot", ready);
            DeselectCrate();
            crateOpenUntil = null;
            return ready || FailCrate();
        }
        if (!container.Inventory.TryPutItem(Rod, engineer) || Rod.ParentInventory != container.Inventory)
        {
            DebugTelemetry.Transfer(engineer, Rod, destination, "crate", false);
            return FailCrate();
        }

        DebugTelemetry.Transfer(engineer, Rod, destination, "crate", true);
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

    private bool FailCrate(bool approach = false)
    {
        ApproachFailed = approach;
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
                    return FailCrate(approach: true);
                }
                Inspect?.Invoke(engineer, destination.ParentInventory);
                // The tongs can use one hand while the other carries the empty/openable crate.
                bool acquired = Protection?.Tasks.EquipForJob(engineer, destination, tongs) ??
                    ResponseHands.Equip(engineer, destination, tongs);
                DebugTelemetry.Received(engineer, destination, "crate", acquired);
                if (acquired && destination.GetRootInventoryOwner() == engineer) { return false; }
                // Use a nearby crate in place if both hands are already occupied.
                if (destination.ParentInventory == null) { return true; }
                return FailCrate(approach: true);
            }
            move(RadiationRoutePlanner.AccessPoint(destination));
            return false;
        }
        if (IsNear(engineer, Rod, 135) && engineer.CanSeeTarget(RodTarget))
        {
            destination.Drop(engineer);
            return destination.ParentInventory == null || FailCrate(approach: true);
        }
        move(RodTarget);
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
            bool fits = !pickedUpWithTongs && grip.CanBePut(Rod);
            if (fits && !AllowExtraction(true)) { return false; }
            if (fits && grip.TryPutItem(Rod, engineer) &&
                Rod.ParentInventory == grip)
            {
                DebugTelemetry.Transfer(engineer, Rod, tongs, "tongs", true);
                PendingUnload = null;
                pickedUpWithTongs = true;
                if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"pickup rod={Rod.ID} npc={engineer.ID} tongs={tongs.ID}"); }
                return true;
            }
            DebugTelemetry.Transfer(engineer, Rod, tongs, "tongs", false);
            tongsRejected = true;
        }
        // This uses the normal pickup interaction and therefore keeps the source mod's burns
        // and inventory restrictions when suitable tools are unavailable.
        if (!AllowExtraction(false)) { return false; }
        bool pickedUp = ResponseHands.Prepare(engineer, Rod, destination, out _) &&
            Rod.GetComponent<Pickable>()?.Pick(engineer) == true && Rod.GetRootInventoryOwner() == engineer;
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"manual pickup rod={Rod.ID} npc={engineer.ID} success={pickedUp}"); }
        DebugTelemetry.Transfer(engineer, Rod, null, "manual", pickedUp);
        if (pickedUp) { PendingUnload = null; }
        else { MarkFailed(); }
        return pickedUp;
    }

    internal static bool CanReceive(Item destination, Item rod, Character engineer) =>
        Rejection(destination, rod, engineer) == null;

    internal static string? Rejection(Item destination, Item rod, Character engineer)
    {
        if (OutpostEquipment.AccessRejection(destination, engineer) is { } reason) { return reason; }
        if (destination.GetComponent<Reactor>() != null)
        {
            if (!ExposedRod.HasFuel(rod)) { return "spent"; }
            if (RadiationSources.ReactorCanLeak(destination, rod))
            {
                if (Diagnostics.Detailed) { DebugTelemetry.ReactorRejected(engineer, rod, destination); }
                return "projected leak";
            }
            if (destination.CurrentHull is not { FireSources.Count: 0 } room) { return "reactor room unsafe"; }
            if (engineer.AIController is not HumanAIController ai || ai.UnreachableHulls.Contains(room)) { return "unreachable"; }
            if (destination.GetComponent<ItemContainer>() is not { Locked: false } container) { return "reactor locked"; }
            if (container.Inventory.AllItems.Any(ExposedRod.HasFuel)) { return "reactor fueled"; }
            return container.Inventory.CanBePut(rod) ? null : "reactor rejects rod";
        }
        if (destination.Prefab.Identifier == OutpostEquipment.Crate)
        {
            // ER normally locks a closed crate. Only its parent storage must already be accessible.
            if (destination.GetComponent<ItemContainer>() is not { } crate ||
                destination.GetComponent<Controller>() is not { } controller) { return "missing crate component"; }
            if (controller.User is { Removed: false } user && user != engineer) { return "crate in use"; }
            return crate.Inventory.CanBePut(rod) || crate.CanBeContained(rod) && SpareRod(crate.Inventory) != null
                ? null : "crate full or incompatible";
        }
        if (destination.GetComponent<Deconstructor>()?.InputContainer is not { ContainedItemCount: 0 } input)
        {
            return "input occupied";
        }
        return input.Inventory.CanBePut(rod) ? null : "input rejects rod";
    }

    private static bool IsNear(ISpatialEntity first, ISpatialEntity second, float distance) =>
        Vector2.DistanceSquared(first.WorldPosition, second.WorldPosition) <= distance * distance;

    private ISpatialEntity RodTarget =>
        Rod.GetRootInventoryOwner() as Character ?? (ISpatialEntity)(Rod.RootContainer ?? Rod);
}
