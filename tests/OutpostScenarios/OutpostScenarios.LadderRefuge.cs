using System.Collections;
using Barotrauma;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private enum ExitCase { Spray, Descent, Adjacent, Unsafe, Order, Grounded }

    private WayPoint RefugeRung() => WayPoint.WayPointList.First(p => p.Ladders != null &&
        p.CurrentHull?.Submarine == outpost && p.CurrentHull.WorldRect.Width > 1000 &&
        p.WorldPosition.Y - RoomCenter(p.CurrentHull).Y is > 140 and < 180);

    private void ReachLadderRefuge(string mode)
    {
        // Exercise the last leg in identical geometry, independent of the hazard's choice of room.
        var rung = RefugeRung();
        var npc = SpawnCharacter("assistant", 0, compartment: rung.CurrentHull);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        npc.TeleportTo(rung.WorldPosition);
        npc.SelectedSecondaryItem = rung.Ladders.Item;
        Check(rung.Ladders.Select(npc) && npc.IsClimbing, "Could not start a retreat on the ladder.");
        var goal = (AIObjectiveGoTo)Activator.CreateInstance(TimingType("ThreatAvoidanceMovement"), InternalInstance,
            null, new object?[] { rung.CurrentHull, npc, manager, Enum.Parse(TimingType("AvoidanceMode"), mode),
                null, null, mode == "IdleDetour", (Func<Hull, bool>)(_ => true) }, null)!;
        goal.OverridePriority = AIObjectiveManager.HighestOrderPriority;
        manager.AddObjective(goal);
        manager.SortObjectives();
        Until(() => Property(goal, "ExitingLadder") is true, 2, "The refuge goal ignored the ladder.");
        Until(() => !npc.IsClimbing && npc.AnimController.OnGround && Property(goal, "ExitingLadder") is false,
            8, "Retreat did not finish on the floor.");
    }

    private void LadderRefuge(ExitCase scenario)
    {
        RemoveDecontaminationSupplies();
        var rung = RefugeRung();
        var hull = rung.CurrentHull;
        float x = rung.WorldPosition.X - hull.WorldPosition.X;
        var patient = SpawnCharacter("medicaldoctor", scenario == ExitCase.Grounded ? x - 160 : x, compartment: hull);
        var manager = ((HumanAIController)patient.AIController).ObjectiveManager;
        var order = HoldPosition(patient);
        var worker = SpawnCharacter("engineer", x - 115, compartment: hull);
        HoldPosition(worker);
        var device = SpawnItem(SprayerId, x - 115, hull);
        var tank = SpawnItem(DeconsolId, x - 115, hull);
        Check(device.OwnInventory.TryPutItem(tank, worker) && worker.Inventory.TryPutItem(device, worker, Hands),
            "Could not equip the responder.");
        Advance(1);
        Contaminate(patient, 40);
        SeedPatientKnowledge(patient, patient);
        SeedPatientKnowledge(worker, patient);
        if (scenario != ExitCase.Grounded)
        {
            patient.TeleportTo(rung.WorldPosition);
            patient.SelectedSecondaryItem = rung.Ladders.Item;
            Check(rung.Ladders.Select(patient) && patient.IsClimbing, "Patient failed to mount ladder.");
        }
        RunPluginUpdate();
        Check(manager.ForcedOrder == order && !IsAvoidingThreat(manager.CurrentObjective, "ContaminatedWait"),
            "A direct order was displaced by patient movement.");
        manager.ClearForcedOrder();
        RunPluginUpdate();
        var goal = manager.Objectives.FirstOrDefault(g => IsAvoidingThreat(g, "ContaminatedWait"))?.CurrentSubObjective;
        Check(goal != null, $"No patient wait. Current goal {manager.CurrentObjective?.DebugTag}.");
        if (scenario == ExitCase.Grounded)
        {
            Check(patient.AnimController.OnGround && !patient.IsClimbing, "The wait did not start on a floor.");
            var start = patient.WorldPosition;
            // The injected dose can trigger a native rescue that correctly preempts the wait.
            Until(() => false, 2, null, () =>
            {
                if (manager.GetObjective<AIObjectiveRescueAll>() is not { } rescue) { return; }
                manager.Objectives.Remove(rescue);
                manager.SortObjectives();
            });
            Check(!patient.IsClimbing && Vector2.Distance(start, patient.WorldPosition) < 40 &&
                manager.Objectives.Any(o => o.CurrentSubObjective == goal), "A grounded patient moved or repeatedly restarted the wait.");
            return;
        }
        if (scenario is ExitCase.Descent or ExitCase.Adjacent or ExitCase.Unsafe)
        {
            // Model failed landing attempts without modifying the station's native waypoint graph.
            var missed = (IDictionary)Field(goal, "missed")!;
            foreach (var point in WayPoint.WayPointList.Where(p => p.Submarine == outpost &&
                (scenario == ExitCase.Descent || p.CurrentHull == hull)))
            {
                missed[point] = Timing.TotalTimeUnpaused + 20;
            }
        }
        if (scenario == ExitCase.Unsafe)
        {
            var below = hull.ConnectedGaps.SelectMany(g => g.linkedTo.OfType<Hull>())
                .First(h => h.WorldPosition.Y < hull.WorldPosition.Y &&
                    rung.WorldPosition.X > h.WorldRect.Left && rung.WorldPosition.X < h.WorldRect.Right);
            var emitter = SpawnCharacter("assistant", 0, player: true, compartment: below);
            SeedPatientKnowledge(patient, emitter);
            Until(() => Property(goal, "ExitingLadder") is true, 2, "Missing patient exit.");
            Advance(2.5f);
            var target = Property(Field(goal, "travel"), "Target") as WayPoint;
            Check(patient.CurrentHull != below && target?.CurrentHull != below,
                "Patient moved toward a known hazard.");
            return;
        }
        if (scenario == ExitCase.Order)
        {
            Until(() => Property(goal, "ExitingLadder") is true, 2, "Patient did not start leaving ladder.");
            var replacement = HoldPosition(patient);
            Until(() => manager.CurrentObjective == replacement && !manager.Objectives.Any(o => o.CurrentSubObjective == goal), 2,
                "Ladder movement ignored a player order.");
            return;
        }
        bool Grounded() => !patient.IsClimbing && patient.AnimController.OnGround;
        Until(Grounded, 10, null);
        Check(Grounded(), $"Patient did not reach ground. Room {patient.CurrentHull?.ID}, climbing {patient.IsClimbing}, " +
            $"offset {patient.WorldPosition - rung.WorldPosition}, goal {manager.CurrentObjective?.DebugTag}, " +
            $"landing {Property(Field(goal, "travel"), "Target")}, descending {Field(goal, "descend")}.");
        if (scenario == ExitCase.Adjacent)
        {
            Check(patient.CurrentHull != hull && hull.ConnectedGaps.Any(g => g.linkedTo.Contains(patient.CurrentHull)),
                "Patient did not move to an adjacent landing.");
        }
        if (scenario != ExitCase.Spray) { return; }
        ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder();
        Until(() => tank.Condition < tank.MaxCondition && ContaminationOf(patient) <= 0, 25,
            "The responder could not finish treating the grounded patient.");
    }
}
