using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class EngineerCleanup
{
    private const double AirlockSeconds = 5;
    private const double CrateOpenSeconds = 3;
    private const double CrateCloseSeconds = 2;
    private const double DeconstructorSeconds = 20;

    private readonly Character engineer;
    private readonly Submarine submarine;
    private Item? destination;
    private OutpostOceanDisposal? ocean;
    private Item? suit;
    private Item? tongs;
    private Deconstructor? deconstructor;
    private ItemContainer? crate;
    private Controller? crateController;
    private readonly double assignedAt;
    private double deadline;
    private double spentBudget;
    private bool budgetChanged;
    internal TravelTimer Timer { get; }
    private double MinimumSeconds => submarine.Info.IsOutpost ? 75 : 40;
    internal double SecondsRemaining => deadline - Timing.TotalTimeUnpaused;
    private bool suppliesReady;
    private readonly HashSet<Item> skippedGear = new();
    internal bool Skipped(Item item) => skippedGear.Contains(item);
    private bool crateReady;
    private bool tongsRejected;
    private bool pickedUpWithTongs;
    private bool started;
    private bool selectedCrate;
    private double? crateOpenUntil;
    private double? crateCloseUntil;
    private double? processingUntil;

    internal EngineerCleanup(Character engineer, Item rod, Submarine submarine, Choice choice, double now)
    {
        this.engineer = engineer;
        Rod = rod;
        this.submarine = submarine;
        assignedAt = now;
        deadline = now + MinimumSeconds;
        Timer = new TravelTimer(engineer);
        ChangeChoice(choice);
    }

    internal Item Rod { get; }
    internal string DebugStep { get; private set; } = "Prepare cleanup";
    internal Character Responder => engineer;
    internal bool Failed { get; private set; }
    internal bool Completed { get; private set; }
    internal Item? Reactor => destination?.GetComponent<Reactor>() != null ? destination : null;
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
    internal Choice CurrentChoice => new(destination, ocean, suit, tongs);
    internal bool IsCarrying => Rod.GetRootInventoryOwner() == engineer;
    internal bool CanChangeChoice => !IsConfirming && crateOpenUntil == null;
    internal bool CanUseChoice => (destination == null || CanReceive(destination, Rod, engineer)) &&
        (ocean == null || ocean.CanUse(engineer));
    private RadiationPlan? route;
    internal RadiationPlan? Route
    {
        get => route;
        set
        {
            route = value;
            if (value == null || !budgetChanged) { return; }
            if (Timer.Resource != null && !value.Routes.Any(r => Timer.Matches(r.Travel))) { EndTravel("replaced"); }
            double minimum = MinimumSeconds;
            double movement = spentBudget + value.Routes.Sum(r => Timer.Matches(r.Travel) ? Timer.Limit :
                r.Seconds > 0 ? TravelTimer.Allowance(r.Seconds) : 0);
            double actions = ocean != null ? AirlockSeconds : crate != null ? CrateOpenSeconds + CrateCloseSeconds : 0;
            deadline = assignedAt + Math.Max(minimum, movement + actions);
            budgetChanged = false;
            if (Diagnostics.Detailed)
            {
                try
                {
                    DebugTelemetry.Current?.Record("cleanup.budget", engineer, Rod, new
                    {
                        minimum, movement, spentBudget, actions, total = deadline - assignedAt, remaining = SecondsRemaining
                    }, true, "Calculated");
                }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
        }
    }

    internal RadiationRoute? ActiveRoute { get; private set; }

    private void TravelTo(Action<ISpatialEntity> move, RadiationTravel step)
    {
        if (!Timer.Matches(step)) { EndTravel("changed"); }
        ActiveRoute = Route?.Routes.FirstOrDefault(r => r.Travel.Step == step.Step && r.Travel.Resource == step.Resource);
        // A staged crate may need a final correction after the plan ended at the rod.
        Timer.Start(ActiveRoute ?? new RadiationRoute(step, null, step.Target.WorldPosition, 0, 0, 0));
        move(step.Target);
    }

    internal void EndTravel(string reason)
    {
        spentBudget += reason == "arrived" ? Timer.Limit : Timer.Elapsed;
        Timer.End(reason);
    }

    private void Arrived(TravelStep step)
    {
        if (Timer.Step == step) { EndTravel("arrived"); }
    }

    internal void MarkFailed()
    {
        if (Reactor != null) { FailedDestination = Reactor; }
        else { Failed = true; }
    }

    internal void MarkMovementFailed(ISpatialEntity target)
    {
        if (destination != null && target == RadiationRoutePlanner.AccessPoint(destination))
        {
            FailedDestination = destination;
        }
        else { MarkFailed(); }
    }

    internal readonly record struct Choice(Item? Destination, OutpostOceanDisposal? Ocean, Item? Suit, Item? Tongs)
    {
        internal Entity?[] Resources => new Entity?[] { Destination, Ocean?.Airlock, Suit, Tongs };
    }

    internal void ChangeChoice(Choice choice)
    {
        if (ResponseTrace.Enabled)
        {
            ResponseTrace.Write(() => $"cleanup npc={engineer.ID} rod={Rod.ID} dest={choice.Destination?.ID} " +
                $"type={choice.Destination?.Prefab.Identifier} airlock={choice.Ocean?.Airlock.ID} grip={choice.Tongs?.ID}");
        }
        if (ocean != choice.Ocean) { ocean?.CloseExit(); }
        if (destination != choice.Destination)
        {
            DeselectCrate();
            // Borrowed crates are released after the replacement sequence has reserved its gear.
            crateReady = false;
        }
        destination = choice.Destination;
        ocean = choice.Ocean;
        suit = choice.Suit;
        tongs = choice.Tongs;
        deconstructor = destination?.GetComponent<Deconstructor>();
        crate = destination?.Prefab.Identifier == OutpostEquipment.Crate ? destination.GetComponent<ItemContainer>() : null;
        crateController = crate == null ? null : destination?.GetComponent<Controller>();
        suppliesReady = IsCarrying;
        budgetChanged = true;
        if (Diagnostics.Enabled) { DebugTelemetry.Gear(engineer, Rod, suit, tongs, "selected"); }
    }

    internal bool UsesTongs(Item item) => IsCarrying && Rod.ParentInventory == item.OwnInventory &&
        item.Prefab.Identifier == OutpostEquipment.Tongs;

    internal Choice AvailableGear(Choice choice)
    {
        if (choice.Suit is { } newSuit && !engineer.HasEquippedItem(newSuit, InvSlotType.OuterClothes) &&
            (Skipped(newSuit) || suppliesReady || !OutpostEquipment.IsUsableSuit(newSuit) ||
            Protection?.Tasks.CanPlan(newSuit, engineer) == false))
        {
            if (Diagnostics.Detailed) { DebugTelemetry.Gear(engineer, Rod, newSuit, null, "excluded suit"); }
            choice = choice with { Suit = null };
        }
        if (choice.Tongs is { } grip && !(IsCarrying ? UsesTongs(grip) :
                !Skipped(grip) && !tongsRejected && !pickedUpWithTongs && Protection?.Tasks.CanPlan(grip, engineer) != false &&
                grip.OwnInventory?.CanBePut(Rod) == true &&
                (engineer.HasEquippedItem(grip) || grip != tongs || !suppliesReady)))
        {
            if (Diagnostics.Detailed) { DebugTelemetry.Gear(engineer, Rod, null, grip, "excluded tongs"); }
            choice = choice with { Tongs = null };
        }
        return choice;
    }

    internal RadiationTravel[] Remaining(Choice choice) =>
        Travel(engineer, Rod, choice, suppliesReady && choice == CurrentChoice, crateReady && destination == choice.Destination);

    internal static RadiationTravel[] Travel(Character npc, Item rod, Choice choice, bool ready = false, bool crateReady = false)
    {
        var steps = new List<RadiationTravel>();
        bool carrying = rod.GetRootInventoryOwner() == npc;
        if (!carrying && !ready)
        {
            if (choice.Suit is { } suit && !npc.HasEquippedItem(suit) && OutpostEquipment.IsUsableSuit(suit))
            {
                steps.Add(new RadiationTravel(RadiationRoutePlanner.AccessPoint(suit), TravelStep.Suit, suit, SuitAfter: suit, Pickup: true));
            }
            if (choice.Tongs is { Removed: false } tongs && !npc.HasEquippedItem(tongs))
            {
                steps.Add(new RadiationTravel(RadiationRoutePlanner.AccessPoint(tongs), TravelStep.Tongs, tongs, Pickup: true));
            }
        }
        var destination = choice.Destination;
        bool stageCrate = !carrying && !crateReady && destination?.Prefab.Identifier == OutpostEquipment.Crate &&
            (destination.ParentInventory != null || !IsNear(destination, rod, 150));
        if (stageCrate && destination!.GetRootInventoryOwner() != npc)
        {
            steps.Add(new RadiationTravel(RadiationRoutePlanner.AccessPoint(destination), TravelStep.Crate, destination, Pickup: true));
        }
        if (!carrying)
        {
            steps.Add(new RadiationTravel(RadiationRoutePlanner.AccessPoint(rod), TravelStep.Rod, rod, CarrySourceAfter: true));
        }
        if (choice.Ocean is { } ocean) { steps.Add(new RadiationTravel(ocean.Approach, TravelStep.Airlock, ocean.Airlock)); }
        else if (!stageCrate && destination != null)
        {
            steps.Add(new RadiationTravel(RadiationRoutePlanner.AccessPoint(destination), TravelStep.Delivery, destination));
        }
        return steps.ToArray();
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
        if (now >= deadline)
        {
            EndTravel("assignment timeout");
            DebugTelemetry.ReasonForTimeout(engineer, Rod, now - assignedAt);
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
        if (!suppliesReady)
        {
            if (suit != null && !Prepare(suit, OutpostEquipment.IsUsableSuit(suit),
                move, stop, InvSlotType.OuterClothes)) { return true; }
            if (tongs != null && !Prepare(tongs, tongs.OwnInventory?.CanBePut(Rod) == true,
                move, stop, InvSlotType.LeftHand, InvSlotType.RightHand)) { return true; }
            if (Diagnostics.Enabled) { DebugTelemetry.Gear(engineer, Rod, suit, tongs, "preparation ended"); }
            suppliesReady = true;
        }
        if (ocean != null)
        {
            DebugStep = IsCarrying ? "Airlock disposal" : "Pick up rod";
            if (Rod.GetRootInventoryOwner() != engineer)
            {
                if (!OutpostEquipment.CanReachItem(engineer, Rod, allowDepleted: true))
                {
                    TravelTo(move, new(RodTarget, TravelStep.Rod, Rod));
                    return true;
                }
                Arrived(TravelStep.Rod);
                if (!TakeRod()) { return false; }
            }
            bool continuing = ocean.Continue(engineer, Rod, target => TravelTo(move, new(target, TravelStep.Airlock, ocean.Airlock)),
                () => { Arrived(TravelStep.Airlock); stop(); }, out bool released);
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
            Arrived(TravelStep.Crate);
            crateReady = true;
        }

        DebugStep = "Pick up rod";
        if (Rod.GetRootInventoryOwner() != engineer &&
            !OutpostEquipment.CanReachItem(engineer, Rod, allowDepleted: true))
        {
            TravelTo(move, new(RodTarget, TravelStep.Rod, Rod));
            return true;
        }
        Arrived(TravelStep.Rod);
        if (Rod.GetRootInventoryOwner() != engineer && !TakeRod())
        {
            return false;
        }
        DebugStep = "Deliver rod";
        if (crateOpenUntil is { } openUntil && now >= openUntil) { return FailCrate(); }
        if (!engineer.CanInteractWith(destination))
        {
            TravelTo(move, new(destination, TravelStep.Delivery, destination));
            return true;
        }
        DebugStep = crate != null ? "Load crate" : "Transfer rod";
        Arrived(TravelStep.Delivery);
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
        EndTravel("released");
        ocean?.CloseExit();
        if (engineer.Removed) { return; }
        DeselectCrate();
        if (!Rod.Removed && Rod.GetRootInventoryOwner() == engineer)
        {
            // Leave the source recoverable if a transfer failed or the NPC was incapacitated.
            Rod.Drop(engineer);
        }
        // The end-of-update equipment pass handles the empty crate after all new reservations.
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
                Arrived(TravelStep.Crate);
                bool acquired = engineer.Inventory.TryPutItem(destination, engineer,
                    new[] { InvSlotType.RightHand, InvSlotType.LeftHand });
                DebugTelemetry.Received(engineer, destination, "crate", acquired);
                if (acquired && destination.GetRootInventoryOwner() == engineer) { return false; }
                // Use a nearby crate in place if both hands are already occupied.
                if (destination.ParentInventory == null) { return true; }
                return FailCrate();
            }
            TravelTo(move, new(RadiationRoutePlanner.AccessPoint(destination), TravelStep.Crate, destination));
            return false;
        }
        if (IsNear(engineer, Rod, 135) && engineer.CanSeeTarget(RodTarget))
        {
            destination.Drop(engineer);
            return destination.ParentInventory == null || FailCrate();
        }
        TravelTo(move, new(RodTarget, TravelStep.Rod, Rod));
        return false;
    }

    internal void SkipGear(Item item, string reason)
    {
        if (Timer.Resource == item) { EndTravel(reason); }
        budgetChanged = true;
        skippedGear.Add(item);
        if (item == suit) { suit = null; }
        if (item == tongs) { tongs = null; }
        Protection?.Tasks.ReleaseItem(this, item);
        DebugTelemetry.SkipGear(engineer, Rod, item, reason);
    }

    internal bool SkipStalledGear(string reason)
    {
        if (Timer.Step is not (TravelStep.Suit or TravelStep.Tongs) || Timer.Resource is not Item item) { return false; }
        SkipGear(item, reason);
        return true;
    }

    private enum EquipmentResult { Moving, Equipped, Unavailable, Failed }

    private bool Prepare(Item item, bool usable, Action<ISpatialEntity> move, Action stop, params InvSlotType[] slots)
    {
        var result = GetEquipment(item, usable, move, slots);
        if (result == EquipmentResult.Equipped) { Arrived(item == suit ? TravelStep.Suit : TravelStep.Tongs); return true; }
        if (result == EquipmentResult.Moving)
        {
            DebugStep = item == suit ? "Acquire suit" : "Acquire tongs";
            return false;
        }
        stop();
        SkipGear(item, result == EquipmentResult.Failed ? "equip failed" : "equipment unavailable");
        DebugStep = "Replan without equipment";
        // The next review evaluates the remaining route with actual protection before pickup.
        return false;
    }

    private EquipmentResult GetEquipment(Item item, bool usable, Action<ISpatialEntity> move, InvSlotType[] slots)
    {
        if (Equipped()) { return EquipmentResult.Equipped; }
        if (!usable || !OutpostEquipment.CanAccess(item, engineer, Protection?.Tasks)) { return EquipmentResult.Unavailable; }
        if (!OutpostEquipment.CanReachItem(engineer, item, tasks: Protection?.Tasks))
        {
            TravelTo(move, new(RadiationRoutePlanner.AccessPoint(item), item == suit ? TravelStep.Suit : TravelStep.Tongs, item));
            return EquipmentResult.Moving;
        }
        Inspect?.Invoke(engineer, item.ParentInventory);
        if (Equip()) { return EquipmentResult.Equipped; }
        if (item == suit && engineer.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes) is { } previousSuit)
        {
            previousSuit.Drop(engineer);
            if (Equip()) { return EquipmentResult.Equipped; }
            engineer.Inventory.TryPutItem(previousSuit, engineer, slots);
        }
        return EquipmentResult.Failed;

        bool Equipped() => item == suit ? engineer.HasEquippedItem(item, InvSlotType.OuterClothes) :
            engineer.HasEquippedItem(item, predicate: CharacterInventory.IsHandSlotType);

        bool Equip()
        {
            bool result = item == suit && Protection is { } gear
                ? gear.Equip(engineer, item, new[] { Rod })
                : engineer.Inventory.TryPutItem(item, engineer, slots);
            if (Diagnostics.Enabled) { DebugTelemetry.Received(engineer, item, item == suit ? "suit" : "tongs", result); }
            return Equipped();
        }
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
                DebugTelemetry.Transfer(engineer, Rod, tongs, "tongs", true);
                pickedUpWithTongs = true;
                if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"pickup rod={Rod.ID} npc={engineer.ID} tongs={tongs.ID}"); }
                return true;
            }
            DebugTelemetry.Transfer(engineer, Rod, tongs, "tongs", false);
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
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"manual pickup rod={Rod.ID} npc={engineer.ID} success={pickedUp}"); }
        DebugTelemetry.Transfer(engineer, Rod, null, "manual", pickedUp);
        if (!pickedUp) { MarkFailed(); }
        return pickedUp;
    }

    internal static bool CanReceive(Item destination, Item rod, Character engineer)
    {
        return OutpostEquipment.IsAvailableTo(destination, engineer) && AcceptsRod(destination, rod, engineer);
    }

    internal static bool AcceptsRod(Item destination, Item rod, Character engineer)
    {
        if (destination.GetComponent<Reactor>() != null)
        {
            if (!ExposedRod.HasFuel(rod)) { return false; }
            if (RadiationSources.ReactorCanLeak(destination, rod))
            {
                if (Diagnostics.Detailed) { DebugTelemetry.ReactorRejected(engineer, rod, destination); }
                return false;
            }
            return destination.CurrentHull is { FireSources.Count: 0 } room &&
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
