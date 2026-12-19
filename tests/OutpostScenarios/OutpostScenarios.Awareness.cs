using Barotrauma;
using Barotrauma.Items.Components;

internal sealed partial class OutpostScenarios
{
    // Sample the addon without ER pulses, native affliction decay or movement between exact boundaries.
    private void ExposureTicks(int count)
    {
        for (int i = 0; i < count; i++)
        {
            Timing.TotalTimeUnpaused += 0.25;
            foreach (var hook in postUpdate) { hook(0.25f); }
        }
    }

    private Hull DistantPlayerRoom() => Hull.HullList.First(hull => hull.Submarine == outpost &&
        hull.WaterPercentage < 5 && hull.WorldRect.Width > 130 &&
        Microsoft.Xna.Framework.Vector2.Distance(RoomCenter(hull), RoomCenter(room)) > 1000);

    private void PlayerSymptoms(bool expired)
    {
        var npc = SpawnCharacter("assistant", -160);
        HoldPosition(npc);
        var player = SpawnCharacter("captain", 60, player: true);
        var source = SpawnItem("fulgurium".ToIdentifier(), 65);
        var illness = AfflictionPrefab.Prefabs[RadiationSickness];
        // Spawning fulgurium advances the game one frame and applies a small ER dose.
        player.CharacterHealth.RemoveAllAfflictions();
        ExposureTicks(1);
        player.CharacterHealth.ApplyAffliction(null, illness.Instantiate(60));
        ExposureTicks(1);
        Check(!Knows(npc, source), "Exactly 30% sickness disclosed the player's source.");
        var origin = player.WorldPosition;
        player.TeleportTo(RoomCenter(DistantPlayerRoom()));
        player.CharacterHealth.ApplyAffliction(null, illness.Instantiate(12));
        ExposureTicks(expired ? 81 : 4);
        Check(!Knows(npc, source), "Hidden sickness disclosed a source.");
        player.TeleportTo(origin);
        ExposureTicks(1);
        Check(Knows(npc, source) == !expired, "Incorrect player symptom window across a visibility gap.");
        Check(!Knows(npc, player), "Sickness alone identified the player as contaminated.");
    }

    private void PlayerContactBoundary()
    {
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var player = SpawnCharacter("captain", 60, player: true);
        player.Oxygen = -40;
        Until(() => player.IsUnconscious, 1, "Player did not lose consciousness.");
        var rod = ConcealedTestRod(room);
        rod.RemoveTag(Active);
        ExposureTicks(1);
        rod.AddTag(Active);
        rod.Drop(null);
        ExposureTicks(1);
        Contaminate(player, 10);
        ExposureTicks(11);
        Check(Knows(npc, rod) && !Knows(npc, player), "The player was recognized before three seconds.");
        ExposureTicks(1);
        Check(KnownLevel(npc, player) == "Low", "A visible unconscious player was ignored at three seconds.");
    }

    private void PlayerContactBreak()
    {
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var player = SpawnCharacter("captain", 60, player: true);
        var rod = ConcealedTestRod(room);
        rod.Drop(null);
        ExposureTicks(1);
        Contaminate(player, 10);
        ExposureTicks(8);
        var origin = npc.WorldPosition;
        npc.TeleportTo(RoomCenter(DistantPlayerRoom()));
        Contaminate(player, 2);
        ExposureTicks(5);
        Check(!Knows(npc, player), "Lost sight did not interrupt player exposure.");
        npc.TeleportTo(origin);
        ExposureTicks(14);
        Check(Knows(npc, rod) && !Knows(npc, player), "A hidden dose was attributed after returning.");
        Contaminate(player, 1);
        ExposureTicks(1);
        Check(Knows(npc, player), "Visible growth during a new contact was missed.");
    }

