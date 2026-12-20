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
    private readonly Dictionary<Item, ThreatPlace> relocated = new();
    private readonly Dictionary<(Item Rod, Character Responder), double> failed = new();
    private readonly Dictionary<(Item Rod, Item Destination), double> failedDestinations = new();
    private readonly Dictionary<(Item Rod, Character Responder, Item Destination), double> failedApproaches = new();

    internal bool IsAssigned(Item rod) => jobs.ContainsKey(rod);
    internal bool IsResponding(Character npc) => active.ContainsKey(npc);
    internal bool IsCarryingForCleanup(Item rod, Character npc) => active.GetValueOrDefault(npc)?.Job.Rod == rod;
    internal bool IsConfirming(Item rod) => jobs.GetValueOrDefault(rod)?.IsConfirming == true;
    internal CleanupObjective? Get(Character npc) => active.GetValueOrDefault(npc);
    internal IEnumerable<CleanupObjective> In(Submarine sub) => active.Values.Where(objective => objective.Submarine == sub);
    internal IEnumerable<CleanupObjective> InOutposts(bool outposts) =>
        active.Values.Where(objective => objective.Submarine.Info.IsOutpost == outposts);

    internal void Assign(Item rod, Submarine submarine, IEnumerable<Character> candidates,
        double now, bool allowOcean = false, FuelRequest? unload = null)
    {
        if (IsAssigned(rod)) { return; }
        foreach (var key in failed.Keys.Where(key => key.Rod.Removed || key.Responder.Removed || failed[key] <= now).ToArray())
        {
            failed.Remove(key);
        }
        foreach (var key in failedApproaches.Keys.Where(key => key.Rod.Removed || key.Responder.Removed ||
            key.Destination.Removed || failedApproaches[key] <= now).ToArray())
        {
            failedApproaches.Remove(key);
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
        bool Relevant() => jobs.ContainsKey(rod) || (unload != null ? unload.Valid : ExposedRod.IsExposed(rod) &&
            ExposedRod.GetRoom(rod)?.Submarine == submarine &&
            (allowOcean ? ExposedRod.GetCarrier(rod) is not { IsIncapacitated: false, IsHandcuffed: false } :
                rod.ParentInventory == null && !SubmarineRodResponse.PlayerPresent(ExposedRod.GetRoom(rod))));
        tasks.Offer(new ResponseTask(new(ResponseTaskKind.RodCleanup, rod),
            Relevant, () => responders, npc => EvaluateCandidate(npc, false))
        {
            LastResort = allowOcean || unload != null ? null : npc => EvaluateCandidate(npc, true)
        });

        TaskPlan? EvaluateCandidate(Character responder, bool temporary)
        {
            if (jobs.ContainsKey(rod)) { return tasks.RejectPlan("already assigned"); }
            if (responder.CurrentHull?.Submarine != submarine || ExposedRod.GetRoom(rod) is not { } room ||
                !(unload?.Valid ?? planner.Knows(responder, rod, room))) { return tasks.RejectPlan("location changed"); }
            if (room.FireSources.Count > 0) { return tasks.RejectPlan("fire in source room"); }
            if (room != responder.CurrentHull && !OutpostEquipment.CanApproach(responder, rod))
            {
                return tasks.RejectPlan("rod room unsafe or unreachable");
            }
            if (!temporary && FindDestination(responder, rod, submarine, allowOcean, unload: unload) == null)
            {
                unload?.Warn("storage");
                return tasks.RejectPlan("no usable destination");
            }
            if (temporary && TemporaryDestination(responder) == null)
            {
                return tasks.RejectPlan("no safer temporary point");
            }
            return new TaskPlan(() =>
            {
                if (jobs.ContainsKey(rod) || unload?.Valid == false || room.FireSources.Count > 0 ||
                    room != responder.CurrentHull && !OutpostEquipment.CanApproach(responder, rod)) { return false; }
                var option = FindDestination(responder, rod, submarine, allowOcean, unload: unload) ??
                    (temporary ? TemporaryDestination(responder) : null);
                if (option is not { } choice) { return false; }
                var job = new EngineerCleanup(responder, rod, submarine, choice)
                {
                    Protection = protection, Inspect = inspect, PendingUnload = unload
                };
                if (!tasks.Reserve(responder, job, choice.Resources)) { return false; }
                jobs.Add(rod, job);
                Start(job, submarine);
                return active.ContainsKey(responder);
            }) { Temporary = temporary };
        }

        EngineerCleanup.Choice? TemporaryDestination(Character responder)
        {
            if (rod.ParentInventory != null || relocated.ContainsKey(rod) ||
                failedDestinations.Keys.Any(k => k.Rod == rod && k.Destination.Prefab.Identifier == OutpostEquipment.Crate) ||
                failedApproaches.Keys.Any(k => k.Rod == rod && k.Destination.Prefab.Identifier == OutpostEquipment.Crate) ||
                jobs.Values.Any(job => job.Destination?.Prefab.Identifier == OutpostEquipment.Crate &&
                    OutpostEquipment.IsInSubmarine(job.Destination, submarine) &&
                    EngineerCleanup.CanReceive(job.Destination, rod, responder))) { return null; }
            var field = planner.For(responder);
            var source = field.Known.FirstOrDefault(t => t.Key.Kind == RadiationThreatKind.ExposedRod && t.Key.Entity == rod);
            if (source.Place == null || RodRelocation.Find(responder, source, planner, tasks) is not { } plan) { return null; }
            return new EngineerCleanup.Choice(null, null) { Relocation = plan };
        }
    }

    private EngineerCleanup.Choice? FindDestination(Character npc, Item rod, Submarine submarine,
        bool allowOcean, EngineerCleanup? job = null, FuelRequest? unload = null)
    {
        var ai = (HumanAIController)npc.AIController;
        var field = planner.For(npc);
        var origin = job?.IsCarrying == true ? npc.WorldPosition : field.Place(rod)?.WorldPosition ?? npc.WorldPosition;
        Item? destination = null;
        unload ??= job?.PendingUnload;
        bool needsGear = false;
        bool needsSpace = false;
        float distance = float.PositiveInfinity;
        foreach (var item in Item.ItemList)
        {
            if (item.Removed || item.Prefab.Identifier != OutpostEquipment.Crate &&
                item.GetComponent<Deconstructor>() == null && item.GetComponent<Reactor>() == null) { continue; }
            var access = RadiationRoutePlanner.AccessPoint(item);
            var room = RadiationRoutePlanner.RoomOf(access);
            if (room?.Submarine != submarine) { continue; }
            string? reason = submarine.Info.IsOutpost && item.GetComponent<Reactor>() != null ? "station reactor" :
                failedDestinations.ContainsKey((rod, item)) ? "retry cooldown" :
                failedApproaches.ContainsKey((rod, npc, item)) ? "worker approach cooldown" :
                tasks.IsReserved(item, job) ? "reserved" : EngineerCleanup.Rejection(item, rod, npc);
            if (reason == null && unload != null && item.GetComponent<Deconstructor>() is { HasPower: false })
            {
                reason = "no power for unloading";
            }
            reason ??= room.FireSources.Count != 0 ? "fire" :
                ai.UnreachableHulls.Contains(room) ? "unreachable" :
                ai.UnsafeHulls.Contains(room) ? "unsafe room" : null;
            if (Diagnostics.Detailed)
            {
                try { DebugTelemetry.Current?.CleanupDestination(npc, rod, item, access, room, reason); }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            if (reason != null) { continue; }
            bool gear = field.NeedsProtection(item, ResponseObjectives.CleanupPriority);
            float d = Vector2.DistanceSquared(access.WorldPosition, origin);
            bool space = item.Prefab.Identifier == OutpostEquipment.Crate && !item.OwnInventory.CanBePut(rod);
            if (destination == null || !space && needsSpace ||
                space == needsSpace && (!gear && needsGear ||
                    gear == needsGear && (d < distance || d == distance && item.ID < destination.ID)))
            {
                destination = item;
                distance = d;
                needsGear = gear;
                needsSpace = space;
            }
        }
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
        if (current.Relocation is { } move)
        {
            // If proper containment becomes available, it wins even during a carry.
            if (FindDestination(job.Responder, job.Rod, station, false, job) is { } normal &&
                tasks.Reserve(job.Responder, job, normal.Resources))
            {
                tasks.ReleaseResource(job, move.Point);
                job.ChangeChoice(normal);
                tasks.UpdateClaims(job.Responder, job);
                return true;
            }
            if (job.Returning || job.IsCarrying && !job.AtDropPoint) { return true; }
            if (RodRelocation.Find(job.Responder, move.Source, planner, tasks, move.Point) != null) { return true; }
            if (!job.IsCarrying) { return false; }
            job.Returning = true;
            return true;
        }
        if (!job.CanChangeChoice || job.CanUseChoice) { return true; }
        if (current.Destination is { } unavailable && !job.CanUseChoice)
        {
            failedDestinations[(job.Rod, unavailable)] = now + 12;
        }
        if (FindDestination(job.Responder, job.Rod, station, station.Info.IsOutpost, job) is not { } replacement ||
            !tasks.Reserve(job.Responder, job, replacement.Resources))
        {
            job.PendingUnload?.Warn("storage");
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
        if (Diagnostics.Enabled && job.CurrentChoice.Relocation is { } plan)
        {
            try
            {
                DebugTelemetry.Current?.Record("cleanup.relocation", job.Responder, job.Rod, new
                {
                    node = plan.Point.ID, room = plan.Point.CurrentHull?.ID, plan.Before, plan.After,
                    reason = "no containment available"
                }, confidence: "Calculated", response: ResponseTaskKind.RodCleanup);
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        tasks.Describe(job.Responder, job.Rod, "Prepare cleanup");
        ResponseObjectives.Activate(job.Responder, objective);
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        if (relocated.Count != 0)
        {
            foreach (var (rod, place) in relocated.ToArray())
            {
                if (rod.Removed || rod.ParentInventory != null || !ExposedRod.IsActive(rod) ||
                    rod.CurrentHull != place.Room || Vector2.DistanceSquared(rod.WorldPosition, place.WorldPosition) > 150 * 150)
                {
                    relocated.Remove(rod);
                }
            }
        }
        foreach (var job in confirming.ToArray())
        {
            if (!job.ConfirmTransfer(now)) { Finish(job); }
        }
    }

    internal bool Continue(EngineerCleanup job, double now, Action<ISpatialEntity> move, Action stop)
    {
        // A trip to storage may take long enough for the pickup room to
        // become unsafe. Check cached knowledge before committing the hands.
        if (job.Destination?.Prefab.Identifier == OutpostEquipment.Crate && !job.IsCarrying &&
            !job.IsConfirming && ExposedRod.GetRoom(job.Rod) != job.Responder.CurrentHull &&
            !OutpostEquipment.CanApproach(job.Responder, job.Rod))
        {
            active[job.Responder].DebugReason = "rod room unsafe or unreachable";
            return false;
        }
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
        if (job.Relocated && job.Rod.CurrentHull is { } room)
        {
            relocated[job.Rod] = ThreatPlace.At(room, job.Rod.WorldPosition);
        }
        tasks.Reason(job.Responder, job.Relocated ? "temporarily relocated" : job.Completed ? "completed" : job.IsConfirming ? "confirming transfer" :
            job.CrateTripFailed ? "crate trip to rod failed" : job.ApproachFailed ? "worker approach failed" :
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
            if (job.ApproachFailed || job.CrateTripFailed) { failedApproaches[(job.Rod, job.Responder, destination)] = Timing.TotalTimeUnpaused + 12; }
            else { failedDestinations[(job.Rod, destination)] = Timing.TotalTimeUnpaused + 12; }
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
        relocated.Clear();
        confirming.Clear();
        failed.Clear();
        failedDestinations.Clear();
        failedApproaches.Clear();
    }
}
