using System.Collections;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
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
            var stepJob = assignments.GetType().GetMethod("Continue", BindingFlags.Instance | BindingFlags.NonPublic)!;
            if (setup == "fills during cleanup")
            {
                RunPluginUpdate();
                Check(Property(jobs[rod], "Reactor") == reactor && rod.ParentInventory == null,
                    "The reactor was not reserved before pickup.");
                Check(reactor.OwnInventory.TryPutItem(oldRod!, user: null), "Could not fill a reserved reactor.");
            }
            Item expected = setup is "empty" or "spent inside" ? reactor : crate;
            Until(() =>
            {
                // Exercise the real assignment and transfers with controlled travel; vanilla evacuation can preempt the job.
                if (jobs[rod] is { } job && CleanupObjective(engineer) is { } objective &&
                    stepJob.Invoke(assignments, new object[] { job, Timing.TotalTimeUnpaused,
                        (Action<ISpatialEntity>)(target => engineer.TeleportTo(target.WorldPosition + new Vector2(0, 20))),
                        (Action)(() => { }) }) is false)
                {
                    objective.GetType().GetMethod("Cancel", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(objective, null);
                }
                return rod.ParentInventory?.Owner == expected;
            }, 22, $"Cleanup did not use the expected destination for {setup}.");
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
        Hull compartment = onOutpost ? room : GetSubmarineRoom();
        var primary = SpawnCharacter("engineer", -70, compartment: compartment);
        var backup = SpawnCharacter("assistant", 20, compartment: compartment);
        SuspendNativeEvacuation(primary);
        SuspendNativeEvacuation(backup);
        var crate = SpawnItem(CrateId, 65, compartment);
        var rod = SpawnItem(SpentRodId, 65, compartment);
        rod.AddTag(Active);
        Until(() => ReferenceEquals(Assigned(), primary), 2, "The engineer did not get the initial cleanup assignment.");
        Until(() => Count("RodCleanupStarted", primary) == 1, 5, "The first responder did not announce cleanup.");
        if (onOutpost)
        {
            primary.Oxygen = -30;
            Until(() => primary.IsUnconscious && !primary.IsDead, 1, "The first cleanup responder did not lose consciousness.");
        }
        else
        {
            var paralysis = AfflictionPrefab.Prefabs["paralysis".ToIdentifier()];
            primary.CharacterHealth.ApplyAffliction(null, paralysis.Instantiate(paralysis.MaxStrength));
        }
        Until(() => ReferenceEquals(Assigned(), backup) || Count("RodCleanupStarted", backup) == 1, 3,
            "The backup did not take the abandoned cleanup assignment.");
        Until(() => rod.ParentInventory?.Owner == crate, 20, "The backup did not contain the rod.");
        Check(Count("RodCleanupStarted", backup) == 1 && Count("RodCleanupFinished", backup) == 1 &&
            Count("RodCleanupFinished", primary) == 0, "The cleanup start and finish events did not follow the actual transfer.");

        object? Assigned() => Property(((IDictionary)Field(Field(ModUpdate.Target, "cleanup"), "jobs")!)[rod], "Responder");
        int Count(string name, Character npc) => events.Count(entry => entry.GetType().Name == name &&
            Property(entry, "Rod") == rod && Property(entry, "Responder") == npc);
    });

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
