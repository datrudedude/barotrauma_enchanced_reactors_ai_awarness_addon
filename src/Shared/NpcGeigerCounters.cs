using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class NpcGeigerCounters(IndirectRadiationResponse radiation, CleanupAssignments cleanup, ResponseTasks tasks)
{
    private const double SearchInterval = 5;
    private const double RetryDelay = 12;
    private const double PickupDeadline = 30;
    private static readonly InvSlotType[] DisplayHands = { InvSlotType.RightHand, InvSlotType.LeftHand };
    private readonly GeigerSuspicion suspicion = new();
    private readonly Dictionary<Character, CounterUse> users = new();
    private readonly Dictionary<Character, Presentation> displayed = new();
    private readonly Dictionary<Character, Pickup> pickups = new();
    private readonly Dictionary<Character, double> retryPickupAt = new();
    private double nextUpdate;
    private double nextSearch;

    internal void Update()
    {
        // Release the hands for work on the next AI update, independently of the scan timer.
        foreach (var (npc, _) in displayed)
        {
            var state = users[npc];
            if (!IsHeld(npc, state.Counter) || !state.OwnsSwitch || !GeigerCounter.IsCharged(state.Counter) || !CanDisplay(npc))
            {
                StowCounter(npc, state);
            }
        }
        foreach (var (npc, use) in users)
        {
            if (use.OwnsSwitch && ResponseTasks.HasPlayerOrder(npc))
            {
                ReleaseSwitch(npc, use);
                use.OwnsSwitch = false;
            }
        }
        double now = Timing.TotalTimeUnpaused;
        if ((now < nextUpdate && pickups.Count == 0) || !radiation.SupportsCounters) { return; }
        // Native movement can finish and yield to idle work between two scan ticks.
        if (pickups.Count > 0)
        {
            foreach (var (npc, pickup) in pickups.ToArray()) { UpdatePickup(npc, pickup, now); }
        }
        if (now < nextUpdate) { return; }
        nextUpdate = now + 1;

        var station = Level.Loaded?.StartOutpost;
        var residents = station?.Info.GetOutpostNPCs().ToHashSet();
        var eligible = Character.CharacterList.Where(npc => npc.IsBot && npc.Inventory != null && ResponseEligibility.CanWork(npc) &&
            npc.AIController is HumanAIController && npc.CurrentHull?.Submarine is { Removed: false } sub &&
            (sub == station ? OutpostResponse.IsStaff(npc, sub, residents!) :
                SubmarineRodResponse.IsPlayerSubmarine(sub) && SubmarineRodResponse.CanRespond(npc))).ToHashSet();
        foreach (var (npc, state) in users.ToArray())
        {
            if (eligible.Contains(npc) && CounterInInventory(npc) == state.Counter) { continue; }
            ReleaseSwitch(npc, state);
            StowCounter(npc, state);
            users.Remove(npc);
        }

        bool sampled = false;
        Item[]? available = null;
        foreach (var npc in eligible)
        {
            if (CounterInInventory(npc) is { } counter)
            {
                if (!sampled) { suspicion.Sample(); sampled = true; }
                if (!users.TryGetValue(npc, out var state))
                {
                    users.Add(npc, state = new CounterUse(counter, now + Random.Shared.NextDouble() * 45));
                }
                Scan(npc, npc.CurrentHull!, state, now);
                if (state.OwnsSwitch && CanDisplay(npc)) { DisplayCounter(npc, state.Counter); }
                else { StowCounter(npc, state); }
                continue;
            }
            if (now < nextSearch || now < retryPickupAt.GetValueOrDefault(npc) || pickups.ContainsKey(npc) ||
                !Eligible(npc) || !ItemPrefab.Prefabs.TryGet(GeigerCounter.Id, out var prefab) ||
                GeigerCounter.FreeSlot(npc.Inventory, prefab) < 0) { continue; }
            available ??= Item.ItemList.Where(GeigerCounter.IsCharged).ToArray();
            var target = FindCounter(npc, available);
            if (target == null) { continue; }
            tasks.Personal(npc, "counter", ResponseTaskKind.CounterPickup, () => Eligible(npc),
                () => StartPickup(npc), target);
        }
        if (now >= nextSearch)
        {
            nextSearch = now + SearchInterval;
            foreach (var npc in retryPickupAt.Keys.Where(npc => npc.Removed || retryPickupAt[npc] <= now).ToArray()) { retryPickupAt.Remove(npc); }
        }
    }

    internal void Reset()
    {
        foreach (var (npc, use) in users)
        {
            ReleaseSwitch(npc, use);
            StowCounter(npc, use);
        }
        users.Clear();
        foreach (var npc in pickups.Keys.ToArray()) { StopPickup(npc); }
        retryPickupAt.Clear();
        suspicion.Reset();
        nextUpdate = 0;
        nextSearch = 0;
    }

    private bool Eligible(Character npc) => npc.Inventory != null &&
        (npc.HasJob("engineer") || npc.HasJob("medicaldoctor") || GeigerCounter.IsSecurity(npc)) &&
        CounterInInventory(npc) == null && npc.CurrentHull?.Submarine is { Removed: false } sub &&
        (sub == Level.Loaded?.StartOutpost ? OutpostResponse.IsStaff(npc, sub, sub.Info.GetOutpostNPCs().ToHashSet()) :
            SubmarineRodResponse.IsPlayerSubmarine(sub) && SubmarineRodResponse.CanRespond(npc));

    private Item? FindCounter(Character npc, IEnumerable<Item> available) =>
        available.Where(item => !tasks.IsReservedForOther(item, npc) && CanCollect(npc, item))
                .OrderBy(item => OutpostEquipment.SupplyTier(item, npc))
                .ThenBy(item => Vector2.DistanceSquared(npc.WorldPosition, RadiationRoutePlanner.AccessPoint(item).WorldPosition))
                .FirstOrDefault(item => OutpostEquipment.HasPickupRoute(npc, item));

    private bool StartPickup(Character npc)
    {
        double now = Timing.TotalTimeUnpaused;
        if (!CanSearch(npc) || now < retryPickupAt.GetValueOrDefault(npc) ||
            !ItemPrefab.Prefabs.TryGet(GeigerCounter.Id, out var prefab) ||
            GeigerCounter.FreeSlot(npc.Inventory, prefab) < 0) { return false; }
        var target = FindCounter(npc, Item.ItemList.Where(GeigerCounter.IsCharged));
        if (target == null) { retryPickupAt[npc] = now + RetryDelay; return false; }
        var goal = PickupGoal(npc, target);
        var pickup = new Pickup(target, goal, now + PickupDeadline);
        if (!tasks.Reserve(npc, pickup, target)) { return false; }
        if (!tasks.TryStart(npc, ResponseTaskKind.CounterPickup, pickup, () => StopPickup(npc), () =>
            ResponseEligibility.CanWork(npc) && !target.Removed && GeigerCounter.FreeSlot(npc.Inventory, target.Prefab) >= 0))
        {
            tasks.Release(pickup);
            return false;
        }
        tasks.Describe(npc, target, "Collect charged counter");
        pickups.Add(npc, pickup);
        ResponseObjectives.Activate(npc, goal);
        return true;
    }

    private bool CanSearch(Character npc)
    {
        if ((!npc.HasJob("engineer") && !npc.HasJob("medicaldoctor") && !GeigerCounter.IsSecurity(npc)) ||
            CounterInInventory(npc) != null || cleanup.IsResponding(npc) || ThreatAvoidance.HasEmergencyWork(npc)) { return false; }
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        if (ResponseTasks.IsFeasible(manager.CurrentOrder)) { return false; }
        return manager.CurrentObjective is not { Abandon: false, IsCompleted: false } current ||
            ResponseObjectives.Background(npc, manager, current) ||
            pickups.GetValueOrDefault(npc)?.Goal == current;
    }

    internal bool UsesCounter(Character npc, Item item) =>
        users.TryGetValue(npc, out var use) && use.Counter == item;

    private bool CanCollect(Character npc, Item item)
    {
        if (!GeigerCounter.IsCharged(item) || item.GetRootInventoryOwner() == npc ||
            !tasks.CanPlan(item, npc)) { return false; }
        var source = RadiationRoutePlanner.AccessPoint(item);
        return (source == item || source is Character || source is Item storage && OutpostEquipment.StoragePriority(storage) > 0) &&
            RadiationRoutePlanner.RoomOf(source) is { } room &&
            room.Submarine == npc.CurrentHull?.Submarine && ThreatAvoidance.IsSafeFor(npc, room) &&
            !radiation.IsKnownDanger(npc, room) && !((HumanAIController)npc.AIController).UnreachableHulls.Contains(room);
    }

    private void UpdatePickup(Character npc, Pickup pickup, double now)
    {
        var item = pickup.Item;
        if (!ResponseEligibility.CanWork(npc) || npc.AIController is not HumanAIController ai ||
            !npc.IsBot || npc.Inventory == null || npc.CurrentHull?.Submarine is not { Removed: false } sub ||
            (sub == Level.Loaded?.StartOutpost ? !OutpostResponse.IsStaff(npc, sub, sub.Info.GetOutpostNPCs().ToHashSet()) :
                !SubmarineRodResponse.IsPlayerSubmarine(sub) || !SubmarineRodResponse.CanRespond(npc)))
        {
            Stop("ineligible");
            return;
        }
        if (!item.Removed && item.ParentInventory == npc.Inventory)
        {
            tasks.FinishPersonal(npc, "counter");
            tasks.Reason(npc, "counter collected");
            StopPickup(npc);
            return;
        }
        if (ResponseTasks.HasPlayerOrder(npc) || !CanSearch(npc)) { Stop("worker busy"); return; }
        if (item.Removed || !CanCollect(npc, item)) { Stop("counter unavailable"); return; }
        int slot = GeigerCounter.FreeSlot(npc.Inventory, item.Prefab);
        if (slot < 0) { Stop("no slot"); return; }
        if (now >= pickup.Expires) { Stop("deadline", retry: true); return; }

        var goal = pickup.Goal;
        var target = RadiationRoutePlanner.AccessPoint(item);
        bool changed = goal.Target != target;
        bool reached = OutpostEquipment.CanReachItem(npc, item);
        if (Diagnostics.Detailed && (reached || changed || goal.IsCompleted || now >= pickup.NextReport))
        {
            DebugTelemetry.CounterTravel(npc, item, goal, pickup.Expires - now, null);
            pickup.NextReport = now + 1;
        }
        if (reached)
        {
            radiation.InspectInventory(npc, item.ParentInventory);
            bool transferred = npc.Inventory.TryPutItem(item, slot, allowSwapping: false, allowCombine: false, user: npc);
            DebugTelemetry.Received(npc, item, "counter", transferred);
            if (item.ParentInventory != npc.Inventory) { Stop("transfer failed", retry: true); return; }
            tasks.FinishPersonal(npc, "counter");
            tasks.Reason(npc, "counter collected");
            StopPickup(npc);
            return;
        }
        if (changed) { pickup.Progress = new MovementProgress(); }
        if (pickup.Progress.IsStalled(npc, target, true, now)) { Stop("stalled", retry: true); return; }
        if (!changed && !goal.IsCompleted)
        {
            if (goal.Abandon) { Stop("abandoned", retry: true); }
            return;
        }
        if (!changed && now < pickup.NextApproach) { return; }
        var manager = ai.ObjectiveManager;
        goal.Abandon = true;
        manager.Objectives.Remove(goal);
        pickup.Goal = PickupGoal(npc, item, closer: !changed);
        pickup.NextApproach = now + 0.25;
        ResponseObjectives.Activate(npc, pickup.Goal);
        DebugTelemetry.Approach(npc, item, changed ? "target moved" : "completed outside reach");

        void Stop(string reason, bool retry = false)
        {
            if (retry) { retryPickupAt[npc] = now + RetryDelay; }
            DebugTelemetry.CounterTravel(npc, item, pickup.Goal, pickup.Expires - now, reason);
            tasks.Reason(npc, reason);
            StopPickup(npc);
        }
    }

    private void StopPickup(Character npc)
    {
        if (!pickups.Remove(npc, out var pickup)) { return; }
        tasks.End(npc, pickup);
        tasks.Release(pickup);
        if (!npc.Removed)
        {
            pickup.Goal.Abandon = true;
            ((HumanAIController)npc.AIController).ObjectiveManager.Objectives.Remove(pickup.Goal);
        }
    }

    private bool CanDisplay(Character npc)
    {
        if (!npc.IsBot || !ResponseEligibility.CanWork(npc) || npc.BothHandsDisabled ||
            npc.AIController is not HumanAIController ai || ResponseTasks.IsFeasible(ai.ObjectiveManager.CurrentOrder) ||
            ai.ObjectiveManager.CurrentObjective is { Abandon: false, IsCompleted: false } current &&
                current is not (AIObjectiveIdle { Behavior: not AIObjectiveIdle.BehaviorType.StayInHull } or ThreatAvoidanceMovement)) { return false; }
        return !cleanup.IsResponding(npc) && !ThreatAvoidance.HasEmergencyWork(npc);
    }

    private void DisplayCounter(Character npc, Item counter)
    {
        if (IsHeld(npc, counter)) { return; }
        var inventory = npc.Inventory;
        int origin = Enumerable.Range(0, inventory.Capacity).FirstOrDefault(index =>
            inventory.SlotTypes[index] == InvSlotType.Any && inventory.GetItemAt(index) == counter, -1);
        if (origin < 0) { return; }
        foreach (var hand in DisplayHands)
        {
            int slot = inventory.FindLimbSlot(hand);
            if (slot < 0 || inventory.GetItemAt(slot) != null) { continue; }
            // The indexed inventory operation can keep an item's original slot while equipping it.
            inventory.RemoveItem(counter);
            if (inventory.TryPutItem(counter, slot, allowSwapping: false, allowCombine: false, user: npc) &&
                inventory.GetItemInLimbSlot(hand) == counter)
            {
                displayed[npc] = new Presentation(origin, counter.UnequipAutomatically);
                counter.UnequipAutomatically = false;
                return;
            }
            if (!inventory.TryPutItem(counter, origin, allowSwapping: false, allowCombine: false, user: npc))
            {
                GeigerCounter.SetSwitch(counter, false);
                counter.Drop(npc);
                return;
            }
        }
    }

    private void StowCounter(Character npc, CounterUse use)
    {
        var counter = use.Counter;
        if (!displayed.Remove(npc, out var presentation)) { return; }
        counter.UnequipAutomatically = presentation.UnequipAutomatically;
        if (!IsHeld(npc, counter)) { return; }
        int origin = presentation.OriginalSlot;
        var inventory = npc.Inventory;
        if (origin < inventory.Capacity && inventory.SlotTypes[origin] == InvSlotType.Any && TryStow(origin)) { return; }
        int slot = GeigerCounter.FreeSlot(inventory, counter.Prefab);
        if (slot >= 0 && slot != origin && TryStow(slot)) { return; }

        ReleaseSwitch(npc, use);
        use.OwnsSwitch = false;
        counter.Drop(npc);

        bool TryStow(int slotIndex) => inventory.GetItemAt(slotIndex) == null && inventory.TryPutItem(counter, slotIndex,
            allowSwapping: false, allowCombine: false, user: npc) && !IsHeld(npc, counter);
    }

    private static bool IsHeld(Character npc, Item counter) => !counter.Removed && npc.Inventory is { } inventory &&
        counter.ParentInventory == inventory && (inventory.GetItemInLimbSlot(InvSlotType.RightHand) == counter ||
            inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == counter);

    private void Scan(Character npc, Hull room, CounterUse use, double now)
    {
        if (ResponseTasks.HasPlayerOrder(npc)) { return; }
        bool known = radiation.HasKnownSourceNearby(npc, room);
        if (known) { use.KeepOnUntil = now + 6; }
        suspicion.ObserveUrgentCues(npc, use.CurrentCues);
        bool urgent = use.CurrentCues.Any(cue => !use.PreviousCues.Contains(cue));
        (use.CurrentCues, use.PreviousCues) = (use.PreviousCues, use.CurrentCues);

        bool switchedOn = GeigerCounter.IsSwitchedOn(use.Counter);
        if (use.OwnsSwitch && !switchedOn) { use.OwnsSwitch = false; }
        if (use.MeasurementRoom != room || !radiation.IsCounterActive(npc, use.Counter))
        {
            use.MeasurementRoom = room;
            use.MeasurementSince = now;
        }
        if (!known && use.PreviousCues.Count == 0 && now - use.MeasurementSince >= 3 &&
            radiation.WasCounterQuiet(npc, use.Counter, now - 3))
        {
            use.QuietRoom = room;
            use.QuietUntil = now + 15;
        }
        bool cautious = use.PreviousCues.Count != 0 || (use.QuietRoom != room || now >= use.QuietUntil) &&
            suspicion.HasEnvironmentalCue(npc, room);
        if (cautious && !use.Cautious)
        {
            if (use.OwnsSwitch) { use.ScanUntil = Math.Max(use.ScanUntil, use.ScanStarted + 12); }
            else { use.NextScan = Math.Min(use.NextScan, now + Pause(cautious: true)); }
        }
        use.Cautious = cautious;

        if (switchedOn && !use.OwnsSwitch) { return; }
        if (urgent) { use.ScanUntil = Math.Max(use.ScanUntil, now + 12); }
        if (use.OwnsSwitch)
        {
            if (now >= use.KeepOnUntil && now >= use.ScanUntil && GeigerCounter.SetSwitch(use.Counter, false))
            {
                use.OwnsSwitch = false;
                use.NextScan = now + Pause(cautious);
            }
            return;
        }
        if ((urgent || now < use.KeepOnUntil || now >= use.NextScan) && GeigerCounter.SetSwitch(use.Counter, true))
        {
            use.OwnsSwitch = true;
            use.ScanStarted = now;
            use.ScanUntil = now + (cautious ? 12 : 6);
        }
    }

    private static double Pause(bool cautious) => cautious ? Random.Shared.Next(20, 36) : Random.Shared.Next(45, 76);

    private Item? CounterInInventory(Character npc)
    {
        var tracked = users.GetValueOrDefault(npc)?.Counter;
        return tracked != null && IsCarried(tracked) ? tracked : npc.Inventory.AllItems.FirstOrDefault(IsCarried);

        bool IsCarried(Item item) => item.ParentInventory == npc.Inventory && GeigerCounter.IsCharged(item);
    }

    private static void ReleaseSwitch(Character npc, CounterUse use)
    {
        if (use.OwnsSwitch && !use.Counter.Removed &&
            (use.Counter.GetRootInventoryOwner() is not Character owner || owner == npc))
        {
            GeigerCounter.SetSwitch(use.Counter, false);
        }
    }

    private static AIObjectiveGoTo PickupGoal(Character npc, Item item, bool closer = false) =>
        new PickupTravel(RadiationRoutePlanner.AccessPoint(item), npc, ((HumanAIController)npc.AIController).ObjectiveManager, closer)
        {
            PriorityGetter = () => ResponseTasks.HasPlayerOrder(npc) ? 0f :
                ResponseObjectives.Priority(npc, ((HumanAIController)npc.AIController).ObjectiveManager, 3f)
        };

    private sealed class Pickup(Item item, AIObjectiveGoTo goal, double expires)
    {
        internal Item Item { get; } = item;
        internal AIObjectiveGoTo Goal { get; set; } = goal;
        internal double Expires { get; } = expires;
        internal MovementProgress Progress { get; set; } = new();
        internal double NextApproach, NextReport;
    }

    private readonly record struct Presentation(int OriginalSlot, bool UnequipAutomatically);

    private sealed class CounterUse(Item counter, double nextScan)
    {
        internal Item Counter { get; } = counter;
        internal double NextScan = nextScan;
        internal double ScanStarted;
        internal double ScanUntil;
        internal double KeepOnUntil;
        internal bool OwnsSwitch;
        internal bool Cautious;
        internal Hull? MeasurementRoom;
        internal double MeasurementSince;
        internal Hull? QuietRoom;
        internal double QuietUntil;
        internal HashSet<Entity> CurrentCues = new();
        internal HashSet<Entity> PreviousCues = new();
    }
}
