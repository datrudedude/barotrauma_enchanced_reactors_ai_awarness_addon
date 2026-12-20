using System.Collections;
using System.Diagnostics;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private static readonly Identifier GeigerId = "geigercounter".ToIdentifier();
    private static readonly Identifier Contamination = "contaminated".ToIdentifier();

    private void LegacyGeigerExpiry()
    {
        ResetRadiationResponse();
        var witness = SpawnCharacter("assistant", -30);
        HoldPosition(witness);
        var carrier = SpawnCharacter("assistant", 0, player: true);
        Type ModType(string name) => ModAssembly.GetType("EnhancedReactorAI." + name, throwOnError: true)!;
        var key = Activator.CreateInstance(ModType("ThreatKey"), Enum.Parse(ModType("RadiationThreatKind"), "GeigerDetected"),
            null, room, Point.Zero)!;
        var tracks = (IDictionary)Field(RadiationResponse, "threats")!;
        bool Known() => Field(((IDictionary)Field(RadiationResponse, "listeners")!)[witness], "Known") is IDictionary known &&
            known.Contains(key);
        void Seed()
        {
            var place = Activator.CreateInstance(ModType("ThreatPlace"), room, carrier.WorldPosition - room.WorldPosition);
            RadiationResponse!.GetType().GetMethod("Observe", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(RadiationResponse, new object?[] { key, place, outpost, new[] { witness },
                    Enum.Parse(ModType("RadiationLevel"), "Medium"), 325f, Timing.TotalTimeUnpaused, null });
            Check(Known(), "Failed to seed legacy knowledge.");
        }

        Seed();
        Advance(14.8f);
        Check(Known(), "The legacy site expired early.");
        Until(() => !Known() && !tracks.Contains(key), 0.6f, "The unconfirmed legacy site survived 15 seconds.");
        Seed();
        CarryCounter(carrier);
        Until(() => !Known(), 5, "A quiet counter failed to clear the legacy site early.");
    }

    private void RefugePlanning()
    {
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var first = SpawnCharacter("assistant", 10, player: true);
        var rooms = room.GetConnectedHulls(includingThis: true, ignoreClosedGaps: true)
            .Where(h => h.Submarine == outpost).ToArray();
        var start = Deck(room).MinBy(p => Vector2.DistanceSquared(p.WorldPosition, npc.WorldPosition))!;
        npc.TeleportTo(start.WorldPosition);
        var points = rooms.SelectMany(Deck).OrderBy(p => Vector2.DistanceSquared(p.WorldPosition, start.WorldPosition))
            .ThenBy(p => p.ID).ToArray();
        var near = points.First(p => Vector2.Distance(p.WorldPosition, start.WorldPosition) >= 200);
        var second = SpawnCharacter("assistant", 0, player: true, compartment: near.CurrentHull);
        var path = ((HumanAIController)npc.AIController).PathSteering.CurrentPath;
        Check(Property(SelectNode(npc, rooms), "Hold") is true, "Left a safe point.");
        SeedPatientKnowledge(npc, first, outpost, "Extreme", start.WorldPosition - room.WorldPosition);
        Check(Property(SelectNode(npc, rooms), "Anchor") == near, "Equal safety did not favor the nearest point.");
        // The second emitter covers the first exit, not the worker. A second Extreme
        // rules it out; Medium makes it an acceptable improvement again.
        var offset = near.WorldPosition - second.CurrentHull.WorldPosition;
        SeedPatientKnowledge(npc, second, outpost, "Extreme", offset);
        var far = points.First(p => Vector2.Distance(p.WorldPosition, start.WorldPosition) >= 200 &&
            Vector2.Distance(p.WorldPosition, near.WorldPosition) >= 200);
        Check(Property(SelectNode(npc, rooms), "Anchor") == far, "A newly hazardous exit stayed selected.");
        SeedPatientKnowledge(npc, second, outpost, "Medium", offset);
        Check(Property(SelectNode(npc, rooms), "Anchor") == near, "Ignored the nearest sufficient improvement.");
        Check(((HumanAIController)npc.AIController).PathSteering.CurrentPath == path, "Ranking changed the native path.");
    }

    private void GeigerStartup()
    {
        ResetRadiationResponse();
        var carrier = SpawnCharacter("assistant", 0, player: true);
        var witness = SpawnCharacter("assistant", -35);
        HoldPosition(witness);
        var counter = CarryCounter(carrier);
        var effect = AfflictionPrefab.Prefabs["radiationsoundextreme".ToIdentifier()].Effects
            .SelectMany(entry => entry.StatusEffects).Single(entry => entry.Duration == 0.6f);
        Until(() => Field(RadiationResponse, "readings") is { } sampler &&
            ((IDictionary)Field(sampler, "powered")!).Contains(counter), 2, "Counter never powered up.");
        var source = SpawnCharacter("assistant", 35, player: true);
        Contaminate(source, 40);
        Advance(0.35f);
        StatusEffect.DurationList.Add(new DurationListElement(effect, carrier, new[] { carrier }, effect.Duration, null));
        Advance(0.22f);
        Check(!Knows(witness, source) && !IsDetecting(counter), "Startup noise identified a real source too soon.");
        Until(() => IsDetecting(counter), 1, "Counter never stabilized.");
        Check(!Knows(witness, source), "The sampler reused the startup pulse.");
        Until(() => Knows(witness, source), 3, "A fresh pulse failed to identify the source after startup.");
        SetCounter(counter, false);
        Until(() => !IsDetecting(counter), 1, "Counter stayed active.");
        SetCounter(counter, true);
        Advance(0.5f);
        Check(!IsDetecting(counter), "Restart skipped stabilization.");
    }

    private void GeigerCounterSignal()
    {
        var carrier = SpawnCharacter("assistant", 0, player: true);
        var emitter = SpawnCharacter("assistant", 70, player: true);
        var witness = SpawnCharacter("assistant", -35);
        HoldPosition(witness);
        var counter = SpawnItem(GeigerId, 0);
        SetCounter(counter, true);
        Contaminate(emitter, 40);
        Advance(1.5f);
        Check(!IsDetecting(counter) && !Knows(witness, emitter), "A floor counter caused an alarm without an ER carrier effect.");

        Check(carrier.Inventory.TryPutItem(counter, carrier, new[] { InvSlotType.Any }), "Could not store the counter in player inventory.");
        Until(() => IsDetecting(counter) && Knows(witness, emitter), 3, "The active counter in the player's inventory did not warn the witness.");

        var bag = SpawnItem("duffelbag".ToIdentifier(), 0);
        Check(carrier.Inventory.TryPutItem(bag, carrier, Hands) && bag.OwnInventory.TryPutItem(counter, carrier),
            "Could not put the counter into the carried bag.");
        Until(() => !IsDetecting(counter), 1, "A nested counter was treated as a directly carried counter.");
        Check(carrier.Inventory.TryPutItem(counter, carrier, Hands), "Could not hold the test counter.");
        Until(() => IsDetecting(counter), 1, "ER's held counter was not picked up by the sampler.");
        counter.Condition = 0;
        Until(() => !IsDetecting(counter), 1, "A drained counter was treated as active.");
        Advance(22);
        Check(Knows(witness, emitter), "The reported source expired while the counter was drained.");
    }

    private static void ReportRadiation(Character player, Hull hull)
    {
        var prefab = OrderPrefab.Prefabs["reporterairadiation".ToIdentifier()];
        Check(prefab.IsReport && prefab.IsVisibleAsReportButton, "Missing native radiation report button.");
        var order = new Order(prefab, hull, targetItem: null, orderGiver: player);
        GameMain.GameSession!.CrewManager!.AddOrder(order, order.FadeOutTime);
    }

    private void PlayerRadiationReport()
    {
        var hull = GetSubmarineRoom();
        var other = Hull.HullList.Where(h => h.Submarine == hull.Submarine && h.WaterPercentage < 5)
            .MaxBy(h => Vector2.DistanceSquared(h.WorldPosition, hull.WorldPosition))!;
        var player = SpawnCharacter("captain", 0, player: true, compartment: hull);
        var local = SpawnCharacter("engineer", 35, compartment: hull);
        var remote = SpawnCharacter("assistant", 0, compartment: other);
        var item = SpawnItem("irradiator".ToIdentifier(), 60, hull);
        var outside = SpawnItem("irradiator".ToIdentifier(), 0, other);
        Contaminate(player, 18);
        Check(!Knows(remote, player) && !Knows(remote, item), "The remote bot already knew the sources.");
        ReportRadiation(player, hull);
        foreach (var npc in new[] { local, remote })
        {
            Check(Knows(npc, player) && Knows(npc, item) && !Knows(npc, outside), "Wrong report scope.");
        }
        Contaminate(local, 18);
        ReportRadiation(player, hull);
        Check(Knows(remote, local), "Refreshing the active marker missed the new source.");
    }

    private void PlayerReportFire(bool reignite)
    {
        var hull = GetSubmarineRoom();
        var start = NearbyRoom(hull);
        var player = SpawnCharacter("captain", 0, player: true, compartment: start);
        var worker = SpawnCharacter("engineer", 0, compartment: start);
        worker.GodMode = true;
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var storage = reignite ? Hull.HullList.First(h => h.Submarine == hull.Submarine && h.RoomName == "roomname.armory") : start;
        if (reignite)
        {
            var card = SpawnItem("idcard".ToIdentifier(), 0, start);
            Check(worker.Inventory.TryPutItem(card, worker, card.AllowedSlots), "Missing crew ID card.");
        }
        var crate = SpawnItem(CrateId, 40, storage);
        var extinguisher = HoldExtinguisher(worker);
        Until(() => manager.GetObjective<AIObjectiveExtinguishFires>() != null, 5, "No native fire loop.");
        manager.WaitTimer = 0;
        var loop = manager.GetObjective<AIObjectiveExtinguishFires>()!;
        var rod = SpawnItem(SpentRodId, 0, hull);
        ReportRadiation(player, hull);
        Check(!loop.ReportedTargets.Contains(hull), "A radiation report invented a fire.");
        var fire = new FireSource(RoomCenter(hull), hull)
            { Size = new Vector2(65, 30), DamagesCharacters = false, DamagesItems = false };
        try
        {
            float charge = extinguisher.Condition;
            int markers = GameMain.GameSession!.CrewManager!.ActiveOrders.Count;
            ReportRadiation(player, hull);
            ReportRadiation(player, hull);
            Check(loop.ReportedTargets.Contains(hull) && GameMain.GameSession.CrewManager.ActiveOrders.Count == markers,
                "Refreshing the report missed the fire or added another marker.");
            RunPluginUpdate();
            Check(CleanupObjective(worker) == null, "Pickup started in a burning room.");
            Until(() => extinguisher.Condition < charge, 20, "The worker did not fight the reported fire.");
            Until(() => fire.Removed, 12, "The reported fire did not go out.");
            if (reignite)
            {
                Until(() => CleanupObjective(worker) != null && worker.CurrentHull == storage,
                    15, "No crate trip after the first all-clear.");
                loop = manager.GetObjective<AIObjectiveExtinguishFires>()!;
                Check(!loop.ReportedTargets.Contains(hull), "The original fire target is still known.");
                fire = new FireSource(RoomCenter(hull), hull)
                    { Size = new Vector2(65, 30), DamagesCharacters = false, DamagesItems = false };
                // Advance only the addon: no native sighting or second player report.
                RunPluginUpdate();
                Check(loop.ReportedTargets.Contains(hull) && rod.ParentInventory == null,
                    "The worker did not learn about the new fire remotely.");
                Until(() => NativeFireSelected(worker), 8, "The new fire did not interrupt the crate trip.");
                Until(() => fire.Removed, 25, "The second fire did not go out.");
            }
            Until(() => rod.ParentInventory == crate.OwnInventory && crate.HasTag(Shielding), 35,
                "Cleanup did not shield the rod after firefighting.");
        }
        finally { if (!fire.Removed) { fire.Remove(); } }
    }

    private void ReportTreatmentPriority()
    {
        RemoveDecontaminationSupplies();
        var hull = GetSubmarineRoom();
        var player = SpawnCharacter("captain", 100, player: true, compartment: hull);
        var worker = SpawnCharacter("engineer", -100, compartment: hull);
        EquipProtection(worker);
        var sprayer = SpawnItem(SprayerId, -100, hull);
        var tank = SpawnItem(DeconsolId, -100, hull);
        Check(sprayer.OwnInventory.TryPutItem(tank, worker) && worker.Inventory.TryPutItem(sprayer, worker, Hands),
            "Could not equip the loaded sprayer.");
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        GivePlayerWaitOrder(worker, player);
        Contaminate(player, 18);
        ReportRadiation(player, hull);
        Advance(3);
        Check(manager.CurrentObjective == manager.CurrentOrder && TreatmentOf(worker) == null,
            "Low contamination interrupted the wait order.");
        Contaminate(player, 100);
        ReportRadiation(player, hull);
        Until(() => TreatmentOf(worker) != null, 5, "Severe contamination did not interrupt the order.");
        Check(manager.CurrentObjective.Priority == 79 && manager.CurrentOrder != null, "Wrong treatment cap or lost order.");
    }

    private void OutpostRadiationAlerts()
    {
        var carrier = SpawnCharacter("assistant", -135, player: true);
        var first = SpawnCharacter("assistant", -165, player: true);
        var second = SpawnCharacter("assistant", 165, player: true);
        var reporter = SpawnCharacter("assistant", 0);
        HoldPosition(reporter);
        var remoteRoom = Hull.HullList.Where(hull => hull.Submarine == outpost && hull.WaterPercentage < 5)
            .OrderByDescending(hull => Vector2.DistanceSquared(hull.WorldPosition, room.WorldPosition)).First();
        var merchant = SpawnCharacter("assistant", 0, compartment: remoteRoom);
        merchant.CampaignInteractionType = CampaignMode.InteractionType.Store;
        var counter = CarryCounter(carrier);
        Contaminate(first, 18);
        Until(() => Knows(merchant, first), 4, "A fresh Low pulse did not alert the remote merchant.");
        Contaminate(first, 45);
        Contaminate(second, 45);
        Until(() => Knows(merchant, first), 3, "The distant merchant did not receive the first alarm.");
        carrier.TeleportTo(RoomCenter(room) + new Vector2(135, 0));
        Until(() => Knows(merchant, second), 3, "The second source in the same room was not reported separately.");

        SetCounter(counter, false);
        Decontaminate(first);
        Advance(4);
        Check(Knows(merchant, first), "Switching off the geiger counter erased the alarm.");
        carrier.TeleportTo(RoomCenter(room) + new Vector2(-140, 0));
        reporter.TeleportTo(RoomCenter(room) + new Vector2(-95, 0));
        int clears = RadiationCount("AllClears");
        var activeSources = DescribeRadiationTracks();
        SetCounter(counter, true);
        Until(() => !Knows(merchant, first), 5, "The distant merchant did not receive the all-clear.");
        Check(Knows(merchant, second) && RadiationCount("AllClears") == clears + 1,
            $"An all-clear affected the other source or was repeated. Second source known: {Knows(merchant, second)}, " +
            $"all-clears: {RadiationCount("AllClears") - clears}. Before: {activeSources}. After: {DescribeRadiationTracks()}.");

        int alarms = RadiationCount("Announcements");
        Contaminate(first, 45);
        Until(() => Knows(merchant, first), 3, "The first source did not trigger a new alarm after the all-clear.");
        Check(RadiationCount("Announcements") == alarms + 1, "The repeated hazard did not produce one new report.");
    }

    private void OutpostRadiationItems()
    {
        var carrier = SpawnCharacter("assistant", 0, player: true);
        var reporter = SpawnCharacter("assistant", -35);
        HoldPosition(reporter);
        var counter = CarryCounter(carrier);
        Until(() => IsDetecting(counter), 2, "The counter did not activate before the pulse test.");
        var source = SpawnItem("irradiator".ToIdentifier(), 55);
        Until(() => Knows(reporter, source), 3, "An emitting item was not identified.");
        source.Remove();
        Until(() => !Knows(reporter, source), 6, "The emitting item's absence was not verified.");

        var effect = AfflictionPrefab.Prefabs["radiationsoundmedium".ToIdentifier()].Effects
            .SelectMany(entry => entry.StatusEffects).Single(entry => entry.Duration == 0.6f);
        int alarms = RadiationCount("Announcements");
        // Seed one actual ER duration entry to isolate the sampling interval from ER's repeating pulses.
        StatusEffect.DurationList.Add(new DurationListElement(effect, carrier, new[] { carrier }, effect.Duration, null));
        Advance(1);
        Check(RadiationCount("Announcements") == alarms, "An unlocated pulse created an alert.");
        var next = SpawnItem("irradiator".ToIdentifier(), 55);
        Until(() => Knows(reporter, next), 3, "A real emitter was missed after an unlocated pulse.");
    }

    private void QuietReportSharesKnowledge() => CaptureRodEvents(events =>
    {
        Hull next = room.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(hull => hull.Submarine == outpost && hull.WaterPercentage < 5 &&
                hull.WorldRect.Width > 130 && hull.WorldRect.Height > 80).First();
        var carrier = SpawnCharacter("assistant", 0, player: true);
        var source = SpawnCharacter("assistant", 35, player: true);
        var speaker = SpawnCharacter("assistant", -30);
        var distant = SpawnCharacter("assistant", 20, compartment: Hull.HullList
            .Where(hull => hull.Submarine == outpost && hull.WaterPercentage < 5 && hull.WorldRect.Width > 130)
            .OrderByDescending(hull => Vector2.DistanceSquared(hull.WorldPosition, room.WorldPosition)).First());
        GivePlayerWaitOrder(speaker, carrier);
        HoldPosition(distant);
        var counter = CarryCounter(carrier);
        Contaminate(source, 45);
        // A native wait order can move the witness out of earshot. Test report delivery, not movement.
        void KeepSpeakerNearCounter() => speaker.TeleportTo(carrier.WorldPosition + new Vector2(-30, 0));
        Until(() => KnownRoom(distant, source) == room, 3,
            "The distant listener did not learn the initial source location.", KeepSpeakerNearCounter);
        int announcements = RadiationCount("Announcements");
        source.TeleportTo(RoomCenter(next) + new Vector2(35, 0));
        carrier.TeleportTo(RoomCenter(next));
        Until(() => KnownRoom(distant, source) == next, 4,
            "Chat suppression prevented the report from updating the listener.", KeepSpeakerNearCounter);
        Check(RadiationCount("Announcements") == announcements && events.Any(entry =>
            entry.GetType().Name == "ThreatReported" && Property(entry, "Announce") is false &&
            Property(Property(Property(Property(entry, "Observation"), "Threat"), "Key"), "Entity") == source),
            "The update repeated the warning in chat or bypassed report delivery.");
        SetCounter(counter, false);
    });

    private void SubmarineRadiationAlerts()
    {
        Hull compartment = GetSubmarineRoom();
        var carrier = SpawnCharacter("assistant", 0, player: true, compartment: compartment);
        var source = SpawnCharacter("assistant", 60, player: true, compartment: compartment);
        var reporter = SpawnCharacter("assistant", -25, compartment: compartment);
        Hull remoteRoom = Hull.HullList.Where(hull => hull.Submarine == compartment.Submarine && hull.WaterPercentage < 5)
            .OrderByDescending(hull => Vector2.DistanceSquared(hull.WorldPosition, compartment.WorldPosition)).First();
        var remote = SpawnCharacter("assistant", -25, compartment: remoteRoom);
        var wrongChannel = SpawnCharacter("assistant", 25, compartment: remoteRoom);
        HoldPosition(remote);
        HoldPosition(wrongChannel);
        HoldPosition(reporter);
        var counter = CarryCounter(carrier);
        Contaminate(source, 40);
        Until(() => Knows(reporter, source), 3, "The nearby crew did not hear the counter.");
        Check(ChatMessage.GetGarbleAmount(remote, reporter, ChatMessage.SpeakRange, obstructionMultiplier: 3) >= 1,
            "The radio test receiver was in local chat range.");
        Check(!Knows(remote, source), "An alarm reached a distant crew member without radio.");
        Decontaminate(source);
        Until(() => !Knows(reporter, source), 5, "Local listeners did not get the all-clear.");

        EquipRadio(reporter, compartment, 12);
        EquipRadio(remote, remoteRoom, 12);
        EquipRadio(wrongChannel, remoteRoom, 13);
        Check(ChatMessage.CanUseRadio(reporter), "The test reporter could not use the headset.");
        Contaminate(source, 45);
        Until(() => Knows(remote, source), 3, "The second alarm did not travel over radio.");
        Check(!Knows(wrongChannel, source), "The alarm leaked to a distant NPC on another channel.");
        SetCounter(counter, false);
        Decontaminate(source);
        Advance(4);
        Check(Knows(remote, source), "The remote NPC forgot the source while the counter was disabled.");
        SetCounter(counter, true);
        Until(() => !Knows(remote, source), 5, "The radio all-clear did not reach the remote listener.");
    }

    private void SubmarineRadiationMovement()
    {
        Hull start = GetSubmarineRoom();
        Hull next = start.GetConnectedHulls(includingThis: false)
            .Where(hull => hull.Submarine == start.Submarine && hull.WaterPercentage < 5 &&
                hull.WorldRect.Width > 130 && hull.WorldRect.Height > 80)
            .OrderBy(hull => Vector2.DistanceSquared(hull.WorldPosition, start.WorldPosition)).First();
        var crew = SpawnCharacter("assistant", -25, compartment: start);
        var carrier = SpawnCharacter("assistant", 0, player: true, compartment: start);
        var source = SpawnCharacter("assistant", 55, player: true, compartment: start);
        CarryCounter(carrier);
        Contaminate(source, 40);
        Until(() => Knows(crew, source), 3, "The crewmate did not learn about the source.");
        Check(KnownRoom(crew, source) == start, "The initial known position was incorrect.");
        var manager = ((HumanAIController)crew.AIController).ObjectiveManager;
        Until(() => IsAvoidingThreat(manager.CurrentObjective, "Withdrawal") || crew.CurrentHull != start,
            3, "The idle crewmate did not avoid the reported radiation.");

        var routine = HoldPosition(crew);
        crew.TeleportTo(RoomCenter(start) + new Vector2(-25, 0));
        Hull hidden = Hull.HullList.Where(hull => hull.Submarine == start.Submarine && hull.WaterPercentage < 5)
            .OrderByDescending(hull => Vector2.DistanceSquared(hull.WorldPosition, start.WorldPosition)).First();
        source.TeleportTo(RoomCenter(hidden));
        Advance(Step);
        Check(Vector2.Distance(crew.WorldPosition, source.WorldPosition) > 650,
            "The source is still within local observation range.");
        Until(() => Field(KnowledgeOf(crew, source), "ClearedLocation") is true, 6,
            "A quiet measurement at the old location did not clear that point.");
        Check(KnownRoom(crew, source) == start, "Clearing the old spot revealed the hidden source or erased its identity.");

        source.TeleportTo(RoomCenter(next));
        carrier.TeleportTo(RoomCenter(next) + new Vector2(35, 0));
        crew.TeleportTo(RoomCenter(next) + new Vector2(-35, 0));
        Until(() => carrier.CurrentHull == next && crew.CurrentHull == next && source.CurrentHull == next, 1,
            "Could not position the counter, witness, and source in the new compartment.");
        Until(() => KnownRoom(crew, source) == next, 3, null);
        Check(KnownRoom(crew, source) == next, $"The crew did not update the source position. Visible: {crew.CanSeeTarget(source)}. " +
            $"Known room: {KnownRoom(crew, source)?.ID}, new room: {next.ID}, tracks: {DescribeRadiationTracks()}.");
        Check(PlanningRoom() == start, "A new observation immediately changed the planned danger compartment.");
        Until(() => PlanningRoom() == next, 2, "A sustained observation did not move the planned danger compartment.");
        Check(Field(KnowledgeOf(crew, source), "ClearedLocation") is false, "The old all-clear carried over to the new location.");
        Until(() => manager.CurrentObjective == routine, 3, "Radiation avoidance preempted work.");
        manager.SetForcedOrder(null);
        var fire = new FireSource(RoomCenter(next), next) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            manager.AddObjective(new AIObjectiveExtinguishFire(crew, next, manager));
            Until(() => manager.CurrentObjective is AIObjectiveExtinguishFire or AIObjectiveExtinguishFires,
                4, "Radiation avoidance preempted firefighting.");
        }
        finally { fire.Remove(); }

        Hull? PlanningRoom() => Property(Property(KnowledgeOf(crew, source), "PlanningPlace"), "Room") as Hull;
    }

    private void ContaminatedNpcWaits()
    {
        var source = SpawnCharacter("assistant", 30);
        var carrier = SpawnCharacter("assistant", 0, player: true);
        var witness = SpawnCharacter("assistant", -45);
        HoldPosition(witness);
        var holding = HoldPosition(source);
        var manager = ((HumanAIController)source.AIController).ObjectiveManager;
        Contaminate(source, 40);
        Advance(0.75f);
        Check(!HasWait(), "The source stopped wandering before anyone discovered its contamination.");
        var counter = CarryCounter(carrier);
        Until(() => Knows(source, source), 3, "The contaminated NPC did not receive the alert.");
        // Keep the rest of this scenario on the existing report and prevent a real medical emergency.
        counter.Remove();
        foreach (var npc in new[] { source, carrier, witness }) { npc.CharacterHealth.RemoveAllAfflictions(); }
        Check(!HasWait() && manager.ForcedOrder == holding, "The alert interrupted an existing order.");
        manager.SetForcedOrder(null);
        Until(HasWait, 3, "The contaminated NPC did not wait once free of other work.");
        Check(!manager.Objectives.Any(goal => IsAvoidingThreat(goal, "Withdrawal")), "The source tried to flee its own radiation.");
        var resumed = HoldPosition(source);
        Until(() => !HasWait() && manager.CurrentObjective == resumed, 2, "The new order did not take priority.");
        manager.SetForcedOrder(null);
        Until(HasWait, 3, null);
        Check(HasWait(), $"The grounded response did not resume. Knows own threat: {Knows(source, source)}. " +
            $"Current order: {manager.CurrentOrder?.DebugTag}. Active objective: {manager.CurrentObjective?.GetType().Name}.");
        // Test the response to a delivered all-clear separately from the live silence checks.
        // Other emitters on this shared map can keep the counter from becoming quiet.
        var observed = Field(KnowledgeOf(source, source), "LastSeen");
        Check(observed != null, "The test source had no recorded Geiger observation.");
        var resolved = Activator.CreateInstance(ModAssembly.GetType("EnhancedReactorAI.ThreatResolved", throwOnError: true)!,
            observed, false)!;
        DeliverReport(resolved, witness, outpost);
        Check(!Knows(source, source), "The delivered all-clear did not clear the source's own report.");
        Until(() => !HasWait(), 2, "The all-clear did not release the contaminated NPC's wait assignment.");

        bool HasWait() => Field(Field(ModUpdate.Target, "avoidance"), "tasks") is IDictionary tasks &&
            Property(tasks[source], "Mode")?.ToString() == "ContaminatedWait";
    }

    private void RodObservationEvents()
    {
        var events = Field(RadiationResponse, "events")!;
        var raised = events.GetType().GetEvent("Raised", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var first = new List<object>();
        var second = new List<object>();
        var add = typeof(List<object>).GetMethod(nameof(List<object>.Add))!;
        var reaction1 = add.CreateDelegate(raised.EventHandlerType!, first);
        var reaction2 = add.CreateDelegate(raised.EventHandlerType!, second);
        raised.GetAddMethod(nonPublic: true)!.Invoke(events, new[] { reaction1 });
        raised.GetAddMethod(nonPublic: true)!.Invoke(events, new[] { reaction2 });
        try
        {
            float before = reputation.Value;
            var rod = SpawnItem(SpentRodId, 0);
            rod.AddTag(Active);
            RunPluginUpdate();
            RunPluginUpdate();
            var carrier = SpawnCharacter("assistant", 0, player: true);
            Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not put the rod in the player's hands.");
            RunPluginUpdate();
            rod.Remove();
            RunPluginUpdate();

            var occurrences = first.Where(occurrence => ReferenceEquals(
                Property(Property(Property(occurrence, "Threat"), "Key"), "Entity"), rod)).ToArray();
            Check(occurrences.Select(occurrence => occurrence.GetType().Name).SequenceEqual(
                new[] { "ThreatDetected", "ThreatMoved", "ThreatResolved" }),
                "The rod did not generate exactly one detection, move, and resolution.");
            Check(first.SequenceEqual(second), "The two reactions did not receive the same events.");
            CheckReputation(before, "Observations without a confirmed violation changed reputation.");
        }
        finally
        {
            raised.GetRemoveMethod(nonPublic: true)!.Invoke(events, new[] { reaction1 });
            raised.GetRemoveMethod(nonPublic: true)!.Invoke(events, new[] { reaction2 });
        }
    }

    private void TraceCounter(string stage, Character worker, Character carrier, Item counter, Entity subject)
    {
        if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_RESPONSE_TRACE") != "1") { return; }
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var rescue = manager.Objectives.OfType<AIObjectiveRescueAll>().FirstOrDefault();
        var targets = rescue == null ? "" : string.Join(",", rescue.Objectives.Select(o =>
            $"{o.Key.ID}/{o.Value.Priority:F1}/{o.Value == rescue.CurrentSubObjective}"));
        var history = ((IDictionary)Field(RadiationResponse, "counterHistory")!)[counter];
        var distance = Vector2.Distance(carrier.WorldPosition, subject.WorldPosition);
        Console.WriteLine(FormattableString.Invariant($"COUNTER-CHECK {stage} t={Timing.TotalTimeUnpaused:F2} distance={distance:F1}") +
            $" ready={IsDetecting(counter)} known={Knows(worker, subject)} confirmed={Field(history, "ConfirmedAt")}" +
            $" objective={manager.CurrentObjective?.DebugTag} priority={manager.CurrentObjective?.Priority:F1}" +
            $" rescue={rescue?.Priority:F1} targets={targets} worker={worker.ID} carrier={carrier.ID}");
        foreach (var npc in characters)
        {
            var effects = npc.CharacterHealth.GetAllAfflictions().Where(a => a.Strength > 0)
                .Select(a => $"{a.Identifier}={a.Strength:F1}");
            Console.WriteLine($"  npc={npc.ID} vitality={npc.Vitality:F1} effects={string.Join(",", effects)}");
        }
    }

    private void RepeatedGeigerApproach()
    {
        ResetRadiationResponse();
        var source = SpawnCharacter("assistant", -95);
        var carrier = SpawnCharacter("assistant", -45, player: true);
        var witness = SpawnCharacter("assistant", -65);
        witness.GodMode = true;
        HoldPosition(witness);
        HoldPosition(source);
        var manager = ((HumanAIController)source.AIController).ObjectiveManager;
        // Native objectives can be rebuilt after clearing the order. The source can be its own rescue target.
        void KeepWorkerAvailable()
        {
            if (manager.GetObjective<AIObjectiveRescueAll>() is { } rescue)
            {
                manager.Objectives.Remove(rescue);
                manager.SortObjectives();
            }
        }
        var counter = CarryCounter(carrier);
        Contaminate(source, 40);
        Until(() => Knows(source, source) && Knows(witness, source), 4,
            "The first approach did not identify the contaminated character.", KeepWorkerAvailable);
        manager.ClearForcedOrder();
        Until(() => HasResponse("ContaminatedWait"), 3, null, KeepWorkerAvailable);
        TraceCounter("wait", source, carrier, counter, source);
        Check(HasResponse("ContaminatedWait"), "The identified source did not wait.");
        var knownOwnSource = KnowledgeOf(source, source);
        float sourceX = source.WorldPosition.X;
        float floorY = RoomCenter(room).Y;
        carrier.TeleportTo(new Vector2(sourceX + 290, floorY));
        Until(() => false, 2.25f, null, KeepWorkerAvailable);
        Check(Knows(witness, source), "Walking outside counter range erased knowledge of the source.");

        // Sample a valid ER sound after the carrier has already stepped past the precise emission radius.
        void PositionAtBoundary()
        {
            float offset = source.WorldPosition.X <= room.WorldPosition.X ? 235 : -235;
            carrier.TeleportTo(source.WorldPosition + new Vector2(offset, 0));
        }
        PositionAtBoundary();
        Until(() => false, 0.3f, null, KeepWorkerAvailable);
        // The source can move during the settling interval. Sample the pulse at the requested distance.
        PositionAtBoundary();
        TraceCounter("boundary", source, carrier, counter, source);
        Check(IsDetecting(counter) && carrier.CurrentHull == room && source.CurrentHull == room &&
            Vector2.Distance(carrier.WorldPosition, source.WorldPosition) > 200 &&
            Vector2.Distance(carrier.WorldPosition, source.WorldPosition) < 260, "The repeat pulse was not sampled at the range boundary.");
        var effect = AfflictionPrefab.Prefabs["radiationsoundmedium".ToIdentifier()].Effects
            .SelectMany(entry => entry.StatusEffects).Single(entry => entry.Duration == 0.6f);
        var history = ((IDictionary)Field(RadiationResponse, "counterHistory")!)[counter]!;
        double previousConfirmation = (double)Field(history, "ConfirmedAt")!;
        int announcements = RadiationCount("Announcements");
        StatusEffect.DurationList.Add(new DurationListElement(effect, carrier, new[] { carrier }, effect.Duration, null));
        Until(() => (double)Field(history, "ConfirmedAt")! > previousConfirmation, 0.75f,
            "The pulse at the range boundary was not associated with the previous emitter.", () =>
            {
                // The sampler runs every 0.25 s. Keep the carrier in the test band until it reads the pulse.
                KeepWorkerAvailable();
                PositionAtBoundary();
            });
        Check(RadiationCount("Announcements") == announcements && ReferenceEquals(KnowledgeOf(source, source), knownOwnSource) &&
            !HasResponse("Withdrawal") && !HasResponse("IdleDetour"),
            $"The second reading generated a new alert or made the source flee itself. " +
            $"Alerts added: {RadiationCount("Announcements") - announcements}. Waiting: {HasResponse("ContaminatedWait")}. " +
            $"Sources: {DescribeRadiationTracks()}.");

        carrier.TeleportTo(new Vector2(source.WorldPosition.X + 40, floorY));
        // A waiting NPC can drift away from the room center during the previous approach.
        var independent = SpawnItem("irradiator".ToIdentifier(), carrier.WorldPosition.X - room.WorldPosition.X);
        bool AvoidsIndependentSource() => Knows(source, independent) && HasResponse("Withdrawal");
        Until(AvoidsIndependentSource, 5, null, KeepWorkerAvailable);
        TraceCounter("independent", source, carrier, counter, independent);
        Check(AvoidsIndependentSource(), "The infected NPC did not avoid the independent source after recognizing its own.");

        bool HasResponse(string mode) => Field(Field(ModUpdate.Target, "avoidance"), "tasks") is IDictionary tasks &&
            Property(tasks[source], "Mode")?.ToString() == mode;
    }

    private void UnmatchedGeigerPulseIsIgnored()
    {
        ResetRadiationResponse();
        var carrier = SpawnCharacter("assistant", 80, player: true);
        var source = SpawnCharacter("assistant", 110);
        var witness = SpawnCharacter("assistant", 45);
        HoldPosition(source);
        HoldPosition(witness);
        var counter = CarryCounter(carrier);
        SetCounter(counter, false);
        var response = RadiationResponse!;
        var measure = response.GetType().GetMethod("Measure", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var level = Enum.Parse(ModAssembly.GetType("EnhancedReactorAI.RadiationLevel", throwOnError: true)!, "Medium");
        var histories = (IDictionary)Field(response, "counterHistory")!;

        int alarms = RadiationCount("Announcements");
        Measure();
        var tracks = (IDictionary)Field(response, "threats")!;
        Check(tracks.Count == 0 && RadiationCount("Announcements") == alarms, "An unmatched pulse created a threat.");
        Contaminate(source, 40);
        Measure();
        Check(tracks.Count == 1 && Field(histories[counter], "Emitter") == source && Knows(witness, source) && Knows(source, source),
            $"The following measurement did not identify exactly one emitter. " +
            $"Confirmed emitter: {Field(histories[counter], "Emitter")}. Source strength: " +
            $"{source.CharacterHealth.GetAfflictionStrengthByIdentifier(Contamination)}. Tracks: {DescribeRadiationTracks()}.");

        void Measure() => measure.Invoke(response, new[] { counter, (object)carrier, outpost, level, Timing.TotalTimeUnpaused });
    }

    private void MixedThreatRefuge(bool onOutpost)
    {
        Hull start = onOutpost ? room : GetSubmarineRoom();
        var crew = SpawnCharacter("assistant", 0, compartment: start);
        var rodCarrier = SpawnCharacter("assistant", -40, player: true, compartment: start);
        var rod = SpawnItem(SpentRodId, -40, start);
        Check(rodCarrier.Inventory.TryPutItem(rod, rodCarrier, Hands), "Could not equip the test rod.");
        const string mode = "Withdrawal";
        var manager = ((HumanAIController)crew.AIController).ObjectiveManager;
        rod.AddTag(Active);
        RunPluginUpdate();
        WayPoint? Refuge() => manager.Objectives.SelectMany(o => o.SubObjectives).OfType<AIObjectiveGoTo>()
            .SingleOrDefault(goal => IsAvoidingThreat(goal, mode))?.Target as WayPoint;
        Until(() => Refuge() != null, 2, "The crew member did not have a refuge with only a rod present.");
        var baseline = Refuge()!;

        rod.RemoveTag(Active);
        RunPluginUpdate();
        var order = HoldPosition(crew);
        var destination = baseline.CurrentHull;
        float x = baseline.WorldPosition.X - destination.WorldPosition.X;
        var source = SpawnCharacter("assistant", x, player: true, compartment: destination);
        var counterCarrier = SpawnCharacter("assistant", x, player: true, compartment: destination);
        var reporter = SpawnCharacter("assistant", x, compartment: destination);
        HoldPosition(reporter);
        if (!onOutpost)
        {
            EquipRadio(crew, start, 17);
            EquipRadio(reporter, destination, 17);
        }
        var counter = CarryCounter(counterCarrier);
        Contaminate(source, 45);
        Until(() => Knows(crew, source), 4, "The crew member did not learn that their usual refuge was contaminated.");
        SetCounter(counter, false);
        Check(crew.CurrentHull == start && manager.ForcedOrder == order, "The test NPC left the starting compartment.");

        manager.ClearForcedOrder();
        rod.AddTag(Active);
        RunPluginUpdate();
        var tasks = manager.Objectives.Where(o => o.Identifier == "enhancedreactorai.radiationavoidance".ToIdentifier()).ToArray();
        var field = PersonalField(crew);
        Check(NodeLevel(field, baseline) >= 2, "The newly reported emitter did not cover the old refuge.");
        Check(tasks.Length == 1 && tasks[0].Identifier == "enhancedreactorai.radiationavoidance".ToIdentifier() &&
            tasks[0].CurrentSubObjective is AIObjectiveGoTo { Target: WayPoint target } &&
            target != baseline && NodeLevel(field, target) < NodeLevel(field, baseline) &&
            Vector2.Distance(target.WorldPosition, source.WorldPosition) >= 200 && tasks[0].Priority > 0,
            "The NPC did not pick a single refuge that avoids both the rod and the known Geiger source.");
    }

    private void IdlePathAvoidsKnownRadiation()
    {
        var observer = SpawnCharacter("assistant", 0);
        var ai = (HumanAIController)observer.AIController;
        var manager = ai.ObjectiveManager;
        HoldPosition(observer);
        var route = room.GetConnectedHulls(includingThis: false)
            .Where(end => end.Submarine == outpost && end.WaterPercentage < 5)
            .OrderByDescending(end => Vector2.DistanceSquared(end.WorldPosition, room.WorldPosition))
            .Select(end => ai.PathSteering.PathFinder.FindPath(observer.SimPosition,
                Submarine.GetRelativeSimPosition(observer, end), outpost, startHull: room,
                nodeFilter: node => node.Waypoint.CurrentHull?.Submarine == outpost,
                endNodeFilter: node => node.Waypoint.CurrentHull == end))
            .First(path => !path.Unreachable && path.Nodes.Select(node => node.CurrentHull).Distinct().Count() >= 3);
        var destination = route.Nodes.Last().CurrentHull;
        var hazardous = route.Nodes.Select(node => node.CurrentHull).First(hull => hull != null && hull != room && hull != destination);
        var source = SpawnCharacter("assistant", 30, player: true, compartment: hazardous);
        var carrier = SpawnCharacter("assistant", 0, player: true, compartment: hazardous);
        HoldPosition(SpawnCharacter("assistant", -35, compartment: hazardous));
        var counter = CarryCounter(carrier);
        Contaminate(source, 40);
        Until(() => Knows(observer, source), 3, "The observer did not learn about the intermediate source.");
        counter.Remove();
        var uninformed = SpawnCharacter("assistant", -20);
        var uninformedAi = (HumanAIController)uninformed.AIController;
        Check(!Knows(uninformed, source), "The second NPC unexpectedly heard the original alert.");
        manager.ClearForcedOrder();
        Until(() => manager.CurrentObjective is AIObjectiveIdle, 4, "The witness did not return to ordinary idling.");

        var safe = new SteeringPath();
        safe.AddNode(route.Nodes.First(node => node.CurrentHull == room));
        ai.PathSteering.SetPath(safe.Nodes.Last().SimPosition, safe);
        RunPluginUpdate();
        Check(ai.PathSteering.CurrentPath == safe && !HasDetour(observer), "A safe vanilla path was replaced.");

        var blocked = CopyRoute();
        var unawareRoute = CopyRoute();
        ai.PathSteering.SetPath(blocked.Nodes.Last().SimPosition, blocked);
        uninformedAi.PathSteering.SetPath(unawareRoute.Nodes.Last().SimPosition, unawareRoute);
        RunPluginUpdate();
        Check(ai.PathSteering.CurrentPath != blocked && HasDetour(observer) && Knows(observer, source),
            "The witness kept a route through the known hazard or forgot the source.");
        Check(uninformedAi.PathSteering.CurrentPath == unawareRoute && !HasDetour(uninformed),
            "The path restriction leaked to an NPC who never received the alert.");

        var order = HoldPosition(observer);
        RunPluginUpdate();
        Check(manager.ForcedOrder == order && !HasDetour(observer), "A work order did not displace the idle detour.");
        manager.ClearForcedOrder();
        Until(() => manager.CurrentObjective is AIObjectiveIdle, 4, "The witness did not resume idling after the order.");

        // Use the normal report handler to deliver a clearance without waiting for unrelated background radiation.
        var known = Field(KnowledgeOf(observer, source), "LastSeen");
        var resolved = Activator.CreateInstance(ModAssembly.GetType("EnhancedReactorAI.ThreatResolved", throwOnError: true)!,
            known, false)!;
        DeliverReport(resolved, observer, outpost);
        Check(!Knows(observer, source), "The all-clear did not clear the route restriction's source.");
        ai.PathSteering.SetPath(route.Nodes.Last().SimPosition, route);
        RunPluginUpdate();
        Check(ai.PathSteering.CurrentPath == route && !HasDetour(observer),
            "The previous route stayed blocked after the all-clear.");

        bool HasDetour(Character npc) => ((HumanAIController)npc.AIController).ObjectiveManager.Objectives
            .Any(goal => IsAvoidingThreat(goal, "IdleDetour"));
        SteeringPath CopyRoute()
        {
            var copy = new SteeringPath();
            foreach (var node in route.Nodes) { copy.AddNode(node); }
            return copy;
        }
    }

    internal void RunRadiationBenchmark()
    {
        var source = SpawnCharacter("assistant", 0, player: true);
        var counters = new List<Item>();
        for (int index = 0; index < 6; index++)
        {
            var carrier = SpawnCharacter("assistant", 35 + index * 10, player: true);
            counters.Add(CarryCounter(carrier));
        }
        for (int index = 0; index < 6; index++)
        {
            var witness = SpawnCharacter("assistant", -35 - index * 10);
            if (index > 0) { HoldPosition(witness); }
        }
        foreach (bool active in new[] { false, true })
        {
            foreach (var counter in counters) { SetCounter(counter, active); }
            Contaminate(source, 45);
            Advance(4);
            int scans = RadiationCount("SourceScans");
            int searches = RadiationCount("RefugeSearches");
            int samples = RadiationCount("Samples");
            foreach (int run in Enumerable.Range(1, 3))
            {
                var timings = new double[600];
                for (int frame = 0; frame < timings.Length; frame++)
                {
                    Timing.TotalTime += Step;
                    Timing.TotalTimeUnpaused += Step;
                    GameMain.GameScreen.Update(Step);
                    long start = Stopwatch.GetTimestamp();
                    foreach (var hook in postUpdate) { hook(Step); }
                    timings[frame] = Stopwatch.GetElapsedTime(start).TotalMicroseconds;
                }
                Array.Sort(timings);
                Console.WriteLine($"BENCH counters={active} run={run} mean-us={timings.Average():F2} p95-us={timings[569]:F2}");
            }
            Console.WriteLine($"BENCH counters={active} samples={RadiationCount("Samples") - samples} " +
                $"source-scans={RadiationCount("SourceScans") - scans} refuge-searches={RadiationCount("RefugeSearches") - searches}");
        }
    }

    private Item CarryCounter(Character character, bool active = true)
    {
        var counter = SpawnItem(GeigerId, 0, character.CurrentHull);
        Check(character.Inventory.TryPutItem(counter, character, new[] { InvSlotType.Any }), "Could not equip a counter.");
        SetCounter(counter, active);
        return counter;
    }

    private static void SetCounter(Item item, bool enabled)
    {
        var component = item.GetComponentByName("CustomInterface".ToIdentifier())!;
        component.SerializableProperties["elementstates".ToIdentifier()].SetValue(component, enabled.ToString());
    }

    private static AIObjectiveGoTo HoldPosition(Character npc)
    {
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var order = new AIObjectiveGoTo(npc, npc, manager, repeat: true) { IsWaitOrder = true };
        manager.SetForcedOrder(order);
        return order;
    }

    private void EquipRadio(Character npc, Hull room, int channel)
    {
        var radio = SpawnItem("headset".ToIdentifier(), 0, room);
        Check(npc.Inventory.TryPutItem(radio, npc, new[] { InvSlotType.Headset }), "Could not equip a headset.");
        radio.GetComponent<WifiComponent>().Channel = channel;
    }

    private static void Contaminate(Character character, float strength) => character.CharacterHealth.ApplyAffliction(null,
        AfflictionPrefab.Prefabs[Contamination].Instantiate(strength));

    private static void Decontaminate(Character character) => character.CharacterHealth.ReduceAfflictionOnAllLimbs(Contamination, 1000);

    private PluginOnPostUpdateDelegate ModUpdate =>
        postUpdate.Single(hook => hook.Method.DeclaringType?.Assembly.GetName().Name == "EnhancedReactorAI.Server");
    private Assembly ModAssembly => ModUpdate.Method.DeclaringType!.Assembly;
    private object? RadiationResponse => Field(ModUpdate.Target, "radiationResponse");

    private void DeliverReport(object observation, Character speaker, Submarine scope)
    {
        var reports = Field(RadiationResponse, "reports")!;
        reports.GetType().GetMethod("Publish", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(reports, new[] { observation, speaker, scope, null, (object)true });
    }

    private void ResetRadiationResponse() => RadiationResponse!.GetType().GetMethod("Reset", BindingFlags.Instance | BindingFlags.NonPublic)!
        .Invoke(RadiationResponse, null);

    private static object? Field(object? instance, string name) => instance?.GetType().GetField(name,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(instance);

    private static object? Property(object? instance, string name) => instance?.GetType().GetProperty(name,
        BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(instance);

    private int RadiationCount(string name) => (int?)Property(RadiationResponse, name) ?? 0;

    private bool IsDetecting(Item counter) => ((IDictionary?)Property(Field(RadiationResponse, "readings"), "Carriers"))?.Contains(counter) == true;

    private object? KnowledgeOf(Character listener, Entity source)
    {
        if (Field(RadiationResponse, "listeners") is not IDictionary listeners ||
            Field(listeners[listener], "Known") is not IDictionary records) { return null; }
        foreach (DictionaryEntry entry in records)
        {
            if (ReferenceEquals(Property(entry.Key, "Entity"), source)) { return entry.Value; }
        }
        return null;
    }

    private bool Knows(Character listener, Entity source) => KnowledgeOf(listener, source) != null;
    private Hull? KnownRoom(Character listener, Entity source) => Property(Property(KnowledgeOf(listener, source), "Place"), "Room") as Hull;

    private string DescribeRadiationTracks() => string.Join("; ", ((IDictionary)Field(RadiationResponse, "threats")!).Values.Cast<object>()
        .Select(track => $"{Property(Property(track, "Key"), "Entity")} {Property(track, "Place")} clear={Field(track, "Cleared")}"));
}
