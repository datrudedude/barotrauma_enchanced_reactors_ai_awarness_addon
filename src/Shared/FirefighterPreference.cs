using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal enum FireScope { Outpost, Submarine }

internal sealed class FirefighterPreference(ResponseTasks tasks, RadiationRoutePlanner planner)
{
    private readonly Dictionary<(Hull Room, Character Worker), Assignment> dispatched = new();
    private readonly Dictionary<Hull, (FireScope Scope, HashSet<Character> Responders)> failed = new();
    private readonly Dictionary<Hull, (FireScope Scope, Character Responder)> interrupted = new();
    private readonly Dictionary<(AIObjectiveExtinguishFires Objective, Hull Room), FireScope> deferred = new();

    internal void Update(FireScope scope, HashSet<Hull> burningRooms, IEnumerable<Character> eligible)
    {
        var responders = burningRooms.Count == 0 ? Array.Empty<Character>() : eligible.ToArray();
        foreach (var (room, attempts) in failed.ToArray())
        {
            if (attempts.Scope == scope && !burningRooms.Contains(room)) { failed.Remove(room); }
        }
        foreach (var (room, previous) in interrupted.ToArray())
        {
            if (previous.Scope == scope && !burningRooms.Contains(room)) { interrupted.Remove(room); }
        }
        foreach (var (key, assignment) in dispatched.ToArray())
        {
            if (assignment.Scope != scope) { continue; }
            var room = key.Room;
            if (!burningRooms.Contains(room)) { Stop(key); }
            else if (!responders.Contains(key.Worker) || !CanRespond(key.Worker, room) || !planner.KnowsFireHazard(key.Worker, room))
            {
                Stop(key, handoff: true);
            }
            else if (assignment.Objective.Abandon || assignment.Objective.IsCompleted)
            {
                Stop(key);
                if (!failed.TryGetValue(room, out var attempts))
                {
                    failed.Add(room, attempts = (scope, new HashSet<Character>()));
                }
                attempts.Responders.Add(key.Worker);
            }
        }

        var assignedRooms = tasks.AssignedFires.Where(burningRooms.Contains).ToHashSet();
        foreach (Hull room in burningRooms)
        {
            var informed = new List<Character>();
            foreach (var npc in responders)
            {
                if (!CanRespond(npc, room)) { continue; }
                bool fire = KnowsFire(npc, room);
                bool radiation = planner.KnowsFireHazard(npc, room);
                if (fire && radiation && failed.GetValueOrDefault(room).Responders?.Contains(npc) != true)
                {
                    informed.Add(npc);
                }
                if (Diagnostics.Detailed)
                {
                    try { DebugTelemetry.Current?.Record("fire.knowledge", npc, room, new { known = fire, radiation }, true); }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
                if (ResponseTrace.Enabled)
                {
                    ResponseTrace.Write(() => $"fire={room.ID} npc={npc.ID} visibleOrReported={fire} radiation={radiation}");
                }
            }
            if (informed.Count == 0) { continue; }
            bool Informed(Character npc) => CanRespond(npc, room) && KnowsFire(npc, room) && planner.KnowsFireHazard(npc, room);
            IEnumerable<Character> Candidates() => informed.Where(Informed)
                .OrderBy(n => n == interrupted.GetValueOrDefault(room).Responder)
                .ThenByDescending(n => n.HasJob("engineer"))
                .ThenByDescending(OutpostEquipment.HasSuit)
                .ThenByDescending(n => n.Inventory.FindItemByTag(Tags.FireExtinguisher) is { Condition: > 0 })
                .ThenBy(n => Vector2.DistanceSquared(n.WorldPosition, room.WorldPosition)).ThenBy(n => n.ID);

            tasks.Offer(new ResponseTask(new(ResponseTaskKind.Firefighting, room),
                () => room.FireSources.Count != 0 && informed.Any(Informed),
                Candidates, npc => new TaskPlan(() => Start(npc, room, scope)), DesiredExecutors: 2));
        }
        UpdateOtherResponders(scope, assignedRooms, responders);
    }

    private bool KnowsFire(Character npc, Hull room)
    {
        if (dispatched.ContainsKey((room, npc))) { return true; }
        var ai = (HumanAIController)npc.AIController;
        var loop = ai.ObjectiveManager.GetObjective<AIObjectiveExtinguishFires>();
        return npc.CurrentHull == room || ai.VisibleHulls.Contains(room) || loop != null &&
            (loop.ReportedTargets.Contains(room) || loop.Targets.Contains(room) || deferred.ContainsKey((loop, room)));
    }

    private bool Start(Character npc, Hull room, FireScope scope)
    {
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var objective = new PreferredFirefighting(npc, room, manager);
        var key = (room, npc);
        if (!tasks.TryStart(npc, ResponseTaskKind.Firefighting, objective, () => Stop(key, handoff: true),
            () => CanRespond(npc, room) && room.FireSources.Count != 0)) { return false; }
        tasks.Describe(npc, room, "Fight fire");
        dispatched.Add(key, new Assignment(scope, npc, objective));
        ResponseObjectives.Activate(npc, objective);
        return true;
    }

    internal bool HasFireWork(Character npc) =>
        dispatched.Values.Any(assignment => assignment.Responder == npc &&
            !assignment.Objective.Abandon && !assignment.Objective.IsCompleted) ||
        npc.AIController is HumanAIController ai && HasFireWork(ai.ObjectiveManager);

    internal static bool HasFireWork(AIObjectiveManager manager) =>
        manager.Objectives.Any(goal => !goal.Abandon && goal.Priority > 0 &&
            goal is AIObjectiveExtinguishFires or AIObjectiveExtinguishFire);

    internal void Reset(FireScope? scope = null)
    {
        foreach (var (room, attempts) in failed.ToArray())
        {
            if (scope == null || attempts.Scope == scope) { failed.Remove(room); }
        }
        foreach (var (room, previous) in interrupted.ToArray())
        {
            if (scope == null || previous.Scope == scope) { interrupted.Remove(room); }
        }
        foreach (var (room, assignment) in dispatched.ToArray())
        {
            if (scope != null && assignment.Scope != scope) { continue; }
            Stop(room);
        }
        foreach (var (target, owner) in deferred.ToArray())
        {
            if (scope != null && scope != owner) { continue; }
            if (!target.Room.Removed) { target.Objective.AddTarget(target.Room); }
            deferred.Remove(target);
        }
    }

    private void Stop((Hull Room, Character Worker) key, bool handoff = false)
    {
        var room = key.Room;
        if (!dispatched.Remove(key, out var assignment)) { return; }
        if (handoff) { interrupted[room] = (assignment.Scope, assignment.Responder); }
        var objective = assignment.Objective;
        tasks.Reason(assignment.Responder, handoff ? "handoff" : room.FireSources.Count == 0 ? "fire cleared" :
            objective.Abandon ? "abandoned" : "unavailable");
        tasks.End(assignment.Responder, objective);
        tasks.Release(objective);
        if (assignment.Responder.Removed) { return; }
        if (!objective.Abandon && !objective.IsCompleted) { objective.Abandon = true; }
    }

    private void UpdateOtherResponders(FireScope scope, HashSet<Hull> assignedRooms, Character[] responders)
    {
        var blocked = new HashSet<(AIObjectiveExtinguishFires Objective, Hull Room)>();
        if (assignedRooms.Count != 0)
        {
            foreach (Character npc in responders)
            {
                if (ResponseTasks.HasPlayerOrder(npc) ||
                    npc.AIController is not HumanAIController ai) { continue; }
                var manager = ai.ObjectiveManager;
                var objective = manager.GetObjective<AIObjectiveExtinguishFires>();
                if (objective == null || manager.IsOrder(objective)) { continue; }

                bool changed = false;
                foreach (Hull room in assignedRooms.Where(room => planner.KnowsFireHazard(npc, room) && AIObjectiveExtinguishFires.IsValidTarget(room, npc)))
                {
                    var target = (objective, room);
                    blocked.Add(target);
                    // Suspend only this fire. Preserve the report so the native loop can pick it up again.
                    bool reported = objective.ReportedTargets.Remove(room);
                    bool targeted = objective.Targets.Remove(room);
                    if (objective.Objectives.Remove(room, out var firefighting))
                    {
                        objective.RemoveSubObjective(ref firefighting);
                        targeted = true;
                    }
                    if (reported || targeted)
                    {
                        deferred[target] = scope;
                        changed = true;
                    }
                }
                if (changed) { manager.SortObjectives(); }
            }
        }

        foreach (var target in deferred.Where(pair => pair.Value == scope && !blocked.Contains(pair.Key))
            .Select(pair => pair.Key).ToArray())
        {
            if (!target.Room.Removed) { target.Objective.AddTarget(target.Room); }
            deferred.Remove(target);
        }
    }

    private static bool CanRespond(Character npc, Hull room) =>
        ResponseEligibility.CanWork(npc) && npc.CurrentHull?.Submarine == room.Submarine &&
        npc.HasBothHands &&
        npc.AIController is HumanAIController ai && !ai.UnreachableHulls.Contains(room) &&
        AIObjectiveExtinguishFires.IsValidTarget(room, npc);

    private sealed record Assignment(FireScope Scope, Character Responder, PreferredFirefighting Objective);

    private sealed class PreferredFirefighting(Character responder, Hull room, AIObjectiveManager manager)
        : AIObjectiveExtinguishFire(responder, room, manager)
    {
        public override Identifier Identifier { get; set; } = "enhancedreactorai.preferredfirefighter".ToIdentifier();
        protected override float GetPriority() => objectiveManager.CurrentObjective is ResponseRoot root ? root.Priority : 0;
    }
}
