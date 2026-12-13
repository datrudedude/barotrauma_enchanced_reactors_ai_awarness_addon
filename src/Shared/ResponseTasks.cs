using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

// Higher priorities may replace an existing addon task. Native emergencies and orders are evaluated separately.
internal enum ResponseTaskKind { ProtectionReturn, CounterPickup, GeigerAvoidance, RodAvoidance, Treatment, RodCleanup, Arrest, Firefighting }

internal sealed class ResponseTasks
{
    private readonly Dictionary<Character, Assignment> active = new();
    private readonly Dictionary<Entity, object> reservations = new();
    private readonly Dictionary<Item, Pickup> pickups = new();
    private sealed record Pickup(Character Worker, Character Holder, bool CanDrop);
    private readonly Dictionary<Item, Character> borrowed = new();
    internal Func<Character, bool> HasKnownThreat { get; set; } = _ => false;
    internal Func<Character, Item, bool> UsesCounter { get; set; } = (_, _) => false;
    private readonly HashSet<Character> changed = new();
    private double nextReview;

    internal IEnumerable<DebugJob> DebugJobs => active.Select(pair =>
        new DebugJob(pair.Key, pair.Value.Kind, pair.Value.Target, pair.Value.Step,
            reservations.Where(r => ReferenceEquals(r.Value, pair.Value.Owner)).Select(r => r.Key).ToArray(),
            (pair.Value.Owner as EngineerCleanup)?.Route ?? Decontamination.DebugRoute(pair.Value.Owner),
            (pair.Value.Owner as EngineerCleanup)?.Timer ?? Decontamination.DebugTimer(pair.Value.Owner),
            (pair.Value.Owner as EngineerCleanup)?.SecondsRemaining));

