using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

// Keep reservations for the lifetime of the job, including travel and gear preparation.
internal sealed class CleanupAssignments(ProtectionGear protection, ThreatEvents events)
{
    private readonly Dictionary<Item, EngineerCleanup> jobs = new();
    private readonly Dictionary<(Item Rod, Character Responder), double> failed = new();
    private readonly Dictionary<(Item Rod, Item Destination), double> failedDestinations = new();

    internal bool IsAssigned(Item rod) => jobs.ContainsKey(rod);
    internal bool ReservesSuit(Item suit) => jobs.Values.Any(job => job.ReservesSuit(suit));
    internal bool IsResponding(Character npc) => jobs.Values.Any(job => job.Responder == npc);
    internal bool IsCarryingForCleanup(Item rod, Character npc) => jobs.GetValueOrDefault(rod)?.Responder == npc;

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
            !failed.ContainsKey((rod, responder))).ToArray();
        var assignment = (!submarine.Info.IsOutpost && rod.ParentInventory == null && ExposedRod.HasFuel(rod)
            ? TryAssign(ocean: false, reactorOnly: true) : null) ?? TryAssign(ocean: false);
        return assignment ?? (allowOcean ? TryAssign(ocean: true) : null);

        (Character, EngineerCleanup)? TryAssign(bool ocean, bool reactorOnly = false)
        {
            foreach (Character responder in responders)
            {
                items ??= getItems().Where(item => !failedDestinations.ContainsKey((rod, item))).ToArray();
                var job = EngineerCleanup.TryCreate(responder, rod, submarine, items, jobs.Values, now, ocean, reactorOnly);
                if (job == null) { continue; }
                job.Protection = protection;
                jobs.Add(rod, job);
                return (responder, job);
            }
            return null;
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

    internal void Release(EngineerCleanup job)
    {
        if (jobs.GetValueOrDefault(job.Rod) != job) { return; }
        jobs.Remove(job.Rod);
        if (job.Failed && !job.Rod.Removed) { failed[(job.Rod, job.Responder)] = Timing.TotalTimeUnpaused + 12; }
        if (job.FailedDestination is { } destination && !job.Rod.Removed)
        {
            failedDestinations[(job.Rod, destination)] = Timing.TotalTimeUnpaused + 12;
        }
        job.Release();
        if (job.Completed && !job.Responder.Removed && job.Responder.CurrentHull is { } room)
        {
            events.Publish(new RodCleanupFinished(job.Rod, job.Responder, room));
        }
    }

    internal void ResetFailures()
    {
        failed.Clear();
        failedDestinations.Clear();
    }
}
