using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed record TaskPlan(Func<bool> Start, Func<bool>? AlternativeAvailable = null)
{
    internal Entity?[] Resources { get; init; } = Array.Empty<Entity?>();
    internal Item? Destination { get; init; }
}

internal readonly record struct TaskKey(ResponseTaskKind Kind, Entity Target);

// Providers describe a job, not its future trips. Claims belong to the selected step.
internal sealed record ResponseTask(TaskKey Key, Func<bool> Valid, Func<IEnumerable<Character>> Candidates,
    Func<Character, TaskPlan?> Evaluate, int RequiredExecutors = 1, int DesiredExecutors = 1)
{
    public float Priority => ResponseObjectives.Priority(Key.Kind);
    public bool Relevant => !Key.Target.Removed && Valid();
}

internal sealed partial class ResponseTasks
{
    internal sealed class TaskAssignment(ResponseTask provider, Character worker, TaskPlan plan, long id)
    {
        internal ResponseTask Provider = provider;
        internal readonly Character Worker = worker;
        internal readonly long Id = id;
        internal float Priority => Provider.Priority;
        internal TaskPlan Plan = plan;
        internal bool Running;
        internal bool NeedsReview;
        internal TaskKey Key => Provider.Key;
        internal bool Blocked => Key.Kind == ResponseTaskKind.RodCleanup && Key.Target is Item rod &&
            ExposedRod.GetRoom(rod)?.FireSources.Count > 0;
    }

    private readonly Dictionary<(Character Worker, TaskKey Key), TaskAssignment> assignments = new();
    private readonly Dictionary<TaskKey, ResponseTask> offers = new();
    private readonly Dictionary<TaskKey, double> retry = new();
    private readonly HashSet<TaskKey> dirty = new();
    internal RadiationPolicy Radiation { get; set; } = null!;

    internal Func<bool>? AlternativeFor(Character npc, Entity target) =>
        running.TryGetValue(npc, out var entry) && entry.Key.Target == target ? entry.Plan.AlternativeAvailable : null;

    internal void Reconsider() => reconsider = true;
    internal void Wake(TaskKey key)
    {
        dirty.Add(key);
        reconsider = true;
    }

    private long nextAssignment;
    private double nextPlanning;
    private Character? evaluating;
    private TaskKey? evaluatingKey;
    private Character? committing;
    private bool reconsider;
    private const int PoolSize = 3;

