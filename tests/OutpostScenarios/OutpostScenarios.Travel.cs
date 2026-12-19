using Barotrauma;

internal sealed partial class OutpostScenarios
{
    private (Character Worker, Item Crate, Item Rod) CrateTrip()
    {
        var start = LongDeck()[0].CurrentHull;
        var target = Hull.HullList.First(h => h.Submarine == start.Submarine && h.RoomName == "roomname.reactorroom");
        var worker = SpawnCharacter("engineer", 0, compartment: start);
        var crate = SpawnItem(CrateId, 0, start);
        var rod = SpawnItem(SpentRodId, 0, target);
        ((HumanAIController)worker.AIController).ObjectiveManager.WaitTimer = 0;
        ReportRodAt(worker, rod, target, rod.WorldPosition);
        return (worker, crate, rod);
    }

    private AIObjectiveGoTo StartCrateDelivery(Character worker, Item rod)
    {
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        RunPluginUpdate();
        var cleanup = CleanupObjective(worker);
        Check(cleanup != null, "No cleanup selected.");
        manager.CurrentObjective.TryComplete(Step);
        Check(Property(Property(cleanup, "Job"), "Destination") is Item crate && crate.GetRootInventoryOwner() == worker,
            "The worker did not pick up a crate at contact.");
        RunPluginUpdate();
        manager.CurrentObjective.TryComplete(Step);
        Check(cleanup!.CurrentSubObjective is AIObjectiveGoTo trip && trip.Target == rod,
            "The worker did not start the trip from the crate to the rod.");
        return (AIObjectiveGoTo)cleanup.CurrentSubObjective;
    }