    private void PlayerLastSighting()
    {
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var player = SpawnCharacter("captain", 60, player: true);
        var rod = ConcealedTestRod(room);
        ExposureTicks(1);
        Contaminate(player, 12);
        ExposureTicks(12);
        Check(!Knows(npc, player) && !Knows(npc, rod), "Unknown rod revealed a patient.");
        var distant = DistantPlayerRoom();
        player.TeleportTo(RoomCenter(distant));
        Contaminate(player, 65);
        Advance(0.5f);
        Check(player.CurrentHull == distant, "Player did not leave the room.");
        rod.Drop(null);
        Until(() => Knows(npc, player), 2, "Late discovery did not explain a witnessed dose.");
        Check(KnownRoom(npc, player) == room && KnownLevel(npc, player) == "Low",
            "A late report leaked the hidden position or dose.");
        var record = KnowledgeOf(npc, player);
        Check(Field(Field(record, "Threat"), "AwaitingSighting") is true,
            "A historical sighting allowed a route to the hidden player.");
        npc.TeleportTo(RoomCenter(distant));
        // The player can fall into the hull below the teleport point while the witness approaches.
        bool Updated() => player.CurrentHull != null && player.CurrentHull != room &&
            KnownRoom(npc, player) == player.CurrentHull && KnownLevel(npc, player) == "High";
        Until(Updated, 2, null);
        Check(Updated(), $"Seeing the player again did not update the observation. Room {KnownRoom(npc, player)?.ID}, " +
            $"expected {player.CurrentHull?.ID}, level {KnownLevel(npc, player)}, visible {npc.CanSeeTarget(player)}.");
        Check(ReferenceEquals(record, KnowledgeOf(npc, player)), "A new sighting replaced the patient record.");
        Check(Field(Field(record, "Threat"), "AwaitingSighting") is false,
            "The new sighting did not release the patient for treatment.");
    }

    private void PlayerContactTreatment(bool crew)
    {
        RemoveDecontaminationSupplies();
        var worker = SpawnCharacter("engineer", -75);
        var witness = SpawnCharacter("assistant", -40);
        HoldPosition(worker);
        HoldPosition(witness);
        var player = SpawnCharacter("captain", 50, player: true);
        if (crew) { worker.TeamID = player.TeamID; }
        EquipProtection(worker);
        var device = SpawnItem(SprayerId, -70);
        var tank = SpawnItem(DeconsolId, -70);
        Check(device.OwnInventory.TryPutItem(tank, worker) && worker.Inventory.TryPutItem(device, worker, Hands),
            "Could not prepare spray equipment.");
        var source = SpawnItem("fulgurium".ToIdentifier(), 60);
        player.CharacterHealth.RemoveAllAfflictions();
        ExposureTicks(1);
        player.CharacterHealth.ApplyAffliction(null, AfflictionPrefab.Prefabs[RadiationSickness].Instantiate(65));
        Contaminate(player, 9);
        ExposureTicks(11);
        Check(Knows(worker, source) && !Knows(worker, player), "Premature player recognition.");
        ExposureTicks(2);
        Check(!Knows(worker, player), "Trace exposure was published.");
        Contaminate(player, 1);
        ExposureTicks(1);
        Check(KnownLevel(worker, player) == "Low" && Knows(witness, player), "Missing player contamination report.");
        source.Remove();
        player.CharacterHealth.ReduceAfflictionOnAllLimbs(RadiationSickness, 1000);
        ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder();
        if (!crew)
        {
            Advance(3);
            Check(TreatmentOf(worker) == null && tank.Condition == tank.MaxCondition, "Visitor treated as crew.");
            return;
        }
        Until(() => Property(TreatmentOf(worker), "Target") == player, 5, "No spray job for observed player.");
        Until(() => ContaminationOf(player) <= 0 && !Knows(worker, player) && !Knows(witness, player), 20,
            "Spray did not clear the observed player.");
        Check(tank.Condition < tank.MaxCondition, "The treatment did not consume spray.");
        Contaminate(player, 12);
        ExposureTicks(2);
        Check(!Knows(worker, player), "The old cause was reused after treatment.");
    }

