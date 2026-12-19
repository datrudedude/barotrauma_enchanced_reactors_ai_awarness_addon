using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;
using Danger = EnhancedReactorAI.RadiationRoutePlanner.Danger;
using Field = EnhancedReactorAI.RadiationRoutePlanner.Field;

namespace EnhancedReactorAI;

internal sealed partial class RadiationPolicy
{
    private readonly Dictionary<Character, (Work Work, Field Field)> reviewed = new();
    private readonly Dictionary<Character, (Work Work, Field Field, SteeringPath Path, int Index, WayPoint? Node)> paths = new();

    private readonly Dictionary<(Character Worker, Item Suit), double> failedAirTrips = new();

    internal float Penalty(Character npc, WayPoint first, WayPoint second)
    {
        var root = ((HumanAIController)npc.AIController).ObjectiveManager.CurrentObjective;
        if (root == null || ResponseObjectives.Critical(root) || DivingTrip(root)) { return 0; }
        var field = planner.For(npc);
        if (field.Known.Length == 0) { return 0; }
        return (float)field.Penalty(first, second);
    }

    internal bool Manual(HumanAIController ai, Vector2 direction)
    {
        var npc = ai.Character;
        if (direction.LengthSquared() < 0.0001f || ai.ObjectiveManager.CurrentObjective is not { } root ||
            npc.CurrentHull == null || Retreat(root) || acquiring.ContainsKey(npc) ||
            Current(root) is not { } job) { return true; }
        var probe = npc.WorldPosition + Vector2.Normalize(direction) * 80;
        var next = Hull.FindHull(probe, npc.CurrentHull);
        if (next == null) { return true; }
        var field = planner.For(npc);
        return Check(root, job, field, field.Near(next, probe), next);
    }

