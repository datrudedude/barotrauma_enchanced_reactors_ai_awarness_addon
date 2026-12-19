using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed record TaskPlan(Func<bool> Start, Func<bool>? AlternativeAvailable = null)
{
    internal Entity?[] Resources { get; init; } = Array.Empty<Entity?>();
    internal Item? Destination { get; init; }
    internal bool Temporary { get; init; }
}

internal readonly record struct TaskKey(ResponseTaskKind Kind, Entity Target);

// Providers describe a job, not its future trips. Claims belong to the selected step.
internal sealed record ResponseTask(TaskKey Key, Func<bool> Valid, Func<IEnumerable<Character>> Candidates,
    Func<Character, TaskPlan?> Evaluate, int RequiredExecutors = 1, int DesiredExecutors = 1)
{
    internal Func<Character, TaskPlan?>? LastResort { get; init; }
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
    private string? rejectionReason;

    internal TaskPlan? RejectPlan(string reason)
    {
        rejectionReason = reason;
        return null;
    }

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

    private void Remove(TaskAssignment entry, string reason, AIObjective? occupiedBy = null, Character? replacement = null)
    {
        if (!assignments.Remove((entry.Worker, entry.Key))) { return; }
        if (entry.Running)
        {
            running.Remove(entry.Worker);
            entry.Running = false;
            Reason(entry.Worker, reason);
            Stop(entry.Worker);
        }
        TraceAssignment(entry, reason, occupiedBy, replacement);
        retry.Clear();
        reconsider = true;
    }

    private void TraceAssignment(TaskAssignment entry, string reason, AIObjective? occupiedBy = null, Character? replacement = null)
    {
        if (!Diagnostics.Enabled) { return; }
        try
        {
            var task = entry.Provider;
            DebugTelemetry.Current?.Record("assignment.change", entry.Worker, task.Key.Target, new
            {
                assignment = entry.Id, kind = task.Key.Kind.ToString(), reason, entry.Priority,
                task.RequiredExecutors, task.DesiredExecutors, entry.Running,
                resources = entry.Plan.Resources.OfType<Entity>().Select(r => r.ID).ToArray(),
                handoff = occupiedBy == null ? null : new
                {
                    current = occupiedBy.Identifier.Value, priority = occupiedBy.Priority, replacement = replacement?.ID
                }
            }, response: task.Key.Kind);
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    private readonly Dictionary<Character, TaskAssignment> running = new();
    private sealed record Bid(Character Worker, TaskPlan Plan);

    private Bid? Evaluate(ResponseTask task, Character npc, bool lastResort = false)
    {
        evaluating = npc;
        evaluatingKey = task.Key;
        TaskPlan? plan;
        string? rejection;
        try
        {
            plan = lastResort ? task.LastResort?.Invoke(npc) : task.Evaluate(npc);
            rejection = plan == null ? rejectionReason ?? "no available resources" :
                !Radiation.Eligible(npc, task.Key, task.Priority) ? "radiation" : null;
        }
        finally { evaluating = null; evaluatingKey = null; rejectionReason = null; }
        if (Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("assignment.candidate", npc, task.Key.Target, new
                {
                    kind = task.Key.Kind.ToString(), task.Priority, rejection, lastResort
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
            var occupiedBy = HigherPriorityWork(worker, provider.Priority);
            var candidates = provider.Candidates();
            if (occupiedBy != null) { candidates = candidates.ToArray(); }
            if (!candidates.Contains(worker))
            {
                Remove(entry, "no longer a candidate");
                continue;
            }
            if (occupiedBy != null && TryHandOff(entry, occupiedBy, candidates)) { continue; }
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
            // Never prefer an exposed floor drop to another worker's usable crate.
            // Only submarine cleanup has a second pass. Its normal search can reach
            // a worker outside the usual shortlist (e.g. different storage access).
            var pool = Pool(task, task.Candidates(), freeOnly: false).ToArray();
            foreach (var candidate in pool)
            {
                if (Evaluate(task, candidate) is not { } best) { continue; }
                Assign(task, best);
                if (++count >= task.DesiredExecutors) { break; }
            }
            if (count == 0 && task.LastResort != null)
            {
                foreach (var candidate in pool.Take(PoolSize))
                {
                    if (Radiation.Blocked(candidate, key) || Evaluate(task, candidate, lastResort: true) is not { } backup) { continue; }
                    Assign(task, backup);
                    break;
                }
            }
        }
        SyncObjectives();
    }

    // Read the selected root's cached bid, not an order, an inventory subtask or
    // a new priority calculation. Equal priorities stay with the native manager.
    private static AIObjective? HigherPriorityWork(Character npc, float priority) =>
        npc.AIController is HumanAIController ai && ai.ObjectiveManager.CurrentObjective is { Abandon: false } current &&
        current.Priority > priority ? current : null;

    private IEnumerable<Character> Pool(ResponseTask task, IEnumerable<Character> candidates, bool freeOnly)
    {
        var eligible = candidates.Distinct().Where(n => CanStart(n) &&
            !assignments.ContainsKey((n, task.Key)) && !Radiation.Blocked(n, task.Key));
        var ranked = freeOnly ? eligible.Where(n => HigherPriorityWork(n, task.Priority) == null) :
            eligible.OrderBy(Occupied);
        return ranked.Take(task.LastResort == null ? PoolSize : int.MaxValue);

        bool Occupied(Character npc)
        {
            if (HigherPriorityWork(npc, task.Priority) is not { } current) { return false; }
            if (Diagnostics.Detailed)
            {
                try
                {
                    DebugTelemetry.Current?.Record("assignment.occupied", npc, task.Key.Target, new
                    {
                        kind = task.Key.Kind.ToString(), task.Priority, current = current.Identifier.Value,
                        currentPriority = current.Priority
                    }, true, response: task.Key.Kind);
                }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            return true;
        }
    }

    private bool TryHandOff(TaskAssignment waiting, AIObjective occupiedBy, IEnumerable<Character> candidates)
    {
        var task = waiting.Provider;
        // Only a feasible, unassigned teammate can replace this worker. Otherwise
        // keep the same waiting assignment, without restarting or reserving gear.
        foreach (var candidate in Pool(task, candidates, freeOnly: true))
        {
            if (Evaluate(task, candidate) is not { } replacement) { continue; }
            Remove(waiting, "higher priority work", occupiedBy, candidate);
            Assign(task, replacement);
            return true;
        }
        return false;
    }

    private void Assign(ResponseTask task, Bid bid)
    {
        var entry = new TaskAssignment(task, bid.Worker, bid.Plan, ++nextAssignment);
        assignments.Add((bid.Worker, task.Key), entry);
        TraceAssignment(entry, "assigned");
    }

    private int Count(TaskKey key) => assignments.Keys.Count(k => k.Key == key);

    private bool Refresh(TaskAssignment entry)
    {
        if (!entry.Provider.Relevant || !entry.Provider.Candidates().Contains(entry.Worker) ||
            Evaluate(entry.Provider, entry.Worker, entry.Plan.Temporary) is not { } fresh) { return false; }
        entry.Plan = fresh.Plan;
        entry.NeedsReview = false;
        TraceAssignment(entry, "reviewed");
        return true;
    }
}
