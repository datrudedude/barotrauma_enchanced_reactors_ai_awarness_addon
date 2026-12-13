using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed partial class ResponseTasks
{
    // Identity belongs to a need, not to a particular counter, refuge or source.
    private sealed record PersonalTask(ResponseTaskKind Kind, Func<bool> Relevant, Func<bool> Start,
        Entity? Resource, long Order, double Priority);
    private readonly Dictionary<(Character Worker, string Need), PersonalTask> personal = new();

    internal void Personal(Character worker, string need, ResponseTaskKind kind, Func<bool> relevant,
        Func<bool> start, Entity? resource = null, double priority = 0)
    {
        var key = (worker, need);
        var previous = personal.GetValueOrDefault(key);
        personal[key] = new(kind, relevant, start, resource, previous?.Order ?? ++nextAssignment, priority);
        if (previous == null)
        {
            // Reconsider competing work before a newly available personal response moves the worker.
            retry.Clear();
            reconsider = true;
            PersonalEvent(worker, kind, "queued", resource);
        }
    }

    internal void FinishPersonal(Character npc, string need)
    {
        if (personal.Remove((npc, need), out var task)) { PersonalEvent(npc, task.Kind, "finished or obsolete", task.Resource); }
    }

    private static void PersonalEvent(Character npc, ResponseTaskKind kind, string reason, Entity? resource)
    {
        if (!Diagnostics.Enabled) { return; }
        try { DebugTelemetry.Current?.Record("queue.personal", npc, resource, new { kind = kind.ToString(), reason }); }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    private void ActivatePersonal()
    {
        foreach (var (key, task) in personal.OrderBy(p => p.Value.Order).ToArray())
        {
            var npc = key.Worker;
            if (npc.Removed || npc.IsDead || !npc.IsBot || !task.Relevant())
            {
                FinishPersonal(npc, key.Need);
                continue;
            }
            if (sequences.ContainsKey(npc) || cancelling.ContainsKey(npc) || !ResponseEligibility.CanWork(npc) ||
                HasPlayerOrder(npc) || active.ContainsKey(npc)) { continue; }
            committing = npc;
            try
            {
                if (task.Start()) { PersonalEvent(npc, task.Kind, "activated", task.Resource); }
            }
            finally { committing = null; }
        }
    }

    internal IEnumerable<string> QueueDetails(Character worker)
    {
        if (sequences.TryGetValue(worker, out var queue))
        {
            foreach (var a in queue)
            {
                var key = a.Provider.Key;
                int assigned = sequences.Values.Count(q => q.Any(other => other.Provider.Key == key));
                yield return $"{(a.Running ? "Active" : "Queued")} {key.Kind} #{key.Target.ID} priority {a.Priority:F1} " +
                    $"crew {assigned}/{a.Provider.DesiredExecutors} min {a.Provider.RequiredExecutors} " +
                    $"cost {a.Plan.Route.Cost:F1} exposure {a.Plan.Route.Exposure:F1} " +
                    $"gear {string.Join(",", a.Plan.Resources.OfType<Entity>().Select(r => r.ID))}";
            }
        }
        foreach (var pair in personal.Where(p => p.Key.Worker == worker).OrderBy(p => p.Value.Order))
        {
            yield return $"Personal {pair.Value.Kind} priority {pair.Value.Priority:F1} (excluded from totals)";
        }
    }
}
