using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

// Keep reservations for the lifetime of the job, including travel and gear preparation.
internal sealed class CleanupAssignments(ProtectionGear protection, ThreatEvents events, ResponseTasks tasks,
    Action<Character, Inventory?> inspect, RadiationRoutePlanner planner)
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

    internal void Assign(Item rod, Submarine submarine, IEnumerable<Character> candidates,
        double now, bool allowOcean = false, Action<Character>? prepare = null)
    {
        if (IsAssigned(rod)) { return; }
        foreach (var key in failed.Keys.Where(key => key.Rod.Removed || key.Responder.Removed || failed[key] <= now).ToArray())
        {
            failed.Remove(key);
        }
        foreach (var key in failedDestinations.Keys.Where(key => key.Rod.Removed || key.Destination.Removed ||
            failedDestinations[key] <= now).ToArray())
        {
            failedDestinations.Remove(key);
        }
        var responders = candidates.Where(responder =>
        {
            string? reason = !ResponseEligibility.CanWork(responder) ? "unavailable" :
                failed.ContainsKey((rod, responder)) ? "retry cooldown" : null;
            if (Diagnostics.Enabled)
            {
                try
                {
                    if (reason != null) { DebugTelemetry.Current?.Reject(responder, rod, reason); }
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            return reason == null;
        })
            .OrderByDescending(npc => npc.GetEquippedItem(OutpostEquipment.Tongs)?.OwnInventory?.CanBePut(rod) == true)
            .ThenBy(npc => planner.Rank(npc, rod))
            .ThenBy(npc => Vector2.DistanceSquared(npc.WorldPosition, planner.For(npc).Place(rod)?.WorldPosition ?? npc.WorldPosition))
            .ThenBy(npc => npc.ID);
        bool Relevant() => jobs.ContainsKey(rod) || ExposedRod.IsExposed(rod) &&
            ExposedRod.GetRoom(rod)?.Submarine == submarine &&
            (allowOcean ? ExposedRod.GetCarrier(rod) is not { IsIncapacitated: false, IsHandcuffed: false } :
                rod.ParentInventory == null && !SubmarineRodResponse.PlayerPresent(ExposedRod.GetRoom(rod)));
        tasks.Offer(new ResponseTask(new(ResponseTaskKind.RodCleanup, rod),
            Relevant, () => responders, EvaluateCandidate));

        TaskPlan? EvaluateCandidate(Character responder)
        {
            if (jobs.ContainsKey(rod) || responder.CurrentHull?.Submarine != submarine ||
                ExposedRod.GetRoom(rod) is not { } room || !planner.Knows(responder, rod, room) ||
                room.FireSources.Count > 0) { return null; }
            if (FindDestination(responder, rod, submarine, allowOcean) == null) { return null; }
            return new(() =>
            {
                if (jobs.ContainsKey(rod) || room.FireSources.Count > 0 ||
                    FindDestination(responder, rod, submarine, allowOcean) is not { } choice) { return false; }
                var job = new EngineerCleanup(responder, rod, submarine, choice)
                {
                    Protection = protection, Inspect = inspect
                };
                if (!tasks.Reserve(responder, job, choice.Resources)) { return false; }
                jobs.Add(rod, job);
                prepare?.Invoke(responder);
                Start(job, submarine);
                return active.ContainsKey(responder);
            });
        }
    }

    private EngineerCleanup.Choice? FindDestination(Character npc, Item rod, Submarine submarine,
        bool allowOcean, EngineerCleanup? job = null)
    {
        var ai = (HumanAIController)npc.AIController;
        var origin = job?.IsCarrying == true ? npc.WorldPosition : planner.For(npc).Place(rod)?.WorldPosition ?? npc.WorldPosition;
        var destination = Item.ItemList.Where(item => !item.Removed && OutpostEquipment.IsInSubmarine(item, submarine) &&
            (!submarine.Info.IsOutpost || item.GetComponent<Reactor>() == null) &&
            !failedDestinations.ContainsKey((rod, item)) && !tasks.IsReserved(item, job) &&
            EngineerCleanup.CanReceive(item, rod, npc) && item.CurrentHull is { } room &&
            !ai.UnreachableHulls.Contains(room) && !ai.UnsafeHulls.Contains(room) && room.FireSources.Count == 0)
            .OrderBy(item => Vector2.DistanceSquared(item.WorldPosition, origin)).ThenBy(item => item.ID).FirstOrDefault();
        if (destination != null) { return new(destination, null); }
        if (!allowOcean) { return null; }
        var reserved = jobs.Values.Where(other => other != job).Select(other => other.Airlock).OfType<Hull>();
        var ocean = OutpostOceanDisposal.Find(npc, submarine, rod, reserved)
            .FirstOrDefault(option => !tasks.IsReserved(option.Airlock, job));
        return ocean == null ? null : new(null, ocean);
    }

    private bool ReviewDestination(EngineerCleanup job, double now)
    {
        var current = job.CurrentChoice;
        var station = active[job.Responder].Submarine;
        if (!job.CanChangeChoice || job.CanUseChoice) { return true; }
        if (current.Destination is { } unavailable && !job.CanUseChoice)
        {
            failedDestinations[(job.Rod, unavailable)] = now + 12;
        }
        if (FindDestination(job.Responder, job.Rod, station, station.Info.IsOutpost, job) is not { } replacement ||
            !tasks.Reserve(job.Responder, job, replacement.Resources))
        {
            active[job.Responder].DebugReason = "no replacement destination";
            return false;
        }
        foreach (var item in current.Resources.Except(replacement.Resources)) { tasks.ReleaseResource(job, item); }
        job.ChangeChoice(replacement);
        tasks.UpdateClaims(job.Responder, job);
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Log(job.Responder, job.Rod, $"Replan destination #{job.Destination?.ID}");
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        return true;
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
        tasks.Describe(job.Responder, job.Rod, "Prepare cleanup");
        ResponseObjectives.Activate(job.Responder, objective);
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        foreach (var job in confirming.ToArray())
        {
            if (!job.ConfirmTransfer(now)) { Finish(job); }
        }
    }

    internal bool Continue(EngineerCleanup job, double now, Action<ISpatialEntity> move, Action stop)
    {
        return ResponseEligibility.CanWork(job.Responder) &&
        ReviewDestination(job, now) && job.Continue(now, move, stop, () =>
        {
            if (ExposedRod.GetRoom(job.Rod) is { } room)
            {
                events.Publish(new RodCleanupStarted(job.Rod, job.Responder, room));
            }
        });
    }

    internal void DebugStep(EngineerCleanup job) => tasks.Step(job.Responder, job.DebugStep);
    internal IEnumerable<EngineerCleanup> DebugConfirming => confirming;

    internal void Release(CleanupObjective objective)
    {
        var job = objective.Job;
        if (active.GetValueOrDefault(job.Responder) != objective) { return; }
        active.Remove(job.Responder);
        tasks.Reason(job.Responder, job.Completed ? "completed" : job.IsConfirming ? "confirming transfer" :
            job.FailedDestination != null ? "destination failed" : job.Failed ? "delivery failed" : objective.DebugReason);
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
        if (Diagnostics.Enabled)
        {
            try
            {
                if (detached) { DebugTelemetry.Current?.Log(job.Responder, job.Rod, job.Completed ? "Transfer confirmed" : "Transfer failed"); }
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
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
