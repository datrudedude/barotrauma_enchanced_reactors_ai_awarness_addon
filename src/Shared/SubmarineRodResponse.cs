using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class SubmarineRodResponse(RadiationThreats threats, ThreatAvoidance avoidance,
    FirefighterPreference firefighterPreference, CleanupAssignments cleanupAssignments, IndirectRadiationResponse radiation)
{
    private const float UpdateInterval = 0.25f;
    private readonly Dictionary<Character, CleanupObjective> cleanups = new();
    private readonly Dictionary<Item, double> retryAt = new();
    private float untilUpdate;

    internal void Update(float deltaTime)
    {
        untilUpdate -= deltaTime;
        if (untilUpdate > 0) { return; }
        untilUpdate = UpdateInterval;
        if (GameMain.GameSession is not { RoundEnding: false } || Level.Loaded == null)
        {
            Reset();
            return;
        }

        DiscourageIdlingInReactorRooms();

        var hazards = threats.Rods.Values
            .Where(source => source.Room?.Submarine is { } sub && IsPlayerSubmarine(sub)).ToArray();
        var byRoom = hazards.ToLookup(source => source.Room);
        firefighterPreference.Update(FireScope.Submarine, byRoom.Select(group => group.Key).OfType<Hull>()
            .Where(room => room.FireSources.Count != 0).ToHashSet(), Character.CharacterList.Where(CanDoResponseWork));
        AssignCleanups(hazards, byRoom, Timing.TotalTimeUnpaused);

        bool HasRod(Hull hull, Character npc)
        {
            cleanups.TryGetValue(npc, out var cleanup);
            return hazards.Any(source => source.Carrier != npc && source.Rod != cleanup?.Job.Rod &&
                radiation.KnownRodRoom(npc, source.Rod) == hull);
        }

        foreach (var npc in avoidance.Responders(AvoidanceMode.SubmarineRod).ToArray())
        {
            var task = avoidance.Get(npc, AvoidanceMode.SubmarineRod)!;
            if (!CanRespond(npc) || task.Goal.Abandon || task.Goal.IsCompleted || npc.IsEscorted && task.HasArrived(npc) ||
                task.SourceRoom is not { } source || !HasRod(source, npc) || npc.CurrentHull?.Submarine != source.Submarine ||
                HasRod(task.Refuge, npc) || !ThreatAvoidance.IsSafeFor(npc, task.Refuge) || avoidance.IsKnownDanger?.Invoke(npc, task.Refuge) == true)
            {
                avoidance.Stop(npc, AvoidanceMode.SubmarineRod);
            }
        }
        if (hazards.Length == 0) { return; }

        foreach (Character npc in Character.CharacterList)
        {
            if (npc.CurrentHull is not { } room || !HasRod(room, npc) || !CanRespond(npc) || ThreatAvoidance.HasEmergencyWork(npc) ||
                npc.AIController is not HumanAIController) { continue; }
            if (avoidance.Get(npc, AvoidanceMode.SubmarineRod)?.SourceRoom == room) { continue; }

            var refuge = avoidance.FindRefuge(npc, room, hull => HasRod(hull, npc) ||
                hazards.Any(source => source.Carrier != npc && radiation.RodCrossing(npc, source.Rod, hull)),
                ignoreClosedGaps: npc.IsEscorted);
            if (refuge == null) { continue; }
            avoidance.Move(npc, refuge, room, AvoidanceMode.SubmarineRod);
        }
    }

    private void AssignCleanups(ExposedRod[] hazards, ILookup<Hull?, ExposedRod> byRoom, double now)
    {
        bool HasOtherCarrier(Character npc, Hull? room) =>
            byRoom[room].Any(source => source.Carrier is { } carrier && carrier != npc &&
                radiation.KnowsRodAt(npc, source.Rod, room));

        foreach (var (npc, task) in cleanups.ToArray())
        {
            var job = task.Job;
            Item rod = job.Rod;
            if (task.Abandon || !CanDoResponseWork(npc) || !ResponseEligibility.CanWork(npc) || npc.BothHandsDisabled ||
                npc.CurrentHull?.Submarine != task.Submarine ||
                HasOtherCarrier(npc, npc.CurrentHull) ||
                (job.IsClosingCrate
                    ? ExposedRod.GetRoom(rod)?.FireSources.Count > 0
                    : (rod.ParentInventory != null && rod.GetRootInventoryOwner() != npc) ||
                      !hazards.Any(source => source.Rod == rod && source.Room?.Submarine == task.Submarine &&
                          source.Room.FireSources.Count == 0 && !HasOtherCarrier(npc, source.Room))))
            {
                task.Cancel();
                cleanups.Remove(npc);
                if (job.Failed || job.FailedDestination != null || !CanDoResponseWork(npc) ||
                    !ResponseEligibility.CanWork(npc) || npc.BothHandsDisabled)
                {
                    retryAt.Remove(rod);
                }
                else { retryAt[rod] = now + 3; }
            }
        }
        foreach (Item rod in retryAt.Keys.Where(rod => rod.Removed || retryAt[rod] <= now).ToArray())
        {
            retryAt.Remove(rod);
        }

        foreach (var hazard in hazards)
        {
            if (hazard.Rod.ParentInventory != null || hazard.Room?.Submarine is not { } sub ||
                hazard.Room.FireSources.Count != 0 ||
                retryAt.ContainsKey(hazard.Rod) || cleanupAssignments.IsAssigned(hazard.Rod))
            {
                continue;
            }
            var candidates = Character.CharacterList.Where(npc => npc.CurrentHull?.Submarine == sub &&
                    CanDoResponseWork(npc) && ResponseEligibility.CanWork(npc) && npc.AIController is HumanAIController &&
                    !npc.BothHandsDisabled && radiation.KnowsRodAt(npc, hazard.Rod, hazard.Room) &&
                    !cleanups.ContainsKey(npc) &&
                    !HasOtherCarrier(npc, npc.CurrentHull) && !HasOtherCarrier(npc, hazard.Room))
                .OrderBy(npc => FirefighterPreference.HasFireWork(((HumanAIController)npc.AIController).ObjectiveManager))
                .ThenByDescending(EngineerCleanup.IsTechnician)
                .ThenByDescending(OutpostEquipment.HasSuit)
                .ThenByDescending(npc => npc.HasJob("engineer"))
                .ThenBy(npc => Vector2.DistanceSquared(npc.WorldPosition, hazard.Rod.WorldPosition)).ToArray();
            if (candidates.Length == 0) { continue; }
            var assignment = cleanupAssignments.Assign(hazard.Rod, sub, candidates,
                () => Item.ItemList.Where(item => !item.Removed && OutpostEquipment.IsInSubmarine(item, sub) &&
                    !firefighterPreference.IsSuitReserved(item)).ToArray(), now);
            if (assignment is { } selected)
            {
                var (responder, job) = selected;
                var manager = ((HumanAIController)responder.AIController).ObjectiveManager;
                var objective = new CleanupObjective(responder, manager, job, sub, cleanupAssignments);
                cleanups.Add(responder, objective);
                manager.AddObjective(objective);
                manager.SortObjectives();
            }
            retryAt[hazard.Rod] = now + 3;
        }
    }

    internal void Reset()
    {
        avoidance.Reset(AvoidanceMode.SubmarineRod);
        foreach (var task in cleanups.Values) { task.Cancel(); }
        cleanups.Clear();
        retryAt.Clear();
        firefighterPreference.Reset(FireScope.Submarine);
        untilUpdate = 0;
    }

    internal static bool IsPlayerSubmarine(Submarine sub) =>
        !sub.Info.IsOutpost && Submarine.MainSubs.Any(main => main != null && (main == sub || main.IsConnectedTo(sub)));

    private static void DiscourageIdlingInReactorRooms()
    {
        // StayInHull also consults AvoidStaying, so keep a room eligible for scripted occupants.
        var assignedRooms = Character.CharacterList.Where(npc => npc.IsBot && !npc.Removed && !npc.IsDead)
            .Select(npc => npc.AIController is HumanAIController ai &&
                ai.ObjectiveManager.GetObjective<AIObjectiveIdle>() is { Behavior: AIObjectiveIdle.BehaviorType.StayInHull } idle
                ? idle.TargetHull ?? npc.CurrentHull : null)
            .OfType<Hull>().ToHashSet();

        foreach (Item item in Item.ItemList)
        {
            if (item.Removed || item.ParentInventory != null ||
                item.GetComponent<Reactor>() == null ||
                item.CurrentHull is not { Submarine: { } sub } room ||
                !IsPlayerSubmarine(sub) || assignedRooms.Contains(room))
            {
                continue;
            }
            // The native timer expires on its own without changing the room's saved settings.
            if (room.TemporaryAvoidStayingTime < 2 * UpdateInterval)
            {
                room.TemporaryAvoidStayingTime = 2 * UpdateInterval;
            }
        }
    }

    internal static bool CanRespond(Character npc) =>
        npc.IsBot && !npc.Removed && !npc.IsIncapacitated && !npc.IsHandcuffed &&
        npc.CurrentHull?.Submarine is { } sub && npc.IsOnFriendlyTeam(sub.TeamID);

    private static bool CanDoResponseWork(Character npc) => !npc.IsEscorted && CanRespond(npc);

    private sealed class CleanupObjective : AIObjective
    {
        private AIObjectiveGoTo? movement;
        private MovementProgress progress = new();
        private double nextAction;
        private bool released;
        private readonly CleanupAssignments assignments;

        internal CleanupObjective(Character npc, AIObjectiveManager manager, EngineerCleanup job, Submarine sub,
            CleanupAssignments assignments)
            : base(npc, manager, priorityModifier: 1)
        {
            Job = job;
            Submarine = sub;
            this.assignments = assignments;
        }

        internal EngineerCleanup Job { get; }
        internal Submarine Submarine { get; }
        public override Identifier Identifier { get; set; } = "enhancedreactorai.cleanuprod".ToIdentifier();
        public override bool KeepDivingGearOn => true;

        protected override float GetPriority() =>
            Priority = IsAllowed && !Abandon && !character.IsEscorted && !FirefighterPreference.HasFireWork(objectiveManager)
                ? (AIObjectiveManager.HighestOrderPriority + AIObjectiveManager.EmergencyObjectivePriority) / 2
                : 0;

        protected override bool CheckObjectiveState() => false;

        protected override void Act(float deltaTime)
        {
            if (Abandon || (Job.Rod.GetRootInventoryOwner() is Character carrier
                ? carrier.CurrentHull : (Job.Rod.RootContainer ?? Job.Rod).CurrentHull)?.FireSources.Count > 0)
            {
                return;
            }
            double now = Timing.TotalTimeUnpaused;
            if (now >= nextAction)
            {
                nextAction = now + UpdateInterval;
                if (movement is { Abandon: true, IsCompleted: false } ||
                    movement is { Abandon: false, IsCompleted: false } && progress.IsStalled(character, movement.Target, true, now))
                {
                    Job.MarkMovementFailed(movement.Target);
                    Cancel();
                    return;
                }
                if (!Job.IsClosingCrate && Job.Rod.ParentInventory != null && Job.Rod.GetRootInventoryOwner() != character ||
                    !assignments.Continue(Job, now, Move, () => movement = null))
                {
                    Cancel();
                    return;
                }
            }
            movement?.TryComplete(deltaTime);
        }

        private void Move(ISpatialEntity target)
        {
            if (movement is { Abandon: false, IsCompleted: false } && movement.Target == target) { return; }
            if (movement?.Target != target) { progress = new MovementProgress(); }
            movement = new AIObjectiveGoTo(target, character, objectiveManager, getDivingGearIfNeeded: false)
            {
                AllowGoingOutside = false,
                SpeakIfFails = false
            };
        }

        public override void OnDeselected()
        {
            Cancel();
            base.OnDeselected();
        }

        internal void Cancel()
        {
            Abandon = true;
            if (released) { return; }
            released = true;
            movement = null;
            assignments.Release(Job);
        }
    }
}
