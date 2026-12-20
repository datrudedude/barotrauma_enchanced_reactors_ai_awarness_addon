using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;

internal sealed partial class OutpostScenarios
{
    private void AutonomousReactorRepair(bool wait)
    {
        var hull = GetSubmarineRoom();
        var engineer = SpawnCharacter("engineer", -40, compartment: hull);
        var manager = ((HumanAIController)engineer.AIController).ObjectiveManager;
        var electrical = "electrical".ToIdentifier();
        engineer.Info.SetSkillLevel(electrical, 45);
        EquipProtection(engineer);
        if (wait) { GivePlayerWaitOrder(engineer, SpawnCharacter("captain", 80, player: true, compartment: hull)); }
        var tool = SpawnItem("screwdriver".ToIdentifier(), -40, hull);
        Check(engineer.Inventory.TryPutItem(tool, engineer, CharacterInventory.AnySlot), "Cannot supply screwdriver.");
        // A machine spawned at world coordinates can have a hull but no owning
        // submarine. Native repair requires a fixture attached to the boat.
        var item = new Item(ItemPrefab.Prefabs["reactor1".ToIdentifier()], hull.Position, hull.Submarine);
        items.Add(item);
        item.Condition = item.MaxCondition * 0.49106358f;
        float before = item.ConditionPercentage;
        var component = item.Repairables.Single();
        Check(AIObjectiveRepairItems.IsValidTarget(item, engineer, false) && component.IsBelowRepairThreshold &&
            !component.IsBelowRepairIconThreshold && component.DegreeOfSuccess(engineer) < AIObjectiveRepairItems.RequiredSuccessFactor,
            "Fixture did not exercise both native cutoffs on a repairable machine.");
        float AutoScore(Item target) => AIObjectiveRepairItems.GetTargetPriority(target, engineer,
            AIObjectiveRepairItems.RequiredSuccessFactor);
        Check(AutoScore(item) == 0, "Mere damage bypassed the autonomous skill cutoff.");
        // Legacy uranium stops leaking at 50%, before the repair progress check.
        var rod = SpawnItem(LegacyRods ? RodPrefab("fulguriumfuelrod").Identifier : RodId, 35, hull);
        rod.AddTag(Active);
        Check(item.OwnInventory.TryPutItem(rod, null), "Cannot install active fuel.");
        Until(() => Knows(engineer, item), 3, "The engineer did not recognize the leak.");
        float score = AutoScore(item);
        Check(score > 0 && score == AIObjectiveRepairItems.GetTargetPriority(item, engineer, 0),
            "The known reactor did not use the explicit-order skill threshold.");
        var other = new Item(item.Prefab, hull.Position + new Microsoft.Xna.Framework.Vector2(150, 0), hull.Submarine);
        items.Add(other);
        other.Condition = other.MaxCondition * 0.5f;
        Check(AutoScore(other) == 0, "A non-emitting reactor inherited the skill exception.");
        // No repair order, seeded repair objective or manual AddTarget.
        bool selected = false;
        Until(() => item.ConditionPercentage > before + 2, 25, null, () =>
        {
            selected |= manager.CurrentObjective is AIObjectiveRepairItems { Priority: >= 78 } repairs &&
                repairs.CurrentSubObjective is AIObjectiveRepairItem child && child.Item == item;
        });
        var loop = manager.Objectives.OfType<AIObjectiveRepairItems>().FirstOrDefault();
        Check(item.ConditionPercentage > before + 2,
            $"Repair did not start: loop={loop?.Identifier}, reported={loop?.ReportedTargets.Contains(item)}, " +
            $"target={loop?.Targets.Contains(item)}, score={loop?.Priority}, child={loop?.CurrentSubObjective?.Priority}, " +
            $"valid={AIObjectiveRepairItems.IsValidTarget(item, engineer, false)}, ignored={item.IgnoreByAI(engineer)}, " +
            $"interactive={item.IsInteractable(engineer)}, condition={item.ConditionPercentage}.");
        Check(selected && (wait ? manager.CurrentOrder is AIObjectiveGoTo { IsWaitOrder: true } : manager.CurrentOrder == null),
            "The autonomous repair did not win selection while preserving the original orders.");
        Until(() => item.ConditionPercentage >= 75 && !Knows(engineer, item), 25,
            "The repair did not stop the leak and clear the alert.");
        Check(AutoScore(item) == 0, "The skill exception survived the all-clear.");
    }

