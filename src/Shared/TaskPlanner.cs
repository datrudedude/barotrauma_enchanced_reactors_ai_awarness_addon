using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

// Limits on search work are local to a single candidate and job.
internal sealed class PlanningState
{
    internal int Variants, Queries;
}

internal sealed record TaskPlan(RadiationPlan Route, Entity?[] Resources, Func<bool> Start,
    Func<RadiationPlan?>? Remaining = null)
{
    internal Item? Destination { get; init; }
}

internal readonly record struct TaskKey(ResponseTaskKind Kind, Entity Target);

internal interface IResponseTaskProvider
{
    TaskKey Key { get; }
    double Priority { get; }
    int RequiredExecutors { get; }
    int DesiredExecutors { get; }
    bool Relevant { get; }
    RouteProfile? Profile(Character npc);
    IEnumerable<Character> Candidates();
    TaskPlan? Evaluate(Character npc, PlanningState state);
}

// Providers own discovery, ranking and native objectives. Scheduling uses only this contract.
internal sealed record ResponseTask(TaskKey Key, Func<double> Score, Func<bool> Valid,
    Func<IEnumerable<Character>> Rank, Func<Character, PlanningState, TaskPlan?> Plan,
    int RequiredExecutors = 1, int DesiredExecutors = 1) : IResponseTaskProvider
{
    internal Func<Character, RouteProfile>? RouteSettings { get; init; }
    public RouteProfile? Profile(Character npc) => RouteSettings?.Invoke(npc);
    public double Priority => Score();
    public bool Relevant => !Key.Target.Removed && Valid();
    public IEnumerable<Character> Candidates() => Rank();
    public TaskPlan? Evaluate(Character npc, PlanningState state) => Plan(npc, state);
}

internal sealed partial class ResponseTasks
{
    internal sealed class TaskAssignment(IResponseTaskProvider provider, Character worker, TaskPlan plan, long id)
    {
        internal IResponseTaskProvider Provider = provider;
        internal readonly Character Worker = worker;
        internal readonly long Id = id;
        internal double Score = provider.Priority;
        internal float Priority => ResponseObjectives.Priority(Provider.Key.Kind, Score);
        internal RouteProfile? Profile = provider.Profile(worker);
        internal TaskPlan Plan = plan;
        internal bool Running;
        internal bool NeedsReview;
        internal double Cost => Plan.Route.Cost;
        internal double Exposure => Plan.Route.Exposure;
        internal TaskKey Key => Provider.Key;
        internal bool Blocked => Key.Kind == ResponseTaskKind.RodCleanup && Key.Target is Item rod &&
            ExposedRod.GetRoom(rod)?.FireSources.Count > 0;
    }

    private readonly Dictionary<(Character Worker, TaskKey Key), TaskAssignment> assignments = new();
    private readonly Dictionary<TaskKey, IResponseTaskProvider> offers = new();
    private readonly Dictionary<TaskKey, double> retry = new();
    private readonly HashSet<TaskKey> dirty = new();
    private readonly HashSet<(TaskKey Task, Character Worker)> orderedCandidates = new();

    internal void ReviewAfterOrder(TaskKey task, Character worker)
    {
        if (worker.AIController is HumanAIController ai && ai.ObjectiveManager.CurrentOrder != null)
        {
            orderedCandidates.Add((task, worker));
        }
    }
    private long nextAssignment;
    private double nextPlanning;
    private Character? evaluating;
    private TaskKey? evaluatingKey;
    private Character? committing;
    private bool reconsider;
    private const int PoolSize = 3;