    internal void Describe(Character npc, Entity target, string step)
    {
        if (!active.TryGetValue(npc, out var job)) { return; }
        job.Target = target;
        job.Step = step;
        try { DebugTelemetry.Current?.Assigned(npc, job.Kind, target, step); }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal void Step(Character npc, string step)
    {
        if (!active.TryGetValue(npc, out var job) || job.Step == step) { return; }
        job.Step = step;
        try
        {
            DebugTelemetry.Current?.Record("task.stage", npc, job.Target, new { kind = job.Kind.ToString(), step });
            DebugTelemetry.Current?.Log(npc, job.Target, $"{job.Kind}: {step}");
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal ResponseTasks(ThreatEvents events)
    {
        events.Raised += occurrence =>
        {
            if (occurrence is ThreatKnowledgeChanged knowledge)
            {
                changed.Add(knowledge.Npc);
                if (ResponseTrace.Enabled)
                {
                    var threat = knowledge.Observation.Threat;
                    ResponseTrace.Write(() => $"npc={knowledge.Npc.ID} {knowledge.Observation.GetType().Name} source={threat.Key.Entity?.ID} level={threat.Level} room={threat.Place?.Room.ID}");
                }
            }
        };
    }

    internal bool CanStart(Character npc, ResponseTaskKind kind) => Blocker(npc, kind) == null;

    internal string? Blocker(Character npc, ResponseTaskKind kind) =>
        npc.Removed || npc.IsDead ? "unavailable" : HasPlayerOrder(npc) ? "player order" :
        active.TryGetValue(npc, out var current) && current.Kind >= kind ? "equal or higher task priority" : null;

    internal bool TryStart(Character npc, ResponseTaskKind kind, object owner, Action stop, Func<bool>? valid = null)
    {
        if (!CanStart(npc, kind)) { return false; }
        if (active.TryGetValue(npc, out var prior)) { prior.Reason = $"superseded by {kind}"; }
        Stop(npc);
        active.Add(npc, new(kind, owner, stop, valid));
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"start npc={npc.ID} task={kind}"); }
        return true;
    }

    internal void End(Character npc, object owner)
    {
        if (active.TryGetValue(npc, out var current) && ReferenceEquals(current.Owner, owner))
        {
            try { DebugTelemetry.Current?.Ended(npc, current.Kind, current.Target, current.Reason); }
            catch (Exception error) { Diagnostics.Fault(error); }
            active.Remove(npc);
        }
    }

    internal bool IsReserved(Entity resource, object? except = null) =>
        reservations.TryGetValue(resource, out var owner) && !ReferenceEquals(owner, except);

    internal bool IsReservedForOther(Item item, Character npc) =>
        IsReserved(item, active.GetValueOrDefault(npc)?.Owner);

    // A conscious donor keeps control of their inventory. Only the committed job can request a drop.
    internal bool CanPlan(Item item, Character worker)
    {
        var holder = item.GetRootInventoryOwner() as Character;
        bool requestDrop = holder != null && holder != worker && !holder.IsDead && !holder.IsUnconscious;
        bool allowed = requestDrop ? CanGive(item, holder!, worker) : OutpostEquipment.CanAccess(item, worker, this);
        if (Diagnostics.Detailed)
        {
            try { DebugTelemetry.Current?.Equipment(worker, item, holder, requestDrop, allowed); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return allowed;
    }

    internal bool CanSpareSuit(Character holder) => !HasKnownThreat(holder) &&
        (holder.IsUnconscious || !ThreatAvoidance.HasEmergencyWork(holder) &&
            (!active.TryGetValue(holder, out var task) || task.Kind is ResponseTaskKind.CounterPickup or ResponseTaskKind.ProtectionReturn));

    private bool CanGive(Item item, Character holder, Character worker) =>
        holder.IsBot && !holder.IsPlayer && ResponseEligibility.CanWork(holder) &&
        OutpostEquipment.CanShare(item, holder, worker) && OutpostEquipment.ContainersAccessible(item, holder) &&
        (!OutpostEquipment.WornByLiving(item, holder) || CanSpareSuit(holder)) &&
        !InUse(holder, item);

    private bool InUse(Character holder, Item item)
    {
        if (holder.AIController is not HumanAIController ai || UsesCounter(holder, item) ||
            GeigerCounter.IsCharged(item) && GeigerCounter.IsSwitchedOn(item) ||
            holder.PickingItem == item || holder.IsAnySelectedItem(item) ||
            holder.HeldItems.Contains(item) && (holder.IsKeyDown(InputType.Use) ||
                holder.IsKeyDown(InputType.Aim) || holder.IsKeyDown(InputType.Shoot))) { return true; }
        var manager = ai.ObjectiveManager;
        return Needs(manager.CurrentObjective) || Needs(manager.ForcedOrder) ||
            manager.CurrentOrders.Any(order => Needs(order.Objective));

        bool Needs(AIObjective? goal) => goal is { Abandon: false, IsCompleted: false } &&
            (goal is AIObjectiveGetItem get && get.TargetItem == item ||
             goal is AIObjectiveContainItem contain && contain.ItemToContain == item ||
             goal is AIObjectiveOperateItem operate && (operate.OperateTarget == item || operate.Component?.Item == item) ||
             goal.SubObjectives.Any(Needs));
    }

    // Track only gear acquired for work. A sprayer keeps its installed tank.
    internal void ReleaseUnusedEquipment()
    {
        if (borrowed.Count == 0) { return; }
        foreach (var (item, worker) in borrowed.ToArray())
        {
            if (!item.Removed && !worker.Removed && !worker.IsDead && IsReserved(item)) { continue; }
            if (item.Removed || worker.Removed || worker.IsDead || worker.IsPlayer || !worker.IsBot ||
                item.GetRootInventoryOwner() != worker || item.ParentInventory?.Owner is Item device &&
                Decontamination.IsSprayer(device))
            {
                borrowed.Remove(item);
                continue;
            }
            if (active.ContainsKey(worker) || !ResponseEligibility.CanWork(worker) || InUse(worker, item) ||
                !Decontamination.IsSprayer(item) && item.OwnInventory?.AllItems.Any() == true) { continue; }
            item.Drop(worker);
            borrowed.Remove(item);
        }
    }

    internal bool Reserve(Character worker, object owner, params Entity?[] resources)
    {
        if (resources.Any(resource => resource != null && IsReserved(resource, owner))) { return false; }
        foreach (var resource in resources)
        {
            if (resource is Item gear && gear.GetRootInventoryOwner() != worker &&
                (Decontamination.IsSprayer(gear) || Decontamination.IsChargedTank(gear) ||
                 gear.Prefab.Identifier == OutpostEquipment.Tongs || gear.Prefab.Identifier == OutpostEquipment.Crate))
            {
                borrowed[gear] = worker;
            }
            if (resource is Item item && item.GetRootInventoryOwner() is Character holder && holder != worker &&
                !pickups.ContainsKey(item) &&
                !(item.ParentInventory?.Owner is Item device && Decontamination.IsSprayer(device)))
            {
                pickups[item] = new(worker, holder, holder.IsBot && !holder.IsDead);
                TracePickup(worker, item, holder, "Reserved equipment");
            }
            if (ResponseTrace.Enabled && resource != null) { ResponseTrace.Write(() => $"reserve {resource.ID} for {owner.GetType().Name}"); }
            if (resource != null) { reservations[resource] = owner; }
            if (Diagnostics.Enabled)
            {
                try
                {
                    if (resource != null) { DebugTelemetry.Current?.Resource(owner, resource, true); }
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
        }
        // Replans and firefighting may reserve gear after the job has started.
        if (active.TryGetValue(worker, out var current) && ReferenceEquals(current.Owner, owner))
        {
            ReviewPickups(worker);
        }
        return true;
    }

    internal bool RequestNearbySuit(Character worker, Item suit)
    {
        if (!active.TryGetValue(worker, out var task) || IsReserved(suit) ||
            !Reserve(worker, task.Owner, suit)) { return false; }
        ReleaseItem(task.Owner, suit);
        return suit.ParentInventory == null;
    }

    // Native objectives can run before the post-update hook sees a newly conscious holder.
    internal void ReviewPickups(Character worker)
    {
        if (pickups.Count == 0 || !active.TryGetValue(worker, out var task)) { return; }
        foreach (var (item, pickup) in pickups.ToArray())
        {
            if (pickup.Worker != worker || !ReferenceEquals(reservations.GetValueOrDefault(item), task.Owner)) { continue; }
            var holder = pickup.Holder;
            if (!item.Removed && !holder.Removed && item.GetRootInventoryOwner() == holder &&
                (holder.IsDead || holder.IsUnconscious)) { continue; }
            pickups.Remove(item);
            if (item.Removed || holder.Removed) { continue; }
            if (item.GetRootInventoryOwner() == worker)
            {
                TracePickup(worker, item, holder, "Collected equipment");
                continue;
            }
            if (item.GetRootInventoryOwner() == holder && pickup.CanDrop &&
                ResponseEligibility.CanWork(worker) && !HasPlayerOrder(worker) &&
                CanGive(item, holder, worker))
            {
                item.Drop(holder);
                if (item.ParentInventory == null)
                {
                    TracePickup(worker, item, holder, "Awake NPC dropped reserved equipment");
                    continue;
                }
            }
            TracePickup(worker, item, holder, "Equipment access changed");
        }
    }

    private static void TracePickup(Character worker, Item item, Character holder, string action)
    {
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Record("equipment.handoff", worker, item,
                    new { action, holder = holder.ID, holder.IsDead, holder.IsUnconscious, item.Condition });
                DebugTelemetry.Current?.Log(worker, item, $"{action}, holder #{holder.ID}");
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"{action} npc={worker.ID} item={item.ID} holder={holder.ID}"); }
    }

    internal void Release(object owner, Entity? keep = null)
    {
        foreach (var resource in reservations.Where(pair => ReferenceEquals(pair.Value, owner) && pair.Key != keep)
            .Select(pair => pair.Key).ToArray())
        {
            reservations.Remove(resource);
            if (resource is Item item) { pickups.Remove(item); }
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Resource(owner, resource, false);
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"release {resource.ID} from {owner.GetType().Name}"); }
        }
    }

    internal void ReleaseItem(object owner, Item? item) => ReleaseResource(owner, item);

    internal void ReleaseResource(object owner, Entity? item)
    {
        if (item != null && reservations.TryGetValue(item, out var reserved) && ReferenceEquals(owner, reserved))
        {
            reservations.Remove(item);
            if (item is Item gear) { pickups.Remove(gear); }
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Resource(owner, item, false);
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"release {item.ID} from {owner.GetType().Name}"); }
        }
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        bool review = now >= nextReview;
        if (review) { nextReview = now + 0.25; }
        var affected = changed.Count == 0 ? null : changed.ToHashSet();
        changed.Clear();
        foreach (var (npc, task) in active.ToArray())
        {
            bool available = ResponseEligibility.CanWork(npc);
            bool ordered = available && HasPlayerOrder(npc);
            if (available && !ordered) { ReviewPickups(npc); }
            if (!available || ordered ||
                (review || affected?.Contains(npc) == true) && task.Valid?.Invoke() == false)
            {
                task.Reason = !available ? "worker unavailable" : ordered ? "player order" : "task conditions invalid";
                Stop(npc);
                if (!npc.Removed && !npc.IsDead && npc.AIController is HumanAIController ai)
                {
                    ai.ObjectiveManager.SortObjectives();
                }
            }
        }
    }

    internal static bool HasPlayerOrder(Character npc)
    {
        if (npc.AIController is not HumanAIController ai) { return false; }
        var orders = ai.ObjectiveManager.CurrentOrders;
        for (int index = orders.Count - 1; index >= 0; index--)
        {
            // Checking an objective can dismiss that order in the native manager.
            if (index >= orders.Count) { continue; }
            var order = orders[index];
            if (order.ManualPriority > 0 && (order.OrderGiver is { IsPlayer: true } ||
                order.OrderGiver == null && npc.IsOnPlayerTeam) && IsFeasible(order.Objective))
            {
                return true;
            }
        }
        return false;
    }

    internal static bool IsFeasible(AIObjective? objective) =>
        objective is { Abandon: false, IsAllowed: true, CanBeCompleted: true, IsCompleted: false };

    internal void Reset()
    {
        foreach (var npc in active.Keys.ToArray()) { Stop(npc); }
        reservations.Clear();
        pickups.Clear();
        borrowed.Clear();
        changed.Clear();
        nextReview = 0;
    }

    private void Stop(Character npc)
    {
        if (active.Remove(npc, out var task))
        {
            try { DebugTelemetry.Current?.Ended(npc, task.Kind, task.Target, task.Reason); }
            catch (Exception error) { Diagnostics.Fault(error); }
            if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"interrupt npc={npc.ID} task={task.Kind}"); }
            task.Stop();
        }
    }

    internal void Reason(Character npc, string reason)
    {
        if (active.TryGetValue(npc, out var job)) { job.Reason = reason; }
    }

    private sealed record Assignment(ResponseTaskKind Kind, object Owner, Action Stop, Func<bool>? Valid)
    {
        internal Entity? Target;
        internal string Step = "";
        internal string Reason = "ended";
    }
}
