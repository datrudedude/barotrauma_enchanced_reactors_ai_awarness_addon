using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed partial class ResponseTasks
{
    // Identity belongs to a need, not to a particular counter, refuge or source.
    private sealed record PersonalTask(ResponseTaskKind Kind, Func<bool> Relevant, Func<bool> Start,
        Entity? Resource, Func<double> Priority, Hull? Refuge);
    private readonly Dictionary<(Character Worker, string Need), PersonalTask> personal = new();

    internal void Personal(Character worker, string need, ResponseTaskKind kind, Func<bool> relevant,
        Func<bool> start, Func<double> priority, Entity? resource = null, Hull? refuge = null)
    {
        var key = (worker, need);
        var previous = personal.GetValueOrDefault(key);
        personal[key] = new(kind, relevant, start, resource, priority, refuge);
        if (previous == null || previous.Kind != kind || previous.Refuge != refuge || previous.Resource != resource)
        {
            // Reconsider competing work before a newly available personal response moves the worker.
            retry.Clear();
            reconsider = true;
            PersonalEvent(worker, kind, "available", resource);
        }
    }

    internal void FinishPersonal(Character npc, string need)
    {
        if (personal.Remove((npc, need), out var task)) { reconsider = true; PersonalEvent(npc, task.Kind, "finished or obsolete", task.Resource); }
    }

    private static void PersonalEvent(Character npc, ResponseTaskKind kind, string reason, Entity? resource)
    {
        if (!Diagnostics.Enabled) { return; }
        try { DebugTelemetry.Current?.Record("objective.personal", npc, resource, new { kind = kind.ToString(), reason }, response: kind); }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    private readonly Dictionary<(Character Worker, ResponseTaskKind Kind), ResponseRoot> roots = new();
    private readonly HashSet<Character> changedKnowledge = new();

    internal void Selection(Character worker, ResponseRoot root, bool selected)
    {
        reconsider = true;
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Record("objective.selection", worker, root.Target?.Key.Target ?? root.Refuge, new
                {
                    assignment = root.Target?.Id, kind = root.Kind.ToString(), selected, root.Priority,
                    current = ((HumanAIController)worker.AIController).ObjectiveManager.CurrentObjective?.Identifier.Value
                }, response: root.Kind);
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        if (!selected && active.GetValueOrDefault(worker)?.Kind == root.Kind)
        {
            bool excluded = root.Target is { } target && Radiation.Blocked(worker, target.Key);
            Pause(worker, excluded ? "radiation exclusion" : "deselected");
        }
    }

    private void Pause(Character worker, string reason)
    {
        if (running.Remove(worker, out var entry))
        {
            entry.Running = false;
            entry.NeedsReview = true;
            entry.Plan = entry.Plan with { Resources = Array.Empty<Entity?>(), Destination = null };
            TraceAssignment(entry, reason);
        }
        Reason(worker, reason);
        Stop(worker);
    }

    private void SyncObjectives()
    {
        foreach (var (key, task) in personal.ToArray())
        {
            if (key.Worker.Removed || key.Worker.IsDead || !key.Worker.IsBot || !task.Relevant())
            {
                FinishPersonal(key.Worker, key.Need);
            }
        }
        var available = assignments.Values.Where(a => !a.Blocked)
            .GroupBy(a => (a.Worker, Kind: a.Key.Kind)).ToDictionary(g => g.Key, g => g.ToArray());
        var requests = new Dictionary<(Character Worker, ResponseTaskKind Kind), PersonalTask>();
        foreach (var (key, task) in personal)
        {
            if (ResponseEligibility.CanWork(key.Worker) && CanStart(key.Worker))
            {
                requests[(key.Worker, task.Kind)] = task;
            }
        }
        var sort = new HashSet<Character>();
        foreach (var key in roots.Keys.Union(available.Keys).Union(requests.Keys).ToArray())
        {
            var (worker, kind) = key;
            var root = roots.GetValueOrDefault(key);
            if (worker.Removed || worker.IsDead || worker.AIController is not HumanAIController ai)
            {
                roots.Remove(key);
                continue;
            }
            var manager = ai.ObjectiveManager;
            var request = requests.GetValueOrDefault(key);
            if (!available.TryGetValue(key, out var targets) && request == null)
            {
                if (root != null)
                {
                    roots.Remove(key);
                    manager.Objectives.Remove(root);
                    sort.Add(worker);
                }
                continue;
            }
            if (root == null || root.Abandon || !manager.Objectives.Contains(root))
            {
                if (root != null)
                {
                    if (active.GetValueOrDefault(worker)?.Kind == kind) { Pause(worker, "native root replaced"); }
                    manager.Objectives.Remove(root);
                }
                roots[key] = root = new(worker, manager, kind, this);
                manager.AddObjective(root);
                sort.Add(worker);
            }
            root.Refuge = request?.Refuge;
            root.PersonalTarget = request?.Resource;
            float score = root.SetTargets(targets ?? Array.Empty<TaskAssignment>(), (float)(request?.Priority() ?? 0));
            if (root.Score != score)
            {
                root.Score = score;
                sort.Add(worker);
                if (Diagnostics.Detailed)
                {
                    try { DebugTelemetry.Current?.Record("objective.priority", worker, root.Target?.Key.Target ?? request?.Resource ?? root.Refuge,
                        new { kind = kind.ToString(), score }, true, confidence: "Calculated", response: kind); }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
            }
        }
        foreach (var worker in sort) { ((HumanAIController)worker.AIController).ObjectiveManager.SortObjectives(); }
        StartSelected(requests);
    }

    private void StartSelected(Dictionary<(Character Worker, ResponseTaskKind Kind), PersonalTask> requests)
    {
        foreach (var (key, root) in roots.ToArray())
        {
            var (worker, kind) = key;
            var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
            if (manager.CurrentObjective != root || root.Priority <= 0 || !CanStart(worker)) { continue; }
            var entry = root.Target;
            if (active.ContainsKey(worker))
            {
                if (entry == null || entry.Running) { continue; }
                Pause(worker, "target changed");
            }
            committing = worker;
            try
            {
                if (entry != null)
                {
                    if ((entry.NeedsReview && !Refresh(entry)) || !entry.Plan.Start())
                    {
                        Remove(entry, "activation failed");
                        continue;
                    }
                    running.Add(worker, entry);
                    entry.Running = true;
                    if (active.TryGetValue(worker, out var job)) { UpdateClaims(worker, job.Owner); }
                    TraceAssignment(entry, "started");
                }
                else if (requests.GetValueOrDefault(key) is { } task)
                {
                    if (task.Start()) { PersonalEvent(worker, kind, "started", task.Resource); }
                    else
                    {
                        FinishPersonal(worker, kind switch
                        {
                            ResponseTaskKind.CounterPickup => "counter",
                            ResponseTaskKind.ReactorSupply => "reactor supply",
                            _ => "refuge"
                        });
                    }
                }
            }
            finally { committing = null; }
        }
        foreach (var entry in assignments.Values) { entry.NeedsReview = !entry.Running; }
    }

    internal IEnumerable<string> AssignmentDetails(Character worker)
    {
        foreach (var a in assignments.Values.Where(a => a.Worker == worker))
        {
            yield return $"{(a.Running ? "Running" : a.Blocked ? "Blocked" : "Assigned")} #{a.Id} {a.Key.Kind} #{a.Key.Target.ID} priority {a.Priority:F1} " +
                $"gear {string.Join(",", a.Plan.Resources.OfType<Entity>().Select(r => r.ID))}";
        }
        foreach (var pair in personal.Where(p => p.Key.Worker == worker))
        {
            var kind = pair.Value.Kind;
            yield return $"Personal {kind} priority {roots.GetValueOrDefault((worker, kind))?.Score ?? 0:F1}";
        }
    }
}
