using System.Collections;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private enum Recovery { Handoff, Loaded, Bag, Wake, Player, Cancel, Stores, Unsafe, Enemy, Donate, Spare }

    private void RecoverTreatment(Recovery mode)
    {
        RemoveDecontaminationSupplies();
        var worker = SpawnCharacter("engineer", -170);
        var patient = SpawnCharacter("assistant", 0);
        bool player = mode is Recovery.Player or Recovery.Bag;
        var holder = SpawnCharacter("assistant", 165, player: player);
        HoldPosition(worker);
        HoldPosition(patient);
        if (!player) { HoldPosition(holder); }
        var observer = SpawnCharacter("assistant", -50, player: true);
        var counter = CarryCounter(observer);
        Contaminate(patient, 40);
        Until(() => Knows(worker, patient) && (player || Knows(holder, patient)), 5, "Missing contamination report.");
        counter.Remove();
        // Keep a player nearby so the server continues simulating the body, clear of the spray.
        observer.TeleportTo(RoomCenter(room) - new Vector2(220, 0));
        bool loaded = mode is Recovery.Loaded or Recovery.Wake;
        var sprayer = SpawnItem(SprayerId, -140);
        var tank = SpawnItem(DeconsolId, 165);
        bool awake = mode is Recovery.Donate or Recovery.Spare;
        var supply = loaded || awake || mode == Recovery.Enemy ? sprayer : tank;
        Item? wrong = null;
        if (awake || mode == Recovery.Enemy)
        {
            wrong = SpawnItem("ethanol".ToIdentifier(), 165);
            Check(sprayer.OwnInventory.TryPutItem(wrong, null), "Could not load the incompatible tank.");
        }
        if (loaded) { Check(sprayer.OwnInventory.TryPutItem(tank, null), "Could not load the sprayer."); }
        if (mode == Recovery.Handoff)
        {
            Check(holder.Inventory.TryPutItem(tank, holder, new[] { InvSlotType.Any }), "Could not give the first worker Deconsol.");
            Free(holder);
            Until(() => Property(TreatmentOf(holder), "Tank") == tank, 4, "The first worker did not reserve Deconsol.");
        }
        if (mode == Recovery.Enemy) { holder.TeamID = CharacterTeamType.Team2; }
        if (mode is Recovery.Loaded or Recovery.Enemy) { holder.Kill(CauseOfDeathType.Unknown, null); }
        else if (!awake)
        {
            holder.Oxygen = -40;
            Until(() => holder.IsUnconscious && !holder.IsDead, 1, "The holder did not lose consciousness.");
        }
        Item? bag = null;
        if (mode == Recovery.Bag)
        {
            bag = SpawnItem("duffelbag".ToIdentifier(), 165);
            Check(holder.Inventory.TryPutItem(bag, holder, Hands) && bag.OwnInventory.TryPutItem(tank, holder),
                "Could not prepare the carried bag.");
        }
        else if (mode != Recovery.Handoff)
        {
            Check(holder.Inventory.TryPutItem(supply, holder, new[] { InvSlotType.Any }) ||
                holder.Inventory.TryPutItem(supply, holder, Hands), "Could not store the supply on the holder.");
        }
        var spare = mode == Recovery.Spare ? SpawnItem(SprayerId, -150) : null;
        var ordinary = mode == Recovery.Stores ? SpawnItem(DeconsolId, 220) : null;
        FireSource? fire = null;
        if (mode == Recovery.Unsafe)
        {
            var remote = room.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
                .First(other => other.Submarine == outpost && other.WorldRect.Width > 150);
            SpawnItem(DeconsolId, 0, remote);
            fire = new FireSource(RoomCenter(remote), remote) { DamagesCharacters = false, DamagesItems = false };
        }
        Check(supply.GetRootInventoryOwner() == holder, "The supply is no longer on its holder.");
        try
        {
            Free(worker);
            // Sample supply selection with the fire present before vanilla firefighting
            // can preempt treatment. Resume the normal simulation after removing it.
            if (fire != null)
            {
                for (int i = 0; i < 5 && TreatmentOf(worker) == null; i++) { RunPluginUpdate(); }
            }
            Until(() =>
            {
                KeepDown();
                return TreatmentOf(worker) != null;
            }, 4, null);
        }
        finally { fire?.Remove(); }
        var job = TreatmentOf(worker);
        Check(job != null && Property(job, "Tank") == (ordinary ?? tank) && Property(job, "Device") == (spare ?? sprayer) &&
            TreatmentOf(holder) == null && (mode == Recovery.Donate ? supply.ParentInventory == null : supply.GetRootInventoryOwner() == holder),
            $"Could not assign the expected supplies. Owner {supply.GetRootInventoryOwner()}, unconscious {holder.IsUnconscious}.");
        if (mode is Recovery.Cancel or Recovery.Wake or Recovery.Player)
        {
            if (mode == Recovery.Cancel)
            {
                HoldPosition(worker);
                Until(() => TreatmentOf(worker) == null, 2, "The order did not release the equipment.");
            }
            // Keep both participants outside native inventory reach through the wake transition.
            // Use the occupied deck height. The hull also contains space below the platform.
            var deck = new Vector2(room.WorldPosition.X, patient.WorldPosition.Y);
            holder.TeleportTo(deck + new Vector2(160, 0));
            worker.TeleportTo(deck - new Vector2(170, 0));
            holder.Oxygen = 100;
            Until(() => !holder.IsUnconscious, 1, "The holder did not wake.");
            Advance(0.1f);
            if (mode != Recovery.Wake)
            {
                Check(supply.GetRootInventoryOwner() == holder && TreatmentOf(worker) != job,
                    "An interrupted task or a waking player lost the reserved supply.");
                return;
            }
            Check(sprayer.ParentInventory == null && tank.ParentInventory == sprayer.OwnInventory &&
                TreatmentOf(worker) == job, "The awake NPC did not drop the intact sprayer for the same job.");
        }
        Until(() =>
        {
            KeepDown();
            return ContaminationOf(patient) <= 0 || TreatmentOf(worker) != job;
        }, 30, null);
        Check(ContaminationOf(patient) <= 0 && (ordinary ?? tank).Condition < tank.MaxCondition,
            $"The recovery did not finish treatment. Supply owner {supply.GetRootInventoryOwner()}, " +
            $"access {worker.CanAccessInventory(holder.Inventory)}, visible {worker.CanSeeTarget(holder)}, " +
            $"enabled {holder.Enabled}, interact {worker.CanInteractWith(holder)}, usable {supply.IsInteractable(worker)}, charge {tank.Condition}.");
        if (wrong != null)
        {
            Until(() => TreatmentOf(worker) == null && (spare ?? sprayer).ParentInventory == null, 4,
                "The worker kept the borrowed sprayer after treatment.");
            Check(wrong.Condition == wrong.MaxCondition && (spare == null ? wrong.ParentInventory == null :
                wrong.ParentInventory == sprayer.OwnInventory && sprayer.GetRootInventoryOwner() == holder),
                "The incompatible tank was used or the worker bypassed ordinary equipment.");
        }
        if (bag != null) { Check(bag.GetRootInventoryOwner() == holder, "The bag moved with its contents."); }
        if (ordinary != null) { Check(tank.GetRootInventoryOwner() == holder, "Ordinary supplies were bypassed."); }

        void KeepDown()
        {
            if (!awake && !holder.IsDead && mode is not (Recovery.Wake or Recovery.Player or Recovery.Cancel)) { holder.Oxygen = -40; }
        }
        static void Free(Character npc) => ((HumanAIController)npc.AIController).ObjectiveManager.ClearForcedOrder();
    }

    private void ConsecutiveTreatments()
    {
        RemoveDecontaminationSupplies();
        var worker = SpawnCharacter("engineer", 0);
        var first = SpawnCharacter("assistant", -115);
        var second = SpawnCharacter("assistant", 120);
        HoldPosition(first);
        HoldPosition(second);
        var sprayer = SpawnItem(SprayerId, 0);
        var tank = SpawnItem(DeconsolId, 0);
        Check(sprayer.OwnInventory.TryPutItem(tank, null), "Could not load the shared sprayer.");
        ReportCharacter(worker, first);
        Until(() => TreatmentOf(worker) != null && sprayer.GetRootInventoryOwner() == worker, 6, "No first treatment.");
        var original = TreatmentOf(worker);
        ReportCharacter(worker, second);
        Until(() => TreatmentOf(worker) != original, 25, "The first treatment did not end.");
        Check(ContaminationOf(first) <= 0 && Property(TreatmentOf(worker), "Target") == second &&
            sprayer.GetRootInventoryOwner() == worker, "The worker discarded the sprayer between patients.");
        Until(() => ContaminationOf(second) <= 0 && sprayer.ParentInventory == null, 25,
            "The sprayer was not released after the second patient.");
        Check(tank.ParentInventory == sprayer.OwnInventory, "The worker unloaded the borrowed device.");
    }

    private void RemoteSuitThreat()
    {
        var worker = SpawnCharacter("engineer", -60);
        var holder = SpawnCharacter("assistant", 0);
        HoldPosition(worker);
        HoldPosition(holder);
        var distant = SpawnCharacter("assistant", 0, compartment: NearbyRoom(room));
        HoldPosition(distant);
        var suit = SpawnItem(SuitId, 0);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0), null), "Missing oxygen.");
        }
        Check(holder.Inventory.TryPutItem(suit, holder, new[] { InvSlotType.OuterClothes }), "Could not equip donor.");
        var tasks = Field(ModUpdate.Target, "tasks")!;
        bool Offered() => (bool)tasks.GetType().GetMethod("CanPlan", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(tasks, new object[] { suit, worker })!;
        Check(Offered(), "Safe donor could not lend the suit.");
        ReportCharacter(holder, distant);
        Check(!Offered(), "The owner ignored a known threat in another compartment.");
        holder.Oxygen = -40;
        Until(() => holder.IsUnconscious, 2, "The donor did not lose consciousness.");
        Check(Knows(holder, distant) && !Offered(), "Loss of consciousness bypassed known danger.");
    }

    private void NearbySuitTransfer()
    {
        var worker = SpawnCharacter("engineer", -35);
        var holder = SpawnCharacter("assistant", 20);
        HoldPosition(holder);
        var suit = SpawnItem(SuitId, 0);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0), null), "Missing oxygen.");
        }
        Check(holder.Inventory.TryPutItem(suit, holder, new[] { InvSlotType.OuterClothes }), "Could not equip donor.");
        var protection = Field(ModUpdate.Target, "protection")!;
        var tasks = Field(ModUpdate.Target, "tasks")!;
        var equipment = ModAssembly.GetType("EnhancedReactorAI.OutpostEquipment", true)!;
        var nearby = equipment.GetMethod("EquipNearbySuit", BindingFlags.Static | BindingFlags.NonPublic)!;
        bool Request() => (bool)nearby.Invoke(null, new object[] { worker, new[] { suit }, protection, Array.Empty<Item>() })!;
        Check(!Request() && holder.HasEquippedItem(suit), "Merely searching made the donor remove the suit.");
        var kind = ModAssembly.GetType("EnhancedReactorAI.ResponseTaskKind", true)!;
        var start = tasks.GetType().GetMethod("TryStart", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Check((bool)start.Invoke(tasks, new object?[] { worker, Enum.Parse(kind, "RodAvoidance"),
            new object(), (Action)(() => { }), null })!, "Could not start a response.");
        Check(Request() && worker.HasEquippedItem(suit), "An active responder could not borrow nearby idle protection.");
        var personal = SpawnItem(SuitId, 0);
        Check(holder.Inventory.TryPutItem(personal, holder, Hands), "Could not give the owner a personal suit.");
        var equip = protection.GetType().GetMethod("Equip", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Check((bool)equip.Invoke(protection, new object[] { holder, personal, Array.Empty<Item>() })! &&
            !((IDictionary)Field(protection, "loans")!).Contains(holder), "Personal gear was recorded as a loan.");
    }

    private void SharingRules()
    {
        var worker = SpawnCharacter("engineer", -50);
        var holder = SpawnCharacter("assistant", 0);
        var player = SpawnCharacter("assistant", 70, player: true);
        HoldPosition(worker);
        HoldPosition(holder);
        var tasks = Field(ModUpdate.Target, "tasks")!;
        bool Offered(Item item) => (bool)tasks.GetType().GetMethod("CanPlan", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(tasks, new object[] { item, worker })!;
        var tank = SpawnItem(DeconsolId, 0);
        Check(holder.Inventory.TryPutItem(tank, holder, new[] { InvSlotType.Any }) && Offered(tank),
            "An unrelated wait order blocked a voluntary handoff.");
        var manager = ((HumanAIController)holder.AIController).ObjectiveManager;
        manager.SetForcedOrder(new AIObjectiveGetItem(holder, tank, manager, true, 1f));
        Check(!Offered(tank) && tank.GetRootInventoryOwner() == holder, "The requested item was still needed by an order.");
        HoldPosition(holder);
        var suit = Wear(holder);
        var personal = Wear(player);
        Check(Offered(suit) && !Offered(personal), "Incorrect permission to request worn protection.");
        holder.Oxygen = player.Oxygen = -40;
        Until(() => holder.IsUnconscious && player.IsUnconscious, 2, "Both holders must pass out.");
        Check(Offered(suit) && !Offered(personal), "The unconscious player's suit was exposed or the NPC suit was unavailable.");
        var protection = Field(ModUpdate.Target, "protection")!;
        var equip = protection.GetType().GetMethod("Equip", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Check((bool)equip.Invoke(protection, new object[] { worker, suit, Array.Empty<Item>() })! &&
            worker.HasEquippedItem(suit) && player.HasEquippedItem(personal), "The safe suit transfer failed.");

        Item Wear(Character owner)
        {
            var item = SpawnItem(SuitId, 0);
            if (!item.OwnInventory.AllItems.Any())
            {
                Check(item.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0), null), "Missing oxygen.");
            }
            Check(owner.Inventory.TryPutItem(item, owner, new[] { InvSlotType.OuterClothes }), "Could not equip suit.");
            return item;
        }
    }

    private void RecoveryAccess()
    {
        var worker = SpawnCharacter("assistant", 0);
        var holder = SpawnCharacter("assistant", 50);
        HoldPosition(worker);
        HoldPosition(holder);
        var equipment = ModAssembly.GetType("EnhancedReactorAI.OutpostEquipment", true)!;
        var available = equipment.GetMethod("IsAvailableTo", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool CanUse(Item item) => (bool)available.Invoke(null, new object[] { item, worker, false })!;
        var tank = SpawnItem(DeconsolId, 0);
        var suit = SpawnItem(SuitId, 0);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0), null), "Could not supply oxygen.");
        }
        var cuffs = SpawnItem("handcuffs".ToIdentifier(), 0);
        Check(holder.Inventory.TryPutItem(suit, holder, new[] { InvSlotType.OuterClothes }) &&
            holder.Inventory.TryPutItem(tank, holder, new[] { InvSlotType.Any }), "Could not prepare protected holder.");
        Check(!CanUse(tank), "A conscious character's supplies were available.");
        holder.CharacterHealth.Stun = 1;
        Check(holder.Stun > 0 && !holder.IsUnconscious, "Could not stun the conscious holder.");
        Check(!CanUse(tank), "A short stun exposed the inventory.");
        holder.CharacterHealth.Stun = 0;
        Check(holder.Inventory.TryPutItem(cuffs, holder, Hands), "Could not restrain the holder.");
        Until(() => holder.IsHandcuffed, 1, "The holder did not become restrained.");
        Check(!CanUse(tank), "Restraint made the holder's supplies available.");
        cuffs.Drop(holder);
        holder.Oxygen = -40;
        Until(() => holder.IsUnconscious, 1, "The holder did not pass out.");
        Check(CanUse(tank) && !CanUse(suit), "The worker could strip a live holder or could not get Deconsol.");
        holder.TeamID = CharacterTeamType.Team2;
        worker.TeamID = CharacterTeamType.Team1;
        Check(!CanUse(tank), "The worker could loot hostile equipment.");
        holder.TeamID = CharacterTeamType.Team1;
        holder.Inventory.Locked = true;
        Check(!CanUse(tank), "The worker could use locked supplies.");
        holder.Inventory.Locked = false;
        var bag = SpawnItem("duffelbag".ToIdentifier(), 0);
        Check(holder.Inventory.TryPutItem(bag, holder, Hands) && bag.OwnInventory.TryPutItem(tank, holder),
            "Could not prepare the nested tank.");
        bag.OwnInventory.Locked = true;
        Check(!CanUse(tank), "The worker could open a locked bag.");
        bag.OwnInventory.Locked = false;
        Check(CanUse(tank), "Unlocking the bag did not restore access.");
        holder.Kill(CauseOfDeathType.Unknown, null);
        Check(CanUse(suit), "The dead holder's usable protection was excluded.");
    }

    private void RecoverCounter()
    {
        var hull = GetSubmarineRoom();
        var existing = Item.ItemList.Where(item => item.Submarine == hull.Submarine &&
            item.Prefab.Identifier == GeigerId && !item.NonInteractable).ToArray();
        foreach (var item in existing) { item.NonInteractable = true; }
        try
        {
            var first = SpawnCharacter("engineer", -45, compartment: hull);
            var second = SpawnCharacter("medicaldoctor", 45, compartment: hull);
            var holder = SpawnCharacter("assistant", 0, player: true, compartment: hull);
            var counter = CarryCounter(holder);
            // Let the native safety check finish before the counter becomes available.
            Until(() => Idle(first) && Idle(second), 6, "The two counter seekers did not become idle.");
            holder.Oxygen = -40;
            Until(() => holder.IsUnconscious, 1, "The player did not pass out.");
            RunNpcCounters(searchNow: true);
            Check(Pickups().Count == 1, "The crew did not share a single reservation.");
            Until(() => counter.ParentInventory?.Owner == first || counter.ParentInventory?.Owner == second,
                5, "Neither crew member collected the unconscious player's counter.");

            static bool Idle(Character npc) =>
                ((HumanAIController)npc.AIController).ObjectiveManager.CurrentObjective is AIObjectiveIdle;
        }
        finally { foreach (var item in existing) { item.NonInteractable = false; } }
    }

    private void RecoverCrate()
    {
        var hull = GetSubmarineRoom();
        var existing = Item.ItemList.Where(item => item.Submarine == hull.Submarine && !item.NonInteractable &&
            (item.Prefab.Identifier == CrateId || item.GetComponent<Deconstructor>() != null)).ToArray();
        foreach (var item in existing) { item.NonInteractable = true; }
        try
        {
            var worker = SpawnCharacter("engineer", -30, compartment: hull);
            worker.GodMode = true;
            SuspendNativeEvacuation(worker);
            var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
            manager.AddObjective(new AIObjectiveGoTo(worker, worker, manager, repeat: true)
            {
                OverridePriority = AIObjectiveManager.HighestOrderPriority
            });
            var tongs = SpawnItem(TongsId, -30, hull);
            Check(worker.Inventory.TryPutItem(tongs, worker, Hands), "Could not equip the crate handler.");
            var holder = SpawnCharacter("assistant", 20, player: true, compartment: hull);
            var crate = SpawnItem(CrateId, 40, hull);
            holder.Kill(CauseOfDeathType.Unknown, null);
            Check(holder.Inventory.TryPutItem(crate, holder, Hands), "Could not give the body a crate.");
            var rod = SpawnItem(SpentRodId, -55, hull);
            rod.Condition = 0;
            Check(rod.HasTag(Active), "The depleted rod was not active.");
            RunPluginUpdate();
            Until(() => crate.GetRootInventoryOwner() == worker, 8,
                "The engineer did not take the empty crate from the dead player.");
            Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 20,
                "The worker did not recover and use the dead player's crate.");
        }
        finally { foreach (var item in existing) { item.NonInteractable = false; } }
    }

    private void RecoverTongs()
    {
        RemoveEmergencyGear();
        SpawnCharacter("assistant", -210, player: true).GodMode = true;
        var worker = SpawnCharacter("engineer", -160);
        worker.GodMode = true;
        SuspendNativeEvacuation(worker);
        var holder = SpawnCharacter("assistant", -100);
        HoldPosition(worker);
        HoldPosition(holder);
        var tongs = SpawnItem(TongsId, -100);
        var crate = SpawnItem(CrateId, 45);
        holder.Kill(CauseOfDeathType.Unknown, null);
        Check(holder.Inventory.TryPutItem(tongs, holder, Hands), "Could not give the body tongs.");
        var rod = SpawnItem(SpentRodId, 175);
        // Align the pickup with the direct route so the optional grip improves its cost.
        worker.TeleportTo(RoomCenter(room) - new Vector2(160, 0));
        holder.TeleportTo(RoomCenter(room) - new Vector2(100, 0));
        ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder();
        RunPluginUpdate();
        var jobs = (IDictionary)Field(Field(ModUpdate.Target, "cleanup"), "jobs")!;
        Until(() => jobs.Contains(rod), 3, "No cleanup assignment for the exposed rod.");
        Check(Property(jobs[rod], "Tongs") == tongs, "The planned grip did not use the dead responder's tongs.");
        Until(() => rod.ParentInventory?.Owner == tongs && worker.HasEquippedItem(tongs), 10,
            "The worker did not pick up the rod with the recovered tongs.");
        Until(() => rod.ParentInventory?.Owner == crate && crate.HasTag(Shielding), 20,
            "The worker did not finish cleanup after collecting the tongs.");
        Until(() => tongs.ParentInventory == null, 5, "The worker kept the borrowed empty tongs.");
    }
}
