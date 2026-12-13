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
    private readonly HashSet<Character> changed = new();
    private double nextReview;

#if CLIENT && DEBUG
    internal IEnumerable<DebugJob> DebugJobs => active.Select(pair =>
        new DebugJob(pair.Key, pair.Value.Kind, pair.Value.Target, pair.Value.Step,
            reservations.Where(r => ReferenceEquals(r.Value, pair.Value.Owner)).Select(r => r.Key).ToArray(),
            (pair.Value.Owner as EngineerCleanup)?.Route ?? Decontamination.DebugRoute(pair.Value.Owner)));

    internal void Describe(Character npc, Entity target, string step)
    {
        if (!active.TryGetValue(npc, out var job)) { return; }
        job.Target = target;
        job.Step = step;
        DebugTelemetry.Current?.Assigned(npc, job.Kind, target, step);
    }

    internal void Step(Character npc, string step)
    {
        if (!active.TryGetValue(npc, out var job) || job.Step == step) { return; }
        job.Step = step;
        DebugTelemetry.Current?.Log(npc, job.Target, $"{job.Kind}: {step}");
    }
#endif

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
                    ResponseTrace.Write($"npc={knowledge.Npc.ID} {knowledge.Observation.GetType().Name} source={threat.Key.Entity?.ID} level={threat.Level} room={threat.Place?.Room.ID}");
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
#if CLIENT && DEBUG
        if (active.TryGetValue(npc, out var prior)) { prior.Reason = $"superseded by {kind}"; }
#endif
        Stop(npc);
        active.Add(npc, new(kind, owner, stop, valid));
        if (ResponseTrace.Enabled) { ResponseTrace.Write($"start npc={npc.ID} task={kind}"); }
        return true;
    }

    internal void End(Character npc, object owner)
    {
        if (active.TryGetValue(npc, out var current) && ReferenceEquals(current.Owner, owner))
        {
#if CLIENT && DEBUG
            DebugTelemetry.Current?.Ended(npc, current.Kind, current.Target, current.Reason);
#endif
            active.Remove(npc);
        }
    }

    internal bool IsReserved(Entity resource, object? except = null) =>
        reservations.TryGetValue(resource, out var owner) && !ReferenceEquals(owner, except);

    internal bool IsReservedForOther(Item item, Character npc) =>
        IsReserved(item, active.GetValueOrDefault(npc)?.Owner);

    internal bool Reserve(object owner, params Entity?[] resources)
    {
        if (resources.Any(resource => resource != null && IsReserved(resource, owner))) { return false; }
        foreach (var resource in resources)
        {
            if (ResponseTrace.Enabled && resource != null) { ResponseTrace.Write($"reserve {resource.ID} for {owner.GetType().Name}"); }
            if (resource != null) { reservations[resource] = owner; }
#if CLIENT && DEBUG
            if (resource != null) { DebugTelemetry.Current?.Resource(owner, resource, true); }
#endif
        }
        return true;
    }

    internal void Release(object owner, Entity? keep = null)
    {
        foreach (var resource in reservations.Where(pair => ReferenceEquals(pair.Value, owner) && pair.Key != keep)
            .Select(pair => pair.Key).ToArray())
        {
            reservations.Remove(resource);
#if CLIENT && DEBUG
            DebugTelemetry.Current?.Resource(owner, resource, false);
#endif
            if (ResponseTrace.Enabled) { ResponseTrace.Write($"release {resource.ID} from {owner.GetType().Name}"); }
        }
    }

    internal void ReleaseItem(object owner, Item? item) => ReleaseResource(owner, item);

    internal void ReleaseResource(object owner, Entity? item)
    {
        if (item != null && reservations.TryGetValue(item, out var reserved) && ReferenceEquals(owner, reserved))
        {
            reservations.Remove(item);
#if CLIENT && DEBUG
            DebugTelemetry.Current?.Resource(owner, item, false);
#endif
            if (ResponseTrace.Enabled) { ResponseTrace.Write($"release {item.ID} from {owner.GetType().Name}"); }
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
#if CLIENT && DEBUG
                task.Reason = !available ? "worker unavailable" : ordered ? "player order" : "task conditions invalid";
#endif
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
        changed.Clear();
        nextReview = 0;
    }

    private void Stop(Character npc)
    {
        if (active.Remove(npc, out var task))
        {
#if CLIENT && DEBUG
            DebugTelemetry.Current?.Ended(npc, task.Kind, task.Target, task.Reason);
#endif
            if (ResponseTrace.Enabled) { ResponseTrace.Write($"interrupt npc={npc.ID} task={task.Kind}"); }
            task.Stop();
        }
    }

#if CLIENT && DEBUG
    internal void Reason(Character npc, string reason)
    {
        if (active.TryGetValue(npc, out var job)) { job.Reason = reason; }
    }
#endif

    private sealed record Assignment(ResponseTaskKind Kind, object Owner, Action Stop, Func<bool>? Valid)
    {
#if CLIENT && DEBUG
        internal Entity? Target;
        internal string Step = "";
        internal string Reason = "ended";
#endif
    }
}
