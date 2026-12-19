using System.Collections;
using System.Reflection;
using Barotrauma;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private const BindingFlags InternalMethod = BindingFlags.Instance | BindingFlags.NonPublic;

    private object? AssignmentFor(Character worker, Entity target)
    {
        var assignments = (IDictionary)Field(Field(ModUpdate.Target, "tasks"), "assignments")!;
        return assignments.Values.Cast<object>().SingleOrDefault(a =>
            Field(a, "Worker") == worker && Property(Property(a, "Key"), "Target") == target);
    }

    // Start with a clearly preferred worker and two informed candidates. Do not
    // advance a physics frame between reporting the source and choosing a worker.
    private (Character Primary, Character Backup, Item Rod, Item Crate) ContestedRod()
    {
        var hull = GetSubmarineRoom();
        var primary = SpawnCharacter("engineer", -30, compartment: hull);
        var backup = SpawnCharacter("assistant", 50, compartment: hull);
        var crate = SpawnItem(CrateId, 80, hull);
        var tongs = SpawnItem(TongsId, -30, hull);
        Check(primary.Inventory.TryPutItem(tongs, primary, Hands), "Could not establish the tongs preference.");
        var rod = new Item(ItemPrefab.Prefabs[SpentRodId], hull.Position, hull.Submarine);
        items.Add(rod);
        ReportRodAt(primary, rod, hull, rod.WorldPosition);
        ReportRodAt(backup, rod, hull, rod.WorldPosition);
        return (primary, backup, rod, crate);
    }

    private static void AutonomousTravel(Character worker, float priority)
    {
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var trip = new AIObjectiveGoTo(worker, worker, manager, repeat: true) { OverridePriority = priority };
        manager.AddObjective(trip);
        manager.SortObjectives();
        Check(manager.CurrentObjective == trip && manager.CurrentOrder == null && trip.Priority == priority,
            "Expected a selected autonomous objective, not a player order.");
    }

    private void TravelAssignment(float priority)
    {
        var (primary, backup, rod, _) = ContestedRod();
        AutonomousTravel(primary, priority);
        RunPluginUpdate();
        var chosen = priority > 80 ? backup : primary;
        Check(AssignmentFor(chosen, rod) != null && AssignmentFor(chosen == primary ? backup : primary, rod) == null,
            $"Wrong cleanup worker against autonomous priority {priority}.");
    }

    private void CombatAssignment(bool interrupt, bool busyBackup = false)
    {
        var enemy = SpawnCharacter("assistant", 0, player: true);
        enemy.TeamID = CharacterTeamType.Team2;
        var (primary, backup, rod, crate) = ContestedRod();
        if (busyBackup) { AutonomousTravel(backup, 90); }
        if (interrupt)
        {
            RunPluginUpdate();
            Check(CleanupObjective(primary) != null && AssignmentFor(backup, rod) == null, "No initial cleanup by the engineer.");
        }
        var original = AssignmentFor(primary, rod);
        var manager = ((HumanAIController)primary.AIController).ObjectiveManager;
        var fight = new AIObjectiveCombat(primary, enemy, AIObjectiveCombat.CombatMode.Defensive, manager);
        manager.AddObjective(fight);
        manager.SortObjectives();
        Check(manager.CurrentObjective == fight && manager.CurrentOrder == null && fight.Priority > 80, "Combat did not take priority.");
        RunPluginUpdate();
        Check(manager.CurrentObjective == fight && CleanupObjective(primary) == null, "Cleanup preempted combat.");
        if (!busyBackup)
        {
            Check(AssignmentFor(primary, rod) == null && CleanupObjective(backup) != null,
                "The available worker did not take over from a combatant.");
            if (interrupt)
            {
                Until(() => rod.GetRootInventoryOwner() == backup, 6, "The replacement did not collect the rod.");
                Until(() => rod.ParentInventory == crate.OwnInventory && crate.HasTag(Shielding), 12,
                    "The replacement did not finish containment.");
            }
            return;
        }
        for (int i = 0; i < 4; i++) { RunPluginUpdate(); }
        Check(original != null && AssignmentFor(primary, rod) == original && AssignmentFor(backup, rod) == null &&
            Field(original, "Running") is false && rod.ParentInventory == null, "Busy workers churned or ran a waiting assignment.");
        manager.Objectives.Remove(fight);
        manager.SortObjectives();
        RunPluginUpdate();
        Check(AssignmentFor(primary, rod) == original && CleanupObjective(primary) != null,
            "Finishing combat failed to resume the original assignment.");
    }

    private void BusyFireTeam()
    {
        var hull = GetSubmarineRoom();
        var busy = SpawnCharacter("engineer", -30, compartment: hull);
        var other = SpawnCharacter("assistant", 45, compartment: hull);
        var rod = SpawnItem(SpentRodId, 0, hull);
        AutonomousTravel(busy, 90);
        var fire = new FireSource(RoomCenter(hull), hull) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            ReportFireAndRod(busy, hull, rod);
            ReportFireAndRod(other, hull, rod);
            RunPluginUpdate();
            var waiting = AssignmentFor(busy, hull);
            var running = AssignmentFor(other, hull);
            Check(waiting != null && running != null && Field(waiting, "Running") is false && Field(running, "Running") is true,
                "Expected one available firefighter and one busy backup.");
            for (int i = 0; i < 4; i++) { RunPluginUpdate(); }
            Check(AssignmentFor(busy, hull) == waiting && AssignmentFor(other, hull) == running,
                "An assigned firefighter was counted again as a free replacement.");
        }
        finally { fire.Remove(); }
    }

    private void AssignmentModel()
    {
        var worker = SpawnCharacter("engineer", -100);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var routine = new AIObjectiveGoTo(worker, worker, manager, repeat: true) { OverridePriority = 88 };
        manager.AddObjective(routine);
        manager.SortObjectives();
        var crate = SpawnItem(CrateId, 100);
        var rod = SpawnItem(SpentRodId, 80);
        var suit = SpawnItem(SuitId, -100);
        RunPluginUpdate();
        var root = manager.Objectives.Single(o => o.Identifier == "enhancedreactorai.rodcleanup".ToIdentifier());
        var assignment = Property(root, "Target");
        Check(assignment != null && manager.CurrentObjective == routine, "No waiting assignment.");
        for (int i = 0; i < 20; i++) { root.CalculatePriority(); RunPluginUpdate(); }
        Check(CleanupObjective(worker) == null && rod.ParentInventory == null && suit.ParentInventory == null &&
            Property(root, "Target") == assignment, "A priority read started work or lost the assignment.");
        manager.Objectives.Remove(root);
        RunPluginUpdate();
        var restored = manager.Objectives.Single(o => o.Identifier == root.Identifier);
        Check(restored != root && Property(restored, "Target") == assignment, "Root replacement lost the assignment.");
        routine.OverridePriority = 10;
        manager.SortObjectives();
        Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 25,
            "Waiting work did not resume and shield the rod.");
    }

    private void RoutineWorkRetreat(bool repair)
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -25, compartment: hull);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var carrier = SpawnCharacter("assistant", 0, player: true, compartment: hull);
        var target = SpawnItem((repair ? "junctionbox" : "wrench").ToIdentifier(), 80, hull);
        if (repair) { target.Condition = 15; }
        // A spent rod can rank below vanilla item cleanup. Use a strong source for this preemption check.
        var rod = SpawnItem(RodId, 0, hull);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not carry the rod.");
        AIObjective routine = repair ? new AIObjectiveRepairItem(worker, target, manager) :
            new AIObjectiveCleanupItem(target, worker, manager);
        manager.AddObjective(routine);
        manager.SortObjectives();
        Check(manager.CurrentObjective == routine && routine.Priority > 2,
            $"Expected competing autonomous work, got {manager.CurrentObjective} with routine priority {routine.Priority}.");
        rod.AddTag(Active);
        RunPluginUpdate();
        Check(IsAvoidingThreat(manager.CurrentObjective, "Withdrawal") && !routine.Abandon,
            "Autonomous work did not yield to the rod warning.");
    }

    private void BackgroundRetreat(bool rod)
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("assistant", -25, compartment: hull);
        var ai = (HumanAIController)worker.AIController;
        var manager = ai.ObjectiveManager;
        var routine = new AIObjectiveGoTo(worker, worker, manager, repeat: true)
        {
            OverridePriority = rod ? AIObjectiveManager.HighestOrderPriority : 10
        };
        manager.AddObjective(routine);
        manager.SortObjectives();
        Check(manager.CurrentObjective == routine, "Background objective never selected.");
        var carrier = SpawnCharacter("assistant", 0, player: true, compartment: hull);
        const string mode = "Withdrawal";
        var path = new SteeringPath();
        path.AddNode(WayPoint.WayPointList.First(p => p.CurrentHull == hull));
        ai.PathSteering.SetPath(path.Nodes.Last().SimPosition, path);
        if (rod)
        {
            var item = SpawnItem(SpentRodId, 0, hull);
            Check(carrier.Inventory.TryPutItem(item, carrier, Hands), "Rod pickup failed.");
            item.AddTag(Active);
            Until(() => manager.Objectives.Any(o => o.Identifier == "enhancedreactorai.radiationavoidance".ToIdentifier()), 2, "No rod goal.");
            Check(manager.CurrentObjective == routine && Withdrawal(worker) == null, "Forced out higher priority travel.");
            routine.OverridePriority = 10;
            manager.SortObjectives();
            Until(() => Withdrawal(worker) != null, 2, "Retreat did not resume.");
        }
        else
        {
            var source = SpawnItem("irradiator".ToIdentifier(), 55, hull);
            SeedEmitter(worker, source, hull, Submarine.MainSub, "Medium");
            Until(() => Knows(worker, source), 3, "No warning.");
        }
        Until(() => IsAvoidingThreat(manager.CurrentObjective, mode) && ai.PathSteering.CurrentPath != path, 2,
            "Retreat did not take control of background travel after selection.");
        manager.SortObjectives();
        Check(IsAvoidingThreat(manager.CurrentObjective, mode) && !routine.Abandon && manager.Objectives.Contains(routine),
            "Background work reclaimed movement or was permanently discarded.");
        if (rod) { return; }
        var order = HoldPosition(worker);
        RunPluginUpdate();
        Check(manager.CurrentObjective == order, "Retreat prevented the forced order.");
        manager.ClearForcedOrder();
        RunPluginUpdate();
        Check(IsAvoidingThreat(manager.CurrentObjective, mode), "Successful refuge search delayed retreat after the order.");
    }

    private void RodSequence()
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -110, compartment: hull);
        worker.GodMode = true;
        SuspendNativeEvacuation(worker);
        EquipProtection(worker);
        var crate = SpawnItem(CrateId, 85, hull);
        var first = SpawnItem(SpentRodId, 100, hull);
        var next = SpawnItem(SpentRodId, 120, hull);
        first.AddTag(Active);
        next.AddTag(Active);
        var tasks = Field(ModUpdate.Target, "tasks")!;
        var registry = (IDictionary)Field(tasks, "assignments")!;
        object[] Entries() => registry.Values.Cast<object>().Where(a => Field(a, "Worker") == worker).ToArray();
        Until(() => Entries().Length == 2, 2, "Missing independent rod assignments.");
        var entries = Entries();
        Check(entries.All(a => Property(a, "Priority") is 80f), "Cleanup did not use fixed priorities.");
        Check(entries.Count(a => (bool)Field(a, "Running")!) == 1 &&
            entries.Select(a => Property(Property(Field(a, "Provider"), "Key"), "Target")).Distinct().Count() == 2,
            "Two active objectives or a duplicate rod assignment.");
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        Until(() => first.ParentInventory?.Owner == crate && next.ParentInventory?.Owner == crate,
            35, "The same worker did not finish both deliveries.", () =>
            {
                Check(manager.Objectives.Count(o => o.Identifier == "enhancedreactorai.rodcleanup".ToIdentifier()) <= 1 &&
                    Entries().Count(a => (bool)Field(a, "Running")!) <= 1, "Duplicate root or concurrent attempts.");
            });
    }

    private static void ReportFire(Character worker, Hull hull)
    {
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var loop = manager.GetObjective<AIObjectiveExtinguishFires>();
        if (loop == null)
        {
            loop = new AIObjectiveExtinguishFires(worker, manager);
            manager.AddObjective(loop);
        }
        loop.AddTarget(hull);
    }

    private void ReportFireAndRod(Character worker, Hull hull, Item rod)
    {
        ReportFire(worker, hull);
        Type TypeOf(string name) => ModAssembly.GetType("EnhancedReactorAI." + name, true)!;
        var key = Activator.CreateInstance(TypeOf("ThreatKey"), Enum.Parse(TypeOf("RadiationThreatKind"), "ExposedRod"),
            rod, null, Point.Zero);
        var place = Activator.CreateInstance(TypeOf("ThreatPlace"), hull, rod.WorldPosition - hull.WorldPosition);
        RadiationResponse!.GetType().GetMethod("Observe", InternalMethod)!.Invoke(RadiationResponse, new object?[]
        {
            key, place, hull.Submarine, new[] { worker }, Enum.Parse(TypeOf("RadiationLevel"), "High"),
            200f, Timing.TotalTimeUnpaused, null
        });
        Check(Knows(worker, rod), "The firefighter missed the separate rod report.");
    }

    private void UnknownFireRadiation()
    {
        var start = GetSubmarineRoom();
        var remote = Hull.HullList.Where(h => h.Submarine == start.Submarine && h.WaterPercentage < 5)
            .MaxBy(h => Vector2.DistanceSquared(h.WorldPosition, start.WorldPosition))!;
        var worker = SpawnCharacter("engineer", 0, compartment: start);
        var suit = SpawnItem(SuitId, 0, start);
        Check(worker.Inventory.TryPutItem(suit, worker, new[] { InvSlotType.OuterClothes }), "No fire suit.");
        var rod = SpawnItem(SpentRodId, 0, remote);
        rod.AddTag(Active);
        var fire = new FireSource(RoomCenter(remote), remote) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            RunPluginUpdate();
            Check(!HasPreferredFirefighterObjective(worker), "Unknown fire triggered dispatch.");
            ReportFire(worker, remote);
            Advance(1.5f);
            Check(!Knows(worker, rod) && !HasPreferredFirefighterObjective(worker),
                "A vanilla fire report revealed an unseen rod.");
        }
        finally { fire.Remove(); }
    }

    private void InterruptCarrierWithFire(bool repair)
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -40, compartment: hull);
        worker.GodMode = true;
        SuspendNativeEvacuation(worker);
        var suit = SpawnItem(SuitId, 0, hull);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0, hull), null), "No oxygen.");
        }
        Check(worker.Inventory.TryPutItem(suit, worker, new[] { InvSlotType.OuterClothes }), "No fire suit.");
        var tongs = SpawnItem(TongsId, -40, hull);
        tongs.UnequipAutomatically = false;
        Check(worker.Inventory.TryPutItem(tongs, worker, Hands), "Could not equip the carrier.");
        var crate = SpawnItem(CrateId, 95, hull);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        AIObjectiveRepairItem? routine = null;
        if (repair)
        {
            var box = SpawnItem("junctionbox".ToIdentifier(), 100, hull);
            box.Condition = 15;
            routine = new AIObjectiveRepairItem(worker, box, manager);
            manager.AddObjective(routine);
            manager.SortObjectives();
            Check(manager.CurrentObjective == routine, "The engineer did not begin routine repair.");
        }
        var rod = SpawnItem(SpentRodId, -45, hull);
        Until(() => rod.GetRootInventoryOwner() == worker, 8, "The worker never carried the rod.");
        var assignments = (IDictionary)Field(Field(ModUpdate.Target, "tasks"), "assignments")!;
        object? RodAssignment() => assignments.Values.Cast<object>().SingleOrDefault(a =>
            Field(a, "Worker") == worker && Property(Property(a, "Key"), "Target") == rod);
        var original = RodAssignment();
        Check(original != null, "No assignment for the carried rod.");
        var fire = new FireSource(RoomCenter(hull), hull) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            RunPluginUpdate();
            Until(() => HasPreferredFirefighterObjective(worker), 2, "The carrier did not switch to fire response.");
            Check(RodAssignment() == original && !(bool)Field(original, "Running")!,
                "Fire erased the cleanup assignment instead of suspending it.");
            Check(rod.ParentInventory == null && CleanupObjective(worker) == null && worker.HasEquippedItem(suit),
                "Fire preemption lost the suit, kept the source or left two active jobs.");
        }
        finally { fire.Remove(); }
        Until(() => rod.ParentInventory?.Owner == crate, 25, "Cleanup did not resume after the fire.");
        if (routine != null)
        {
            Until(() => manager.CurrentObjective == routine && !routine.Abandon, 6,
                "The manager did not return to the original repair after containment.");
        }
    }

    private void FireTeam()
    {
        var hull = GetSubmarineRoom();
        var responders = new[] { SpawnCharacter("engineer", -40, compartment: hull),
            SpawnCharacter("assistant", 40, compartment: hull) };
        foreach (var worker in responders)
        {
            var suit = SpawnItem(SuitId, 0, hull);
            if (!suit.OwnInventory.AllItems.Any())
            {
                Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0, hull), null), "No oxygen.");
            }
            Check(worker.Inventory.TryPutItem(suit, worker, new[] { InvSlotType.OuterClothes }), "No fire suit.");
        }
        var rod = SpawnItem(SpentRodId, 0, hull);
        rod.AddTag(Active);
        var fire = new FireSource(RoomCenter(hull), hull) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            Until(() => responders.All(HasPreferredFirefighterObjective), 2, "Two equipped responders did not start together.");
            var manager = ((HumanAIController)responders[1].AIController).ObjectiveManager;
            var original = manager.CurrentObjective.CurrentSubObjective as AIObjectiveExtinguishFire;
            responders[0].Kill(CauseOfDeathType.Drowning, null, log: false);
            Until(() => !HasPreferredFirefighterObjective(responders[0]), 2, "Dead worker kept a fire assignment.");
            Check(manager.CurrentObjective.CurrentSubObjective == original && !original.Abandon, "Surviving firefighter restarted.");
        }
        finally { fire.Remove(); }
    }
}