    private void LooseRodRepair(bool ordered)
    {
        var hull = GetSubmarineRoom();
        var engineer = SpawnCharacter("engineer", -40, compartment: hull);
        var manager = ((HumanAIController)engineer.AIController).ObjectiveManager;
        engineer.Info.SetSkillLevel("electrical".ToIdentifier(), 100);
        EquipProtection(engineer);
        var player = SpawnCharacter("captain", 80, player: true, compartment: hull);
        var tool = SpawnItem("screwdriver".ToIdentifier(), -40, hull);
        Check(engineer.Inventory.TryPutItem(tool, engineer, CharacterInventory.AnySlot), "Missing screwdriver.");
        var reactor = new Item(ItemPrefab.Prefabs["reactor1".ToIdentifier()], hull.Position, hull.Submarine);
        items.Add(reactor);
        var fuel = SpawnItem(RodId, 35, hull);
        fuel.AddTag(Active);
        Check(reactor.OwnInventory.TryPutItem(fuel, null), "Cannot install active fuel.");
        reactor.Condition = reactor.MaxCondition * 0.3f;
        if (ordered)
        {
            var order = new Order(OrderPrefab.Prefabs["repairsystems".ToIdentifier()], Identifier.Empty,
                reactor, null, player).WithManualPriority(CharacterInfo.HighestManualOrderPriority);
            engineer.SetOrder(order, isNewOrder: true, speak: false);
        }
        var component = reactor.Repairables.Single();
        Until(() => component.CurrentFixer == engineer, 20, "Engineer did not begin reactor repair.");
        var original = manager.CurrentOrder;
        Check(!ordered || original is AIObjectiveRepairItems loop && loop.PrioritizedItem == reactor,
            "Missing targeted repair order.");
        var loose = SpawnItem(SpentRodId, 20, hull);
        loose.AddTag(Active);
        Until(() => Knows(engineer, loose), 3, "Engineer missed the loose rod.");
        Until(() => component.CurrentFixer == null, 1, "Repair continued beside a known rod.");
        var paused = reactor.Condition;
        Advance(3);
        Check(Knows(engineer, loose) && reactor.Condition <= paused && component.CurrentFixer == null &&
            new AIObjectiveRepairItem(engineer, reactor, manager, isPriority: true).CalculatePriority() == 0,
            "The protected engineer resumed repair before rod clearance.");
        loose.RemoveTag(Active);
        loose.Remove();
        Until(() => !Knows(engineer, loose) && reactor.Condition > paused, 20, "Repair did not resume.");
        Check(!ordered || manager.CurrentOrder == original, "Rod clearance replaced the repair order.");
    }

    private void VisibleReactor()
    {
        var engineer = SpawnCharacter("engineer", 65);
        engineer.GodMode = true;
        HoldPosition(engineer);
        var (item, rod) = SpawnLeakingReactor();
        var manager = ((HumanAIController)engineer.AIController).ObjectiveManager;
        // The native outpost engineer can have no autonomous repair bid. Exercise
        // both cases without asking the addon to manufacture a repair objective.
        var repair = new Repair(engineer, item, manager, 35);
        var other = new Repair(engineer, SpawnItem("junctionbox".ToIdentifier(), 0), manager, 45);
        var loop = new Repairs(engineer, manager);
        loop.Set(repair, other);
        engineer.Info.SetSkillLevel("electrical".ToIdentifier(), 100);
        item.Condition = item.MaxCondition * (LegacyRods ? 0.4f : 0.6f);
        Until(() => Knows(engineer, item), 2, "A visible leak needed a counter.");
        Check(!Knows(engineer, rod), "Installed fuel was reported as a second source.");
        float priority = repair.CalculatePriority();
        var native = new AIObjectiveRepairItem(engineer, item, manager, isPriority: true);
        Check(native.CalculatePriority() == 78, $"Native target scored {native.Priority}, abandoned={native.Abandon}.");
        Check(priority == 78 && loop.CalculatePriority() == 78, $"Known leaking reactor repair scored {priority}.");
        Check(new Repair(engineer, item, manager, 0).CalculatePriority() == 0 &&
            new Repair(engineer, item, manager, 93).CalculatePriority() == 93, "A zero or stronger bid changed.");
        loop.Set(other, repair);
        Check(loop.CalculatePriority() == 45, "A different repair inherited the reactor priority.");
        item.Condition = item.MaxCondition * 0.75f;
        Until(() => !Knows(engineer, item), 2, "A repaired reactor required a counter for all-clear.");
        Check(repair.CalculatePriority() < 78, "The repair boost survived the all-clear.");
        rod.Remove();
        item.Condition = item.MaxCondition * 0.2f;
        Advance(1);
        Check(!Knows(engineer, item), "Damage alone created an emitter.");
    }