    private void ExposureBoundary(string band)
    {
        // SpawnItem advances a native frame that can sample contact before the first controlled tick.
        var npc = SpawnCharacter("assistant", 0, compartment: DistantPlayerRoom());
        var source = SpawnItem((band == "Medium" ? "fulgurium" : "wrench").ToIdentifier(), 15);
        if (band == "Low") { source.AddTag("radioactivematerial".ToIdentifier()); }
        npc.TeleportTo(RoomCenter(room));
        HoldPosition(npc);
        ExposureTicks(1);
        Contaminate(npc, 10);
        npc.CharacterHealth.ApplyAffliction(null, AfflictionPrefab.Prefabs[RadiationSickness].Instantiate(65));
        ExposureTicks(1);
        Check(KnownLevel(npc, source) == band && !Knows(npc, npc), "Symptoms and self-recognition were coupled.");
        ExposureTicks(10);
        Check(!Knows(npc, npc), "Exposure qualified at 2.75 seconds.");
        ExposureTicks(1);
        if (band == "Medium")
        {
            Check(KnownLevel(npc, npc) == "Low", "Medium exposure did not qualify at three seconds and dose ten.");
        }
        else
        {
            ExposureTicks(8);
            Check(!Knows(npc, npc), "Low exposure qualified after five seconds.");
        }
    }

    private void ExposureBreak(bool replace)
    {
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var rod = ConcealedTestRod(room);
        ExposureTicks(1);
        Contaminate(npc, 12);
        ExposureTicks(8);
        var container = (Item)rod.ParentInventory.Owner;
        container.AddTag(Shielding);
        ExposureTicks(2);
        if (replace) { rod = ConcealedTestRod(room); }
        else { container.RemoveTag(Shielding); }
        rod.Drop(null);
        ExposureTicks(1);
        Contaminate(npc, 1);
        ExposureTicks(8);
        Check(Knows(npc, rod) && !Knows(npc, npc), "Separate exposures were added together.");
        ExposureTicks(4);
        Check(Knows(npc, npc), "A new uninterrupted exposure did not qualify.");
    }

    private void DelayedExposureReport()
    {
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var witness = SpawnCharacter("assistant", 20);
        HoldPosition(witness);
        var source = SpawnItem("fulgurium".ToIdentifier(), 15);
        ExposureTicks(1);
        Contaminate(npc, 12);
        ExposureTicks(13);
        Check(!Knows(npc, source) && !Knows(npc, npc), "Contact alone revealed a hidden source.");
        var distant = Hull.HullList.First(hull => hull.Submarine == outpost && hull.WaterPercentage < 5 &&
            hull.WorldRect.Width > 130 && Microsoft.Xna.Framework.Vector2.Distance(RoomCenter(hull), source.WorldPosition) > 500);
        npc.TeleportTo(RoomCenter(distant));
        ExposureTicks(2);
        Check(!Knows(npc, npc), "Leaving range disclosed the cause.");
        witness.CharacterHealth.ApplyAffliction(null, AfflictionPrefab.Prefabs[RadiationSickness].Instantiate(65));
        ExposureTicks(1);
        Check(Knows(npc, source) && Knows(npc, npc), "A later report did not explain a qualified exposure.");
    }

    private void TraceExposure()
    {
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var rod = ConcealedTestRod(room);
        ExposureTicks(1);
        Contaminate(npc, 9);
        ExposureTicks(13);
        rod.Drop(null);
        ExposureTicks(5);
        Check(Knows(npc, rod) && !Knows(npc, npc) && TreatmentOf(npc) == null, "A trace dose triggered a response.");
        rod.Remove();
        ExposureTicks(1);
        Contaminate(npc, 1);
        ExposureTicks(1);
        Check(Knows(npc, npc), "The qualified cause was lost below ten.");
        var record = KnowledgeOf(npc, npc);
        ExposureTicks(4);
        Check(ReferenceEquals(record, KnowledgeOf(npc, npc)), "Stable contamination was rediscovered.");
    }

    private void SicknessWindow(bool expired)
    {
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var rod = ConcealedTestRod(room);
        var illness = AfflictionPrefab.Prefabs[RadiationSickness];
        npc.CharacterHealth.ApplyAffliction(null, illness.Instantiate(55));
        ExposureTicks(1);
        npc.CharacterHealth.ApplyAffliction(null, illness.Instantiate(5));
        ExposureTicks(expired ? 80 : 79);
        npc.CharacterHealth.ApplyAffliction(null, illness.Instantiate(6));
        ExposureTicks(1);
        Check(Knows(npc, rod) == !expired, "Incorrect inclusive twenty-second sickness window.");
    }

