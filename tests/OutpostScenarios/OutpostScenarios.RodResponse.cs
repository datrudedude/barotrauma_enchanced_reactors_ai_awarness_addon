using System.Collections;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private void FloorRodWitness(bool onOutpost)
    {
        Hull sourceRoom = onOutpost ? room : GetSubmarineRoom();
        Hull remoteRoom = Hull.HullList.Where(hull => hull.Submarine == sourceRoom.Submarine &&
                hull.WaterPercentage < 5 && hull.WorldRect.Width >= 100)
            .OrderByDescending(hull => Vector2.DistanceSquared(hull.WorldPosition, sourceRoom.WorldPosition)).First();
        var remote = SpawnCharacter("engineer", 0, compartment: remoteRoom);
        var wrongChannel = onOutpost ? null : SpawnCharacter("assistant", 25, compartment: remoteRoom);
        HoldPosition(remote);
        if (wrongChannel != null) { HoldPosition(wrongChannel); }
        var rod = SpawnItem(SpentRodId, 0, sourceRoom);
        rod.AddTag(Active);
        Advance(0.6f);
        Check(!Knows(remote, rod) && CleanupObjective(remote) == null,
            "A distant engineer knew about the floor rod before anyone witnessed it.");
        var witness = SpawnCharacter("assistant", -35, compartment: sourceRoom);
        HoldPosition(witness);
        Until(() => Knows(witness, rod), 2, "The witness needed a counter to recognize the visible rod.");
        if (onOutpost)
        {
            Check(Knows(remote, rod), "The witness did not warn the distant outpost resident.");
            return;
        }

        Check(ChatMessage.GetGarbleAmount(remote, witness, ChatMessage.SpeakRange, obstructionMultiplier: 3) >= 1,
            "The remote crew member was within local chat range.");
        Check(!Knows(remote, rod), "The floor report reached a distant crewmate without a radio.");
        rod.Remove();
        EquipRadio(witness, sourceRoom, 21);
        EquipRadio(remote, remoteRoom, 21);
        EquipRadio(wrongChannel!, remoteRoom, 22);
        var nextRod = SpawnItem(SpentRodId, 0, sourceRoom);
        nextRod.AddTag(Active);
        Until(() => Knows(remote, nextRod), 2, "The visual witness's report did not cross the matching radio channel.");
        Check(!Knows(wrongChannel!, nextRod), "The rod report reached a different radio channel.");
    }

    private void HiddenRodWitness()
    {
        Hull compartment = GetSubmarineRoom();
        var carrier = SpawnCharacter("assistant", 0, player: true, compartment: compartment);
        var witness = SpawnCharacter("assistant", 35, compartment: compartment);
        HoldPosition(witness);
        var locker = SpawnItem("mediumsteelcabinet".ToIdentifier(), -25, compartment);
        var rod = SpawnItem(RodId, -25, compartment);
        Check(locker.OwnInventory.TryPutItem(rod, user: null), "Could not hide the active rod in an unshielded cabinet.");
        rod.AddTag(Active);
        Advance(0.75f);
        Check(!Knows(witness, rod), "The witness saw the rod through the cabinet.");
        var counter = CarryCounter(carrier);
        Until(() => IsDetecting(counter), 2, "The counter did not activate before the pulse.");
        // Seed the native Geiger pulse so the fixture does not damage the submarine with an active reactor effect.
        var pulse = AfflictionPrefab.Prefabs["radiationsoundmedium".ToIdentifier()].Effects
            .SelectMany(effect => effect.StatusEffects).Single(effect => effect.Duration == 0.6f);
        StatusEffect.DurationList.Add(new DurationListElement(pulse, carrier, new[] { carrier }, pulse.Duration, null));
        Until(() => Knows(witness, rod), 2, "The ER Geiger pulse did not identify the hidden rod.");
        var record = KnowledgeOf(witness, rod);
        rod.Drop(null);
        Advance(0.5f);
        Check(rod.ParentInventory == null && ReferenceEquals(record, KnowledgeOf(witness, rod)),
            "Seeing a rod that had been detected by a counter replaced its knowledge record.");
        var known = (IDictionary)Field(((IDictionary)Field(RadiationResponse, "listeners")!)[witness], "Known")!;
        Check(known.Keys.Cast<object>().Count(key => Property(key, "Entity") == rod) == 1,
            "The two means of detection created duplicate rod records.");
        counter.Remove();
        var remoteRoom = Hull.HullList.Where(hull => hull.Submarine == compartment.Submarine && hull.WaterPercentage < 5)
            .OrderByDescending(hull => Vector2.DistanceSquared(hull.WorldPosition, compartment.WorldPosition)).First();
        var remoteLocker = SpawnItem("mediumsteelcabinet".ToIdentifier(), 0, remoteRoom);
        Check(remoteLocker.OwnInventory.TryPutItem(rod, user: null), "Could not conceal the rod in a different room.");
        Advance(1.5f);
        Check(KnownRoom(witness, rod) == compartment, "A source that moved out of sight updated the witness's memory.");
        var crate = SpawnItem(CrateId, 0, remoteRoom);
        Check(crate.OwnInventory.TryPutItem(rod, user: null) && crate.HasTag(Shielding), "Could not shield the moved rod.");
        Until(() => !Knows(witness, rod), 2, "Shielding the rod did not end the response.");
    }

    private void PassengerRodResponse()
    {
        Hull compartment = GetSubmarineRoom();
        var passenger = SpawnCharacter("engineer", 0, compartment: compartment);
        passenger.TeamID = CharacterTeamType.FriendlyNPC;
        passenger.IsEscorted = true;
        var idle = ((HumanAIController)passenger.AIController).ObjectiveManager.GetObjective<AIObjectiveIdle>();
        idle.Behavior = AIObjectiveIdle.BehaviorType.StayInHull;
        idle.TargetHull = compartment;
        var crate = SpawnItem(CrateId, 85, compartment);
        var rod = SpawnItem(SpentRodId, 20, compartment);
        rod.AddTag(Active);
        Until(() => Knows(passenger, rod) && RodAvoidance(passenger) != null, 2,
            "The passenger stayed in the assigned room after seeing the rod.");
        Check(CleanupObjective(passenger) == null, "An eligible passenger was assigned the cleanup.");
        Check(rod.ParentInventory == null && rod.DontCleanUp, "Vanilla tidying could take the exposed rod before the crew response.");
        var crew = SpawnCharacter("assistant", -35, compartment: compartment);
        Until(() => CleanupObjective(crew) != null || rod.ParentInventory?.Owner == crate, 4,
            "The available crew member did not take over cleanup.");
        Check(CleanupObjective(passenger) == null, "The passenger took the cleanup job from the crew member.");
    }

    private void ReactorCleanup(string setup)
    {
        Hull compartment = GetSubmarineRoom();
        var installedReactors = Item.ItemList.Where(item => item.Submarine == compartment.Submarine &&
            !item.NonInteractable && item.GetComponent<Reactor>() != null).ToArray();
        foreach (var installed in installedReactors) { installed.NonInteractable = true; }
        try
        {
            var engineer = SpawnCharacter("engineer", 0, compartment: compartment);
            engineer.GodMode = true;
            var reactor = SpawnItem("reactor1".ToIdentifier(), 65, compartment);
            var crate = SpawnItem(CrateId, -65, compartment);
            var tongs = SpawnItem(TongsId, 0, compartment);
            Check(engineer.Inventory.TryPutItem(tongs, engineer, Hands), "Could not equip cleanup tongs.");
            Item? oldRod = null;
            if (setup is "spent inside" or "fuel inside")
            {
                oldRod = SpawnItem(setup == "spent inside" ? SpentRodId : RodId, 65, compartment);
                Check(reactor.OwnInventory.TryPutItem(oldRod, user: null), "Could not fill the reactor fixture.");
            }
            if (setup == "fills during cleanup")
            {
                oldRod = SpawnItem(RodId, -65, compartment);
                Check(crate.OwnInventory.TryPutItem(oldRod, user: null), "Could not stage the spare fuel in the shielded crate.");
                engineer.TeleportTo(RoomCenter(compartment) + new Vector2(-155, 0));
            }
            if (setup == "damaged") { reactor.Condition = reactor.MaxCondition * 0.4f; }
            var rod = SpawnItem(setup == "spent outside" ? SpentRodId : RodId, 20, compartment);
            rod.AddTag(Active);
            var assignments = Field(ModUpdate.Target, "cleanup")!;
            var jobs = (IDictionary)Field(assignments, "jobs")!;
            RunPluginUpdate();
            if (setup == "fills during cleanup")
            {
                var job = jobs[rod];
                Check(Property(job, "Reactor") == reactor && rod.ParentInventory == null,
                    "The reactor was not reserved before pickup.");
                Check(reactor.OwnInventory.TryPutItem(oldRod!, user: null), "Could not fill a reserved reactor.");
                var stepJob = assignments.GetType().GetMethod("Continue", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Check(stepJob.Invoke(assignments, new object[] { job!, Timing.TotalTimeUnpaused,
                        (Action<ISpatialEntity>)(_ => { }), (Action)(() => { }) }) is false &&
                    Property(job, "FailedDestination") == reactor,
                    "The reserved job did not reject the now-occupied reactor.");
                var objective = CleanupObjective(engineer)!;
                objective.GetType().GetMethod("Cancel", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(objective, null);
                RunPluginUpdate();
            }
            Item expected = setup is "empty" or "spent inside" ? reactor : crate;
            // Check the reserved route before vanilla travel or evacuation can change the scene.
            Check(Field(jobs[rod], "destination") == expected, $"Cleanup did not reserve the expected destination for {setup}.");
            Check(oldRod == null || oldRod.ParentInventory?.Owner == reactor, "Cleanup removed the rod already in the reactor.");
        }
        finally
        {
            foreach (var installed in installedReactors) { installed.NonInteractable = false; }
        }
    }

    private void RodReports(bool onOutpost) => CaptureRodEvents(events =>
    {
        Hull compartment = onOutpost ? room : GetSubmarineRoom();
        var carrier = SpawnCharacter("captain", -20, player: true, compartment: compartment);
        var witness = SpawnCharacter("assistant", 20, compartment: compartment);
        HoldPosition(witness);
        var tongs = SpawnItem(TongsId, -20, compartment);
        var rod = SpawnItem(RodId, -20, compartment);
        Check(carrier.Inventory.TryPutItem(tongs, carrier, Hands) && tongs.OwnInventory.TryPutItem(rod, carrier),
            "Could not arrange the exposed rod in the carrier's tongs.");
        rod.AddTag(Active);
        Until(() => onOutpost ? events.Any(entry => entry.GetType().Name == "ThreatWitnessed") : Sightings() == 1,
            2, "No warning followed the carried rod sighting.");
        Advance(1);
        Check(Sightings() == (onOutpost ? 0 : 1), "The carried rod repeated its report or duplicated the outpost warning.");
        rod.Drop(carrier);
        Until(() => Sightings() == (onOutpost ? 1 : 2), 2, "No new report followed the dropped rod.");
        Advance(1);
        Check(Sightings() == (onOutpost ? 1 : 2), "The floor report repeated on the same rod.");

        int Sightings() => events.Count(entry => entry.GetType().Name == "RodSighted" &&
            Property(Property(entry, "Source"), "Rod") == rod);
    });

    private void CleanupHandoff(bool onOutpost) => CaptureRodEvents(events =>
    {
        if (onOutpost) { RemoveEmergencyGear(); }
        Hull compartment = onOutpost ? room : GetSubmarineRoom();
        float edge = Math.Min(185, compartment.WorldRect.Width / 2f - 35);
        var primary = SpawnCharacter("engineer", -edge, compartment: compartment);
        var backup = SpawnCharacter("assistant", edge - 55, compartment: compartment);
        backup.GodMode = true;
        Vector2 primaryStart = RoomCenter(compartment) - new Vector2(edge, 0);
        SuspendNativeEvacuation(primary);
        SuspendNativeEvacuation(backup);
        var crate = SpawnItem(CrateId, edge - 30, compartment);
        var rod = SpawnItem(SpentRodId, edge, compartment);
        rod.AddTag(Active);
        Until(() => ReferenceEquals(Assigned(), primary), 2, "The engineer did not get the initial cleanup assignment.");
        Until(() =>
        {
            primary.TeleportTo(primaryStart);
            return Count("RodCleanupStarted", primary) == 1;
        }, 5, "The first responder did not announce cleanup.");
        Check(rod.ParentInventory == null, "The first responder already reached the rod before the handoff.");
        if (onOutpost)
        {
            primary.Oxygen = -30;
        }
        else
        {
            var paralysis = AfflictionPrefab.Prefabs["paralysis".ToIdentifier()];
            primary.CharacterHealth.ApplyAffliction(null, paralysis.Instantiate(paralysis.MaxStrength));
        }
        Until(() =>
        {
            // Keep travel out of the transition. The simulation can take several updates to apply the impairment.
            primary.TeleportTo(primaryStart);
            return onOutpost ? primary.IsUnconscious && !primary.IsDead : primary.CharacterHealth.IsParalyzed;
        }, 1, "The first cleanup responder did not become incapacitated.");
        backup.TeleportTo(RoomCenter(compartment) + new Vector2(edge - 55, 0));
        Until(() => ReferenceEquals(Assigned(), backup) || Count("RodCleanupStarted", backup) == 1, 3,
            "The backup did not take the abandoned cleanup assignment.");
        Until(() => rod.ParentInventory?.Owner == crate && Count("RodCleanupFinished", backup) == 1,
            20, "The backup did not contain the rod and finish the assignment.");
        Check(Count("RodCleanupStarted", backup) == 1 && Count("RodCleanupFinished", backup) == 1 &&
            Count("RodCleanupFinished", primary) == 0, "The cleanup start and finish events did not follow the actual transfer.");

        object? Assigned() => Property(((IDictionary)Field(Field(ModUpdate.Target, "cleanup"), "jobs")!)[rod], "Responder");
        int Count(string name, Character npc) => events.Count(entry => entry.GetType().Name == name &&
            Property(entry, "Rod") == rod && Property(entry, "Responder") == npc);
    });

    private void CrewUsesCrate(bool onShelf, bool closeTimesOut = false) => CaptureRodEvents(events =>
    {
        Hull compartment = GetSubmarineRoom();
        var engineer = SpawnCharacter("engineer", 0, compartment: compartment);
        engineer.GodMode = true;
        var manager = ((HumanAIController)engineer.AIController).ObjectiveManager;
        var routine = new AIObjectiveGoTo(engineer, engineer, manager, repeat: true)
        {
            OverridePriority = AIObjectiveManager.HighestOrderPriority
        };
        manager.AddObjective(routine);
        var tongs = SpawnItem(TongsId, 0, compartment);
        Check(engineer.Inventory.TryPutItem(tongs, engineer, Hands), "Could not equip cleanup tongs.");
        var crate = SpawnItem(CrateId, 35, compartment);
        if (onShelf)
        {
            var shelf = SpawnItem("fuelrodcrateshelf".ToIdentifier(), 35, compartment);
            Check(shelf.OwnInventory.TryPutItem(crate, user: null), "Could not stow the test crate.");
        }
        var controller = crate.GetComponent<Controller>();
        var container = crate.GetComponent<ItemContainer>();
        var rod = SpawnItem(SpentRodId, -35, compartment);
        rod.Condition = 0;
        SuspendNativeEvacuation(engineer);
        Check(rod.HasTag(Active), "The depleted fixture rod did not emit radiation.");
        Until(() => controller.User == engineer && !container.Locked, 12, "The engineer did not open the crate.");
        Check(rod.GetRootInventoryOwner() == engineer, "The engineer opened the crate before collecting the rod.");
        Until(() => rod.ParentInventory?.Owner == crate, 3, "The engineer did not load the crate.");
        Check(!engineer.IsAnySelectedItem(crate) && Finishes() == 0,
            "The NPC kept the crate selected or reported completion before closing it.");
        if (closeTimesOut)
        {
            // Keep the crate open while the job's clock advances past the close deadline.
            var cleanup = Field(ModUpdate.Target, "cleanup")!;
            var job = ((IDictionary)Field(cleanup, "jobs")!)[rod]!;
            var stepJob = cleanup.GetType().GetMethod("Continue", BindingFlags.Instance | BindingFlags.NonPublic)!;
            Check(!container.Locked && stepJob.Invoke(cleanup, new object[] { job, Timing.TotalTimeUnpaused + 2.1,
                    (Action<ISpatialEntity>)(_ => { }), (Action)(() => { }) }) is false &&
                Property(job, "FailedDestination") == crate, "The open crate outlived the close deadline.");
            var objective = CleanupObjective(engineer)!;
            objective.GetType().GetMethod("Cancel", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(objective, null);
            Advance(1);
            Check(CleanupObjective(engineer) == null && rod.ParentInventory?.Owner == crate && Finishes() == 0,
                "The failed job disturbed the rod or reported completion.");
        }
        else
        {
            Until(() => container.Locked && crate.HasTag(Shielding) && Finishes() == 1, 3,
                "The engineer did not leave the rod in a closed, shielded crate.");
        }
        Until(() => manager.CurrentObjective == routine, 3, "The engineer did not resume routine work.");
        Check(controller.User == null && Finishes() == (closeTimesOut ? 0 : 1), "The cleanup did not release the crate cleanly.");

        int Finishes() => events.Count(entry => entry.GetType().Name == "RodCleanupFinished" && Property(entry, "Rod") == rod);
    });

    private void CrewRetriesCrate()
    {
        Hull compartment = GetSubmarineRoom();
        var engineer = SpawnCharacter("engineer", 0, compartment: compartment);
        engineer.GodMode = true;
        var manager = ((HumanAIController)engineer.AIController).ObjectiveManager;
        manager.AddObjective(new AIObjectiveGoTo(engineer, engineer, manager, repeat: true)
        {
            OverridePriority = AIObjectiveManager.HighestOrderPriority
        });
        var player = SpawnCharacter("captain", 20, player: true, compartment: compartment);
        var first = SpawnItem(CrateId, 20, compartment);
        var second = SpawnItem(CrateId, 90, compartment);
        var rod = SpawnItem(SpentRodId, 10, compartment);
        var cleanup = Field(ModUpdate.Target, "cleanup")!;
        var jobs = (IDictionary)Field(cleanup, "jobs")!;
        RunPluginUpdate();
        var job = jobs[rod];
        Check(Field(job, "destination") == first && rod.ParentInventory == null, "The test did not reserve the first crate before pickup.");
        var controller = first.GetComponent<Controller>();
        Check(controller.Select(player), "The player could not occupy the reserved crate.");
        player.SelectedItem = first;
        Until(() => Field(jobs[rod], "destination") == second, 4, "Cleanup did not switch to the next crate.");
        Check(((IDictionary)Field(cleanup, "failedDestinations")!).Contains((rod, first)),
            "The failed crate was not put on cooldown.");
        Check(controller.User == player && player.IsAnySelectedItem(first), "Cleanup interrupted the player using the first crate.");
        player.SelectedItem = null;
        Until(() => rod.ParentInventory?.Owner == second && second.GetComponent<ItemContainer>().Locked &&
            second.HasTag(Shielding), 10, "Cleanup did not finish with the alternate crate.");
    }

    private void FirefighterHandoff(bool onOutpost)
    {
        Hull compartment = onOutpost ? room : GetSubmarineRoom();
        var primary = SpawnCharacter("engineer", -35, compartment: compartment);
        var backup = SpawnCharacter("assistant", 35, compartment: compartment);
        var cuffs = onOutpost ? null : SpawnItem("handcuffs".ToIdentifier(), -35, compartment);
        foreach (var npc in new[] { primary, backup })
        {
            var suit = SpawnItem(SuitId, 0, compartment);
            if (!suit.OwnInventory.AllItems.Any())
            {
                Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0, compartment), user: null),
                    "Could not fill the firefighter's suit.");
            }
            Check(npc.Inventory.TryPutItem(suit, npc, new[] { InvSlotType.OuterClothes }), "Could not equip the firefighter.");
        }
        var rod = SpawnItem(SpentRodId, 0, compartment);
        rod.AddTag(Active);
        var fire = new FireSource(RoomCenter(compartment), compartment) { DamagesCharacters = false, DamagesItems = false };
        RunPluginUpdate();
        Until(() => HasPreferred(primary), 2, "The engineer did not get the preferred firefighting assignment.");
        if (onOutpost) { primary.Kill(CauseOfDeathType.Drowning, null, log: false); }
        else
        {
            Check(primary.Inventory.TryPutItem(cuffs!, primary, Hands), "Could not cuff the first firefighter.");
            Until(() => primary.IsHandcuffed, 1, "The firefighter fixture was not handcuffed.");
        }
        Until(() => HasPreferred(backup) && !HasPreferred(primary), 3, "Preferred firefighting did not pass to the backup.");
        backup.Kill(CauseOfDeathType.Drowning, null, log: false);
        Until(() => !HasPreferred(backup), 2, "The preferred firefighting assignment survived without an available responder.");
        fire.Remove();

        static bool HasPreferred(Character npc) => npc.AIController is HumanAIController ai &&
            ai.ObjectiveManager.Objectives.Any(goal => !goal.Abandon && !goal.IsCompleted &&
                goal.Identifier == "enhancedreactorai.preferredfirefighter".ToIdentifier());
    }

    private void CaptureRodEvents(Action<List<object>> test)
    {
        var events = Field(RadiationResponse, "events")!;
        var raised = events.GetType().GetEvent("Raised", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var captured = new List<object>();
        var listener = typeof(List<object>).GetMethod(nameof(List<object>.Add))!
            .CreateDelegate(raised.EventHandlerType!, captured);
        raised.GetAddMethod(nonPublic: true)!.Invoke(events, new[] { listener });
        try { test(captured); }
        finally { raised.GetRemoveMethod(nonPublic: true)!.Invoke(events, new[] { listener }); }
    }

    private static void SuspendNativeEvacuation(Character npc)
    {
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        foreach (var safety in manager.Objectives.OfType<AIObjectiveFindSafety>())
        {
            safety.Abandon = true;
        }
    }
}
