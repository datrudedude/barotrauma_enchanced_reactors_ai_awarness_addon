using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

// Keep reservations for the lifetime of the job, including travel and gear preparation.
internal sealed class CleanupAssignments(ProtectionGear protection, ThreatEvents events, ResponseTasks tasks,
    Action<Character, Inventory?> inspect)
{
    private readonly Dictionary<Item, EngineerCleanup> jobs = new();
    private readonly Dictionary<Character, CleanupObjective> active = new();
    private readonly HashSet<EngineerCleanup> confirming = new();
    private readonly Dictionary<(Item Rod, Character Responder), double> failed = new();
    private readonly Dictionary<(Item Rod, Item Destination), double> failedDestinations = new();

    internal bool IsAssigned(Item rod) => jobs.ContainsKey(rod);
    internal bool IsResponding(Character npc) => active.ContainsKey(npc);
    internal bool IsCarryingForCleanup(Item rod, Character npc) => active.GetValueOrDefault(npc)?.Job.Rod == rod;
    internal bool IsConfirming(Item rod) => jobs.GetValueOrDefault(rod)?.IsConfirming == true;
    internal CleanupObjective? Get(Character npc) => active.GetValueOrDefault(npc);
    internal IEnumerable<CleanupObjective> In(Submarine sub) => active.Values.Where(objective => objective.Submarine == sub);
    internal IEnumerable<CleanupObjective> InOutposts(bool outposts) =>
        active.Values.Where(objective => objective.Submarine.Info.IsOutpost == outposts);

    internal (Character Responder, EngineerCleanup Job)? Assign(Item rod, Submarine submarine,
        IEnumerable<Character> candidates, Func<Item[]> getItems, double now, bool allowOcean = false)
    {
        if (IsAssigned(rod)) { return null; }
        Item[]? items = null;
        foreach (var key in failed.Keys.Where(key => key.Rod.Removed || key.Responder.Removed || failed[key] <= now).ToArray())
        {
            failed.Remove(key);
        }
        foreach (var key in failedDestinations.Keys.Where(key => key.Rod.Removed || key.Destination.Removed ||
            failedDestinations[key] <= now).ToArray())
        {
            failedDestinations.Remove(key);
        }
        var responders = candidates.Where(responder => ResponseEligibility.CanWork(responder) &&
            tasks.CanStart(responder, ResponseTaskKind.RodCleanup) &&
            !failed.ContainsKey((rod, responder))).ToArray();
        var assignment = (!submarine.Info.IsOutpost && rod.ParentInventory == null && ExposedRod.HasFuel(rod)
            ? TryAssign(ocean: false, reactorOnly: true) : null) ?? TryAssign(ocean: false);
        return assignment ?? (allowOcean ? TryAssign(ocean: true) : null);

        (Character, EngineerCleanup)? TryAssign(bool ocean, bool reactorOnly = false)
        {
            foreach (Character responder in responders)
            {
                items ??= getItems().Where(item => !tasks.IsReserved(item) &&
                    !failedDestinations.ContainsKey((rod, item))).ToArray();
                var job = EngineerCleanup.TryCreate(responder, rod, submarine, items, jobs.Values, now, ocean, reactorOnly);
                if (job == null) { continue; }
                job.Protection = protection;
                job.Inspect = inspect;
                if (!tasks.Reserve(job, job.Destination, job.Suit, job.Tongs, job.Airlock)) { continue; }
                jobs.Add(rod, job);
                return (responder, job);
            }
            return null;
        }
    }

    internal void Start(EngineerCleanup job, Submarine sub)
    {
        var ai = (HumanAIController)job.Responder.AIController;
        var objective = new CleanupObjective(job, sub, ai, this);
        if (!tasks.TryStart(job.Responder, ResponseTaskKind.RodCleanup, job, objective.Cancel,
            () => ResponseEligibility.CanWork(job.Responder) && !job.Responder.BothHandsDisabled))
        {
            Finish(job);
            return;
        }
        active.Add(job.Responder, objective);
        ai.ObjectiveManager.AddObjective(objective);
        ai.ObjectiveManager.SortObjectives();
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        foreach (var job in confirming.ToArray())
        {
            if (!job.ConfirmTransfer(now)) { Finish(job); }
        }
    }

    internal bool Continue(EngineerCleanup job, double now, Action<ISpatialEntity> move, Action stop) =>
        ResponseEligibility.CanWork(job.Responder) && job.Continue(now, move, stop, () =>
        {
            if (ExposedRod.GetRoom(job.Rod) is { } room)
            {
                events.Publish(new RodCleanupStarted(job.Rod, job.Responder, room));
            }
        });

    internal void Release(CleanupObjective objective)
    {
        var job = objective.Job;
        if (active.GetValueOrDefault(job.Responder) != objective) { return; }
        active.Remove(job.Responder);
        tasks.End(job.Responder, job);
        if (job.IsConfirming && !job.Completed && !job.Failed && job.FailedDestination == null)
        {
            confirming.Add(job);
            tasks.Release(job, keep: job.Destination);
            job.Release();
            return;
        }
        Finish(job);
    }

    private void Finish(EngineerCleanup job)
    {
        if (jobs.GetValueOrDefault(job.Rod) != job) { return; }
        jobs.Remove(job.Rod);
        bool detached = confirming.Remove(job);
        tasks.Release(job);
        if (job.Failed && !job.Rod.Removed) { failed[(job.Rod, job.Responder)] = Timing.TotalTimeUnpaused + 12; }
        if (job.FailedDestination is { } destination && !job.Rod.Removed)
        {
            failedDestinations[(job.Rod, destination)] = Timing.TotalTimeUnpaused + 12;
        }
        if (!detached) { job.Release(); }
        if (!job.Completed) { return; }
        if (!job.Responder.Removed && (job.Responder.CurrentHull ?? job.Destination?.CurrentHull) is { } room)
        {
            events.Publish(new RodCleanupFinished(job.Rod, job.Responder, room));
        }
        events.Publish(new ThreatSourceEliminated(new(RadiationThreatKind.ExposedRod, job.Rod)));
    }

    internal void ResetFailures()
    {
        foreach (var objective in active.Values.ToArray()) { objective.Cancel(); }
        foreach (var job in confirming.ToArray())
        {
            jobs.Remove(job.Rod);
            tasks.Release(job);
        }
        confirming.Clear();
        failed.Clear();
        failedDestinations.Clear();
    }
}