    private static void Operate(Character worker, Item source)
    {
        var order = new Order(OrderPrefab.Prefabs["operatereactor".ToIdentifier()], "powerup".ToIdentifier(),
            source, source.GetComponent<Reactor>(), worker).WithManualPriority(CharacterInfo.HighestManualOrderPriority);
        worker.SetOrder(order, isNewOrder: true, speak: false);
    }

    private void WithIsolatedStock(Hull hull, Action test)
    {
        var supplies = Item.ItemList.Where(i => i.Submarine == hull.Submarine && !i.NonInteractable &&
            (i.Prefab.Identifier == TongsId || i.Prefab.Identifier == CrateId || i.Prefab.Identifier == SuitId ||
             i.Prefab.Identifier == "hazmatsuit2".ToIdentifier() || i.GetComponent<Deconstructor>() != null)).ToArray();
        try
        {
            foreach (var item in supplies) { item.NonInteractable = true; }
            test();
        }
        finally
        {
            foreach (var item in supplies.Where(i => !i.Removed)) { item.NonInteractable = false; }
        }
    }

    private void FuelWaitsForCrate()
    {
        var hull = GetSubmarineRoom();
        WithIsolatedStock(hull, () =>
        {
            var worker = SpawnCharacter("engineer", 0, compartment: hull);
            worker.Info.SetSkillLevel("electrical".ToIdentifier(), 100);
            var source = SpawnItem("reactor1".ToIdentifier(), 55, hull);
            var rod = SpawnItem(SpentRodId, 55, hull);
            rod.Condition = 0;
            Check(source.OwnInventory.TryPutItem(rod, null), "Cannot install spent rod.");
            Operate(worker, source);
            Until(() => source.GetComponent<Reactor>().LastAIUser == worker, 8, "Operator never reached reactor.");
            Until(() => false, 5, null, () =>
                Check(rod.ParentInventory == source.OwnInventory, "Unloaded without a safe destination."));
            var crate = SpawnItem(CrateId, -55, hull);
            Until(() => rod.ParentInventory == crate.OwnInventory && crate.GetComponent<ItemContainer>().Locked,
                20, "New storage did not restore unloading.");
        });
    }