    private void SpeechWindow()
    {
        var first = SpawnCharacter("assistant", 0);
        var second = SpawnCharacter("assistant", 50);
        var allow = TimingType("NpcSpeechLimiter").GetMethod("Allow",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        bool Say(Character npc) => (bool)allow.Invoke(null, new object[] { npc, "test" })!;
        Check(Say(first) && Say(first) && Say(first) && !Say(first) && Say(second), "Incorrect per-speaker quota.");
        Timing.TotalTimeUnpaused += 4.75;
        Check(!Say(first), "Speech quota expired early.");
        Timing.TotalTimeUnpaused += 0.25;
        Check(Say(first) && Say(first) && Say(first) && !Say(first), "Dropped speech consumed a future slot.");
    }

    private Item ConcealedTestRod(Hull hull)
    {
        // Use an inert item with the addon's rod tags so ER cannot change the injected doses.
        var locker = SpawnItem("mediumsteelcabinet".ToIdentifier(), -25, hull);
        var rod = SpawnItem("wrench".ToIdentifier(), -25, hull);
        Check(locker.OwnInventory.TryPutItem(rod, null), "Could not conceal the tagged test item.");
        rod.AddTag("fuelroditem".ToIdentifier());
        rod.AddTag(Active);
        return rod;
    }

    private void SicknessThresholds()
    {
        var hull = GetSubmarineRoom();
        var npc = SpawnCharacter("assistant", 0, compartment: hull);
        HoldPosition(npc);
        var rod = ConcealedTestRod(hull);
        var shielded = ConcealedTestRod(hull);
        ((Item)shielded.ParentInventory.Owner).AddTag(Shielding);
        var sickness = AfflictionPrefab.Prefabs[RadiationSickness];
        Advance(0.5f);
        void Add(float strength)
        {
            npc.CharacterHealth.ApplyAffliction(null, sickness.Instantiate(strength));
            Advance(0.5f);
        }
        Add(60);
        Check(!Knows(npc, rod), "Exactly 30% sickness raised an alert.");
        Advance(21);
        Add(10);
        Check(!Knows(npc, rod), "An expired baseline or exactly five percentage points raised an alert.");
        npc.CharacterHealth.ReduceAfflictionOnAllLimbs(RadiationSickness, 15);
        Advance(0.5f);
        Check(!Knows(npc, rod), "Treatment triggered a radiation alert.");
        Add(12);
        Check(Knows(npc, rod), "A rise across 30% within the window did not identify the hidden rod.");
        Check(!Knows(npc, shielded), "Symptoms disclosed a shielded rod.");
        var record = KnowledgeOf(npc, rod);
        Check(KnownLevel(npc, rod) == "High", "A symptom-discovered rod did not use the normal rod level.");
        rod.Drop(null);
        Advance(0.5f);
        Check(ReferenceEquals(record, KnowledgeOf(npc, rod)) && KnownLevel(npc, rod) == "High",
            "Visual identification replaced the rod or changed its base level.");
    }

    private void SymptomSources()
    {
        RemoveDecontaminationSupplies();
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var emitter = SpawnCharacter("assistant", 65, player: true);
        var listener = SpawnCharacter("assistant", -65);
        HoldPosition(listener);
        var shower = SpawnItem(ShowerId, 80);
        shower.GetComponent<Holdable>().AttachToWall();
        var tank = SpawnItem(DeconsolId, 15);
        Check(shower.OwnInventory.TryPutItem(tank, null), "Could not supply the shower.");
        var rod = ConcealedTestRod(room);
        Contaminate(emitter, 80);
        Advance(0.5f);
        Contaminate(npc, 18);
        Advance(0.5f);
        Check(!Knows(npc, rod) && !Knows(npc, emitter) && !Knows(npc, npc), "An unknown exposure revealed itself.");
        Advance(2.5f);
        npc.CharacterHealth.ApplyAffliction(null, AfflictionPrefab.Prefabs[RadiationSickness].Instantiate(65));
        Until(() => Knows(npc, rod) && Knows(npc, emitter) && Knows(npc, npc), 2,
            "Symptoms did not identify both sources and the patient's contamination.");
        Check(Knows(listener, rod) && Knows(listener, emitter), "The listener did not receive both reports.");
        Check(KnownLevel(listener, npc) == "Low" && KnownLevel(listener, emitter) == "High",
            "An exposure report changed the patient's or emitter's intensity.");
        var record = KnowledgeOf(npc, emitter);
        rod.Remove();
        npc.CharacterHealth.ReduceAfflictionOnAllLimbs(RadiationSickness, 1000);
        EquipProtection(npc);
        ((HumanAIController)npc.AIController).ObjectiveManager.SetForcedOrder(null);
        Until(() => TreatmentOf(npc) != null || ContaminationOf(npc) <= 1, 8,
            "The patient did not seek treatment for known low contamination.");
        var counter = CarryCounter(emitter);
        Until(() => IsDetecting(counter), 2, "The verification counter did not start.");
        Advance(1.5f);
        Check(ReferenceEquals(record, KnowledgeOf(npc, emitter)) && KnownLevel(npc, emitter) == "High",
            "A Geiger reading replaced the symptom record or changed its severity.");
    }

    private string? KnownLevel(Character npc, Entity source) =>
        Property(Field(KnowledgeOf(npc, source), "LastSeen"), "Level")?.ToString();

    private void SymptomRetreat()
    {
        // Use the seeded station refuge, independent of the Dugong's late-round state.
        var npc = SpawnCharacter("assistant", -25);
        var emitter = SpawnCharacter("assistant", 55, player: true);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var routine = new AIObjectiveGoTo(npc, npc, manager, repeat: true) { OverridePriority = 10 };
        manager.AddObjective(routine);
        manager.SortObjectives();
        Advance(0.5f);
        Check(manager.CurrentObjective == routine, "Expected background travel before the dose.");
        Contaminate(emitter, 40);
        var illness = AfflictionPrefab.Prefabs[RadiationSickness];
        npc.CharacterHealth.ApplyAffliction(null, illness.Instantiate(65));
        // Check each handoff before native AI can create a separate rescue for the injected illness.
        RunPluginUpdate();
        Check(IsAvoidingThreat(manager.CurrentObjective, "Withdrawal"), "Symptoms did not interrupt routine work.");
        Check(KnownLevel(npc, emitter) == "Medium" && !routine.Abandon, "Incorrect severity or discarded routine.");
        var order = HoldPosition(npc);
        Contaminate(emitter, 40);
        npc.CharacterHealth.ApplyAffliction(null, illness.Instantiate(12));
        RunPluginUpdate();
        Check(KnownLevel(npc, emitter) == "High", "Renewed symptoms did not update severity.");
        Check(manager.CurrentObjective?.Priority == 81 && manager.ForcedOrder == order && !order.Abandon, "A severe exposure did not temporarily displace the order.");
        manager.ClearForcedOrder();
        RunPluginUpdate();
        Check(IsAvoidingThreat(manager.CurrentObjective, "Withdrawal"), "Retreat did not resume.");
    }

    private void KnownExposure()
    {
        var hull = GetSubmarineRoom();
        var npc = SpawnCharacter("assistant", 0, compartment: hull);
        HoldPosition(npc);
        var rod = ConcealedTestRod(hull);
        Advance(0.5f);
        Contaminate(npc, 12);
        Advance(0.5f);
        Check(!Knows(npc, npc), "Contamination was recognized before learning its source.");
        Advance(2.5f);
        Check(!Knows(npc, npc), "Duration alone disclosed a hidden cause.");
        rod.Drop(null);
        Until(() => Knows(npc, rod) && Knows(npc, npc), 2, "Seeing the rod did not explain earlier contamination.");
        Decontaminate(npc);
        Until(() => !Knows(npc, npc), 2, "The completed exposure was retained.");
        rod.Remove();
        Advance(0.5f);
        Contaminate(npc, 12);
        Advance(0.5f);
        var next = ConcealedTestRod(hull);
        next.Drop(null);
        Until(() => Knows(npc, next), 2, "The new rod was not seen.");
        Advance(3.25f);
        Check(!Knows(npc, npc), "An unrelated sighting explained an earlier dose.");
        Contaminate(npc, 12);
        Until(() => Knows(npc, npc), 2, "Exposure to an already known source went unnoticed.");
    }
}
