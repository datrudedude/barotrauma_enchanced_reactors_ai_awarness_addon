using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class SubmarineRodResponse
{
    private const float UpdateInterval = 0.25f;
    private readonly Dictionary<Character, Avoidance> objectives = new();
    private readonly Dictionary<Character, CleanupObjective> cleanups = new();
    private readonly Dictionary<Item, double> retryAt = new();
    private readonly FirefighterPreference firefighterPreference = new();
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

        var hazards = Item.ItemList.Where(OutpostResponse.IsExposedRod)
            .Select(rod =>
            {
                var carrier = rod.GetRootInventoryOwner() as Character;
                return new Hazard(rod, carrier != null ? carrier.CurrentHull : (rod.RootContainer ?? rod).CurrentHull, carrier);
            })
            .Where(source => source.Room?.Submarine is { } sub && IsPlayerSubmarine(sub)).ToArray();
        var byRoom = hazards.ToLookup(source => source.Room);
        firefighterPreference.Update(byRoom.Select(group => group.Key).OfType<Hull>()
            .Where(room => room.FireSources.Count != 0).ToHashSet(), Character.CharacterList.Where(CanRespond));
        AssignCleanups(hazards, byRoom, Timing.TotalTimeUnpaused);

        bool HasRod(Hull hull, Character npc)
        {
            cleanups.TryGetValue(npc, out var cleanup);
            return byRoom[hull].Any(source => source.Carrier != npc && source.Rod != cleanup?.Job.Rod);
        }

        foreach (var (npc, task) in objectives.ToArray())
        {
            if (!CanRespond(npc) || task.Objective.Abandon || task.Objective.IsCompleted ||
                !HasRod(task.ExposedRoom, npc) || npc.CurrentHull?.Submarine != task.ExposedRoom.Submarine ||
                HasRod(task.Refuge, npc) || !IsSafe(task.Refuge))
            {
                task.Objective.Abandon = true;
                objectives.Remove(npc);
            }
        }
        if (hazards.Length == 0) { return; }

        foreach (Character npc in Character.CharacterList)
        {
            if (npc.CurrentHull is not { } room || !HasRod(room, npc) || !CanRespond(npc) ||
                npc.AIController is not HumanAIController ai) { continue; }
            if (objectives.TryGetValue(npc, out var previous) && previous.ExposedRoom == room) { continue; }

            var refuge = room.GetConnectedHulls(includingThis: false)
                .Where(hull => hull.Submarine == room.Submarine && IsSafe(hull) &&
                    !HasRod(hull, npc) && !ai.UnreachableHulls.Contains(hull) && !ai.UnsafeHulls.Contains(hull))
                .OrderBy(hull => Vector2.DistanceSquared(npc.WorldPosition, hull.WorldPosition))
                .FirstOrDefault();
            if (refuge == null) { continue; }

            if (previous != null) { previous.Objective.Abandon = true; }
            var manager = ai.ObjectiveManager;
            var goal = new AvoidRodMovement(refuge, npc, manager);
            manager.AddObjective(goal);
            manager.SortObjectives();
            objectives[npc] = new Avoidance(room, refuge, goal);
        }
    }

    private void AssignCleanups(Hazard[] hazards, ILookup<Hull?, Hazard> byRoom, double now)
    {
        bool HasOtherCarrier(Character npc, Hull? room) =>
            byRoom[room].Any(source => source.Carrier != null && source.Carrier != npc);

        foreach (var (npc, task) in cleanups.ToArray())
        {
            Item rod = task.Job.Rod;
            if (task.Abandon || !CanRespond(npc) || npc.HasLostAllHands ||
                npc.CurrentHull?.Submarine != task.Submarine ||
                (rod.ParentInventory != null && rod.GetRootInventoryOwner() != npc) ||
                HasOtherCarrier(npc, npc.CurrentHull) ||
                !hazards.Any(source => source.Rod == rod && source.Room?.Submarine == task.Submarine &&
                    source.Room.FireSources.Count == 0 && !HasOtherCarrier(npc, source.Room)))
            {
                task.Cancel();
                cleanups.Remove(npc);
                retryAt[rod] = now + 3;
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
                retryAt.ContainsKey(hazard.Rod) || cleanups.Values.Any(task => task.Job.Rod == hazard.Rod))
            {
                continue;
            }
            var candidates = Character.CharacterList.Where(npc => npc.CurrentHull?.Submarine == sub &&
                    CanRespond(npc) && npc.AIController is HumanAIController ai && !npc.BothHandsDisabled &&
                    !cleanups.ContainsKey(npc) &&
                    !HasOtherCarrier(npc, npc.CurrentHull) && !HasOtherCarrier(npc, hazard.Room))
                .OrderBy(npc => FirefighterPreference.HasFireWork(((HumanAIController)npc.AIController).ObjectiveManager))
                .ThenByDescending(EngineerCleanup.IsTechnician)
                .ThenByDescending(OutpostEquipment.HasSuit)
                .ThenByDescending(npc => npc.HasJob("engineer"))
                .ThenBy(npc => Vector2.DistanceSquared(npc.WorldPosition, hazard.Rod.WorldPosition));
            Item[]? items = null;
            foreach (Character responder in candidates)
            {
                items ??= Item.ItemList.Where(item => !item.Removed && OutpostResponse.IsOnStation(item, sub) &&
                    !firefighterPreference.IsSuitReserved(item)).ToArray();
                var job = EngineerCleanup.TryCreate(responder, hazard.Rod, sub, items,
                    cleanups.Values.Select(task => task.Job), now);
                if (job == null) { continue; }
                var manager = ((HumanAIController)responder.AIController).ObjectiveManager;
                var objective = new CleanupObjective(responder, manager, job, sub);
                cleanups.Add(responder, objective);
                manager.AddObjective(objective);
                manager.SortObjectives();
                break;
            }
            retryAt[hazard.Rod] = now + 3;
        }
    }

    internal void Reset()
    {
        foreach (var task in objectives.Values) { task.Objective.Abandon = true; }
        objectives.Clear();
        foreach (var task in cleanups.Values) { task.Cancel(); }
        cleanups.Clear();
        retryAt.Clear();
        firefighterPreference.Reset();
        untilUpdate = 0;
    }

    private static bool IsPlayerSubmarine(Submarine sub) =>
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

    private static bool CanRespond(Character npc) =>
        npc.IsBot && !npc.Removed && !npc.IsIncapacitated && !npc.IsHandcuffed &&
        npc.CurrentHull?.Submarine is { } sub && npc.IsOnFriendlyTeam(sub.TeamID);

    private static bool IsSafe(Hull hull) =>
        !hull.Removed && hull.OxygenPercentage > 35 && hull.WaterPercentage < 50 &&
        hull.LethalPressure <= 0 && hull.FireSources.Count == 0;

    private sealed record Avoidance(Hull ExposedRoom, Hull Refuge, AvoidRodMovement Objective);
    private sealed record Hazard(Item Rod, Hull? Room, Character? Carrier);

    // A separate type lets the manager keep regular GoTo orders alongside this objective.
    private sealed class AvoidRodMovement : AIObjectiveGoTo
    {
        internal AvoidRodMovement(Hull refuge, Character npc, AIObjectiveManager manager)
            : base(refuge, npc, manager, repeat: true, getDivingGearIfNeeded: false)
        {
            AllowGoingOutside = false;
            SpeakIfFails = false;
            PriorityGetter = () => FirefighterPreference.HasFireWork(manager) ? 0f : 2f;
        }
    }

    private sealed class CleanupObjective : AIObjective
    {
        private AIObjectiveGoTo? movement;
        private double nextAction;
        private bool released;

        internal CleanupObjective(Character npc, AIObjectiveManager manager, EngineerCleanup job, Submarine sub)
            : base(npc, manager, priorityModifier: 1)
        {
            Job = job;
            Submarine = sub;
        }

        internal EngineerCleanup Job { get; }
        internal Submarine Submarine { get; }
        public override Identifier Identifier { get; set; } = "enhancedreactorai.cleanuprod".ToIdentifier();
        public override bool KeepDivingGearOn => true;

        protected override float GetPriority() =>
            Priority = IsAllowed && !Abandon && !FirefighterPreference.HasFireWork(objectiveManager)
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
                if (Job.Rod.ParentInventory != null && Job.Rod.GetRootInventoryOwner() != character ||
                    !Job.Continue(now, Move, () => movement = null))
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
            Job.Release();
        }
    }
}
