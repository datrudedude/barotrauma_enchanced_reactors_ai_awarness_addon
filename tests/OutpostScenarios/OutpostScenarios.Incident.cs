using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private void ManualCarryExposure()
    {
        var carrier = SpawnCharacter("captain", 0, player: true);
        EquipProtection(carrier);
        var witness = SpawnCharacter("assistant", 60, player: true);
        var tongs = SpawnItem(TongsId, 0);
        var rod = SpawnItem(RodId, 0);
        EnhancedReactorAI.ManualRod.Activate(rod, items.Add);
        EnhancedReactorAI.ManualRod.Activate(rod, _ => throw new InvalidOperationException("Duplicate emitter."));
        Check(tongs.OwnInventory.TryPutItem(rod, null) && carrier.Inventory.TryPutItem(tongs, carrier, Hands),
            "Could not carry the debug rod.");
        float dose = witness.CharacterHealth.GetAfflictionStrengthByIdentifier(RadiationSickness);
        Advance(2);
        Check(rod.GetRootInventoryOwner() == carrier && rod.HasTag(Active) && rod.HasTag("provocative".ToIdentifier()) &&
            rod.GetComponent<LightComponent>().IsOn && rod.OwnInventory.AllItems.Count() == 1 &&
            witness.CharacterHealth.GetAfflictionStrengthByIdentifier(RadiationSickness) > dose + 1 &&
            ContaminationOf(witness) > 0, "The debug rod produced a warning without real ER exposure.");
    }

    private Item HoldExtinguisher(Character npc)
    {
        var extinguisher = SpawnItem("extinguisher".ToIdentifier(), 0, npc.CurrentHull);
        extinguisher.UnequipAutomatically = false;
        Check(npc.Inventory.TryPutItem(extinguisher, npc, extinguisher.AllowedSlots) &&
            Hands.All(h => npc.Inventory.GetItemInLimbSlot(h) == extinguisher), "Expected a real two-handed extinguisher.");
        return extinguisher;
    }

    private void FillPockets(Character npc)
    {
        for (int i = 0; i < npc.Inventory.Capacity; i++)
        {
            if (npc.Inventory.SlotTypes[i] != InvSlotType.Any || npc.Inventory.GetItemAt(i) != null) { continue; }
            var filler = SpawnItem("wrench".ToIdentifier(), 0, npc.CurrentHull);
            Check(npc.Inventory.TryPutItem(filler, i, false, false, npc), "Could not fill an ordinary slot.");
        }
    }

    private void HoldWithoutPickup()
    {
        var worker = SpawnCharacter("engineer", 0);
        var suit = SpawnItem(SuitId, 0);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0), null), "Cannot charge suit.");
        }
        var emitter = SpawnItem("irradiator".ToIdentifier(), 0);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var wait = new AIObjectiveGoTo(worker, worker, manager, repeat: true) { OverridePriority = 88 };
        manager.AddObjective(wait);
        manager.SortObjectives();
        SeedEmitter(worker, emitter, room, outpost, "Low", worker.WorldPosition - room.WorldPosition);
        Check(manager.CurrentObjective == wait && worker.CanInteractWith(suit), "No waiting worker with a suit in reach.");
        wait.TryComplete(Step);
        Check(suit.ParentInventory == null && wait.CurrentSubObjective == null,
            "A stationary job took optional gear without a trip.");
    }

    private void IncidentHands()
    {
        var npc = SpawnCharacter("engineer", 0);
        HoldPosition(npc);
        var tool = SpawnItem("wrench".ToIdentifier(), 0);
        var tongs = SpawnItem(TongsId, 0);
        var rod = SpawnItem(RodId, 0);
        var extinguisher = SpawnItem("extinguisher".ToIdentifier(), 0);
        var crate = SpawnItem(CrateId, 0);
        var tank = SpawnItem(DeconsolId, 0);
        var equip = TimingType("ResponseHands").GetMethod("Equip", BindingFlags.NonPublic | BindingFlags.Static)!;
        bool Take(Item item, Item? keep = null) => equip.Invoke(null, new object?[] { npc, item, keep }) is true;
        Check(npc.Inventory.TryPutItem(tool, npc, Hands) && Take(tongs) && npc.HeldItems.Contains(tool),
            "Taking tongs displaced the tool despite a free hand.");
        rod.AddTag(Active);
        Check(tongs.OwnInventory.TryPutItem(rod, null), "Could not load the tongs.");
        Check(!Take(extinguisher) && npc.HeldItems.Contains(tool) && npc.HeldItems.Contains(tongs),
            "A two-handed pickup partially cleared hands despite a protected rod.");
        Check(Take(crate) && npc.HeldItems.Contains(tongs) && !npc.HeldItems.Contains(tool) &&
            tool.ParentInventory == npc.Inventory, "The spare tool was not stowed or the loaded tongs were dropped.");
        Check(!Take(tank, crate) && npc.HeldItems.Contains(crate) && rod.GetRootInventoryOwner() == npc,
            "A refill displaced a reserved crate or rod.");
        crate.Drop(npc);
        rod.Drop(npc);
        tongs.Drop(npc);
        Check(Take(rod) && !Take(extinguisher) && npc.HeldItems.Contains(rod),
            "A required tool displaced a manually carried active rod.");
    }

    private void IncidentSprayer()
    {
        RemoveDecontaminationSupplies();
        var worker = SpawnCharacter("engineer", -85);
        var subject = SpawnCharacter("assistant", 55);
        HoldPosition(worker);
        HoldPosition(subject);
        worker.GodMode = true;
        FillPockets(worker);
        var sprayer = SpawnItem(SprayerId, -55);
        var tank = SpawnItem(DeconsolId, -100);
        var extinguisher = HoldExtinguisher(worker);
        Contaminate(subject, 40);
        SeedPatientKnowledge(worker, subject);
        ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder();
        Until(() => tank.Condition < tank.MaxCondition && ContaminationOf(subject) < 40, 15,
            "The worker did not load and use a sprayer with full pockets and occupied hands.");
        Check(extinguisher.ParentInventory == null && tank.ParentInventory == sprayer.OwnInventory &&
            worker.HeldItems.Contains(sprayer), "The worker lost the refill or kept the two-handed blocker.");
    }

    private void IncidentExtinguisher()
    {
        var hull = LongDeck()[0].CurrentHull;
        var npc = SpawnCharacter("engineer", -60, compartment: hull);
        npc.GodMode = true;
        var tools = Hands.Select(hand =>
        {
            var item = SpawnItem("wrench".ToIdentifier(), -60, hull);
            item.UnequipAutomatically = false;
            Check(npc.Inventory.TryPutItem(item, npc, new[] { hand }), "Cannot occupy a hand.");
            return item;
        }).ToArray();
        var extinguisher = SpawnItem("extinguisher".ToIdentifier(), -60, hull);
        float charge = extinguisher.Condition;
        var rod = SpawnItem(SpentRodId, 25, hull);
        var fire = new FireSource(RoomCenter(hull), hull)
            { Size = new Vector2(70, 30), DamagesCharacters = false, DamagesItems = false };
        ((HumanAIController)npc.AIController).ObjectiveManager.WaitTimer = 0;
        ReportFireAndRod(npc, hull, rod);
        RunPluginUpdate();
        Until(() => extinguisher.Condition < charge, 9, "No actual use of the two-handed tool.");
        Check(tools.All(item => item.ParentInventory == npc.Inventory && !npc.HeldItems.Contains(item)) &&
            Hands.All(hand => npc.Inventory.GetItemInLimbSlot(hand) == extinguisher),
            "The emergency pickup did not stow both old tools and equip the extinguisher.");
    }

    private void IncidentHandoff()
    {
        var shelf = Item.ItemList.First(i => i.Submarine == Submarine.MainSub &&
            i.Prefab.Identifier == "coilgunammoshelf".ToIdentifier() && i.CurrentHull?.RoomName == "roomname.armory");
        var start = GetSubmarineRoom();
        var workers = new[] { SpawnCharacter("engineer", 0, compartment: start), SpawnCharacter("assistant", 15, compartment: start) };
        var crate = SpawnItem(CrateId, 0, shelf.CurrentHull);
        Check(shelf.OwnInventory.TryPutItem(crate, null), "Cannot stock shelf.");
        var rod = new Item(ItemPrefab.Prefabs[SpentRodId], start.Position, start.Submarine);
        items.Add(rod);
        foreach (var npc in workers) { ReportRodAt(npc, rod, start, rod.WorldPosition); }
        RunPluginUpdate();
        var jobs = (System.Collections.IDictionary)Field(Field(ModUpdate.Target, "cleanup"), "jobs")!;
        var job = jobs[rod]!;
        var first = (Character)Property(job, "Responder")!;
        Check(Property(job, "Destination") == crate, "No initial shelf claim.");
        job.GetType().GetMethod("MarkMovementFailed", InternalInstance)!.Invoke(job, new object[] { shelf });
        var goal = CleanupObjective(first)!;
        goal.GetType().GetMethod("Cancel", InternalInstance)!.Invoke(goal, null);
        RunPluginUpdate();
        Check(jobs[rod] is { } replacement && Property(replacement, "Responder") == workers.Single(n => n != first) &&
            Property(replacement, "Destination") == crate, "One worker's failed route excluded the crate for the whole crew.");
    }

    private void IncidentCleanupAir()
    {
        var deck = LongDeck();
        var start = deck[0].CurrentHull;
        var target = Item.ItemList.First(i => i.Submarine == Submarine.MainSub && i.GetComponent<Reactor>() != null).CurrentHull;
        var worker = SpawnCharacter("engineer", deck[0].WorldPosition.X - start.WorldPosition.X, compartment: start);
        var ai = (HumanAIController)worker.AIController;
        worker.GodMode = true;
        var card = SpawnItem("idcard".ToIdentifier(), 0, start);
        Check(worker.Inventory.TryPutItem(card, worker, card.AllowedSlots), "Missing ID card.");
        var suit = ChargedSuit(start, deck[^1].WorldPosition.X - start.WorldPosition.X);
        ChargedDivingGear(start, false, deck[0].WorldPosition.X - start.WorldPosition.X);
        var crate = SpawnItem(CrateId, 0, start);
        var rod = SpawnItem(SpentRodId, 0, target);
        float oxygen = target.Oxygen;
        try
        {
            bool Protected() => HumanAIController.HasDivingGear(worker, AIObjectiveFindDivingGear.GetMinOxygen(worker));
            void LowAir()
            {
                target.Oxygen = target.Volume * 0.04f;
                Check(worker.CurrentHull != target || Protected(), "Worker entered the oxygen-starved room without air.");
            }
            LowAir();
            // A cached unsafe room prevents vanilla GoTo from reaching its gear
            // search at all. CrateRoomBlocked covers that separate refusal.
            ai.ObjectiveManager.WaitTimer = 0;
            ReportRodAt(worker, rod, target, rod.WorldPosition);
            RunPluginUpdate();
            Until(Protected, 12, "Cleanup skipped breathing protection.", LowAir);
            Check(suit.GetRootInventoryOwner() != worker, "The addon fetched a distant Hazmat for air alone.");
            Check(worker.CurrentHull != target, "Worker entered the oxygen-starved room before equipping protection.");
            Until(() => rod.ParentInventory == crate.OwnInventory && crate.HasTag(Shielding), 40,
                "The worker could not finish cleanup in an oxygen-starved room.", LowAir);
        }
        finally { target.Oxygen = oxygen; }
    }

    private void FireThenCrate()
    {
        var shelf = Item.ItemList.First(i => i.Submarine == Submarine.MainSub &&
            i.Prefab.Identifier == "coilgunammoshelf".ToIdentifier() && i.CurrentHull?.RoomName == "roomname.armory");
        var hull = shelf.CurrentHull;
        var worker = SpawnCharacter("engineer", shelf.WorldPosition.X - hull.WorldPosition.X, compartment: hull);
        worker.GodMode = true;
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        HoldPosition(worker);
        var card = SpawnItem("idcard".ToIdentifier(), 0, hull);
        Check(worker.Inventory.TryPutItem(card, worker, card.AllowedSlots), "Missing crew ID card.");
        FillPockets(worker);
        var crate = SpawnItem(CrateId, 0, hull);
        for (int i = 0; i < 7; i++)
        {
            Check(crate.OwnInventory.TryPutItem(SpawnItem(RodId, 0, hull), null), "Could not stock the crate.");
        }
        Check(shelf.OwnInventory.TryPutItem(crate, null), "Could not stock the armory shelf.");
        Advance(1.25f);
        var extinguisher = HoldExtinguisher(worker);
        var rod = SpawnItem(SpentRodId, 20, hull);
        var fire = new FireSource(RoomCenter(hull), hull)
            { Size = new Vector2(65, 30), DamagesCharacters = false, DamagesItems = false };
        manager.ClearForcedOrder();
        manager.WaitTimer = 0;
        float charge = extinguisher.Condition;
        ReportFireAndRod(worker, hull, rod);
        RunPluginUpdate();
        Until(() => extinguisher.Condition < charge, 8, "The firefighter never used the extinguisher.");
        Check(rod.ParentInventory == null && crate.ParentInventory == shelf.OwnInventory, "Cleanup displaced firefighting.");
        Until(() => fire.Removed, 10, "The fire did not go out.");
        Until(() => crate.GetRootInventoryOwner() == worker, 8, "The extinguisher blocked the loaded shelf crate.");
        Check(extinguisher.ParentInventory == null, "No free pocket: the two-handed extinguisher should be on the deck.");
        Until(() => rod.ParentInventory == crate.OwnInventory && crate.HasTag(Shielding), 15,
            "No manual pickup and confirmed shielding after firefighting.");
    }

}
