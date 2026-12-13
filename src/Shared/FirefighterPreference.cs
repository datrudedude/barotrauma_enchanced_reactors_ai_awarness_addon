using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal enum FireScope { Outpost, Submarine }

internal sealed class FirefighterPreference(ProtectionGear protection, RadiationThreats threats, ResponseTasks tasks)
{
    private const double SuitSearchSeconds = 6;
    private readonly Dictionary<Hull, Assignment> dispatched = new();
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
        foreach (var (room, assignment) in dispatched.ToArray())
        {
            if (assignment.Scope != scope) { continue; }
            if (!burningRooms.Contains(room))
            {
                Stop(room);
            }
            else if (!responders.Contains(assignment.Responder) || !CanRespond(assignment.Responder, room))
            {
                Stop(room, handoff: true);
            }
            else if (assignment.Objective.Abandon || assignment.Objective.IsCompleted || assignment.Objective.IsStalled() ||
                !OutpostEquipment.HasSuit(assignment.Responder) && !assignment.Objective.CanPrepare)
            {
                Stop(room);
                if (!failed.TryGetValue(room, out var attempts))
                {
                    failed.Add(room, attempts = (scope, new HashSet<Character>()));
                }
                attempts.Responders.Add(assignment.Responder);
            }
        }

        var protectedRooms = responders.Where(npc => npc.CurrentHull is { } room &&
                burningRooms.Contains(room) && IsProtectedFirefighter(npc, room))
            .Select(npc => npc.CurrentHull!).ToHashSet();

        Item[]? availableSuits = null;
        foreach (Hull room in burningRooms)
        {
            if (protectedRooms.Contains(room) || dispatched.ContainsKey(room)) { continue; }
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Begin(room, ResponseTaskKind.Firefighting, "no eligible equipped worker or suit");
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            availableSuits ??= Item.ItemList.Where(OutpostEquipment.IsUsableSuit).ToArray();
            var selected = responders.Where(npc => CanRespond(npc, room) &&
                    tasks.CanStart(npc, ResponseTaskKind.Firefighting) &&
                    failed.GetValueOrDefault(room).Responders?.Contains(npc) != true &&
                    !dispatched.Values.Any(current => current.Responder == npc &&
                        !current.Objective.Abandon && !current.Objective.IsCompleted))
                .Select(npc => (Npc: npc, Equipped: OutpostEquipment.HasSuit(npc)))
                .Select(candidate => (candidate.Npc, candidate.Equipped,
                    Suit: candidate.Equipped ? null : FindSuit(candidate.Npc, room, availableSuits)))
                .Where(candidate =>
                {
                    bool ready = candidate.Equipped || candidate.Suit != null;
                    if (Diagnostics.Enabled)
                    {
                        try
                        {
                            DebugTelemetry.Current?.FireCandidate(candidate.Npc, room, ready, candidate.Equipped,
                                candidate.Npc == interrupted.GetValueOrDefault(room).Responder);
                        }
                        catch (System.Exception error) { Diagnostics.Fault(error); }
                    }
                    return ready;
                })
                .OrderBy(candidate => candidate.Npc == interrupted.GetValueOrDefault(room).Responder)
                .ThenByDescending(candidate => candidate.Npc.HasJob("engineer"))
                .ThenByDescending(candidate => candidate.Equipped)
                .ThenByDescending(candidate => candidate.Npc.Inventory.FindItemByTag(Tags.FireExtinguisher) is { Condition: > 0 })
                .ThenBy(candidate => Vector2.DistanceSquared(candidate.Npc.WorldPosition, room.WorldPosition))
                .FirstOrDefault();
            if (selected.Npc?.AIController is not HumanAIController ai)
            {
                if (Diagnostics.Enabled)
                {
                    try
                    {
                        DebugTelemetry.Current?.Wait(room, ResponseTaskKind.Firefighting, "no eligible equipped worker or suit");
                    }
                    catch (System.Exception error) { Diagnostics.Fault(error); }
                }
                continue;
            }
            var manager = ai.ObjectiveManager;
            var objective = new PreferredFirefighting(selected.Npc, room, manager, selected.Suit, protection, threats, tasks);
            if (!tasks.TryStart(selected.Npc, ResponseTaskKind.Firefighting, objective, () => Stop(room, handoff: true),
                () => CanRespond(selected.Npc, room) && room.FireSources.Count != 0))
            {
                continue;
            }
            if (!tasks.Reserve(selected.Npc, objective, selected.Suit))
            {
                tasks.End(selected.Npc, objective);
                continue;
            }
            tasks.Describe(selected.Npc, room, selected.Equipped ? "Fight fire" : "Acquire suit for fire");
            dispatched.Add(room, new Assignment(scope, selected.Npc, objective));
            manager.AddObjective(objective);
            manager.SortObjectives();
        }

        // Give the designated firefighter time to put on the reserved suit before sending unprotected help.
        foreach (var (room, assignment) in dispatched)
        {
            if (assignment.Scope != scope) { continue; }
            bool preparing = assignment.Objective.IsPreparing;
            if (preparing) { protectedRooms.Add(room); }
            tasks.Step(assignment.Responder, preparing ? "Acquire suit for fire" : "Respond to fire");
        }
        UpdateOtherResponders(scope, protectedRooms, responders);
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

    private void Stop(Hull room, bool handoff = false)
    {
        if (!dispatched.Remove(room, out var assignment)) { return; }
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
