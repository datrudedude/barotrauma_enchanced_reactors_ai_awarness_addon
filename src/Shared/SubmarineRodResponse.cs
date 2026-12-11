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
            var cleanup = cleanupAssignments.Get(npc);
            return radiation.KnownRods(npc).Any(rod => rod != cleanup?.Job.Rod &&
                radiation.KnownRodRoom(npc, rod) == hull);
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
        foreach (Character npc in Character.CharacterList)
        {
            if (npc.CurrentHull is not { Submarine: { } sub } room || !IsPlayerSubmarine(sub) || !CanRespond(npc) ||
                !HasRod(room, npc) || ThreatAvoidance.HasEmergencyWork(npc) ||
                ResponseTasks.HasPlayerOrder(npc) || npc.AIController is not HumanAIController) { continue; }
            if (avoidance.Get(npc, AvoidanceMode.SubmarineRod)?.SourceRoom == room) { continue; }

            var refuge = avoidance.FindRefuge(npc, room, hull => HasRod(hull, npc) ||
                radiation.KnownRods(npc).Any(rod => radiation.RodCrossing(npc, rod, hull)),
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

        foreach (var task in cleanupAssignments.InOutposts(false).ToArray())
        {
            var job = task.Job;
            Character npc = job.Responder;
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
                    !cleanupAssignments.IsResponding(npc) &&
                    !HasOtherCarrier(npc, npc.CurrentHull) && !HasOtherCarrier(npc, hazard.Room))
                .OrderBy(npc => FirefighterPreference.HasFireWork(((HumanAIController)npc.AIController).ObjectiveManager))
                .ThenByDescending(EngineerCleanup.IsTechnician)
                .ThenByDescending(OutpostEquipment.HasSuit)
                .ThenByDescending(npc => npc.HasJob("engineer"))
                .ThenBy(npc => Vector2.DistanceSquared(npc.WorldPosition, hazard.Rod.WorldPosition)).ToArray();
            if (candidates.Length == 0) { continue; }
            var assignment = cleanupAssignments.Assign(hazard.Rod, sub, candidates,
                () => Item.ItemList.Where(item => !item.Removed && OutpostEquipment.IsInSubmarine(item, sub)).ToArray(), now);
            if (assignment is { } selected)
            {
                cleanupAssignments.Start(selected.Job, sub);
            }
            else { retryAt[hazard.Rod] = now + 3; }
        }
    }

    internal void Reset()
    {
        avoidance.Reset(AvoidanceMode.SubmarineRod);
        foreach (var task in cleanupAssignments.InOutposts(false).ToArray()) { task.Cancel(); }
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

}