    private void Refuel(bool full)
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", 0, compartment: hull);
        worker.Info.SetSkillLevel("electrical".ToIdentifier(), 100);
        worker.GodMode = true;
        var source = SpawnItem("reactor1".ToIdentifier(), 60, hull);
        var reactor = source.GetComponent<Reactor>();
        var box = SpawnItem(CrateId, -60, hull);
        var spent = new List<Item>();
        if (full)
        {
            while (!source.OwnInventory.IsFull())
            {
                var empty = SpawnItem(SpentRodId, 60, hull);
                empty.Condition = 0;
                Check(source.OwnInventory.TryPutItem(empty, null), "Could not fill reactor.");
                spent.Add(empty);
            }
        }
        var fresh = SpawnItem(RodId, -20, hull);
        Check(worker.Inventory.TryPutItem(fresh, worker, Hands), "Could not supply replacement.");
        var load = typeof(ReactorBase).GetProperty("Load")!;
        Operate(worker, source);
        // The isolated reactor has no grid. Supply a load, not an AI fuel request.
        Until(() => fresh.ParentInventory == source.OwnInventory, 35, "The operator failed to refuel.", () =>
        {
            load.SetValue(reactor, 500f);
            Check(spent.All(i => i.ParentInventory != null), "Vanilla cleared a spent rod onto the floor.");
        });
        if (full)
        {
            Check(spent.Any(i => i.ParentInventory == box.OwnInventory), "No spent rod was secured before loading.");
        }
    }

    private void WeakReactor()
    {
        if (LegacyRods) { return; } // 1.0.36 has a different spent-fuel leak threshold.
        var source = SpawnItem("reactor1".ToIdentifier(), 30);
        var rod = SpawnItem(SpentRodId, 30);
        Check(source.OwnInventory.TryPutItem(rod, null), "Could not install spent rod.");
        var observer = SpawnCharacter("assistant", -50);
        HoldPosition(observer);
        source.Condition = source.MaxCondition * 0.60f;
        Until(() => Knows(observer, source), 2, "No visual recognition of a weak leak.");
        var elsewhere = Hull.HullList.Where(h => h.Submarine == outpost && h.OxygenPercentage > 50 &&
            h.WaterPercentage < 5).OrderByDescending(h => (RoomCenter(h) - source.WorldPosition).LengthSquared()).First();
        var origin = observer.WorldPosition;
        observer.TeleportTo(RoomCenter(elsewhere));
        HoldPosition(observer);
        source.Condition = source.MaxCondition;
        Advance(1);
        Check(Knows(observer, source), "A hidden repair granted an all-clear.");
        observer.TeleportTo(origin);
        HoldPosition(observer);
        Until(() => !Knows(observer, source), 2, "The visible repair did not clear the weak leak.");
    }

    private void UnloadForecast()
    {
        var source = SpawnItem("reactor1".ToIdentifier(), 35);
        var spent = SpawnItem(SpentRodId, 35);
        Check(source.OwnInventory.TryPutItem(spent, null), "Cannot install spent rod.");
        var npc = SpawnCharacter("engineer", -30);
        HoldPosition(npc);
        var policy = Property(Field(ModUpdate.Target, "tasks"), "Radiation")!;
        bool Allowed(bool grip) => (bool)policy.GetType().GetMethod("CanExtract", InternalInstance)!
            .Invoke(policy, new object[] { npc, spent, grip })!;
        Check(Allowed(false), "Healthy worker refused normal spent fuel.");
        var sickness = AfflictionPrefab.Prefabs[RadiationSickness];
        bool changed = false;
        for (int i = 1; i <= 40 && !changed; i++)
        {
            npc.CharacterHealth.ApplyAffliction(null, sickness.Instantiate(sickness.MaxStrength * 0.01f));
            changed = !Allowed(false) && Allowed(true);
        }
        Check(changed && !Knows(npc, spent) && spent.ParentInventory == source.OwnInventory,
            "The forecast did not distinguish tongs from hands, or published a simulated hazard.");
    }

    private void ReserveSuit()
    {
        RemoveEmergencyGear();
        var engineer = SpawnCharacter("engineer", 0);
        engineer.GodMode = true;
        var suit = SpawnItem(SuitId, 15);
        var grip = SpawnItem(TongsId, 20);
        Until(() => engineer.HasEquippedItem(suit, InvSlotType.OuterClothes), 25, "No personal suit was donned.");
        Advance(7);
        Check(engineer.HasEquippedItem(suit, InvSlotType.OuterClothes) && grip.GetRootInventoryOwner() != engineer,
            "A personal suit was returned like a loan or tongs occupied a hand.");
    }

    private void OperatorPrepares()
    {
        var hull = GetSubmarineRoom();
        WithIsolatedStock(hull, () =>
        {
            var source = SpawnItem("reactor1".ToIdentifier(), 55, hull);
            var box = SpawnItem(CrateId, -55, hull);
            var rod = SpawnItem(SpentRodId, 55, hull);
            rod.Condition = 0;
            Check(source.OwnInventory.TryPutItem(rod, null), "Cannot install spent rod.");
            var suit = SpawnItem(SuitId, 0, hull);
            var grip = SpawnItem(TongsId, -30, hull);
            var npc = SpawnCharacter("engineer", 0, compartment: hull);
            npc.Info.SetSkillLevel("electrical".ToIdentifier(), 100);
            npc.GodMode = true;
            Operate(npc, source);
            Until(() => rod.ParentInventory != source.OwnInventory, 20, "No spent rod pickup.");
            Check(npc.HasEquippedItem(suit, InvSlotType.OuterClothes) && rod.ParentInventory == grip.OwnInventory,
                "The operator picked up fuel without first taking the available suit and tongs.");
            Until(() => rod.ParentInventory == box.OwnInventory && box.GetComponent<ItemContainer>().Locked,
                10, "The prepared operator did not finish containment.");
        });
    }

    private void FuelSorting()
    {
        var hull = GetSubmarineRoom();
        var npc = SpawnCharacter("engineer", -60, compartment: hull);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var source = SpawnItem("reactor1".ToIdentifier(), 55, hull);
        var box = SpawnItem(CrateId, 0, hull);
        var fresh = SpawnItem(RodId, 0, hull);
        Advance(0.4f);
        bool Protected(Item item) => (bool)TimingType("FuelOrders").GetMethod("Protected", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { item })!;
        Check(!Protected(fresh), "New fuel was protected.");
        var cleanup = new AIObjectiveCleanupItem(fresh, npc, manager);
        var dismantle = new AIObjectiveDeconstructItem(fresh, npc, manager);
        fresh.AddTag(Active);
        cleanup.TryComplete(Step);
        dismantle.TryComplete(Step);
        Check(cleanup.Abandon && dismantle.Abandon, "A stale order could still take activated fuel.");
        var tidy = new AIObjectiveCleanupItem(box, npc, manager);
        tidy.TryComplete(Step);
        Check(tidy.Abandon && box.ParentInventory == null, "Tidying moved an empty reactor-room crate.");
        var spent = SpawnItem(SpentRodId, 0, hull);
        Check(Protected(spent), "Spent fuel was not protected.");
        Check(box.OwnInventory.TryPutItem(spent, null), "Could not load crate.");
        tidy = new AIObjectiveCleanupItem(box, npc, manager);
        tidy.TryComplete(Step);
        Check(tidy.Abandon && box.ParentInventory == null, "Tidying moved a loaded reactor-room crate.");
    }

    private void ReserveGear(bool station)
    {
        var hull = station ? room : GetSubmarineRoom();
        WithIsolatedStock(hull, () =>
        {
            var npc = SpawnCharacter("engineer", 0, compartment: hull);
            npc.GodMode = true;
            var belt = SpawnItem("toolbelt".ToIdentifier(), 0, hull);
            Check(npc.Inventory.TryPutItem(belt, npc, belt.AllowedSlots), "Could not equip a belt.");
            var tongs = SpawnItem(TongsId, 15, hull);
            if (!station)
            {
                Advance(6);
                Check(tongs.GetRootInventoryOwner() is not Character, "The last shared tongs were taken.");
            }
            var spare = station ? null : SpawnItem(TongsId, 20, hull);
            Until(() => belt.OwnInventory.AllItems.Any(i => i.Prefab.Identifier == TongsId), 23,
                "No spare tongs were stowed.");
            Check(station || new[] { tongs, spare! }.Count(i => i.GetRootInventoryOwner() is not Character) == 1,
                "The engineer did not leave one pair for the crew.");
        });
    }

    private void OperatorFuel(string variant)
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", 0, compartment: hull);
        worker.Info.SetSkillLevel("electrical".ToIdentifier(), 100);
        worker.GodMode = true;
        var source = SpawnItem("reactor1".ToIdentifier(), 55, hull);
        var reactor = source.GetComponent<Reactor>();
        var box = SpawnItem(CrateId, -60, hull);
        var tongs = SpawnItem(TongsId, -20, hull);
        var spare = new List<Item>();
        if (variant == "full crate")
        {
            while (!box.OwnInventory.IsFull())
            {
                var fresh = SpawnItem(RodId, -60, hull);
                Check(box.OwnInventory.TryPutItem(fresh, null), "Cannot fill the shielded crate.");
                spare.Add(fresh);
            }
        }
        var rod = SpawnItem(variant == "excess" ? RodId : SpentRodId, 55, hull);
        if (variant != "excess") { rod.Condition = 0; }
        Check(source.OwnInventory.TryPutItem(rod, null), "Cannot install test rod.");
        var other = variant == "excess" ? SpawnItem(RodId, 55, hull) : null;
        if (other != null) { Check(source.OwnInventory.TryPutItem(other, null), "Cannot install second rod."); }
        Operate(worker, source);
        Until(() => reactor.LastAIUser == worker || rod.ParentInventory != source.OwnInventory ||
            CleanupObjective(worker) != null, 8, "The operator did not take the control panel.");
        if (other != null)
        {
            bool excess = false;
            Until(() => false, 3, null, () =>
            {
                excess |= reactor.TooMuchFuel();
                Check(rod.ParentInventory == source.OwnInventory && other.ParentInventory == source.OwnInventory,
                    "An operator removed usable fuel.");
            });
            Check(excess, "The excess-fuel branch was not exercised.");
            return;
        }
        Until(() => rod.ParentInventory == box.OwnInventory && box.GetComponent<ItemContainer>().Locked, 32,
            "Operator did not shield spent fuel.", () =>
                Check(rod.ParentInventory != null, "Operator dumped a rod onto the floor."));
        if (spare.Count > 0)
        {
            Check(spare.Count(item => item.ParentInventory != box.OwnInventory) == 1, "Expected one cleared slot.");
        }
    }
}
