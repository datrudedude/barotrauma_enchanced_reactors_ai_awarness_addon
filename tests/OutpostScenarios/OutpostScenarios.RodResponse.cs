using System.Collections;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private static ItemPrefab RodPrefab(string tag) => ItemPrefab.Prefabs.Single(prefab =>
        prefab.Tags.Contains("fuelroditem".ToIdentifier()) && prefab.Tags.Contains(tag.ToIdentifier()));

    private float InterferenceRange(Item item) => (float)ModAssembly
        .GetType("EnhancedReactorAI.RadiationInterference", true)!
        .GetMethod("GetRange", BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, new[] { item })!;

    private object? CatalogueSource(Item item)
    {
        var rods = Property(Field(RadiationResponse, "sources"), "Rods");
        var capture = ModAssembly.GetType("EnhancedReactorAI.RadiationSources", true)!
            .GetMethod("Capture", BindingFlags.Static | BindingFlags.NonPublic)!;
        var sources = (IEnumerable)capture.Invoke(null, new[] { rods, true, true })!;
        return sources.Cast<object>().SingleOrDefault(source => Property(source, "Entity") == item);
    }

    private void RodProfiles()
    {
        float common = LegacyRods ? 1500f : 999f;
        var wreck = SpawnItem("reactor1wrecked".ToIdentifier(), 0);
        foreach (var (tag, proximity, emission) in new[]
        {
            ("fuelrod", 650f, common), ("thoriumfuelrod", 500f, 1000f),
            ("fulguriumfuelrod", 750f, 2000f), ("fulguriumfuelrodvolatile", 750f, common),
            ("emptyfuelrod", 230f, common)
        })
        {
            var rod = SpawnItem(RodPrefab(tag).Identifier, 0);
            Check(LegacyRods || rod.Prefab.Identifier == tag.ToIdentifier(), $"Unexpected prefab for {tag}.");
            if (tag is "fuelrod" or "thoriumfuelrod" or "fulguriumfuelrod")
            {
                Check(!rod.HasTag(Active) && wreck.OwnInventory.TryPutItem(rod, user: null),
                    $"Could not load fresh {tag} into the wreck.");
                Until(() => rod.HasTag(Active), 2, $"ER did not activate {tag} in the wreck.");
                Check(CatalogueSource(rod) == null, $"Installed {tag} counted as exposed.");
                rod.Drop(null);
            }
            Advance(0.3f); // Past the conversion delay of ER's hidden migration prefabs.
            var source = CatalogueSource(rod);
            Check(Property(source, "IsRod") is true && Equals(Property(source, "Range"), emission),
                $"Wrong emitter or physical radius for {tag}.");
            Check(InterferenceRange(rod) == emission, $"Wrong casualty exclusion radius for {tag}.");
            var rods = (IDictionary)Property(Field(RadiationResponse, "sources"), "Rods")!;
            Check(Equals(Property(Property(rods[rod], "Description"), "Range"), proximity),
                $"Wrong NPC proximity radius for {tag}.");
            rod.Remove();
        }
        // An old save can supply instance tags before ER runs the conversion effect.
        var conversions = ItemPrefab.Prefabs.Where(p => p.Tags.Contains("fuelroditem".ToIdentifier()) &&
            p.Tags.Contains("nuclearcartridge".ToIdentifier()));
        foreach (var prefab in conversions)
        {
            var stub = new Item(prefab, room.Position, room.Submarine);
            items.Add(stub);
            stub.AddTag(Active);
            Check(InterferenceRange(stub) == 0, $"Conversion item {prefab.Identifier} looked like an active emitter.");
            stub.Remove();
        }
    }

    private void VolatileCarrier()
    {
        var carrier = SpawnCharacter("captain", -35, player: true);
        carrier.GodMode = true;
        SpawnCharacter("mechanic", 15);
        var rod = SpawnItem(RodPrefab("fulguriumfuelrodvolatile").Identifier, -35);
        Check(rod.HasTag(Active) && carrier.Inventory.TryPutItem(rod, carrier, Hands),
            "The naturally active volatile rod could not be equipped.");
        float before = reputation.Value;
        Advance(0.75f);
        CheckReputation(before - 5, "Close contact with a volatile rod did not bypass the normal warning interval.");
    }

    private void ReactorLeakBands()
    {
        var (reactor, rod) = SpawnLeakingReactor();
        Advance(0.3f);
        Check(rod.ParentInventory?.Owner == reactor && CatalogueSource(rod) == null,
            "An installed rod was lost or counted as a separate emitter.");
        CheckBand(LegacyRods ? null : "High");
        reactor.Condition = reactor.MaxCondition * 0.4f;
        CheckBand(LegacyRods ? "Medium" : "Extreme");
        reactor.Condition = reactor.MaxCondition * 0.75f;
        CheckBand(null);
        var extra = SpawnItem(RodPrefab("fulguriumfuelrod").Identifier, 150);
        Check(reactor.OwnInventory.TryPutItem(extra, user: null), "Could not load the second fuel rod.");
        extra.AddTag(Active);
        reactor.Condition = reactor.MaxCondition * 0.6f;
        Advance(0.3f);
        CheckBand(LegacyRods ? "Medium" : "Extreme");
        rod.Remove();
        extra.Remove();
        var spent = SpawnItem(SpentRodId, 150);
        Check(reactor.OwnInventory.TryPutItem(spent, user: null), "Could not load spent fuel.");
        Advance(0.3f);
        CheckBand(LegacyRods ? null : "Low");
        reactor.Condition = 0;
        Check(InterferenceRange(reactor) == (LegacyRods ? 3000f : 4500f),
            "Wrong casualty exclusion radius for a broken reactor.");

        void CheckBand(string? expected)
        {
            var actual = Property(CatalogueSource(reactor), "Level")?.ToString();
            Check(actual == expected, $"Expected {expected ?? "no leak"}, found {actual ?? "no leak"} at " +
                $"{reactor.ConditionPercentage}% and {reactor.GetComponent<Reactor>().AvailableFuel} fuel.");
        }
    }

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

    private void BulkheadGeigerReading()
    {
        var carrier = SpawnCharacter("assistant", 0, player: true);
        var witness = SpawnCharacter("assistant", 35);
        HoldPosition(witness);
        var adjacent = Hull.HullList.Where(hull => hull != room && hull.Submarine == outpost &&
                hull.WaterPercentage < 5 && hull.WorldRect.Width > 130 && hull.WorldRect.Height > 80)
            .OrderBy(hull => Vector2.DistanceSquared(RoomCenter(hull), carrier.WorldPosition))
            .First(hull => !carrier.CanSeeTarget(hull));
        var locker = SpawnItem("mediumsteelcabinet".ToIdentifier(), 0, adjacent);
        var crate = SpawnItem(CrateId, 0, adjacent);
        var first = HideRod();
        Advance(0.75f);
        Check(!Knows(witness, first) && !carrier.CanSeeTarget(first) && carrier.CurrentHull != adjacent &&
            Vector2.Distance(carrier.WorldPosition, locker.WorldPosition) < 1500,
            $"The rod must be in range and out of sight. Visible: {carrier.CanSeeTarget(first)}, known: {Knows(witness, first)}.");
        var counter = CarryCounter(carrier);
        Until(() => IsDetecting(counter), 2, "The counter did not activate.");
        Pulse();
        Until(() => KnownRoom(witness, first) == adjacent, 2,
            "The counter did not locate the hidden rod across the bulkhead.");
        var second = HideRod();
        Advance(1.25f);
        Pulse();
        Until(() => KnownRoom(witness, second) == adjacent, 2, "The second rod was not identified.");
        counter.Remove();
        Check(crate.OwnInventory.TryPutItem(first, user: null), "Could not shield the first rod.");
        Until(() => !Knows(witness, first), 2, "The first rod stayed in memory.");
        Check(Knows(witness, second), "Shielding one rod cleared the other.");
        Check(crate.OwnInventory.TryPutItem(second, user: null), "Could not shield the second rod.");
        Until(() => !Knows(witness, second), 2, "The second rod stayed in memory.");
        Check(!((IDictionary)Field(RadiationResponse, "threats")!).Keys.Cast<object>()
            .Any(key => Property(key, "Site") == room), "A phantom hazard remained at the counter.");

        Item HideRod()
        {
            var rod = SpawnItem(SpentRodId, 0, adjacent);
            Check(locker.OwnInventory.TryPutItem(rod, user: null), "Could not hide the rod.");
            rod.AddTag(Active);
            return rod;
        }

        void Pulse()
        {
            var pulse = AfflictionPrefab.Prefabs["radiationsoundmedium".ToIdentifier()].Effects
                .SelectMany(effect => effect.StatusEffects).Single(effect => effect.Duration == 0.6f);
            StatusEffect.DurationList.Add(new DurationListElement(pulse, carrier, new[] { carrier }, pulse.Duration, null));
        }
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

    private void InspectRodCabinet()
    {
        Hull compartment = GetSubmarineRoom();
        var observer = SpawnCharacter("assistant", 0, compartment: compartment);
        HoldPosition(observer);
        var cabinet = SpawnItem("mediumsteelcabinet".ToIdentifier(), 30, compartment);
        var first = SpawnItem(SpentRodId, 30, compartment);
        Check(cabinet.OwnInventory.TryPutItem(first, user: null), "Could not put the first rod away.");
        Advance(0.6f);
        Check(!Knows(observer, first), "A nearby NPC saw a rod inside a cabinet without inspecting it.");
        observer.SelectedItem = cabinet;
        Until(() => Knows(observer, first), 2, "Inspecting the cabinet did not reveal the rod.");
        observer.SelectedItem = null;

        var second = SpawnItem(SpentRodId, 30, compartment);
        Check(cabinet.OwnInventory.TryPutItem(second, user: null), "Could not put the second rod away.");
        Advance(0.6f);
        Check(Knows(observer, first) && !Knows(observer, second), "Closing the cabinet updated or erased the NPC's knowledge.");
        observer.SelectedItem = cabinet;
        Until(() => Knows(observer, second), 2, "Inspecting the cabinet again did not reveal its new contents.");
    }

    private void PlayerOrderHandsOffRod(bool onOutpost) => CaptureRodEvents(events =>
    {
        if (onOutpost) { RemoveEmergencyGear(); }
        Hull compartment = onOutpost ? room : GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -30, compartment: compartment);
        var backup = SpawnCharacter("assistant", 165, compartment: compartment);
        var captain = SpawnCharacter("captain", onOutpost ? -90 : 0, player: true,
            compartment: onOutpost ? compartment : NearbyRoom(compartment));
        worker.GodMode = backup.GodMode = true;
        SuspendNativeEvacuation(worker);
        SuspendNativeEvacuation(backup);
        // Keep the outpost crate usable in place. A nearby deconstructor can otherwise
        // receive the rod in the pickup tick, before the player can interrupt the carry.
        var crate = SpawnItem(CrateId, onOutpost ? -30 : 100, compartment);
        var tongs = SpawnItem(TongsId, -30, compartment);
        Check(worker.Inventory.TryPutItem(tongs, worker, Hands), "Could not equip the first responder's tongs.");
        // Native idle work can stow the tongs before the first threat scan and change the winning responder.
        bool automatic = tongs.UnequipAutomatically;
        Item rod;
        try
        {
            tongs.UnequipAutomatically = false;
            void PositionCandidates()
            {
                if (CleanupObjective(worker) != null || CleanupObjective(backup) != null) { return; }
                worker.TeleportTo(RoomCenter(compartment) + new Vector2(-30, 0));
                backup.TeleportTo(RoomCenter(compartment) + new Vector2(165, 0));
            }
            PositionCandidates();
            rod = SpawnItem(SpentRodId, -50, compartment);
            Until(() => rod.ParentInventory?.Owner == tongs, 12, "The first responder did not start carrying the rod in tongs.",
                PositionCandidates);
        }
        finally { tongs.UnequipAutomatically = automatic; }

        GivePlayerWaitOrder(worker, captain);
        RunPluginUpdate();
        Check(rod.GetRootInventoryOwner() != worker && tongs.GetRootInventoryOwner() == worker,
            "The addon did not release the rod from the tongs when interrupting cleanup.");
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        Until(() => manager.CurrentObjective == manager.CurrentOrder && manager.CurrentOrder is AIObjectiveGoTo { IsWaitOrder: true } &&
            CleanupObjective(worker) == null, 2, "The explicit player order did not preempt cleanup.");
        Check(rod.GetRootInventoryOwner() != worker, "The worker still held the unshielded rod after taking the order.");
        Until(() => (rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding) || onOutpost && rod.Removed) &&
            events.Any(entry => entry.GetType().Name == "RodCleanupFinished" &&
                Property(entry, "Rod") == rod && Property(entry, "Responder") == backup),
            28, "The other responder did not take over and confirm disposal.");
        Check(!events.Any(entry => entry.GetType().Name == "RodCleanupFinished" &&
            Property(entry, "Rod") == rod && Property(entry, "Responder") == worker),
            "The interrupted worker reported a successful cleanup.");
    });

    private static void GivePlayerWaitOrder(Character npc, Character player)
    {
        var order = new Order(OrderPrefab.Prefabs["wait".ToIdentifier()], npc, targetItem: null, orderGiver: player)
            .WithManualPriority(CharacterInfo.HighestManualOrderPriority);
        npc.SetOrder(order, isNewOrder: true, speak: false);
    }

    private static void DismissPlayerOrders(Character npc, Character player)
    {
        var order = OrderPrefab.Dismissal.CreateInstance(OrderPrefab.OrderTargetType.Entity, orderGiver: player)
            .WithManualPriority(CharacterInfo.HighestManualOrderPriority);
        npc.SetOrder(order, isNewOrder: true, speak: false);
    }

    private void PlayerOrderDefersArrest()
    {
        var carrier = SpawnCharacter("captain", -35, player: true);
        carrier.GodMode = true;
        var guard = SpawnCharacter("securityofficer", 55);
        guard.GiveJobItems(isPvPMode: false, createNetworkEvent: false);
        var guardStart = RoomCenter(room) + new Vector2(55, 0);
        var rod = SpawnRod(-35);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "The carrier could not equip the test rod.");
        Until(() =>
        {
            if (HasArrestOrder(guard, carrier)) { return true; }
            guard.TeleportTo(guardStart);
            return false;
        }, 8, "The guard did not attempt the addon arrest.");
        float afterViolation = reputation.Value;
        GivePlayerWaitOrder(guard, carrier);
        Until(() => !HasArrestOrder(guard, carrier), 1, "The addon arrest did not yield to the explicit order.");
        Check(carrier.IsCriminal && reputation.Value == afterViolation && Knows(guard, rod),
            "Interrupting enforcement erased the incident or the guard's hazard knowledge.");
        DismissPlayerOrders(guard, carrier);
        Until(() => HasArrestOrder(guard, carrier), 4, "The guard did not resume enforcement after dismissal.");
        Check(reputation.Value == afterViolation, "Resuming enforcement charged for the same incident twice.");
    }

    private void PlayerOrderDefersFirefighting()
    {
        Hull compartment = GetSubmarineRoom();
        var engineer = SpawnCharacter("engineer", -35, compartment: compartment);
        var player = SpawnCharacter("captain", 90, player: true, compartment: compartment);
        var suit = SpawnItem(SuitId, -35, compartment);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0, compartment), user: null),
                "Could not supply the firefighter's suit.");
        }
        Check(engineer.Inventory.TryPutItem(suit, engineer, new[] { InvSlotType.OuterClothes }),
            "Could not equip the firefighter.");
        SpawnItem(SpentRodId, 0, compartment);
        var fire = new FireSource(RoomCenter(compartment), compartment) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            Until(() => HasPreferredFirefighterObjective(engineer), 2, "The engineer did not receive the preferred task.");
            GivePlayerWaitOrder(engineer, player);
            Until(() => !HasPreferredFirefighterObjective(engineer), 1, "The addon firefighter task did not yield to the order.");
            Advance(0.5f);
            Check(!HasPreferredFirefighterObjective(engineer), "The coordinator reassigned the firefighter during the order.");
            DismissPlayerOrders(engineer, player);
            Until(() => HasPreferredFirefighterObjective(engineer), 3, "The engineer did not regain the preferred task.");
        }
        finally { fire.Remove(); }
    }

    private static bool HasPreferredFirefighterObjective(Character npc) => npc.AIController is HumanAIController ai &&
        ai.ObjectiveManager.Objectives.SelectMany(o => o.SubObjectives).Any(goal => !goal.Abandon && !goal.IsCompleted &&
            goal.Identifier == "enhancedreactorai.preferredfirefighter".ToIdentifier());

    private static Hull NearbyRoom(Hull source) =>
        source.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .First(other => other.Submarine == source.Submarine && other.WaterPercentage < 5);

    private void PlayerConsciousnessDuringCleanup()
    {
        Hull compartment = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -95, compartment: compartment);
        worker.GodMode = true;
        SuspendNativeEvacuation(worker);
        var player = SpawnCharacter("captain", 0, player: true, compartment: compartment);
        var second = SpawnCharacter("assistant", 35, player: true, compartment: compartment);
        SpawnItem(CrateId, 75, compartment);
        var rod = SpawnItem(SpentRodId, 90, compartment);
        RunPluginUpdate();
        Check(Knows(worker, rod) && rod.DontCleanUp && CleanupObjective(worker) == null,
            "Player presence did not block cleanup while retaining the rod alert.");
        second.Kill(CauseOfDeathType.Drowning, null, log: false);
        RunPluginUpdate();
        Check(CleanupObjective(worker) == null, "Cleanup started with one conscious player remaining.");
        player.Oxygen = -30;
        Until(() => player.IsUnconscious && !player.IsDead, 1, "The player did not lose consciousness.");
        RunPluginUpdate();
        Check(second.IsDead && CleanupObjective(worker) != null && rod.ParentInventory == null,
            "An unconscious player or a corpse prevented assignment.");
        player.Oxygen = 100;
        Until(() => !player.IsUnconscious && !player.IsDead, 1, "The player did not wake up.");
        RunPluginUpdate();
        Check(CleanupObjective(worker) == null && rod.ParentInventory == null && Knows(worker, rod),
            "Waking up did not cancel pickup while preserving the alert.");
    }

    private void PlayerEntersDuringCleanup()
    {
        Hull compartment = GetSubmarineRoom();
        Hull nearby = NearbyRoom(compartment);
        var player = SpawnCharacter("captain", 0, player: true, compartment: nearby);
        var worker = SpawnCharacter("engineer", -30, compartment: compartment);
        worker.GodMode = true;
        SuspendNativeEvacuation(worker);
        var tongs = SpawnItem(TongsId, -30, compartment);
        Check(worker.Inventory.TryPutItem(tongs, worker, Hands), "Could not equip tongs.");
        var crate = SpawnItem(CrateId, 100, compartment);
        var rod = SpawnItem(SpentRodId, -45, compartment);
        RunPluginUpdate();
        Check(CleanupObjective(worker) != null && rod.ParentInventory == null,
            "A player in another compartment blocked assignment.");
        MovePlayer(compartment);
        Check(CleanupObjective(worker) == null && rod.ParentInventory == null,
            "The worker kept the assignment or picked up the rod after player entry.");
        MovePlayer(nearby);
        Check(CleanupObjective(worker) != null, "Cleanup did not resume immediately after the player left.");
        Until(() => rod.ParentInventory?.Owner == tongs, 12, "The responder did not collect the rod.");
        MovePlayer(compartment);
        Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 15,
            "Player entry interrupted delivery of a carried rod.");

        void MovePlayer(Hull target)
        {
            player.TeleportTo(RoomCenter(target));
            Until(() => player.CurrentHull == target, 1, "The player did not reach the target compartment.");
            RunPluginUpdate();
        }
    }

    private void ResetRodResponse()
    {
        Hull compartment = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -30, compartment: compartment);
        worker.GodMode = true;
        SuspendNativeEvacuation(worker);
        var tongs = SpawnItem(TongsId, -30, compartment);
        Check(worker.Inventory.TryPutItem(tongs, worker, Hands), "Could not equip tongs before the reset.");
        SpawnItem(CrateId, 85, compartment);
        var rod = SpawnItem(SpentRodId, -45, compartment);
        Until(() => rod.ParentInventory?.Owner == tongs && CleanupObjective(worker) != null, 12,
            "The fixture did not reach the carrying stage.");
        var old = CleanupObjective(worker);
        Check(Knows(worker, rod) && rod.DontCleanUp, "The fixture had no managed rod alert before reset.");

        var plugin = ModUpdate.Target!;
        plugin.GetType().GetMethod("Reset", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(plugin, new object[] { true });
        Check(CleanupObjective(worker) == null && !Knows(worker, rod) && !rod.DontCleanUp &&
            rod.ParentInventory == null, "Scene reset left the active assignment, rod, knowledge, or housekeeping flag behind.");
        Until(() => Knows(worker, rod) && CleanupObjective(worker) is { } replacement && replacement != old, 4,
            "The reset prevented the same crew from recognizing and taking the next cleanup job.");
    }

    private void DeconstructorConfirmation() => CaptureRodEvents(events =>
    {
        RemoveEmergencyGear();
        var worker = SpawnCharacter("engineer", -100);
        var witness = SpawnCharacter("assistant", -150);
        witness.IsEscorted = true;
        var carrier = SpawnCharacter("assistant", 90, player: true);
        var counter = CarryCounter(carrier);
        var emitter = SpawnItem("irradiator".ToIdentifier(), 115);
        HoldPosition(witness);
        Until(() => Knows(witness, emitter), 4, "The witness did not receive the independent radiation alert.");
        SetCounter(counter, false);
        var rod = SpawnItem(SpentRodId, -175);
        Until(() => rod.ParentInventory?.Owner is Item station &&
            station.GetComponent<Deconstructor>() is { IsActive: true }, 25, "Cleanup did not start the deconstructor.");
        var deconstructor = ((Item)rod.ParentInventory.Owner).GetComponent<Deconstructor>();
        deconstructor.SetActive(false, worker, createNetworkEvent: true);
        Advance(1);
        Check(!rod.Removed && Finished() == 0 && Knows(witness, rod),
            "The rod alert or cleanup ended before the deconstructor processed the rod.");
        deconstructor.SetActive(true, worker, createNetworkEvent: true);
        Until(() => rod.Removed && Finished() == 1 && !Knows(witness, rod), 15,
            "Processing the rod did not complete cleanup and clear the alert.");
        Check(Knows(witness, emitter), "Clearing the rod also cleared the independent radiation alert.");

        int Finished() => events.Count(entry => entry.GetType().Name == "RodCleanupFinished" && Property(entry, "Rod") == rod);
    });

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
        Until(() => Knows(passenger, rod) && CleanupObjective(passenger) != null, 2,
            "The informed passenger did not accept the floor cleanup.");
        Check(rod.DontCleanUp, "Vanilla tidying could take the exposed rod before the passenger response.");
        Until(() => rod.GetRootInventoryOwner() == passenger, 5, "The passenger did not collect the rod.");
        Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 20,
            "The passenger did not shield the rod in the crate.");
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
            var crate = SpawnItem(CrateId, setup == "closer crate" ? 20 : -65, compartment);
            var tongs = SpawnItem(TongsId, 0, compartment);
            Check(engineer.Inventory.TryPutItem(tongs, engineer, Hands), "Could not equip cleanup tongs.");
            Item? oldRod = null;
            if (setup is "spent inside" or "fuel inside")
            {
                oldRod = SpawnItem(setup == "spent inside" ? SpentRodId : RodId, 65, compartment);
                Check(reactor.OwnInventory.TryPutItem(oldRod, user: null), "Could not fill the reactor fixture.");
            }
            if (setup is "fills during cleanup" or "fills during transport")
            {
                oldRod = SpawnItem(RodId, -65, compartment);
                Check(crate.OwnInventory.TryPutItem(oldRod, user: null), "Could not stage the spare fuel in the shielded crate.");
                engineer.TeleportTo(RoomCenter(compartment) + new Vector2(-155, 0));
            }
            if (setup == "damaged") { reactor.Condition = reactor.MaxCondition * 0.4f; }
            if (setup == "partly damaged") { reactor.Condition = reactor.MaxCondition * 0.6f; }
            var rod = SpawnItem(setup == "spent outside" ? SpentRodId : RodId, 20, compartment);
            rod.AddTag(Active);
            var assignments = Field(ModUpdate.Target, "cleanup")!;
            var jobs = (IDictionary)Field(assignments, "jobs")!;
            RunPluginUpdate();
            if (setup is "fills during cleanup" or "fills during transport")
            {
                var job = jobs[rod];
                Check(Property(job, "Reactor") == reactor && rod.ParentInventory == null,
                    "The reactor was not reserved before pickup.");
                bool carrying = setup == "fills during transport";
                var objective = CleanupObjective(engineer);
                if (carrying)
                {
                    Check(tongs.OwnInventory.TryPutItem(rod, engineer), "Could not simulate a rod carried in the reserved tongs.");
                }
                Check(reactor.OwnInventory.TryPutItem(oldRod!, user: null), "Could not fill the reserved reactor.");
                var stepJob = assignments.GetType().GetMethod("Continue", BindingFlags.Instance | BindingFlags.NonPublic)!;
                Check(stepJob.Invoke(assignments, new object[] { job!, Timing.TotalTimeUnpaused,
                        (Action<ISpatialEntity>)(_ => { }), (Action)(() => { }) }) is true &&
                    ReferenceEquals(jobs[rod], job) && objective != null && ReferenceEquals(CleanupObjective(engineer), objective) &&
                    Property(job, "Reactor") == null && (carrying ? rod.ParentInventory?.Owner == tongs : rod.ParentInventory == null),
                    $"Cleanup did not preserve the assignment and pickup state when the reactor {setup}.");
            }
            Item expected = setup is "empty" or "spent inside" || setup == "partly damaged" && LegacyRods ? reactor : crate;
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
        // Keep the first trip outside pickup range while making it cheaper than the backup's.
        var primary = SpawnCharacter("assistant", -edge / 2, compartment: compartment);
        var backup = SpawnCharacter("engineer", -edge, compartment: compartment);
        backup.GodMode = true;
        Vector2 primaryStart = RoomCenter(compartment) - new Vector2(edge / 2, 0);
        SuspendNativeEvacuation(primary);
        SuspendNativeEvacuation(backup);
        var crate = SpawnItem(CrateId, edge - 30, compartment);
        // Idle movement between detection and bidding can make the backup's trip cheaper.
        void PositionCandidates()
        {
            if (onOutpost || CleanupObjective(primary) != null || CleanupObjective(backup) != null) { return; }
            primary.TeleportTo(primaryStart);
            backup.TeleportTo(RoomCenter(compartment) - new Vector2(edge, 0));
        }
        PositionCandidates();
        var rod = SpawnItem(SpentRodId, edge, compartment);
        rod.AddTag(Active);
        Until(() => ReferenceEquals(Assigned(), primary), 2,
            "The assistant with lower subjective threat did not get the initial cleanup assignment.", PositionCandidates);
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
        Hull storage = compartment.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(h => h.Submarine == compartment.Submarine && h.WaterPercentage < 5 && h.WorldRect.Width >= 160)
            .OrderBy(h => Vector2.DistanceSquared(RoomCenter(h), RoomCenter(compartment))).First();
        float near = RoomCenter(compartment).X < RoomCenter(storage).X ? -55 : 55;
        var player = SpawnCharacter("captain", near, player: true, compartment: storage);
        var first = SpawnItem(CrateId, near, storage);
        var second = SpawnItem(CrateId, -near, storage);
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
        Until(() => HasPreferredFirefighterObjective(primary), 2, "The engineer did not get the preferred firefighting assignment.");
        if (onOutpost) { primary.Kill(CauseOfDeathType.Drowning, null, log: false); }
        else
        {
            Check(primary.Inventory.TryPutItem(cuffs!, primary, Hands), "Could not cuff the first firefighter.");
            Until(() => primary.IsHandcuffed, 1, "The firefighter fixture was not handcuffed.");
        }
        Until(() => HasPreferredFirefighterObjective(backup) && !HasPreferredFirefighterObjective(primary), 3,
            "Preferred firefighting did not pass to the backup.");
        backup.Kill(CauseOfDeathType.Drowning, null, log: false);
        Until(() => !HasPreferredFirefighterObjective(backup), 2, "The preferred firefighting assignment survived without an available responder.");
        fire.Remove();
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
        catch
        {
            foreach (var entry in captured.Where(e => e.GetType().Name is "RodCleanupStarted" or "RodCleanupFinished"))
            {
                Console.Error.WriteLine($"  {entry.GetType().Name} rod={(Property(entry, "Rod") as Item)?.ID} " +
                    $"worker={(Property(entry, "Responder") as Character)?.ID}");
            }
            throw;
        }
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