    internal void Offer(ResponseTask provider)
    {
        if (provider.RequiredExecutors < 1 || provider.DesiredExecutors < provider.RequiredExecutors ||
            provider.DesiredExecutors > 2) { throw new ArgumentOutOfRangeException(nameof(provider)); }
        if (!offers.ContainsKey(provider.Key))
        {
            dirty.Add(provider.Key);
            if (Diagnostics.Enabled)
            {
                try { DebugTelemetry.Current?.Begin(provider.Key.Target, provider.Key.Kind, "awaiting candidates"); }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
        }
        offers[provider.Key] = provider;
    }

    internal bool Managed(Character npc) => active.TryGetValue(npc, out var job) &&
        job.Kind is ResponseTaskKind.RodCleanup or ResponseTaskKind.Treatment or ResponseTaskKind.Firefighting;

    private bool Claimed(Entity resource, Character? except, TaskKey? current = null)
    {
        if (personal.Any(p => p.Key.Worker != except && p.Value.Resource == resource)) { return true; }
        int slots = 0;
        foreach (var entry in assignments.Values)
        {
            if (!entry.Plan.Resources.Contains(resource)) { continue; }
            if (entry.Worker != except) { return true; }
            if ((evaluatingKey ?? current) is not { } key || key == entry.Key || resource is not Item item) { continue; }
            // Reusable protection and tools may be shared. Never promise the same
            // charge or the last free destination slot twice, even to one worker.
            if (Decontamination.IsChargedTank(item)) { return true; }
            if (key.Kind != ResponseTaskKind.RodCleanup || entry.Key.Kind != key.Kind ||
                entry.Plan.Destination != item) { continue; }
            if (item.Prefab.Identifier != OutpostEquipment.Crate ||
                item.OwnInventory.Capacity - item.OwnInventory.AllItems.Count() <= ++slots) { return true; }
        }
        return false;
    }

    internal bool Retained(Character worker, Entity item) => assignments.Values.Any(a =>
        a.Worker == worker && a.Plan.Resources.Contains(item));

    internal IEnumerable<Character> AssignedWorkers => assignments.Keys.Select(k => k.Worker).Concat(personal.Keys.Select(k => k.Worker));

    internal IEnumerable<Hull> AssignedFires => assignments.Values.Where(a => a.Key.Kind == ResponseTaskKind.Firefighting)
        .Select(a => a.Key.Target).OfType<Hull>();

    internal void UpdateClaims(Character worker, object owner)
    {
        if (!running.TryGetValue(worker, out var entry) || active.GetValueOrDefault(worker)?.Owner != owner) { return; }
        entry.Plan = entry.Plan with
        {
            Resources = reservations.Where(p => ReferenceEquals(p.Value, owner)).Select(p => p.Key).ToArray(),
            Destination = (owner as EngineerCleanup)?.Destination
        };
    }

    private void ForgetRunning(Character worker, string reason)
    {
        reconsider = true;
        if (!running.Remove(worker, out var entry)) { return; }
        entry.Running = false;
        Remove(entry, reason);
    }

    private void Remove(TaskAssignment entry, string reason)
    {
        if (!assignments.Remove((entry.Worker, entry.Key))) { return; }
        if (entry.Running)
        {
            running.Remove(entry.Worker);
            entry.Running = false;
            Reason(entry.Worker, reason);
            Stop(entry.Worker);
        }
        TraceAssignment(entry, reason);
        retry.Clear();
        reconsider = true;
    }

    private void TraceAssignment(TaskAssignment entry, string reason)
    {
        if (!Diagnostics.Enabled) { return; }
        try
        {
            var task = entry.Provider;
            DebugTelemetry.Current?.Record("assignment.change", entry.Worker, task.Key.Target, new
            {
                assignment = entry.Id, kind = task.Key.Kind.ToString(), reason, entry.Priority,
                task.RequiredExecutors, task.DesiredExecutors, entry.Running,
                resources = entry.Plan.Resources.OfType<Entity>().Select(r => r.ID).ToArray()
            }, response: task.Key.Kind);
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    private readonly Dictionary<Character, TaskAssignment> running = new();
    private sealed record Bid(Character Worker, TaskPlan Plan);

    private Bid? Evaluate(ResponseTask task, Character npc)
    {
        evaluating = npc;
        evaluatingKey = task.Key;
        TaskPlan? plan;
        string? rejection;
        try
        {
            plan = task.Evaluate(npc);
            rejection = plan == null ? "no available resources" :
                !Radiation.Eligible(npc, task.Key, task.Priority) ? "radiation" : null;
        }
        finally { evaluating = null; evaluatingKey = null; }
        if (Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("assignment.candidate", npc, task.Key.Target, new
                {
                    kind = task.Key.Kind.ToString(), task.Priority, rejection
                }, true, confidence: "Calculated", response: task.Key.Kind);
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return rejection == null ? new(npc, plan!) : null;
    }

    private bool IsReservedForOtherResource(Entity resource, Character worker) =>
        reservations.TryGetValue(resource, out var owner) && active.GetValueOrDefault(worker)?.Owner != owner &&
        !Radiation.OwnsReservation(worker, owner);

    internal void Schedule()
    {
        double now = Timing.TotalTimeUnpaused;
        if (offers.Count == 0 && personal.Count == 0 && assignments.Count == 0 && roots.Count == 0)
        {
            changedKnowledge.Clear();
            return;
        }
        if (!reconsider && dirty.Count == 0 && now < nextPlanning) { return; }
        nextPlanning = now + 0.25;
        reconsider = false;
        foreach (var (key, task) in offers.ToArray())
        {
            if (task.Relevant) { continue; }
            offers.Remove(key);
            if (Diagnostics.Enabled)
            {
                try { DebugTelemetry.Current?.CloseTask(key); }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            retry.Remove(key);
            dirty.Remove(key);
        }
        foreach (var entry in assignments.Values.ToArray())
        {
            var worker = entry.Worker;
            if (!ResponseEligibility.CanWork(worker) || !CanStart(worker) ||
                !offers.TryGetValue(entry.Key, out var provider))
            {
                Remove(entry, "worker unavailable or target resolved");
                continue;
            }
            entry.Provider = provider;
            if (Radiation.Blocked(worker, entry.Key))
            {
                Remove(entry, "radiation exclusion");
                continue;
            }
            if (entry.Running)
            {
                if (entry.Blocked) { Pause(worker, "fire in source room"); }
                continue;
            }
            if (entry.Blocked) { continue; }
            if (!provider.Candidates().Contains(worker) || Occupied(worker, provider.Priority) &&
                provider.Candidates().Any(n => n != worker && CanStart(n) && !Occupied(n, provider.Priority) &&
                    !Radiation.Blocked(n, entry.Key) && Evaluate(provider, n) != null))
            {
                Remove(entry, "no longer a candidate");
                continue;
            }
            if (changedKnowledge.Contains(worker))
            {
                if (!Refresh(entry)) { Remove(entry, "no longer feasible"); }
            }
        }
        changedKnowledge.Clear();
        foreach (var task in offers.Values.OrderByDescending(t => t.Priority).ToArray())
        {
            var key = task.Key;
            if (!dirty.Remove(key) && retry.GetValueOrDefault(key) > now) { continue; }
            int count = Count(key);
            if (count >= task.DesiredExecutors) { retry[key] = double.PositiveInfinity; continue; }
            retry[key] = now + 1;
            // Skip exclusions before limiting the pool. Do not penalize an otherwise busy worker.
            var pool = task.Candidates().Distinct().Where(n => CanStart(n) &&
                !assignments.ContainsKey((n, key)) && !Radiation.Blocked(n, key)).OrderBy(n => Occupied(n, task.Priority)).Take(PoolSize).ToArray();
            foreach (var candidate in pool)
            {
                if (Evaluate(task, candidate) is not { } best) { continue; }
                var entry = new TaskAssignment(task, best.Worker, best.Plan, ++nextAssignment);
                assignments.Add((best.Worker, key), entry);
                TraceAssignment(entry, "assigned");
                if (++count >= task.DesiredExecutors) { break; }
            }
        }
        SyncObjectives();
    }

    // Prefer a free worker over one currently obeying a stronger order. If no substitute
    // can take it, leave the bid waiting; the native manager still decides when it runs.
    private static bool Occupied(Character npc, float priority) =>
        npc.AIController is HumanAIController ai && ai.ObjectiveManager.CurrentOrder is { } order &&
        order == ai.ObjectiveManager.CurrentObjective && order.Priority > priority;

    private int Count(TaskKey key) => assignments.Keys.Count(k => k.Key == key);

    private bool Refresh(TaskAssignment entry)
    {
        if (!entry.Provider.Relevant || !entry.Provider.Candidates().Contains(entry.Worker) ||
            Evaluate(entry.Provider, entry.Worker) is not { } fresh) { return false; }
        entry.Plan = fresh.Plan;
        entry.NeedsReview = false;
        TraceAssignment(entry, "reviewed");
        return true;
    }
}