    internal void Offer(IResponseTaskProvider provider)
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
        if (!Diagnostics.Detailed) { return; }
        try
        {
            foreach (var item in entry.Plan.Resources.OfType<Item>().Where(i => Retained(worker, i)))
            {
                DebugTelemetry.Current?.Record("equipment.retained", worker, item, new { reason = "another assignment" });
            }
        }
        catch (Exception error) { Diagnostics.Fault(error); }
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
                task.RequiredExecutors, task.DesiredExecutors, entry.Running, entry.Profile,
                cost = entry.Plan.Route.Cost, exposure = entry.Plan.Route.Exposure,
                resources = entry.Plan.Resources.OfType<Entity>().Select(r => r.ID).ToArray()
            }, response: task.Key.Kind);
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    private readonly Dictionary<Character, TaskAssignment> running = new();
    private sealed record Bid(Character Worker, TaskPlan Plan);

    private Bid? Evaluate(IResponseTaskProvider task, Character npc, double score)
    {
        evaluating = npc;
        evaluatingKey = task.Key;
        TaskPlan? plan;
        var limit = task.Profile(npc)?.Limit;
        string? rejection;
        try
        {
            plan = task.Evaluate(npc, new());
            rejection = plan == null ? "no plan" :
                !double.IsFinite(plan.Route.Cost) || !double.IsFinite(plan.Route.Exposure) ? "invalid estimate" :
                plan.Route.Exposure > limit ? "individual exposure" :
                plan.Resources.OfType<Entity>().Any(r => r.Removed || Claimed(r, npc) ||
                    IsReservedForOtherResource(r, npc)) ? "resource unavailable" : null;
        }
        finally { evaluating = null; evaluatingKey = null; }
        if (Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("assignment.candidate", npc, task.Key.Target, new
                {
                    kind = task.Key.Kind.ToString(), priority = score, cost = plan?.Route.Cost,
                    exposure = plan?.Route.Exposure, limit, rejection
                }, true, confidence: "Calculated", response: task.Key.Kind);
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return rejection == null ? new(npc, plan!) : null;
    }

    private bool IsReservedForOtherResource(Entity resource, Character worker) =>
        reservations.TryGetValue(resource, out var owner) && active.GetValueOrDefault(worker)?.Owner != owner;

    internal void Schedule()
    {
        // A personal retreat can move an informed candidate during the normal one-second bid cooldown.
        if (orderedCandidates.Count > 0)
        {
            foreach (var entry in orderedCandidates.ToArray())
            {
                var (key, worker) = entry;
                if (!offers.ContainsKey(key) || worker.Removed || worker.IsDead)
                {
                    orderedCandidates.Remove(entry);
                    continue;
                }
                if (worker.AIController is HumanAIController ai && ai.ObjectiveManager.CurrentOrder != null) { continue; }
                orderedCandidates.Remove(entry);
                dirty.Add(key);
                if (Diagnostics.Detailed)
                {
                    try { DebugTelemetry.Current?.Record("assignment.orderReleased", worker, key.Target, new { kind = key.Kind.ToString() }, response: key.Kind); }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
            }
        }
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
                Remove(entry, "worker unavailable, ordered or target resolved");
                continue;
            }
            entry.Provider = provider;
            double score = provider.Priority;
            var profile = provider.Profile(worker);
            bool changedPlan = entry.Score != score || entry.Profile != profile || changedKnowledge.Contains(worker);
            entry.Profile = profile;
            entry.Score = score;
            if (entry.Running)
            {
                if (entry.Blocked) { Pause(worker, "fire in source room"); }
                else if (entry.Plan.Remaining is { } remaining)
                {
                    if (remaining() is { } route)
                    {
                        entry.Plan = entry.Plan with { Route = route };
                        if (route.Exposure > profile?.Limit) { Remove(entry, "individual exposure"); }
                    }
                    else if (entry.Key.Kind == ResponseTaskKind.Firefighting)
                    {
                        Remove(entry, "fire route no longer feasible");
                    }
                }
                continue;
            }
            if (entry.Blocked) { continue; }
            if (!provider.Candidates().Contains(worker))
            {
                Remove(entry, "no longer a candidate");
                continue;
            }
            if (changedPlan || entry.Plan.Resources.OfType<Entity>().Any(r => r.Removed ||
                IsReservedForOtherResource(r, worker) || r is Item item && !CanPlan(item, worker)))
            {
                if (!Refresh(entry)) { Remove(entry, "no longer feasible"); }
            }
        }
        changedKnowledge.Clear();
        // Priority orders resource allocation, never execution.
        foreach (var (task, score) in offers.Values.Select(t => (t, t.Priority)).OrderByDescending(p => p.Priority).ToArray())
        {
            var key = task.Key;
            if (!dirty.Remove(key) && retry.GetValueOrDefault(key) > now) { continue; }
            int count = Count(key);
            if (count >= task.DesiredExecutors) { retry[key] = double.PositiveInfinity; continue; }
            retry[key] = now + 1;
            var pool = task.Candidates().Distinct().Where(n => CanStart(n) && ResponseEligibility.CanWork(n))
                .Take(PoolSize).ToArray();
            while (count < task.DesiredExecutors)
            {
                var best = pool.Where(n => !assignments.ContainsKey((n, key))).Select(n => Evaluate(task, n, score))
                    .OfType<Bid>().MinBy(b => b.Plan.Route.Cost);
                if (best == null) { break; }
                var entry = new TaskAssignment(task, best.Worker, best.Plan, ++nextAssignment);
                assignments.Add((best.Worker, key), entry);
                TraceAssignment(entry, "assigned");
                count++;
            }
        }
        SyncObjectives();
    }

    private int Count(TaskKey key) => assignments.Keys.Count(k => k.Key == key);

    private bool Refresh(TaskAssignment entry)
    {
        if (!entry.Provider.Relevant || !entry.Provider.Candidates().Contains(entry.Worker) ||
            Evaluate(entry.Provider, entry.Worker, entry.Score) is not { } fresh) { return false; }
        entry.Plan = fresh.Plan;
        entry.NeedsReview = false;
        TraceAssignment(entry, "reviewed");
        return true;
    }
}
