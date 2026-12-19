using System.Collections;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private sealed class RescueTrip(Character npc, AIObjectiveManager manager) : AIObjectiveRescueAll(npc, manager, 1)
    {
        protected override float GetPriority() => 65;
        internal void Seek(Character patient)
        {
            var child = ObjectiveConstructor(patient);
            Objectives[patient] = child;
            AddSubObjective(child);
        }
    }

    private void BlockedRescueStaysBlocked()
    {
        RemoveEmergencyGear();
        var medic = SpawnCharacter("medicaldoctor", 0);
        var ai = (HumanAIController)medic.AIController;
        var manager = ai.ObjectiveManager;
        var route = room.GetConnectedHulls(includingThis: false).Where(h => h.Submarine == outpost)
            .Select(h => ai.PathSteering.PathFinder.FindPath(medic.SimPosition, Submarine.GetRelativeSimPosition(medic, h),
                outpost, startHull: room, endNodeFilter: node => node.Waypoint.CurrentHull == h))
            .First(p => !p.Unreachable && p.Nodes.Select(w => w.CurrentHull).OfType<Hull>().Distinct().Count() >= 3);
        var end = route.Nodes[^1].CurrentHull;
        var patient = SpawnCharacter("assistant", 0, true, end);
        var hazard = route.Nodes.First(p => p.CurrentHull != room && p.CurrentHull != end && p.CurrentHull != null);
        var emitter = SpawnItem("irradiator".ToIdentifier(), 0, hazard.CurrentHull);
        var rescue = new RescueTrip(medic, manager);
        var routine = new AIObjectiveGoTo(medic, medic, manager, repeat: true) { OverridePriority = 20 };
        manager.AddObjective(rescue);
        manager.Objectives.Add(routine);
        manager.SortObjectives();
        rescue.Seek(patient);
        manager.SortObjectives();
        Check(manager.CurrentObjective == rescue, "Missing rescue bid.");
        void Report(string level) => SeedEmitter(medic, emitter, hazard.CurrentHull, outpost, level,
            hazard.WorldPosition - hazard.CurrentHull.WorldPosition);
        Report("Extreme");
        ai.PathSteering.SetPath(route.Nodes[^1].SimPosition, route);
        typeof(IndoorsSteeringManager).GetMethod("GetDiffAndAdvance", InternalInstance)!.Invoke(ai.PathSteering, null);
        var deck = Deck(room);
        for (int step = 0; step < 6; step++)
        {
            medic.TeleportTo(deck[step % 2].WorldPosition);
            RunPluginUpdate();
            manager.SortObjectives();
            Check(manager.CurrentObjective == routine && !rescue.Abandon, "A local step reopened an unsafe rescue route.");
        }
        Report("Low");
        RunPluginUpdate();
        manager.SortObjectives();
        Check(manager.CurrentObjective == rescue, "The safe corridor did not restore rescue.");
    }

    private void BlockedRepairStaysBlocked()
    {
        RemoveEmergencyGear();
        var npc = SpawnCharacter("engineer", 0);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var remote = NearbyRoom(room);
        var box = SpawnItem("junctionbox".ToIdentifier(), 0, remote);
        var local = SpawnItem("junctionbox".ToIdentifier(), 0, room);
        var emitter = SpawnItem("irradiator".ToIdentifier(), 15, remote);
        var unrelated = SpawnCharacter("assistant", 0, true, DistantPlayerRoom());
        var deck = Deck(room);
        Check(deck.Length > 1, "Need two local nodes.");
        npc.TeleportTo(deck[0].WorldPosition);
        var loop = new Repairs(npc, manager);
        manager.AddObjective(loop);
        manager.SortObjectives();
        var unsafeJob = new Repair(npc, box, manager, 55);
        var safeJob = new Repair(npc, local, manager, 35);
        loop.Set(unsafeJob, safeJob);
        manager.SortObjectives();
        Check(loop.CurrentSubObjective == unsafeJob, "The repair was never competitive.");
        SeedEmitter(npc, emitter, remote, outpost, "Extreme");
        manager.SortObjectives();
        var exclusions = (IDictionary)Field(Property(Field(ModUpdate.Target, "tasks"), "Radiation"), "excluded")!;
        object? Exclusion() => exclusions.Keys.Cast<object>().Where(key => Equals(Property(key, "Target"), box))
            .Select(key => exclusions[key]).SingleOrDefault();
        var original = Exclusion();
        Check(original != null && loop.CurrentSubObjective == safeJob, "No unsafe repair exclusion.");
        for (int i = 0; i < 6; i++)
        {
            npc.TeleportTo(deck[i % 2 == 0 ? deck.Length - 1 : 0].WorldPosition);
            SeedPatientKnowledge(npc, unrelated, outpost, i % 2 == 0 ? "High" : "Medium");
            RunPluginUpdate();
            manager.SortObjectives();
            Check(Exclusion() == original && loop.CurrentSubObjective == safeJob,
                "A step or distant report reactivated an unchanged dangerous repair.");
        }
        SeedEmitter(npc, emitter, remote, outpost, "Low");
        RunPluginUpdate();
        manager.SortObjectives();
        Check(Exclusion() == null && loop.CurrentSubObjective == unsafeJob,
            "An actual reduction at the blocking point failed to restore the repair.");
    }

    private void ContinuousWithdrawal()
    {
        var deck = LongDeck();
        var first = deck[0];
        var hull = first.CurrentHull;
        var npc = SpawnCharacter("assistant", first.WorldPosition.X - hull.WorldPosition.X, compartment: hull);
        var patient = SpawnCharacter("assistant", first.WorldPosition.X - hull.WorldPosition.X, true, hull);
        var carrier = SpawnCharacter("assistant", deck[^2].WorldPosition.X - hull.WorldPosition.X, true, hull);
        var rod = SpawnItem(RodId, 0, hull);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Cannot hold test rod.");
        npc.TeleportTo(first.WorldPosition);
        Contaminate(patient, 75);
        SeedPatientKnowledge(npc, patient, hull.Submarine, "High");
        RunPluginUpdate();
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var root = manager.CurrentObjective;
        var trip = root.CurrentSubObjective;
        Check(IsAvoidingThreat(root, "Withdrawal") && !Knows(npc, rod), "Expected a patient-only withdrawal.");
        rod.AddTag(Active);
        ReportRodAt(npc, rod, hull, deck[^2].WorldPosition);
        RunPluginUpdate();
        Check(Knows(npc, rod) && NodeLevel(PersonalField(npc), first) > 4,
            "The second source did not contribute.");
        Check(manager.CurrentObjective == root && root.CurrentSubObjective == trip && !trip.Abandon,
            "Adding a weak rod contribution replaced an improving retreat.");
        rod.RemoveTag(Active);
        RunPluginUpdate();
        Check(!Knows(npc, rod) && manager.CurrentObjective == root && root.CurrentSubObjective == trip,
            "Removing one emitter interrupted withdrawal from another.");
    }

    private void TemporaryStorage() => CaptureRodEvents(events =>
    {
        var deck = LongDeck();
        var hull = deck[0].CurrentHull;
        float x = deck[1].WorldPosition.X - hull.WorldPosition.X;
        var engineer = SpawnCharacter("engineer", x, compartment: hull);
        var resident = SpawnCharacter("assistant", x + 50, compartment: hull);
        engineer.GodMode = resident.GodMode = true;
        HoldPosition(resident);
        SuspendNativeEvacuation(engineer);
        ((HumanAIController)engineer.AIController).ObjectiveManager.WaitTimer = 0;
        var card = SpawnItem("idcard".ToIdentifier(), x, hull);
        Check(engineer.Inventory.TryPutItem(card, engineer, card.AllowedSlots), "Missing crew ID card.");
        var tongs = SpawnItem(TongsId, x, hull);
        Check(engineer.Inventory.TryPutItem(tongs, engineer, Hands), "Could not equip tongs.");
        var rod = SpawnItem(SpentRodId, x, hull);
        int Finished() => events.Count(entry => entry.GetType().Name == "RodCleanupFinished" && Property(entry, "Rod") == rod);
        var original = rod.WorldPosition;
        Until(() => rod.GetRootInventoryOwner() == engineer, 6, "The uncontained source was not picked up.");
        Until(() => rod.ParentInventory == null && Vector2.Distance(original, rod.WorldPosition) > 150,
            30, "The worker never reached a better drop site.");
        Advance(2);
        Check(rod.ParentInventory == null && rod.HasTag(Active) && Knows(engineer, rod) && Finished() == 0,
            "Relocation cleared the hazard or immediately repeated pickup.");
        var field = PersonalField(engineer);
        Check(NodeLevel(field, deck[1]) < 0.75 * 4 * Math.Sqrt(0.5 / 3),
            "The drop did not actually reduce the source exposure near the resident.");
        var crate = SpawnItem(CrateId, rod.WorldPosition.X - rod.CurrentHull.WorldPosition.X, rod.CurrentHull);
        Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding) && Finished() == 1,
            18, "Real containment did not supersede temporary storage.");
    });

    private void ArmoryOutsideShortlist()
    {
        var hull = GetSubmarineRoom();
        var shelf = Item.ItemList.First(i => i.Submarine == hull.Submarine &&
            i.Prefab.Identifier == "coilgunammoshelf".ToIdentifier() && i.CurrentHull?.RoomName == "roomname.armory");
        var workers = Enumerable.Range(0, 4).Select(i => SpawnCharacter(i == 3 ? "securityofficer" : "assistant",
            15 * i, compartment: hull)).ToArray();
        var crate = SpawnItem(CrateId, 0, shelf.CurrentHull);
        Check(shelf.OwnInventory.TryPutItem(crate, null), "Could not stock the armory.");
        // Avoid advancing a simulation frame between the controlled reachability state and scheduling.
        var rod = new Item(ItemPrefab.Prefabs[SpentRodId], hull.Position, hull.Submarine);
        items.Add(rod);
        foreach (var worker in workers)
        {
            var ai = (HumanAIController)worker.AIController;
            if (worker != workers[^1]) { ai.UnreachableHulls.Add(shelf.CurrentHull); }
            ReportRodAt(worker, rod, hull, rod.WorldPosition);
        }
        RunPluginUpdate();
        var jobs = (IDictionary)Field(Field(ModUpdate.Target, "cleanup"), "jobs")!;
        var job = jobs[rod];
        Check(Property(job, "Responder") == workers[^1] && Property(job, "Destination") == crate,
            "An inaccessible shelf for three workers prevented the fourth worker from containing the rod.");
    }

    private void ArmoryCrate(bool remote)
    {
        var sub = Submarine.MainSub;
        var shelf = Item.ItemList.First(i => i.Submarine == sub && i.Prefab.Identifier == "coilgunammoshelf".ToIdentifier()
            && i.CurrentHull?.RoomName == "roomname.armory");
        var reactor = Item.ItemList.First(i => i.Submarine == sub && i.GetComponent<Reactor>() != null);
        var engineRoom = reactor.CurrentHull;
        var armory = shelf.CurrentHull;
        var start = remote ? Hull.HullList.First(h => h.Submarine == sub && h.RoomName == "roomname.medbay") : armory;
        var engineer = SpawnCharacter("engineer", remote ? 0 : shelf.WorldPosition.X - armory.WorldPosition.X, compartment: start);
        engineer.GodMode = true;
        SuspendNativeEvacuation(engineer);
        ((HumanAIController)engineer.AIController).ObjectiveManager.WaitTimer = 0;
        var card = SpawnItem("idcard".ToIdentifier(), 0, start);
        Check(engineer.Inventory.TryPutItem(card, engineer, card.AllowedSlots), "Missing crew ID card.");
        var crate = SpawnItem(CrateId, 0, armory);
        var rod = SpawnItem(RodId, 0, engineRoom);
        float prior = reactor.Condition;
        try
        {
            Check(shelf.OwnInventory.TryPutItem(crate, null), "Dugong ammo shelf refused the fuel rod crate.");
            if (remote)
            {
                var spare = SpawnItem(RodId, 0, armory);
                Check(crate.OwnInventory.TryPutItem(spare, null), "Could not stow the spare.");
                HoldPosition(engineer);
                Advance(1.25f); // ER has now applied its storage state to the crate.
                ((HumanAIController)engineer.AIController).ObjectiveManager.ClearForcedOrder();
            }
            reactor.Condition = reactor.MaxCondition * 0.6f;
            rod.AddTag(Active);
            // Isolate the crate trip from recurring reactor fires after checking the fire gate.
            var fire = new FireSource(RoomCenter(engineRoom), engineRoom)
                { DamagesCharacters = false, DamagesItems = false };
            ReportRodAt(engineer, rod, engineRoom, rod.WorldPosition);
            RunPluginUpdate();
            Check(CleanupObjective(engineer) == null && !fire.Removed, "Cleanup ignored a live fire.");
            Extinguish();
            void Extinguish()
            {
                foreach (var flame in engineRoom.FireSources.ToArray()) { flame.Remove(); }
            }
            Until(() => CleanupObjective(engineer) != null || crate.GetRootInventoryOwner() == engineer, 3,
                $"No crate assignment (crate room {crate.CurrentHull?.ID}, shelf {armory.ID}, interactable {crate.IsInteractable(engineer)}).", Extinguish);
            Until(() => crate.GetRootInventoryOwner() == engineer, remote ? 15 : 5, "The worker did not retrieve the crate from the ammo shelf.", Extinguish);
            Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 45,
                "The armory crate did not reach and shield the rod.", Extinguish);
        }
        finally { reactor.Condition = prior; }
    }
}
