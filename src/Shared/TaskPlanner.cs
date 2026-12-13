using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

// Each bid has its own projection. No inventory or knowledge mutations during search.
internal sealed class PlanningState
{
    internal double Cost, Exposure;
    internal int Variants, Queries;
    internal Vector2? Arrival;
    internal Hull? Room;
    internal Item? Suit;
    internal readonly HashSet<Entity> Resolved = new();
    internal readonly HashSet<Entity> Held = new();
    internal readonly HashSet<Entity> Consumed = new();
    private readonly Dictionary<Item, int> deposits = new();

    internal void Deposit(Item destination)
    {
        if (destination.OwnInventory is not { } inventory) { return; }
        int count = deposits.GetValueOrDefault(destination) + 1;
        deposits[destination] = count;
        if (inventory.Capacity - inventory.AllItems.Count() <= count) { Consumed.Add(destination); }
        Held.Remove(destination);
    }

    internal void Apply(TaskPlan plan)
    {
        Cost += plan.Route.Cost;
        Exposure += plan.Route.Exposure;
        foreach (var leg in plan.Route.Routes)
        {
            Arrival = leg.Arrival;
            Room = Hull.FindHull(leg.Arrival) ?? RadiationRoutePlanner.RoomOf(leg.Travel.Target);
            Suit = leg.Travel.SuitAfter ?? Suit;
            if (leg.Travel.Pickup) { Held.Add(leg.Travel.Resource); }
        }
        plan.Project?.Invoke(this);
    }
}

internal sealed record TaskPlan(RadiationPlan Route, Entity?[] Resources, Func<bool> Start,
    Action<PlanningState>? Project = null, Func<RadiationPlan?>? Remaining = null);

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
    TaskPlan? Cancellation(Character npc);
}

// Providers own discovery, ranking and native objectives. Scheduling uses only this contract.
internal sealed record ResponseTask(TaskKey Key, Func<double> Score, Func<bool> Valid,
    Func<IEnumerable<Character>> Rank, Func<Character, PlanningState, TaskPlan?> Plan,
    int RequiredExecutors = 1, int DesiredExecutors = 1,
    Func<Character, TaskPlan?>? Cancel = null) : IResponseTaskProvider
{
    internal Func<Character, RouteProfile>? RouteSettings { get; init; }
    public RouteProfile? Profile(Character npc) => RouteSettings?.Invoke(npc);
    public double Priority => Score();
    public bool Relevant => !Key.Target.Removed && Valid();
    public IEnumerable<Character> Candidates() => Rank();
    public TaskPlan? Evaluate(Character npc, PlanningState state) => Plan(npc, state);
    public TaskPlan? Cancellation(Character npc) => Cancel == null ? Immediate : Cancel(npc);
    private static readonly TaskPlan Immediate = new(new(Array.Empty<RadiationRoute>(), 0, 0),
        Array.Empty<Entity>(), () => true);
}

internal sealed partial class ResponseTasks
{
    private sealed class TaskAssignment(IResponseTaskProvider provider, Character worker, TaskPlan plan, long id)
    {
        internal IResponseTaskProvider Provider = provider;
        internal readonly Character Worker = worker;
        internal readonly long Id = id;
        internal readonly double Priority = provider.Priority;
        internal readonly RouteProfile? Profile = provider.Profile(worker);
        internal TaskPlan Plan = plan;
        internal bool Running;
        internal bool Prepared;
    }

    private readonly Dictionary<Character, List<TaskAssignment>> sequences = new();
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
    private Character? committing;
    private bool reconsider;
    private const int PoolSize = 3;
    private const double MaxExposure = 45, MaxCost = 150;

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

    internal bool Managed(Character npc) => sequences.TryGetValue(npc, out var q) && q.Count > 0 && q[0].Running;
    private bool Claimed(Entity resource, Character? except) => sequences.Any(pair => pair.Key != except &&
        pair.Value.Any(a => !a.Running && a.Plan.Resources.Contains(resource))) ||
        personal.Any(p => p.Key.Worker != except && p.Value.Resource == resource);

    internal bool Retained(Character worker, Entity item) => sequences.TryGetValue(worker, out var q) &&
        q.Any(a => a.Plan.Resources.Contains(item));

