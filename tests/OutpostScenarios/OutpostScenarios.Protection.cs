using System.Collections;
using Barotrauma;
using Barotrauma.Items.Components;

internal sealed partial class OutpostScenarios
{
    private enum SuitRecovery { Ventilate, Spare, Refill, Pressure, Cooldown }

    // Keep the source, worker and supply points fixed between planning and
    // the first real TryComplete. Only the suitability of the gear changes.
    private void CleanupProtection(SuitRecovery recovery)
    {
        var start = LongDeck()[0].CurrentHull;
        var target = Hull.HullList.First(h => h.Submarine == start.Submarine && h.RoomName == "roomname.reactorroom");
        var deck = Deck(target);
        var worker = SpawnCharacter("medicaldoctor", 0, compartment: start);
        var ai = (HumanAIController)worker.AIController;
        var manager = ai.ObjectiveManager;
        var crate = SpawnItem(CrateId, 0, start);
        var suit = recovery is SuitRecovery.Ventilate or SuitRecovery.Spare
            ? ChargedSuit(target, deck[^1].WorldPosition.X - target.WorldPosition.X) : ChargedSuit(start, 0);
        var spare = recovery == SuitRecovery.Spare ? ChargedSuit(start, 0) : null;
        if (spare != null) { spare.Condition = 0; }
        var tank = suit.OwnInventory.AllItems.First(i => i.HasTag(Tags.OxygenSource));
        var rod = SpawnItem(RodId, deck[0].WorldPosition.X - target.WorldPosition.X, target);
        rod.AddTag(Active);
        float oxygen = target.Oxygen, pressure = target.LethalPressure;
        try
        {
            ReportRodAt(worker, rod, target, deck[0].WorldPosition);
            var tasks = Field(ModUpdate.Target, "tasks");
            var policy = Property(tasks, "Radiation")!;
            var exclusions = (IDictionary)Field(policy, "excluded")!;
            object? Block() => exclusions.Keys.Cast<object>().Where(k => Property(k, "Target") == rod &&
                Property(k, "Worker") == worker).Select(k => exclusions[k]).SingleOrDefault();
            var reservations = (IDictionary)Field(tasks, "reservations")!;
            if (recovery == SuitRecovery.Spare)
            {
                // Lose air *after* selection. Execution must revalidate the same
                // gear instead of relying on the earlier successful evaluation.
                target.Oxygen = target.Volume;
                RunPluginUpdate();
                Check(CleanupObjective(worker) != null, "The original suit was not usable before air loss.");
            }
            target.Oxygen = target.Volume * 0.04f;
            if (recovery == SuitRecovery.Pressure)
            {
                // Even the ordinary ER suit is rated for 6000 m. Change only
                // this test item's rating, not the game's depth check or prefab.
                typeof(Wearable).GetField(nameof(Wearable.PressureProtection))!.SetValue(suit.GetComponent<Wearable>(), 0f);
                target.LethalPressure = 1;
                Check(!AIObjectiveFindDivingGear.IsSuitablePressureProtection(suit, Tags.HeavyDivingGear, worker),
                    "The test suit still passes native depth checks.");
            }
            if (recovery == SuitRecovery.Refill)
            {
                tank.Condition = tank.MaxCondition * 0.01f;
                Check(tank.ConditionPercentage < AIObjectiveFindDivingGear.GetMinOxygen(worker), "Tank not below native minimum.");
            }
            Check(ai.NeedsDivingGear(target, out bool needsSuit, manager) && needsSuit == (recovery == SuitRecovery.Pressure),
                "Missing native breathing requirement.");
            if (recovery == SuitRecovery.Cooldown)
            {
                // Two seconds left on a previous trip for another job.
                ((IDictionary)Field(policy, "failedAirTrips")!)[(worker, suit)] = Timing.TotalTimeUnpaused + 2;
            }
            if (recovery == SuitRecovery.Spare)
            {
                manager.CurrentObjective.TryComplete(Step);
                Check(Block() != null, "The worker tried to fetch the suit from the airless room.");
            }
            object? original = Block();
            for (int i = 0; i < 6; i++)
            {
                RunPluginUpdate();
                original ??= Block();
                Check(original != null && Block() == original && AssignmentFor(worker, rod) == null &&
                    CleanupObjective(worker) == null && !reservations.Contains(crate) && !reservations.Contains(suit),
                    "Unusable gear reopened a blocked pickup or retained a claim.");
            }

            switch (recovery)
            {
                case SuitRecovery.Ventilate: target.Oxygen = target.Volume; break;
                case SuitRecovery.Spare: spare!.Condition = spare.MaxCondition; break;
                case SuitRecovery.Refill: tank.Condition = tank.MaxCondition; break;
                case SuitRecovery.Pressure: target.LethalPressure = 0; break;
                case SuitRecovery.Cooldown: break; // The next review crosses the existing expiry.
            }
            RunPluginUpdate();
            Check(Block() == null && CleanupObjective(worker) != null, "A usable suit did not restore cleanup.");
            manager.CurrentObjective.TryComplete(Step);
            var pickup = ((IDictionary)Field(policy, "acquiring")!)[worker];
            Check(pickup != null && Field(pickup, "Suit") == (spare ?? suit) &&
                Field(pickup, "ForAir") is bool air && air == (recovery != SuitRecovery.Ventilate),
                "Execution did not request the expected suit or breathing protection.");
        }
        finally { target.Oxygen = oxygen; target.LethalPressure = pressure; }
    }

    private Item ChargedSuit(Hull hull, float x)
    {
        var suit = SpawnItem(SuitId, x, hull);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), x, hull), null), "No oxygen.");
        }
        return suit;
    }

    private void CleanupBreathingGear(bool equipped)
    {
        var (worker, _, rod) = CrateTrip();
        var target = rod.CurrentHull;
        var suit = equipped ? EquipProtection(worker) : null;
        float oxygen = target.Oxygen;
        try
        {
            target.Oxygen = target.Volume * 0.04f;
            var trip = StartCrateDelivery(worker, rod);
            var root = ((HumanAIController)worker.AIController).ObjectiveManager.CurrentObjective;
            Check(!root.GetSubObjectivesRecursive(false).OfType<AIObjectiveFindDivingGear>().Any(),
                "The addon started looking for breathing gear before native travel.");
            root.TryComplete(Step);
            trip.Update(Step);
            Check((trip.CurrentSubObjective is AIObjectiveFindDivingGear) == !equipped &&
                (suit == null || worker.HasEquippedItem(suit)), "Unexpected native diving trip or lost protection.");
        }
        finally { target.Oxygen = oxygen; }
    }
}
