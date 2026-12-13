using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal enum FireScope { Outpost, Submarine }

internal sealed class FirefighterPreference(ProtectionGear protection, RadiationThreats threats, ResponseTasks tasks, RadiationRoutePlanner planner)
{
    private const double SuitSearchSeconds = 6;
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
            else if (!responders.Contains(key.Worker) || !CanRespond(key.Worker, room) || planner.Level(key.Worker, room) <= 0)
            {
                Stop(key, handoff: true);
            }
            else if (assignment.Objective.Abandon || assignment.Objective.IsCompleted || assignment.Objective.IsStalled() ||
                !OutpostEquipment.HasSuit(key.Worker) && !assignment.Objective.CanPrepare)
            {
                Stop(key);
                if (!failed.TryGetValue(room, out var attempts))
                {
                    failed.Add(room, attempts = (scope, new HashSet<Character>()));
                }
                attempts.Responders.Add(key.Worker);
            }
        }

        var protectedRooms = responders.Where(npc => npc.CurrentHull is { } room &&
                burningRooms.Contains(room) && IsProtectedFirefighter(npc, room))
            .Select(npc => npc.CurrentHull!).ToHashSet();
        foreach (Hull room in burningRooms)
        {
            if (ResponseTrace.Enabled || Diagnostics.Detailed)
            {
                foreach (var n in responders.Where(n => CanRespond(n, room)))
                {
                    if (Diagnostics.Detailed)
                    {
                        try
                        {
                            var ai = (HumanAIController)n.AIController;
                            DebugTelemetry.Current?.Record("fire.knowledge", n, room, new
                            {
                                visible = n.CurrentHull == room || ai.VisibleHulls.Contains(room),
                                known = KnowsFire(n, room), radiation = planner.Level(n, room)
                            }, true);
                        }
                        catch (Exception error) { Diagnostics.Fault(error); }
                    }
                    if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"fire={room.ID} npc={n.ID} visibleOrReported={KnowsFire(n, room)} radiation={planner.Level(n, room)}"); }
                }
            }
            IEnumerable<Character> Informed() => responders.Where(n => CanRespond(n, room) &&
                KnowsFire(n, room) && planner.Level(n, room) > 0 && failed.GetValueOrDefault(room).Responders?.Contains(n) != true);
            IEnumerable<Character> Candidates() => Informed()
                .OrderBy(n => n == interrupted.GetValueOrDefault(room).Responder)
                .ThenByDescending(n => n.HasJob("engineer"))
                .ThenByDescending(OutpostEquipment.HasSuit)
                .ThenByDescending(n => n.Inventory.FindItemByTag(Tags.FireExtinguisher) is { Condition: > 0 })
                .ThenBy(n => Vector2.DistanceSquared(n.WorldPosition, room.WorldPosition)).ThenBy(n => n.ID);

            tasks.Offer(new ResponseTask(new(ResponseTaskKind.Firefighting, room),
                () => 3 * Informed().Select(n => planner.Level(n, room)).DefaultIfEmpty().Max(),
                () => room.FireSources.Count != 0 && threats.Rods.Values.Any(rod => rod.Room == room),
                Candidates, (npc, state) => PlanFire(npc, room, scope, state), DesiredExecutors: 2)
                { RouteSettings = _ => RouteProfile.Fire });
        }
        foreach (var (key, assignment) in dispatched)
        {
            if (assignment.Scope != scope) { continue; }
            bool preparing = assignment.Objective.IsPreparing;
            if (preparing) { protectedRooms.Add(key.Room); }
            tasks.Step(assignment.Responder, preparing ? "Acquire suit for fire" : "Respond to fire");
        }
        UpdateOtherResponders(scope, protectedRooms, responders);
    }

    private bool KnowsFire(Character npc, Hull room)
    {
        if (dispatched.ContainsKey((room, npc))) { return true; }
        var ai = (HumanAIController)npc.AIController;
        var loop = ai.ObjectiveManager.GetObjective<AIObjectiveExtinguishFires>();
        return npc.CurrentHull == room || ai.VisibleHulls.Contains(room) || loop != null &&
            (loop.ReportedTargets.Contains(room) || loop.Targets.Contains(room) || deferred.ContainsKey((loop, room)));
    }

    private TaskPlan? PlanFire(Character npc, Hull room, FireScope scope, PlanningState state)
    {
        bool equipped = OutpostEquipment.HasSuit(npc) || state.Suit != null;
        Item? suit = equipped ? null : FindSuit(npc, room, Item.ItemList.Where(OutpostEquipment.IsUsableSuit).ToArray());
        if (Diagnostics.Detailed)
        {
            try { DebugTelemetry.Current?.FireCandidate(npc, room, equipped || suit != null, equipped,
                npc == interrupted.GetValueOrDefault(room).Responder); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        if (!equipped && suit == null) { return null; }
        RadiationPlan? Remaining(PlanningState? projection)
        {
            var steps = new List<RadiationTravel>();
            if (suit != null && !OutpostEquipment.HasSuit(npc))
            {
                steps.Add(new(RadiationRoutePlanner.AccessPoint(suit), TravelStep.Suit, suit, SuitAfter: suit, Pickup: true));
            }
            steps.Add(new(room, TravelStep.Fire, room));
            var variant = new RadiationRoutePlanner.Variant<Hull>(room, steps.ToArray());
            return planner.Choose(npc, room, room.Submarine, RouteProfile.Fire, new[] { variant },
                h => h == room || h == npc.CurrentHull || ThreatAvoidance.IsSafeFor(npc, h), state: projection)?.Plan;
        }
        if (Remaining(state) is not { } route) { return null; }
        var extinguisher = npc.Inventory.FindItemByTag(Tags.FireExtinguisher);
        return new(route, new Entity?[] { suit ?? state.Suit, extinguisher },
            () => Start(npc, room, scope, suit, extinguisher), projection => projection.Resolved.Add(room),
            () => Remaining(null));
    }

    private bool Start(Character npc, Hull room, FireScope scope, Item? suit, Item? extinguisher)
    {
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var objective = new PreferredFirefighting(npc, room, manager, suit, protection, threats, tasks);
        var key = (room, npc);
        if (!tasks.TryStart(npc, ResponseTaskKind.Firefighting, objective, () => Stop(key, handoff: true),
            () => CanRespond(npc, room) && room.FireSources.Count != 0)) { return false; }
        if (!tasks.Reserve(npc, objective, suit, extinguisher))
        {
            tasks.End(npc, objective);
            return false;
        }
        tasks.Describe(npc, room, suit == null ? "Fight fire" : "Acquire suit for fire");
        dispatched.Add(key, new Assignment(scope, npc, objective));
        manager.AddObjective(objective);
        manager.SortObjectives();
        return true;
    }

    internal bool HasFireWork(Character npc) =>
        dispatched.Values.Any(assignment => assignment.Responder == npc &&
            !assignment.Objective.Abandon && !assignment.Objective.IsCompleted) ||
        npc.AIController is HumanAIController ai && HasFireWork(ai.ObjectiveManager);

    internal static bool HasFireWork(AIObjectiveManager manager) =>
        manager.Objectives.Any(goal => !goal.Abandon && goal.Priority > 0 &&
            goal is AIObjectiveExtinguishFires or AIObjectiveExtinguishFire);

    private Item? FindSuit(Character npc, Hull fireRoom, Item[] suits) =>
        OutpostEquipment.FindSuits(suits, npc, tasks).FirstOrDefault(suit =>
            OutpostEquipment.IsInSubmarine(suit, fireRoom.Submarine) &&
            !tasks.IsReservedForOther(suit, npc) &&
            (suit.GetRootInventoryOwner() == npc ||
                RadiationRoutePlanner.RoomOf(RadiationRoutePlanner.AccessPoint(suit)) is { } room && room.FireSources.Count == 0 &&
                Vector2.DistanceSquared(npc.WorldPosition, suit.WorldPosition) <= 700 * 700 &&
                OutpostEquipment.HasPickupRoute(npc, suit)));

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
            objective.Abandon ? "abandoned" : "stalled or unavailable");
        tasks.End(assignment.Responder, objective);
        tasks.Release(objective);
        if (assignment.Responder.Removed) { return; }
        if (!objective.Abandon && !objective.IsCompleted) { objective.Abandon = true; }
        ((HumanAIController)assignment.Responder.AIController).ObjectiveManager.Objectives.Remove(objective);
    }

    private void UpdateOtherResponders(FireScope scope, HashSet<Hull> protectedRooms, Character[] responders)
    {
        var blocked = new HashSet<(AIObjectiveExtinguishFires Objective, Hull Room)>();
        if (protectedRooms.Count != 0)
        {
            foreach (Character npc in responders)
            {
                if (OutpostEquipment.HasSuit(npc) || ResponseTasks.HasPlayerOrder(npc) ||
                    npc.AIController is not HumanAIController ai) { continue; }
                var manager = ai.ObjectiveManager;
                var objective = manager.GetObjective<AIObjectiveExtinguishFires>();
                if (objective == null || manager.IsOrder(objective)) { continue; }

                foreach (Hull room in protectedRooms.Where(room => AIObjectiveExtinguishFires.IsValidTarget(room, npc)))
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
                        manager.SortObjectives();
                    }
                }
            }
        }

        foreach (var target in deferred.Where(pair => pair.Value == scope && !blocked.Contains(pair.Key))
            .Select(pair => pair.Key).ToArray())
        {
            if (!target.Room.Removed) { target.Objective.AddTarget(target.Room); }
            deferred.Remove(target);
        }
    }

    private static bool IsProtectedFirefighter(Character npc, Hull room)
    {
        if (!CanRespond(npc, room) || !OutpostEquipment.HasSuit(npc) || npc.AIController is not HumanAIController ai ||
            npc.Inventory.FindItemByTag(Tags.FireExtinguisher) is not { Condition: > 0 } item ||
            !npc.HasEquippedItem(item) || item.GetComponent<RepairTool>() is not { } extinguisher)
        {
            return false;
        }
        var objective = ai.ObjectiveManager.CurrentObjective;
        var firefighting = objective is AIObjectiveExtinguishFires loop &&
            loop.Objectives.TryGetValue(room, out var task) && loop.CurrentSubObjective == task
            ? task
            : objective is PreferredFirefighting preferred && preferred.Room == room ? preferred : null;
        return firefighting is { Abandon: false, IsCompleted: false } &&
            room.FireSources.Any(fire => !fire.Removed && Math.Abs(npc.WorldPosition.X - fire.WorldPosition.X) < extinguisher.Range) &&
            npc.CanSeeTarget(room);
    }

    private static bool CanRespond(Character npc, Hull room) =>
        ResponseEligibility.CanWork(npc) && npc.CurrentHull?.Submarine == room.Submarine &&
        npc.HasBothHands &&
        npc.AIController is HumanAIController ai && !ai.UnreachableHulls.Contains(room) &&
        AIObjectiveExtinguishFires.IsValidTarget(room, npc);

    private sealed record Assignment(FireScope Scope, Character Responder, PreferredFirefighting Objective);

    private sealed class PreferredFirefighting(Character responder, Hull room, AIObjectiveManager manager, Item? suit,
        ProtectionGear protection, RadiationThreats threats, ResponseTasks tasks)
        : AIObjectiveExtinguishFire(responder, room, manager)
    {
        private readonly double preparationDeadline = Timing.TotalTimeUnpaused + SuitSearchSeconds;
        private AIObjectiveGoTo? getSuit;
        private AIObjectiveGoTo? lastTravel;
        private MovementProgress progress = new();
        internal Hull Room { get; } = room;
        internal Item? Suit { get; } = suit;
        internal bool CanPrepare => Suit is { Removed: false } && Timing.TotalTimeUnpaused < preparationDeadline &&
            OutpostEquipment.IsUsableSuit(Suit) && OutpostEquipment.CanAccess(Suit, character, tasks);
        internal bool IsPreparing => !Abandon && !IsCompleted && CanPrepare &&
            !OutpostEquipment.HasSuit(character) && objectiveManager.CurrentObjective == this;
        public override Identifier Identifier { get; set; } = "enhancedreactorai.preferredfirefighter".ToIdentifier();

        internal bool IsStalled()
        {
            var travel = getSuit ?? CurrentSubObjective as AIObjectiveGoTo;
            if (lastTravel != travel)
            {
                if (travel?.Target != lastTravel?.Target) { progress = new MovementProgress(); }
                lastTravel = travel;
            }
            if (travel is not { IsCompleted: false }) { return false; }
            bool active = objectiveManager.CurrentObjective == this;
            return progress.IsStalled(character, travel.Target, active, Timing.TotalTimeUnpaused) || active && travel.Abandon;
        }

        protected override float GetPriority()
        {
            if (!CanRespond(character, Room) || ResponseTasks.HasPlayerOrder(character)) { return Priority = 0f; }
            float priority = base.GetPriority();
            if (priority <= 0 || Abandon) { return priority; }
            return Priority = Math.Max(priority, AIObjectiveManager.EmergencyObjectivePriority - 1);
        }

        protected override void Act(float deltaTime)
        {
            if (!CanRespond(character, Room) || ResponseTasks.HasPlayerOrder(character)) { return; }
            if (OutpostEquipment.HasSuit(character))
            {
                getSuit = null;
                base.Act(deltaTime);
                return;
            }
            tasks.ReviewPickups(character);
            if (!CanPrepare || Suit == null)
            {
                Abandon = true;
                return;
            }
            if (OutpostEquipment.CanReachItem(character, Suit, tasks: tasks))
            {
                bool equipped = protection.Equip(character, Suit, threats.Rods.Values.Where(rod => rod.Room == Room).Select(rod => rod.Rod));
                DebugTelemetry.Received(character, Suit, "fire suit", equipped);
                if (!equipped)
                {
                    Abandon = true;
                }
                return;
            }
            var target = RadiationRoutePlanner.AccessPoint(Suit);
            if (getSuit?.Target != target || getSuit.IsCompleted)
            {
                bool closer = getSuit?.Target == target;
                if (closer) { DebugTelemetry.Approach(character, Suit, "fire suit outside reach"); }
                getSuit = new PickupTravel(target, character, objectiveManager, closer);
            }
            getSuit.TryComplete(deltaTime);
            if (getSuit.Abandon) { Abandon = true; }
        }
    }
}
