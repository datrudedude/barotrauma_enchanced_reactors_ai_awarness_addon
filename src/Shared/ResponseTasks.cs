using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

// Kind identifies behaviour for diagnostics. Providers own priorities.
internal enum ResponseTaskKind { CounterPickup, GeigerAvoidance, RodAvoidance, Treatment, RodCleanup, Arrest, Firefighting }

internal sealed partial class ResponseTasks
{
    private readonly Dictionary<Character, Assignment> active = new();
    private readonly Dictionary<Entity, object> reservations = new();
    private readonly Dictionary<Item, Character> borrowed = new();
    internal Action? PatientChanged { get; set; }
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
                changedKnowledge.Add(knowledge.Npc);
                if (knowledge.Observation.Threat.Key.Entity is Character) { PatientChanged?.Invoke(); }
                if (Managed(knowledge.Npc)) { reconsider = true; }
                if (ResponseTrace.Enabled)
                {
                    var threat = knowledge.Observation.Threat;
                    ResponseTrace.Write(() => $"npc={knowledge.Npc.ID} {knowledge.Observation.GetType().Name} source={threat.Key.Entity?.ID} level={threat.Level} room={threat.Place?.Room.ID}");
                }
            }
        };
    }

    internal bool CanStart(Character npc) => !npc.Removed && !npc.IsDead &&
        !HasPlayerOrder(npc);

    internal bool TryStart(Character npc, ResponseTaskKind kind, object owner, Action stop, Func<bool>? valid = null)
    {
        if (!CanStart(npc)) { return false; }
        if (active.ContainsKey(npc)) { return false; }
        active.Add(npc, new(kind, owner, stop, valid));
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"start npc={npc.ID} task={kind}"); }
        return true;
    }

    internal void End(Character npc, object owner, string? reason = null)
    {
        if (active.TryGetValue(npc, out var current) && ReferenceEquals(current.Owner, owner))
        {
            try { DebugTelemetry.Current?.Ended(npc, current.Kind, current.Target, reason ?? current.Reason); }
            catch (Exception error) { Diagnostics.Fault(error); }
            active.Remove(npc);
            roots.GetValueOrDefault((npc, current.Kind))?.Detach();
            ForgetRunning(npc, current.Reason);
        }
    }

    internal bool IsReserved(Entity resource, object? except = null)
    {
        if (reservations.TryGetValue(resource, out var owner) && !ReferenceEquals(owner, except) &&
            (evaluating == null || active.GetValueOrDefault(evaluating)?.Owner != owner)) { return true; }
        if (assignments.Count == 0 && personal.Count == 0) { return false; }
        var worker = evaluating ?? committing;
        if (worker == null && except != null)
        {
            worker = active.FirstOrDefault(pair => ReferenceEquals(pair.Value.Owner, except)).Key;
        }
        var key = worker == null ? null : running.GetValueOrDefault(worker)?.Key;
        return Claimed(resource, worker, key);
    }

    internal bool IsReservedForOther(Item item, Character npc) =>
        IsReservedForOtherResource(item, npc) || Claimed(item, npc);

    internal bool CanPlan(Item item, Character worker)
    {
        var holder = item.GetRootInventoryOwner() as Character;
        bool allowed = OutpostEquipment.IsAvailableTo(item, worker);
        if (Diagnostics.Detailed)
        {
            try { DebugTelemetry.Current?.Equipment(worker, item, holder, false, allowed); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return allowed;
    }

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
            if (!item.Removed && !worker.Removed && !worker.IsDead && reservations.ContainsKey(item)) { continue; }
            if (item.Removed || worker.Removed || worker.IsDead || worker.IsPlayer || !worker.IsBot ||
                item.GetRootInventoryOwner() != worker || item.ParentInventory?.Owner is Item device &&
                Decontamination.IsSprayer(device))
            {
                borrowed.Remove(item);
                continue;
            }
            if (!ResponseEligibility.CanWork(worker) || InUse(worker, item) ||
                !Decontamination.IsSprayer(item) && item.OwnInventory?.AllItems.Any() == true) { continue; }
            item.Drop(worker);
            if (Diagnostics.Enabled)
            {
                try { DebugTelemetry.Current?.Record("equipment.return", worker, item, new { released = item.ParentInventory == null }); }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            if (item.GetRootInventoryOwner() != worker) { borrowed.Remove(item); }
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
        UpdateClaims(worker, owner);
        return true;
    }

    internal void Release(object owner, Entity? keep = null)
    {
        foreach (var resource in reservations.Where(pair => ReferenceEquals(pair.Value, owner) && pair.Key != keep)
            .Select(pair => pair.Key).ToArray())
        {
            reservations.Remove(resource);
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
            if (active.FirstOrDefault(p => ReferenceEquals(p.Value.Owner, owner)).Key is { } worker)
            {
                UpdateClaims(worker, owner);
            }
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
            if (!available || ordered ||
                (review || affected?.Contains(npc) == true) && task.Valid?.Invoke() == false)
            {
                task.Reason = !available ? "worker unavailable" : ordered ? "player order" : "task conditions invalid";
                Stop(npc);
                reconsider = true;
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
        foreach (var (key, root) in roots)
        {
            if (!key.Worker.Removed && key.Worker.AIController is HumanAIController ai)
            {
                ai.ObjectiveManager.Objectives.Remove(root);
            }
        }
        roots.Clear();
        changedKnowledge.Clear();
        running.Clear();
        assignments.Clear();
        offers.Clear();
        orderedCandidates.Clear();
        retry.Clear();
        dirty.Clear();
        personal.Clear();
        nextPlanning = 0;
        nextAssignment = 0;
        reservations.Clear();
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
            ForgetRunning(npc, task.Reason);
            if (personal.Any(p => p.Key.Worker == npc && p.Value.Kind == task.Kind))
            {
                PersonalEvent(npc, task.Kind, "paused", task.Target);
            }
            roots.GetValueOrDefault((npc, task.Kind))?.Detach();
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