    private Item ChargedDivingGear(Hull hull, bool pressure, float offset)
    {
        var gear = SpawnItem((pressure ? "divingsuit" : "divingmask").ToIdentifier(), offset, hull);
        if (!gear.OwnInventory.AllItems.Any())
        {
            Check(gear.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0, hull), null),
                "Could not charge native gear.");
        }
        return gear;
    }

    private void NativeBreathing(bool pressure)
    {
        var (worker, _, rod) = CrateTrip();
        var gear = ChargedDivingGear(worker.CurrentHull, pressure, 20);
        var target = rod.CurrentHull;
        float oxygen = target.Oxygen, initialPressure = target.LethalPressure;
        try
        {
            var trip = StartCrateDelivery(worker, rod);
            void Hazard()
            {
                if (pressure) { target.LethalPressure = 1; }
                else { target.Oxygen = target.Volume * 0.04f; }
            }
            Hazard();
            trip.TryComplete(Step);
            Check(trip.CurrentSubObjective is AIObjectiveFindDivingGear search &&
                Field(search, "gearTag") is Identifier tag && tag == (pressure ? Tags.HeavyDivingGear : Tags.LightDivingGear),
                "The active travel step did not start the expected native search.");
            Until(() => worker.HasEquippedItem(gear) && trip.CurrentSubObjective == null && !trip.Abandon,
                8, "The worker did not finish equipping native gear.", Hazard);
            Check(worker.CurrentHull != target, "The worker entered the destination before gearing up.");
        }
        finally { target.Oxygen = oxygen; target.LethalPressure = initialPressure; }
    }

    private void NativeGearUnavailable()
    {
        var (worker, _, rod) = CrateTrip();
        var trip = StartCrateDelivery(worker, rod);
        var target = rod.CurrentHull;
        float oxygen = target.Oxygen;
        try
        {
            target.Oxygen = target.Volume * 0.04f;
            trip.TryComplete(Step);
            foreach (var expected in new[] { Tags.LightDivingGear, Tags.HeavyDivingGear })
            {
                trip.Update(Step);
                var search = trip.CurrentSubObjective as AIObjectiveFindDivingGear;
                Check(search != null && Field(search, "gearTag") is Identifier tag && tag == expected,
                    $"Expected a native search for {expected}.");
                search!.TryComplete(Step);
                var get = search.CurrentSubObjective as AIObjectiveGetItem;
                Check(get is { IsFindDivingGearSubObjective: true, AllowToFindDivingGear: false },
                    "Native equipment retrieval can recursively request diving gear.");
                // Make supplies unavailable only to this search. Let the server
                // time out and choose the fallback without forcing abandonment.
                get!.ItemFilter = _ => false;
                for (int i = 0; i < 600 && !search.Abandon; i++) { trip.TryComplete(Step); }
                Check(search.Abandon, $"Native search for {expected} did not give up.");
            }
            Check(trip.Abandon && !trip.GetSubObjectivesRecursive(false).OfType<AIObjectiveFindDivingGear>().Any(),
                "Failed searches restarted the trip.");
        }
        finally { target.Oxygen = oxygen; }
    }

    private void CrateRoomBlocked(bool afterSelection)
    {
        var (worker, crate, rod) = CrateTrip();
        var ai = (HumanAIController)worker.AIController;
        if (afterSelection)
        {
            RunPluginUpdate();
            Check(CleanupObjective(worker) != null, "Missing assignment before the obstruction.");
            ai.UnreachableHulls.Add(rod.CurrentHull);
            ai.ObjectiveManager.CurrentObjective.TryComplete(Step);
        }
        else { ai.UnsafeHulls.Add(rod.CurrentHull); }
        RunPluginUpdate();
        Check(CleanupObjective(worker) == null && crate.ParentInventory == null,
            "The worker committed to a crate despite a known obstruction.");
        ai.UnsafeHulls.Remove(rod.CurrentHull);
        ai.UnreachableHulls.Remove(rod.CurrentHull);
        for (int i = 0; i < 4; i++) { RunPluginUpdate(); }
        Check(CleanupObjective(worker) != null, "Clearing the obstruction did not restore cleanup.");
    }

    private void CrateDeliveryFailure(bool handoff)
    {
        var (worker, crate, rod) = CrateTrip();
        var spare = handoff ? null : SpawnItem(CrateId, 10, worker.CurrentHull);
        var other = handoff ? SpawnCharacter("assistant", 15, compartment: worker.CurrentHull) : null;
        var ai = (HumanAIController)worker.AIController;
        var trip = StartCrateDelivery(worker, rod);
        var first = crate.GetRootInventoryOwner() == worker ? crate : spare;
        var via = Hull.HullList.First(h => h.Submarine == worker.Submarine && h != worker.CurrentHull &&
            h != rod.CurrentHull && Deck(h).Length > 0);
        var path = new SteeringPath();
        path.AddNode(Deck(via)[0]);
        path.AddNode(Deck(rod.CurrentHull)[0]);
        ai.PathSteering.SetPath(path.Nodes.Last().SimPosition, path);
        ai.UnsafeHulls.Add(via);
        for (int i = 0; i < 240 && !trip.Abandon; i++) { trip.TryComplete(Step); }
        Check(trip.Abandon && path.Unreachable, "Native navigation did not reject the unsafe path.");
        RunPluginUpdate();
        ai.ObjectiveManager.CurrentObjective.TryComplete(Step);
        if (other != null) { ReportRodAt(other, rod, rod.CurrentHull, rod.WorldPosition); }
        // The crate is still in the first worker's hands during the first
        // review. Wait for release and another bid, well inside the 12 s exclusion.
        Until(() => CleanupObjective(other ?? worker) != null, 4, "No alternative after a failed delivery.");
        var expected = handoff ? crate : first == crate ? spare : crate;
        Check(expected != null && Property(Property(CleanupObjective(other ?? worker), "Job"), "Destination") == expected,
            "The failed delivery repeated immediately or excluded a different worker or crate.");
    }

    private void SprayerRoomBlocked()
    {
        RemoveDecontaminationSupplies();
        var worker = SpawnCharacter("engineer", -85);
        var subject = SpawnCharacter("assistant", 55);
        HoldPosition(subject);
        var storage = NearbyRoom(room);
        var sprayer = SpawnItem(SprayerId, 0, storage);
        var tank = SpawnItem(DeconsolId, 0, storage);
        Check(sprayer.OwnInventory.TryPutItem(tank, null), "Could not load the sprayer.");
        var ai = (HumanAIController)worker.AIController;
        ai.UnsafeHulls.Add(storage);
        Contaminate(subject, 40);
        SeedPatientKnowledge(worker, subject);
        RunPluginUpdate();
        Check(TreatmentOf(worker) == null, "The worker claimed an unsafe sprayer.");
        ai.UnsafeHulls.Remove(storage);
        for (int i = 0; i < 4; i++) { RunPluginUpdate(); }
        Check(Property(TreatmentOf(worker), "Device") == sprayer, "The accessible sprayer was not reconsidered.");
    }
}