    internal bool BeginStep(AIObjective root)
    {
        var npc = root.character;
        if (acquiring.ContainsKey(npc) || root is ResponseRoot { CurrentSubObjective: null } ||
            Current(root) is not { } work) { return true; }
        executing[npc] = (root, work);
        if (excluded.TryGetValue(work.Key, out var block))
        {
            if (work.Priority < block.Required)
            {
                if (root is AIObjectiveIdle idle) { idle.TargetHull = null; idle.Reset(); }
                return false;
            }
            excluded.Remove(work.Key);
        }
        var field = planner.For(npc);
        if (reviewed.TryGetValue(npc, out var last) && last == (work, field)) { return true; }
        reviewed[npc] = (work, field);
        if (Diagnostics.Detailed && work.Target is Gap leak && root is AIObjectiveFixLeak or AIObjectiveFixLeaks)
        {
            try { DebugTelemetry.Current?.LeakStep(npc, leak, root, work.Priority); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        var danger = field.Target(work.Target);
        if (Diagnostics.Detailed && field.Known.Length != 0 && root is not ResponseRoot)
        {
            try { DebugTelemetry.Current?.Evaluated(npc, work.Target, work.Priority, danger.Level * field.RiskFactor,
                danger.Priority(field.RiskFactor), danger.Priority(field.RiskFactor) > work.Priority ? "ProtectionRequired" : "Eligible"); }
            catch (Exception e) { Diagnostics.Fault(e); }
        }
        return Check(root, work, field, danger, Room(field, work.Target), atTarget: true);
    }

    internal bool Follow(Character npc, SteeringPath path)
    {
        var ai = (HumanAIController)npc.AIController;
        var root = ai.ObjectiveManager.CurrentObjective;
        int index = Math.Max(0, path.CurrentIndex);
        if (root == null || index >= path.Nodes.Count || Retreat(root)) { return true; }
        acquiring.TryGetValue(npc, out var request);
        var work = request?.Job ?? Current(root, path.Nodes[^1]);
        if (work is not { } job) { return true; }
        var field = planner.For(npc);
        if (field.Known.Length == 0) { return true; }
        var current = field.Current();
        var state = (job, field, path, index, current.Node);
        if (paths.TryGetValue(npc, out var last) && last == state) { return true; }
        executing[npc] = (root, job);
        Danger peak = current;
        Hull? hazard = peak.Level > 0 ? npc.CurrentHull : null;
        List<ushort>? rooms = Diagnostics.Detailed ? new() : null;
        for (int i = index; i < path.Nodes.Count; i++)
        {
            var node = path.Nodes[i];
            if (node.Removed) { return true; }
            if (rooms != null && node.CurrentHull is { } room && (rooms.Count == 0 || rooms[^1] != room.ID))
            {
                rooms.Add(room.ID);
            }
            var value = field.At(node);
            if (value.Level > peak.Level)
            {
                peak = value;
                hazard = node.CurrentHull;
            }
        }
        float avoid = peak.Priority(field.RiskFactor);
        if (Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("path.radiation", npc, job.Target, new
                {
                    job.Key.Kind, job.Priority, kv = job.Critical ? 0 : 1, index, end = path.Nodes.Count - 1,
                    rooms,
                    hazard = hazard?.ID, subjective = field.RiskFactor * peak.Level, peakNode = peak.Node?.ID, avoid,
                    outcome = avoid > job.Priority ? "ProtectionRequired" : "SafePath"
                }, true, "Calculated");
            }
            catch (Exception e) { Diagnostics.Fault(e); }
        }
        if (request != null)
        {
            if (avoid > job.Priority)
            {
                Finish(request, false, "unsafe approach");
                return false;
            }
        }
        else if (!Check(root, job, field, peak, hazard)) { return false; }
        paths[npc] = state;
        return true;
    }

    // Vanilla GoTo can reject an unsafe hull before it gets to the gear search.
    // Only prepare for an actual destination, never for a nested supply trip.
    private static bool NeedsAir(AIObjective root, Hull? room, out bool pressure)
    {
        pressure = false;
        var npc = root.character;
        if (room == null || room == npc.CurrentHull || room.Removed ||
            root is not (ResponseRoot { Kind: ResponseTaskKind.Firefighting or ResponseTaskKind.RodCleanup } or AIObjectiveExtinguishFire or
                AIObjectiveExtinguishFires or AIObjectiveFixLeak or AIObjectiveFixLeaks) ||
            npc.AIController is not HumanAIController ai || !ai.NeedsDivingGear(room, out pressure, ai.ObjectiveManager))
        {
            return false;
        }
        float minimum = AIObjectiveFindDivingGear.GetMinOxygen(npc);
        return pressure ? !HumanAIController.HasDivingSuit(npc, minimum) :
            !HumanAIController.HasDivingGear(npc, minimum) && !OutpostEquipment.HasSuit(npc);
    }

    private bool Check(AIObjective root, Work work, Field field, Danger danger, Hull? room, bool atTarget = false)
    {
        if (DivingTrip(root)) { return true; }
        var npc = work.Worker;
        bool pressure = false;
        bool air = atTarget && NeedsAir(root, room, out pressure);
        if (danger.Level <= 0 && !air) { return true; }
        float avoid = danger.Priority(field.RiskFactor);
        bool optional = !air && avoid <= work.Priority;
        if (root is AIObjectiveIdle)
        {
            if (!optional && avoid > RadiationRoutePlanner.StartWithdrawal && root is AIObjectiveIdle idle)
            {
                idle.TargetHull = null;
                ((HumanAIController)npc.AIController).PathSteering.ResetPath();
                return false;
            }
            return true;
        }
        // A self-targeted GoTo holds position. It has no approach on which to
        // opportunistically equip gear for a different, still waiting assignment.
        if (optional && (root is AIObjectiveGoTo && work.Target == npc || OutpostEquipment.HasSuit(npc) ||
            npc.InWater || root is AIObjectiveCombat or AIObjectiveFindSafety)) { return true; }

        var suit = FindSuit(work, field, danger, optional, air: air, pressure: pressure);
        if (suit == null)
        {
            if (air && avoid <= work.Priority)
            {
                var controller = (HumanAIController)npc.AIController;
                var gear = new AIObjectiveFindDivingGear(npc, pressure, root.objectiveManager);
                gear.Completed += () =>
                {
                    if (!npc.Removed && room is { Removed: false }) { controller.AskToRecalculateHullSafety(room); }
                    TraceAir("completed");
                };
                gear.Abandoned += () => TraceAir("abandoned");
                controller.PathSteering.ResetPath();
                root.GetActiveObjective().AddSubObjective(gear, addFirst: true);
                TraceAir("requested");

                void TraceAir(string action)
                {
                    if (!Diagnostics.Enabled || npc.Removed || room is not { Removed: false }) { return; }
                    try { DebugTelemetry.Current?.Record("emergency.air", npc, work.Target, new
                        { work.Key.Kind, pressure, room = room.ID, room.OxygenPercentage, room.WaterPercentage, action },
                        response: work.Key.Response); }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
                return false;
            }
            if (!optional)
            {
                Block(work, field, room, danger, avoid, "ProtectionUnavailable");
                ((HumanAIController)npc.AIController).SteeringManager.Reset();
            }
            return optional;
        }
        var parent = root.GetActiveObjective();
        var request = new ProtectionObjective(this, root, parent, work, suit, room, danger, avoid, air);
        if (!tasks.Reserve(npc, request, suit))
        {
            if (avoid > work.Priority) { Block(work, field, room, danger, avoid, "ProtectionUnavailable"); }
            return optional;
        }
        acquiring.Add(npc, request);
        if (Diagnostics.Enabled)
        {
            try { DebugTelemetry.Current?.Record("protection.request", npc, work.Target,
                new { work.Key.Kind, suit = suit.ID, optional, air, pressure, work.Priority, avoid, hazard = room?.ID }); }
            catch (Exception e) { Diagnostics.Fault(e); }
        }
        if (optional)
        {
            bool equipped = protection.Equip(npc, suit);
            Finish(request, equipped, equipped ? "equipped locally" : "optional pickup failed");
            return true;
        }
        var ai = (HumanAIController)npc.AIController;
        ai.SteeringManager.Reset();
        ai.PathSteering.ResetPath();
        parent.AddSubObjective(request, addFirst: true);
        return false;
    }

    private Item? FindSuit(Work work, Field field, Danger danger, bool local, Item? skip = null,
        bool air = false, bool pressure = false)
    {
        var npc = work.Worker;
        if (npc.CurrentHull is not { } from || npc.AIController is not HumanAIController ai ||
            npc.InWater || from.LethalPressure > 0 || ai.NeedsDivingGear(from, out _, ai.ObjectiveManager)) { return null; }
        var worn = npc.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes);
        if (worn != null && (local || !OutpostEquipment.IsSuit(worn))) { return null; }
        foreach (var suit in OutpostEquipment.FindSuits(Item.ItemList, npc, tasks))
        {
            if (suit == skip || suit == worn || tasks.IsReservedForOther(suit, npc) ||
                !OutpostEquipment.CanApproach(npc, suit) || local && !OutpostEquipment.CanReachItem(npc, suit)) { continue; }
            if (air && (failedAirTrips.ContainsKey((npc, suit)) || !suit.OwnInventory.AllItems.Any(tank =>
                tank.HasTag(Tags.OxygenSource) && tank.ConditionPercentage >= AIObjectiveFindDivingGear.GetMinOxygen(npc)))) { continue; }
            if (pressure && !AIObjectiveFindDivingGear.IsSuitablePressureProtection(suit, Tags.HeavyDivingGear, npc)) { continue; }
            if (air && Room(field, suit) is { } storage && storage != from &&
                ai.NeedsDivingGear(storage, out _, ai.ObjectiveManager)) { continue; }
            var at = field.Target(suit);
            if (at.Priority(field.RiskFactor) > work.Priority) { continue; }
            double risk = RadiationRoutePlanner.Risk(npc, suit);
            float predicted = danger.Priority(risk);
            bool suitable = (air || risk < field.RiskFactor) && predicted <= work.Priority;
            if (Diagnostics.Detailed)
            {
                try { DebugTelemetry.Current?.Record("protection.candidate", npc, work.Target,
                    new { suit = suit.ID, local, work.Priority, predicted, suitable }, true, "Calculated"); }
                catch (Exception e) { Diagnostics.Fault(e); }
            }
            if (suitable) { return suit; }
        }
        return null;
    }

    private void Finish(ProtectionObjective request, bool equipped, string reason)
    {
        var work = request.Job;
        var npc = work.Worker;
        if (acquiring.GetValueOrDefault(npc) != request) { return; }
        acquiring.Remove(npc);
        tasks.Release(request);
        request.Done();
        bool failed = !equipped && reason is not ("cancelled" or "deselected" or "reset" or "no longer needed");
        if (failed && request.ForAir) { failedAirTrips[(npc, request.Suit)] = Timing.TotalTimeUnpaused + 12; }
        if (equipped || request.ForAir || request.Required > work.Priority) { Invalidate(npc); }
        if (!npc.Removed && !npc.IsDead && npc.AIController is HumanAIController ai &&
            ai.ObjectiveManager.CurrentObjective == request.Root)
        {
            if (request.ForAir || request.Required > work.Priority)
            {
                if (request.ForAir && request.Room is { Removed: false } target) { ai.AskToRecalculateHullSafety(target); }
                ai.PathSteering.ResetPath();
                ai.SteeringManager.Reset();
                if (failed && request.Required > work.Priority)
                {
                    Block(work, planner.For(npc), request.Room, request.Danger, request.Required, "ProtectionUnavailable", request.Suit);
                }
            }
        }
        if (Diagnostics.Enabled)
        {
            try { DebugTelemetry.Current?.Record("protection.result", npc, work.Target,
                new { suit = request.Suit.ID, equipped, reason, work.Key.Kind }); }
            catch (Exception e) { Diagnostics.Fault(e); }
        }
    }

    // Own the reservation and the journey, then use the native specific-item interaction at contact.
    // Failure is reported to the work owner, never propagated as abandonment of a player order.
    private sealed class ProtectionObjective : AIObjective
    {
        private readonly RadiationPolicy policy;
        internal readonly AIObjective Root, Parent;
        internal readonly Work Job;
        internal readonly Item Suit;
        internal readonly Item? OriginalSuit;
        internal readonly Hull? Room;
        internal readonly Danger Danger;
        internal readonly float Required;
        internal readonly bool ForAir;
        private AIObjectiveGoTo? trip;

        internal ProtectionObjective(RadiationPolicy policy, AIObjective root, AIObjective parent, Work job,
            Item suit, Hull? room, Danger danger, float required, bool forAir) : base(job.Worker, root.objectiveManager, 1)
        {
            this.policy = policy;
            Root = root;
            Parent = parent;
            Job = job;
            Suit = suit;
            OriginalSuit = character.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes);
            Room = room;
            Danger = danger;
            Required = required;
            ForAir = forAir;
            AbandonWhenCannotCompleteSubObjectives = false;
        }

        public override Identifier Identifier { get; set; } = "enhancedreactorai.protection".ToIdentifier();
        protected override bool AllowInAnySub => true;
        public override bool KeepDivingGearOn => true;
        protected override float GetPriority() => Job.Priority;
        protected override bool CheckObjectiveState() => false;
        internal void Done()
        {
            subObjectives.Clear();
            IsCompleted = true;
        }

        protected override void Act(float deltaTime)
        {
            if (!OutpostEquipment.IsUsableSuit(Suit) || !OutpostEquipment.IsAvailableTo(Suit, character) ||
                trip?.Abandon == true)
            {
                policy.Finish(this, false, trip?.Abandon == true ? "PathUnreachable" : "item unavailable");
                return;
            }
            if (OutpostEquipment.CanReachItem(character, Suit))
            {
                bool equipped = character.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes) == OriginalSuit &&
                    !character.InWater && character.CurrentHull is { LethalPressure: <= 0 } room &&
                    !HumanAIController.NeedsDivingGear(room, out _, objectiveManager) &&
                    policy.protection.Equip(character, Suit);
                policy.Finish(this, equipped, equipped ? "equipped" : "equip failed");
                return;
            }
            if (trip != null && trip.CloseEnough <= 20)
            {
                policy.Finish(this, false, "outside interaction range");
                return;
            }
            trip = new PickupTravel(RadiationRoutePlanner.AccessPoint(Suit), character, objectiveManager, trip != null);
            AddSubObjective(trip);
        }
    }
}