    private void ForgetRunning(Character worker, string reason)
    {
        if (!sequences.TryGetValue(worker, out var queue) || queue.Count == 0 || !queue[0].Running)
        {
            if (personal.Keys.Any(key => key.Worker == worker)) { reconsider = true; }
            return;
        }
        var old = queue[0];
        queue.RemoveAt(0);
        TraceQueue(old, reason);
        if (Diagnostics.Detailed)
        {
            foreach (var item in old.Plan.Resources.OfType<Item>().Where(i => Retained(worker, i)))
            {
                try { DebugTelemetry.Current?.Record("equipment.retained", worker, item, new { reason = "queued assignment" }); }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
        }
        retry.Clear();
        if (offers.ContainsKey(old.Provider.Key)) { dirty.Add(old.Provider.Key); }
        reconsider = true;
        if (queue.Count == 0) { sequences.Remove(worker); }
    }

    private void Remove(TaskAssignment entry, string reason)
    {
        var key = entry.Provider.Key;
        if (offers.ContainsKey(key)) { dirty.Add(key); }
        if (entry.Running) { Reason(entry.Worker, reason); Stop(entry.Worker); }
        else if (sequences.TryGetValue(entry.Worker, out var queue))
        {
            TraceQueue(entry, reason);
            queue.Remove(entry);
            if (queue.Count == 0) { sequences.Remove(entry.Worker); }
        }
    }

    private void TraceQueue(TaskAssignment entry, string reason)
    {
        if (!Diagnostics.Enabled) { return; }
        try
        {
            var task = entry.Provider;
            DebugTelemetry.Current?.Record("queue.change", entry.Worker, task.Key.Target, new
            {
                assignment = entry.Id, kind = task.Key.Kind.ToString(), reason, entry.Priority,
                task.RequiredExecutors, task.DesiredExecutors, entry.Running, entry.Profile,
                cost = entry.Plan.Route.Cost, exposure = entry.Plan.Route.Exposure,
                resources = entry.Plan.Resources.OfType<Entity>().Select(r => r.ID).ToArray()
            });
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal static bool WithinBudget(bool append, double cost, double exposure) =>
        double.IsFinite(cost) && double.IsFinite(exposure) && (!append || cost <= MaxCost && exposure <= MaxExposure);

    private sealed record Bid(Character Worker, int Keep, TaskPlan Plan, TaskPlan? Cancel, double Cost);

    private Bid? Evaluate(IResponseTaskProvider task, Character npc)
    {
        if (!ResponseEligibility.CanWork(npc) || !CanStart(npc)) { return null; }
        var queue = sequences.GetValueOrDefault(npc);
        if (cancelling.ContainsKey(npc) || queue?.Any(a => a.Provider.Key == task.Key) == true) { return null; }
        int count = queue?.Count ?? 0;
        var state = new PlanningState();
        int keep = 0;
        TaskPlan? cancel = null;
        while (keep < count && queue![keep].Priority >= task.Priority)
        {
            var prior = queue[keep++];
            var plan = prior.Plan;
            if (prior.Running && plan.Remaining != null)
            {
                if (plan.Remaining() is not { } remaining || remaining.Exposure > prior.Profile?.Limit) { return null; }
                plan = plan with { Route = remaining };
            }
            state.Apply(plan);
        }
        if (keep == 0 && count > 0 && queue![0].Running)
        {
            cancel = queue[0].Provider.Cancellation(npc);
            if (cancel == null) { return null; }
            state.Apply(cancel);
        }
        evaluating = npc;
        TaskPlan? selected;
        try { selected = task.Evaluate(npc, state); }
        finally { evaluating = null; }
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"bid={task.Key.Kind} target={task.Key.Target.ID} worker={npc.ID} keep={keep} prior={state.Cost} cost={selected?.Route.Cost} exposure={selected?.Route.Exposure}"); }
        if (selected == null || selected.Route.Exposure > task.Profile(npc)?.Limit || selected.Resources.OfType<Entity>().Any(r => r.Removed || Claimed(r, npc) ||
            IsReservedForOtherResource(r, npc))) { return null; }
        double total = state.Cost + selected.Route.Cost, exposure = state.Exposure + selected.Route.Exposure;
        bool append = count > 0 && keep == count;
        bool feasible = WithinBudget(append, total, exposure);
        if (Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("queue.candidate", npc, task.Key.Target, new
                {
                    task.Priority, keep, count, append, total, exposure, MaxCost, MaxExposure, feasible,
                    cancellation = cancel?.Route.Cost, priorCost = state.Cost, priorExposure = state.Exposure,
                    suit = state.Suit?.ID, resolved = state.Resolved.Select(r => r.ID).ToArray()
                }, true);
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return feasible ? new(npc, keep, selected, cancel, total) : null;
    }

    private bool IsReservedForOtherResource(Entity resource, Character worker) =>
        reservations.TryGetValue(resource, out var owner) && active.GetValueOrDefault(worker)?.Owner != owner;

    private void Commit(IResponseTaskProvider task, Bid bid)
    {
        var npc = bid.Worker;
        if (sequences.TryGetValue(npc, out var old))
        {
            foreach (var entry in old.Skip(bid.Keep).Reverse().ToArray()) { Remove(entry, "higher priority"); }
        }
        if (!sequences.TryGetValue(npc, out var q)) { sequences[npc] = q = new(); }
        var assignment = new TaskAssignment(task, npc, bid.Plan, ++nextAssignment);
        assignment.Prepared = bid.Keep == 0 && bid.Cancel == null;
        q.Add(assignment);
        TraceQueue(assignment, "assigned");
        if (bid.Cancel != null && !bid.Cancel.Start()) { cancelling[npc] = bid.Cancel; }
    }

    // A cancellation step returns true once the worker is free to start the new head.
    private readonly Dictionary<Character, TaskPlan> cancelling = new();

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
                    try { DebugTelemetry.Current?.Record("queue.orderReleased", worker, key.Target, new { kind = key.Kind.ToString() }); }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
            }
        }
        double now = Timing.TotalTimeUnpaused;
        if (offers.Count == 0 && personal.Count == 0 && sequences.Count == 0 && cancelling.Count == 0) { return; }
        if (!reconsider && dirty.Count == 0 && now < nextPlanning) { return; }
        nextPlanning = now + 0.25;
        reconsider = false;
        foreach (var (worker, action) in cancelling.ToArray())
        {
            if (worker.Removed || worker.IsDead || HasPlayerOrder(worker) ||
                ResponseEligibility.CanWork(worker) && action.Start()) { cancelling.Remove(worker); }
        }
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
        foreach (var (worker, queue) in sequences.ToArray())
        {
            bool invalid = !ResponseEligibility.CanWork(worker) || !CanStart(worker);
            bool suffix = false;
            foreach (var entry in queue.ToArray())
            {
                if (invalid || !offers.TryGetValue(entry.Provider.Key, out var provider))
                {
                    if (!entry.Running || invalid) { Remove(entry, "unavailable or resolved"); }
                    continue;
                }
                entry.Provider = provider;
                suffix |= entry.Priority != provider.Priority || entry.Profile != provider.Profile(worker) || !entry.Running &&
                    entry.Plan.Resources.OfType<Entity>().Any(r => r.Removed || IsReservedForOtherResource(r, worker));
                if (suffix) { Remove(entry, "priority or resources changed"); }
            }
        }
        // One pass per key, including displaced lower priority jobs. No recursive dispatch.
        foreach (var task in offers.Values.OrderByDescending(t => t.Priority).ToArray())
        {
            var key = task.Key;
            if (!dirty.Remove(key) && retry.GetValueOrDefault(key) > now) { continue; }
            var assigned = sequences.Values.SelectMany(q => q).Where(a => a.Provider.Key == key).ToList();
            if (assigned.Count >= task.DesiredExecutors) { retry[key] = double.PositiveInfinity; continue; }
            retry[key] = now + 1;
            var pool = task.Candidates().Distinct().Where(n => CanStart(n) && ResponseEligibility.CanWork(n))
                .Take(PoolSize).ToArray();
            while (assigned.Count < task.DesiredExecutors)
            {
                var best = pool.Where(n => assigned.All(a => a.Worker != n)).Select(n => Evaluate(task, n))
                    .OfType<Bid>().MinBy(b => b.Cost);
                if (best == null) { break; }
                Commit(task, best);
                assigned.Add(sequences[best.Worker][^1]);
            }
        }
        foreach (var (worker, queue) in sequences.ToArray())
        {
            if (!cancelling.ContainsKey(worker)) { ActivateHead(worker, queue); }
        }
        ActivatePersonal();
    }

    private void ActivateHead(Character worker, List<TaskAssignment> queue)
    {
        // Only advance past rejected heads. Bidding and displacement stay in the single scheduling pass.
        while (queue.Count > 0)
        {
            var head = queue[0];
            var task = head.Provider;
            if (sequences.Values.Count(q => q.Any(a => a.Provider.Key == task.Key)) < task.RequiredExecutors)
            {
                if (head.Running) { Remove(head, "below minimum crew"); }
                head.Prepared = false;
                return;
            }
            if (head.Running) { return; }
            TaskPlan? fresh = head.Plan;
            if (!head.Prepared)
            {
                evaluating = worker;
                try { fresh = task.Relevant && task.Candidates().Contains(worker) ? task.Evaluate(worker, new()) : null; }
                finally { evaluating = null; }
            }
            if (fresh == null || fresh.Route.Exposure > task.Profile(worker)?.Limit) { Remove(head, "activation infeasible"); continue; }
            head.Plan = fresh;
            committing = worker;
            bool started;
            try { started = fresh.Start(); }
            finally { committing = null; }
            if (!started) { Remove(head, "activation failed"); continue; }
            head.Running = true;
            TraceQueue(head, "activated");
            return;
        }
    }
}
