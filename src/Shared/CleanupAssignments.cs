using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

// Keep reservations for the lifetime of the job, including travel and gear preparation.
internal sealed class CleanupAssignments(ProtectionGear protection)
{
    private readonly Dictionary<Item, EngineerCleanup> jobs = new();
    private readonly Dictionary<(Item Rod, Character Responder), double> failed = new();

    internal bool IsAssigned(Item rod) => jobs.ContainsKey(rod);
    internal bool ReservesSuit(Item suit) => jobs.Values.Any(job => job.ReservesSuit(suit));
    internal bool IsResponding(Character npc) => jobs.Values.Any(job => job.Responder == npc);

    internal (Character Responder, EngineerCleanup Job)? Assign(Item rod, Submarine submarine,
        IEnumerable<Character> candidates, Func<Item[]> getItems, double now, bool allowOcean = false)
    {
        if (IsAssigned(rod)) { return null; }
        Item[]? items = null;
        foreach (var key in failed.Keys.Where(key => key.Rod.Removed || key.Responder.Removed || failed[key] <= now).ToArray())
        {
            failed.Remove(key);
        }
        var responders = candidates.Where(responder => !failed.ContainsKey((rod, responder))).ToArray();
        var assignment = TryAssign(ocean: false);
        return assignment ?? (allowOcean ? TryAssign(ocean: true) : null);

        (Character, EngineerCleanup)? TryAssign(bool ocean)
        {
            foreach (Character responder in responders)
            {
                items ??= getItems();
                var job = EngineerCleanup.TryCreate(responder, rod, submarine, items, jobs.Values, now, ocean);
                if (job == null) { continue; }
                job.Protection = protection;
                jobs.Add(rod, job);
                return (responder, job);
            }
            return null;
        }
    }

    internal void Release(EngineerCleanup job)
    {
        if (jobs.GetValueOrDefault(job.Rod) != job) { return; }
        jobs.Remove(job.Rod);
        if (job.Failed && !job.Rod.Removed) { failed[(job.Rod, job.Responder)] = Timing.TotalTimeUnpaused + 12; }
        job.Release();
    }

    internal void ResetFailures() => failed.Clear();
}
