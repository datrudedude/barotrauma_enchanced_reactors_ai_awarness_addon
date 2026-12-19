using System.Reflection;
using Barotrauma;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private const BindingFlags InternalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private Type TimingType(string name) => ModAssembly.GetType("EnhancedReactorAI." + name, true)!;

    private Item EquipProtection(Character worker)
    {
        var suit = SpawnItem(SuitId, 0, worker.CurrentHull);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0, worker.CurrentHull), null),
                "Could not charge the suit.");
        }
        Check(worker.Inventory.TryPutItem(suit, worker, new[] { InvSlotType.OuterClothes }), "Could not wear protection.");
        return suit;
    }

    private void CorridorProtection(bool withSuit, bool unsafeApproach = false)
    {
        RemoveEmergencyGear();
        var npc = SpawnCharacter("engineer", -175);
        var ai = (HumanAIController)npc.AIController;
        var manager = ai.ObjectiveManager;
        var path = room.GetConnectedHulls(includingThis: false).Where(h => h.Submarine == outpost && h.WaterPercentage < 5)
            .Select(h => ai.PathSteering.PathFinder.FindPath(npc.SimPosition, Submarine.GetRelativeSimPosition(npc, h),
                outpost, startHull: room, endNodeFilter: node => node.Waypoint.CurrentHull == h))
            .First(p => !p.Unreachable && p.Nodes.Select(w => w.CurrentHull).OfType<Hull>().Distinct().Count() >= 3);
        var end = path.Nodes.Last().CurrentHull;
        var hazard = path.Nodes.Select(w => w.CurrentHull).First(h => h != null && h != room && h != end);
        var emitter = SpawnItem("irradiator".ToIdentifier(), 0, hazard);
        Item? suit = null;
        if (withSuit)
        {
            suit = SpawnItem(SuitId, 160);
            if (!suit.OwnInventory.AllItems.Any())
            {
                Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 160), null), "No oxygen.");
            }
        }
        var work = new AIObjectiveGoTo(end, npc, manager, repeat: true) { OverridePriority = 42 };
        var other = new AIObjectiveGoTo(npc, npc, manager, repeat: true) { OverridePriority = 30 };
        manager.AddObjective(work);
        manager.Objectives.Add(other);
        manager.SortObjectives();
        Check(manager.CurrentObjective == work, "Test trip was not selected.");
        SeedEmitter(npc, emitter, hazard, outpost, "Extreme");
        var advance = typeof(IndoorsSteeringManager).GetMethod("GetDiffAndAdvance", InternalInstance)!;
        var safe = new SteeringPath();
        safe.AddNode(path.Nodes.First(w => w.CurrentHull == room));
        ai.PathSteering.SetPath(safe.Nodes[0].SimPosition, safe);
        advance.Invoke(ai.PathSteering, null);
        Check(work.CurrentSubObjective == null, "An off-path hazard triggered protection.");
        ai.PathSteering.SetPath(path.Nodes.Last().SimPosition, path);
        var direction = (Vector2)advance.Invoke(ai.PathSteering, null)!;
        Check(direction == Vector2.Zero && npc.CurrentHull == room && !work.Abandon, "Entered an unsafe corridor.");
        if (suit != null)
        {
            Check(work.CurrentSubObjective?.Identifier == "enhancedreactorai.protection".ToIdentifier(),
                "No protection child on the original trip.");
            if (unsafeApproach)
            {
                // Force the gear trip through the same mandatory crossing. No second suit search is allowed.
                ai.PathSteering.SetPath(path.Nodes.Last().SimPosition, path);
                Check((Vector2)advance.Invoke(ai.PathSteering, null)! == Vector2.Zero,
                    "The equipment trip entered the unsafe corridor.");
                RunPluginUpdate();
                Check(manager.CurrentObjective == other && !work.Abandon && suit.ParentInventory == null &&
                    !((System.Collections.IDictionary)Field(Field(ModUpdate.Target, "tasks"), "reservations")!).Contains(suit),
                    "A blocked trip kept the reservation or the wrong job.");
                return;
            }
            Until(() => npc.HasEquippedItem(suit), 12, "No protective pickup before crossing.", () =>
            {
                Check(npc.CurrentHull != hazard && manager.CurrentObjective == work, "Crossing before equipment or lost work.");
                Check(work.GetSubObjectivesRecursive(false).Count(o => o.Identifier ==
                    "enhancedreactorai.protection".ToIdentifier()) <= 1, "Recursive protection.");
            });
            Until(() => ai.PathSteering.CurrentPath is { Unreachable: false } next && next != path &&
                next.Nodes.LastOrDefault()?.CurrentHull == end, 6, "Did not rebuild the original trip.");
        }
        else
        {
            RunPluginUpdate();
            Check(manager.CurrentObjective == other && !work.Abandon, "Blocked the wrong objective.");
            for (int pass = 0; pass < 3; pass++) { manager.SortObjectives(); RunPluginUpdate(); }
            Check(manager.CurrentObjective == other, "Unsafe target was retried without a change.");
            SeedEmitter(npc, emitter, hazard, outpost, "Low");
            RunPluginUpdate();
            Check(manager.CurrentObjective == work, "The changed report did not restore this target.");
        }
    }

    // Fix only the competing bids; use the actual loop, sorter and target types.
    private sealed class Repairs(Character npc, AIObjectiveManager manager) : AIObjectiveRepairItems(npc, manager)
    {
        protected override float GetPriority() => 45;
        internal void Set(AIObjective one, AIObjective two)
        {
            subObjectives.Clear();
            AddSubObjective(one);
            AddSubObjective(two, allowMultipleInstances: true);
        }
    }

    private sealed class Repair(Character npc, Item item, AIObjectiveManager manager, float priority)
        : AIObjectiveRepairItem(npc, item, manager)
    {
        protected override float GetPriority() => Priority = priority;
    }

    private void RepairTargets()
    {
        RemoveEmergencyGear();
        var npc = SpawnCharacter("engineer", 0);
        var ai = (HumanAIController)npc.AIController;
        var manager = ai.ObjectiveManager;
        var remote = NearbyRoom(room);
        var localBox = SpawnItem("junctionbox".ToIdentifier(), 0);
        var remoteBox = SpawnItem("junctionbox".ToIdentifier(), 0, remote);
        var source = SpawnItem("irradiator".ToIdentifier(), 25, remote);
        var repairs = new Repairs(npc, manager);
        manager.AddObjective(repairs);
        manager.SortObjectives();
        var first = new Repair(npc, remoteBox, manager, 55);
        var second = new Repair(npc, localBox, manager, 35);
        repairs.Set(first, second);
        manager.SortObjectives();
        Check(manager.CurrentObjective == repairs && repairs.CurrentSubObjective == first,
            "Vanilla did not select the higher repair bid.");
        SeedEmitter(npc, source, remote, outpost, "Extreme");
        manager.SortObjectives();
        Check(repairs.CurrentSubObjective == second && !first.Abandon && repairs.SubObjectives.Contains(first),
            "One dangerous cabinet disabled the repair loop or erased its sibling.");
        SeedEmitter(npc, source, remote, outpost, "Low");
        RunPluginUpdate();
        manager.SortObjectives();
        Check(repairs.CurrentSubObjective == first, "Changed knowledge did not restore the original repair.");
    }

    private void SickCarrier()
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -40, compartment: hull);
        SuspendNativeEvacuation(worker);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var order = HoldPosition(worker);
        var crate = SpawnItem(CrateId, 30, hull);
        var rod = SpawnItem(SpentRodId, -45, hull);
        RunPluginUpdate();
        Until(() => rod.GetRootInventoryOwner() == worker && CleanupObjective(worker) != null, 8, "No active carrier.");
        Check(manager.CurrentObjective.Priority == 80 && manager.ForcedOrder == order, "Wrong carrier priority.");
        var illness = AfflictionPrefab.Prefabs[RadiationSickness];
        worker.CharacterHealth.ApplyAffliction(null, illness.Instantiate(illness.MaxStrength * 0.35f));
        RunPluginUpdate();
        Check(manager.CurrentObjective.Priority == 81 && Withdrawal(worker) != null &&
            rod.ParentInventory == null && CleanupObjective(worker) == null, "Avoidance did not safely interrupt the carry.");
        RunPluginUpdate();
        Check(CleanupObjective(worker) == null, "The still-unsafe assignment restarted.");
        var backup = SpawnCharacter("engineer", 0, compartment: hull);
        EquipProtection(backup);
        Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 25, "No protected handoff.");
    }

    private void DivingConflict()
    {
        RemoveEmergencyGear();
        var npc = SpawnCharacter("engineer", 0);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var diving = SpawnItem("divingsuit".ToIdentifier(), 0);
        Check(npc.Inventory.TryPutItem(diving, npc, new[] { InvSlotType.OuterClothes }), "Missing diving suit.");
        var suit = SpawnItem(SuitId, 10);
        var remote = NearbyRoom(room);
        var hazard = SpawnItem("irradiator".ToIdentifier(), 0, remote);
        SeedEmitter(npc, hazard, remote, outpost, "Extreme");
        var work = new AIObjectiveGoTo(remote, npc, manager) { OverridePriority = 40 };
        manager.AddObjective(work);
        manager.SortObjectives();
        Check(manager.CurrentObjective == work, "No competing trip.");
        work.TryComplete(Step);
        Check(npc.HasEquippedItem(diving) && suit.ParentInventory == null && work.CurrentSubObjective == null,
            "Radiation protection displaced diving equipment.");
    }

    private void BlockedOrder()
    {
        RemoveEmergencyGear();
        var worker = SpawnCharacter("engineer", 0);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var remote = NearbyRoom(room);
        var hazard = SpawnItem("irradiator".ToIdentifier(), 0, remote);
        var order = new AIObjectiveGoTo(remote, worker, manager, repeat: true) { IsWaitOrder = true };
        manager.SetForcedOrder(order);
        manager.SortObjectives();
        Check(manager.CurrentObjective == order && order.Priority == AIObjectiveManager.HighestOrderPriority,
            "No active wait order.");
        SeedEmitter(worker, hazard, remote, outpost, "Extreme");
        order.TryComplete(Step);
        RunPluginUpdate();
        Check(manager.CurrentObjective != order && manager.ForcedOrder == order && !order.Abandon,
            "The unsafe order either remained active or was cancelled.");
        var suit = SpawnItem(SuitId, 0);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0), null), "No oxygen.");
        }
        RunPluginUpdate();
        Check(manager.CurrentObjective == order && !order.Abandon, "An available suit did not restore the same order.");
        Until(() => worker.HasEquippedItem(suit), 5, "The resumed order did not equip protection.");
        Check(worker.CurrentHull != remote && manager.CurrentObjective == order, "The order crossed first or was replaced.");
    }

    private void UnprotectedFirefighter()
    {
        RemoveEmergencyGear();
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -100, compartment: hull);
        worker.GodMode = true;
        // Wait for the native autonomous loop; a delayed duplicate replaces an
        // early manual report and leaves the worker with no assigned target.
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        Until(() => manager.DelayedObjectives.Count == 0, 2, "Native jobs failed to initialize.");
        manager.WaitTimer = 0;
        var extinguisher = HoldExtinguisher(worker);
        var carrier = SpawnCharacter("captain", 90, player: true, compartment: hull);
        var rod = SpawnItem(SpentRodId, 90, hull);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "No exposed source.");
        var fire = new FireSource(RoomCenter(hull), hull)
        {
            Size = new Vector2(75, 30), DamagesCharacters = false, DamagesItems = false
        };
        try
        {
            ReportFireAndRod(worker, hull, rod);
            RunPluginUpdate();
            Until(() => NativeFireSelected(worker), 3, "The game did not select native firefighting.");
            float charge = extinguisher.Condition;
            Until(() => extinguisher.Condition < charge, 8, "The worker never used the extinguisher.");
            Check(worker.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes) == null,
                "The firefighter waited for a suit.");
        }
        finally { if (!fire.Removed) { fire.Remove(); } }
    }

    private sealed class Emergency(Character npc, AIObjectiveManager manager) : AIObjectiveFixLeaks(npc, manager)
    {
        protected override float GetPriority() => 90;
    }

    private void PersonalPenalty()
    {
        var npc = SpawnCharacter("engineer", 0);
        var ai = (HumanAIController)npc.AIController;
        var order = HoldPosition(npc);
        var source = SpawnItem("irradiator".ToIdentifier(), 0);
        var point = Deck(room).MinBy(p => Vector2.DistanceSquared(p.WorldPosition, source.WorldPosition))!;
        var neighbor = point.linkedTo.OfType<WayPoint>().First(p => p.CurrentHull == room);
        Check(Vector2.Distance(point.WorldPosition, source.WorldPosition) < 200, "No exposed endpoint.");
        var first = new PathNode(point);
        var last = new PathNode(neighbor);
        float? Penalty() => ai.PathSteering.PathFinder.GetNodePenalty(first, last);
        var original = Penalty();
        Check(!Knows(npc, source) && original.HasValue, "Unusable control edge.");
        SeedEmitter(npc, source, room, outpost, "Medium");
        Check(Penalty() > original, "Personal knowledge did not affect vanilla path cost.");
        order.AddSubObjective(new AIObjectiveGetItem(npc, source, ai.ObjectiveManager, false));
        float? ordinary = Penalty();
        Check(ordinary > original, "A nested pickup lost the work context.");
        var emergency = new Emergency(npc, ai.ObjectiveManager);
        ai.ObjectiveManager.SetForcedOrder(emergency);
        ai.ObjectiveManager.SortObjectives();
        emergency.AddSubObjective(new AIObjectiveGetItem(npc, source, ai.ObjectiveManager, false));
        Check(ai.ObjectiveManager.CurrentObjective == emergency && Penalty() == original,
            "A critical job charged a radiation penalty.");
    }
}
