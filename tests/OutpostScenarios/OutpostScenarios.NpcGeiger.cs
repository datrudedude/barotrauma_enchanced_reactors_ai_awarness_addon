using System.Collections;
using System.Reflection;
using Barotrauma;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private void GeigerStock()
    {
        var engineer = SpawnCharacter("engineer", -60);
        var guard = SpawnCharacter("securityofficer", 35);
        var full = SpawnCharacter("securityofficer", 75);
        var medic = SpawnCharacter("medicaldoctor", 0);
        foreach (var npc in new[] { engineer, guard, full, medic }) { HoldPosition(npc); }
        for (int i = 0; i < full.Inventory.Capacity; i++)
        {
            if (full.Inventory.SlotTypes[i] != InvSlotType.Any) { continue; }
            var filler = SpawnItem("wrench".ToIdentifier(), 75);
            Check(full.Inventory.TryPutItem(filler, i, false, false, full), "Could not fill the guard's inventory.");
        }

        var cabinet = SpawnItem("mediumsteelcabinet".ToIdentifier(), -70);
        cabinet.AddTag("engcab".ToIdentifier());
        var existing = SpawnItem(GeigerId, -70);
        Check(cabinet.OwnInventory.TryPutItem(existing, user: null), "Could not stock the fixture cabinet.");
        var stock = ModAssembly.GetType("EnhancedReactorAI.OutpostEquipment", throwOnError: true)!
            .GetMethod("Stock", BindingFlags.Static | BindingFlags.NonPublic)!;
        Stock();
        Check(Counters(engineer) == 1 && Counters(guard) == 1 && Counters(full) == 0 && Counters(medic) == 0,
            "Counter issue did not respect job or free slots.");
        Check(CabinetCounters().Length == 2 && CabinetCounters().Contains(existing), "Stock did not preserve and top up the cabinet counters.");
        Stock();
        Check(Counters(engineer) == 1 && Counters(guard) == 1 && CabinetCounters().Length == 2, "Stock duplicated counters.");

        foreach (var counter in CabinetCounters()) { counter.Remove(); }
        for (int i = 0; i < cabinet.OwnInventory.Capacity; i++)
        {
            if (cabinet.OwnInventory.GetItemAt(i) != null ||
                cabinet.OwnInventory.HowManyCanBePut(ItemPrefab.Prefabs[GeigerId], i, condition: null) <= 0) { continue; }
            var filler = SpawnItem(GeigerId, -70);
            Check(cabinet.OwnInventory.TryPutItem(filler, i, false, false, user: null), "Could not fill the cabinet fixture.");
            filler.Condition = 0;
        }
        int before = Item.ItemList.Count(item => item.Prefab.Identifier == GeigerId);
        Stock();
        Check(Item.ItemList.Count(item => item.Prefab.Identifier == GeigerId) == before, "Stock spawned a counter despite the full cabinet.");

        void Stock()
        {
            var supplies = cabinet.OwnInventory.AllItems.Append(cabinet).ToArray();
            stock.Invoke(null, new object[] { supplies, outpost });
            Entity.Spawner.Update(createNetworkEvents: false);
            foreach (var counter in new[] { engineer, guard }.SelectMany(npc => npc.Inventory.AllItems).Concat(CabinetCounters()))
            {
                if (counter.Prefab.Identifier == GeigerId && !items.Contains(counter)) { items.Add(counter); }
            }
        }

        Item[] CabinetCounters() => cabinet.OwnInventory.AllItems.Where(item => item.Prefab.Identifier == GeigerId && item.Condition > 0).ToArray();
        static int Counters(Character npc) => npc.Inventory.AllItems.Count(item => item.Prefab.Identifier == GeigerId && item.Condition > 0);
    }

    private void GeigerPickup()
    {
        Hull compartment = GetSubmarineRoom();
        var unavailable = Item.ItemList.Where(item => item.Prefab.Identifier == GeigerId && item.Submarine == compartment.Submarine &&
            !item.NonInteractable).ToArray();
        foreach (var item in unavailable) { item.NonInteractable = true; }
        try
        {
            var engineer = SpawnCharacter("engineer", -50, compartment: compartment);
            var medic = SpawnCharacter("medicaldoctor", 45, compartment: compartment);
            var player = SpawnCharacter("captain", -5, player: true, compartment: compartment);
            var privateCounter = CarryCounter(player);
            var drained = SpawnItem(GeigerId, 22, compartment);
            var cabinet = SpawnItem("mediumsteelcabinet".ToIdentifier(), 22, compartment);
            Check(cabinet.OwnInventory.TryPutItem(drained, user: null), "Could not store the exhausted counter.");
            drained.Condition = 0;
            var counter = SpawnItem(GeigerId, 28, compartment);
            counter.Condition = counter.MaxCondition / 2;
            HoldPosition(engineer);
            HoldPosition(medic);
            RunNpcCounters(searchNow: true);
            Check(Pickups().Count == 0 && counter.ParentInventory == null, "The counter search preempted a work order.");
            ((HumanAIController)engineer.AIController).ObjectiveManager.ClearForcedOrder();
            ((HumanAIController)medic.AIController).ObjectiveManager.ClearForcedOrder();
            Until(() =>
            {
                var pickups = Pickups();
                if (pickups.Count == 1 && pickups.Keys.OfType<Character>().Single() is { } owner)
                {
                    Check(Property(pickups[owner], "Item") == counter, "The NPC reserved an unavailable counter.");
                    owner.TeleportTo(counter.WorldPosition + new Vector2(0, 15));
                }
                else { Check(pickups.Count < 2, "Two crew members reserved the same counter."); }
                return counter.ParentInventory?.Owner is Character npc && (npc == engineer || npc == medic);
            }, 12, "The crew did not take the partially charged counter.");
            Check(privateCounter.ParentInventory?.Owner == player, "The counter search moved a player's counter.");
            Check(drained.ParentInventory?.Owner == cabinet,
                $"The counter search moved an exhausted counter. Charge: {drained.Condition}, parent: {drained.ParentInventory?.Owner}.");
        }
        finally
        {
            foreach (var item in unavailable) { item.NonInteractable = false; }
        }
    }

    private void GeigerSchedule()
    {
        var npc = SpawnCharacter("assistant", 0);
        HoldPosition(npc);
        var counter = CarryCounter(npc, active: false);
        var state = RegisterCounter(npc);
        double now = Timing.TotalTimeUnpaused;
        SetCounterField(state, "NextScan", now + 70);
        var crate = SpawnItem(CrateId, 30);
        RunNpcCounters();
        Check(Field(state, "Cautious") is true && (double)Field(state, "NextScan")! <= Timing.TotalTimeUnpaused + 35 &&
            !IsCounterOn(counter), "A nearby crate did not shorten the cooldown without starting a scan.");

        var nausea = AfflictionPrefab.Prefabs["nausea".ToIdentifier()];
        npc.CharacterHealth.ApplyAffliction(null, nausea.Instantiate(12));
        Until(() => IsCounterOn(counter), 2, "New nausea did not start a scan.");
        double stop = (double)Field(state, "ScanUntil")!;
        Check(stop >= Timing.TotalTimeUnpaused + 11, "New nausea did not start a longer scan.");
        Advance(2);
        Check((double)Field(state, "ScanUntil")! == stop && Field(state, "OwnsSwitch") is true,
            "A persistent symptom altered the active scan.");
        npc.CharacterHealth.RemoveAllAfflictions();
        counter.Drop(npc);
        RunNpcCounters();
        Check(!IsCounterOn(counter), "The dropped, automatically switched counter was left on.");

        var other = SpawnCharacter("assistant", 30);
        HoldPosition(other);
        counter = CarryCounter(other, active: false);
        var otherState = RegisterCounter(other);
        SetCounterField(otherState, "NextScan", Timing.TotalTimeUnpaused + 60);
        var sick = SpawnCharacter("assistant", 70, player: true);
        sick.CharacterHealth.ApplyAffliction(null, nausea.Instantiate(12));
        RunNpcCounters();
        Check(!IsCounterOn(counter), "An NPC reacted to another character's hidden nausea.");
        var vomiting = nausea.PeriodicEffects.SelectMany(effect => effect.StatusEffects).Single(effect => effect.Duration == 2);
        StatusEffect.DurationList.Add(new DurationListElement(vomiting, sick, new[] { sick }, vomiting.Duration, null));
        Until(() => IsCounterOn(counter), 1.5f, "The NPC did not react to visible vomiting.");

        var manual = SpawnCharacter("assistant", -60);
        HoldPosition(manual);
        counter = CarryCounter(manual);
        Advance(2);
        Check(IsCounterOn(counter) && Field(RegisterCounter(manual), "OwnsSwitch") is false,
            "Automation took over a counter that was already switched on.");
    }

    private void GeigerPickupNeedsInventorySlot()
    {
        Hull compartment = GetSubmarineRoom();
        var npc = SpawnCharacter("engineer", -45, compartment: compartment);
        HoldPosition(npc);
        Item? filler = null;
        int freed = -1;
        for (int i = 0; i < npc.Inventory.Capacity; i++)
        {
            if (npc.Inventory.SlotTypes[i] != InvSlotType.Any) { continue; }
            filler = SpawnItem("wrench".ToIdentifier(), -45, compartment);
            Check(npc.Inventory.TryPutItem(filler, i, false, false, npc), "Could not fill an ordinary slot.");
            freed = i;
        }
        Check(filler != null && Hands.All(hand => npc.Inventory.GetItemInLimbSlot(hand) == null),
            "The fixture did not leave the two hand slots free.");
        var counter = SpawnItem(GeigerId, -45, compartment);
        var spare = SpawnItem("wrench".ToIdentifier(), -45, compartment);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        manager.ClearForcedOrder();
        Until(() => manager.CurrentObjective is AIObjectiveIdle, 3, "The pickup fixture did not become idle.");
        RunNpcCounters(searchNow: true);
        Check(!Pickups().Contains(npc) && counter.ParentInventory == null, "Free hands started a pickup with no inventory space.");
        filler!.Drop(npc);
        RunNpcCounters(searchNow: true);
        Check(Pickups().Contains(npc), "A free ordinary slot did not allow a pickup.");
        var reserved = (Item)Property(Pickups()[npc], "Item")!;
        Check(npc.Inventory.TryPutItem(spare, freed, false, false, npc), "Could not occupy the slot during pickup.");
        RunNpcCounters();
        Check(!Pickups().Contains(npc) && reserved.ParentInventory?.Owner != npc &&
            Hands.All(hand => npc.Inventory.GetItemInLimbSlot(hand) == null), "The pickup did not give up after losing its inventory slot.");
    }

    private void GeigerPresentation()
    {
        var npc = SpawnCharacter("securityofficer", 0);
        HoldPosition(npc);
        var counter = CarryCounter(npc, active: false);
        var wrench = SpawnItem("wrench".ToIdentifier(), 0);
        wrench.UnequipAutomatically = false;
        var screwdriver = SpawnItem("screwdriver".ToIdentifier(), 0);
        var filler = SpawnItem("wrench".ToIdentifier(), 0);
        var inventory = npc.Inventory;
        Check(inventory.TryPutItem(wrench, npc, new[] { InvSlotType.RightHand }) &&
            inventory.TryPutItem(screwdriver, npc, new[] { InvSlotType.LeftHand }), "Could not equip both hands.");
        var state = RegisterCounter(npc);
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var origin = Enumerable.Range(0, inventory.Capacity).Single(index => inventory.GetItemAt(index) == counter);
        ResumeIdling();
        SetCounterField(state, "NextScan", Timing.TotalTimeUnpaused);
        RunNpcCounters();
        Check(IsCounterOn(counter) && inventory.GetItemAt(origin) == counter &&
            inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == screwdriver, "The scan swapped out an occupied hand.");

        screwdriver.Drop(npc);
        origin = Enumerable.Range(0, inventory.Capacity).Single(index => inventory.GetItemAt(index) == counter);
        RunNpcCounters();
        Check(InLeftHand() && inventory.GetItemInLimbSlot(InvSlotType.RightHand) == wrench, "The scan did not use the only free hand.");
        int trackedOrigin = DisplayOrigin();
        Check(trackedOrigin == origin && inventory.GetItemAt(origin) == null, "Displaying the counter did not free its ordinary slot.");
        Until(() =>
        {
            double now = Timing.TotalTimeUnpaused;
            if (now >= (double)Field(state, "ScanUntil")!) { return !IsCounterOn(counter); }
            Check(InLeftHand() && IsCounterOn(counter), $"Vanilla interrupted an idle scan after " +
                $"{now - (double)Field(state, "ScanStarted")!:F2}s. Goal: {manager.CurrentObjective?.DebugTag}.");
            return false;
        }, 14, "The idle scan did not end on schedule.");
        Check(!InLeftHand() && !IsCounterOn(counter) && inventory.GetItemAt(origin) == counter && counter.UnequipAutomatically,
            "The completed scan did not return the counter to ordinary inventory.");

        SetCounterField(state, "NextScan", Timing.TotalTimeUnpaused);
        RunNpcCounters();
        origin = DisplayOrigin();
        Check(InLeftHand() && inventory.TryPutItem(filler, origin, false, false, npc), "Could not occupy the counter's old slot.");
        HoldPosition(npc);
        RunPluginUpdate();
        Check(!InLeftHand() && IsCounterOn(counter) && counter.ParentInventory == inventory && inventory.GetItemAt(origin) == filler &&
            counter.UnequipAutomatically,
            "A new order did not stow the still-active counter in a different slot.");

        ResumeIdling();
        SetCounterField(state, "ScanUntil", Timing.TotalTimeUnpaused + 20);
        RunNpcCounters();
        Check(InLeftHand(), "The idle NPC did not display the counter again.");
        for (int i = 0; i < inventory.Capacity; i++)
        {
            if (inventory.SlotTypes[i] != InvSlotType.Any || inventory.GetItemAt(i) != null) { continue; }
            var item = SpawnItem("wrench".ToIdentifier(), 0);
            Check(inventory.TryPutItem(item, i, false, false, npc), "Could not fill the remaining ordinary slot.");
        }
        HoldPosition(npc);
        RunPluginUpdate();
        Check(counter.ParentInventory == null && !IsCounterOn(counter) && inventory.GetItemInLimbSlot(InvSlotType.RightHand) == wrench,
            "The NPC did not drop and switch off the counter with no room to stow it.");

        bool InLeftHand() => inventory.GetItemInLimbSlot(InvSlotType.LeftHand) == counter;
        int DisplayOrigin() => (int)Property(((IDictionary)Field(NpcCounters, "displayed")!)[npc], "OriginalSlot")!;
        void ResumeIdling()
        {
            manager.ClearForcedOrder();
            Until(() => manager.CurrentObjective is AIObjectiveIdle { Behavior: not AIObjectiveIdle.BehaviorType.StayInHull }, 3,
                "The fixture NPC did not resume wandering.");
        }
    }

    private void AutonomousGeiger()
    {
        ResetRadiationResponse();
        var npc = SpawnCharacter("assistant", -125);
        var first = SpawnCharacter("assistant", -155, player: true);
        var second = SpawnCharacter("assistant", 165, player: true);
        HoldPosition(npc);
        var counter = CarryCounter(npc, active: false);
        var state = RegisterCounter(npc);
        float charge = counter.Condition;
        Contaminate(first, 45);
        Contaminate(second, 45);
        SetCounterField(state, "NextScan", Timing.TotalTimeUnpaused);
        Until(() => Knows(npc, first), 4, "An ordinary NPC scan did not discover the nearby source.");
        npc.TeleportTo(RoomCenter(room) + new Vector2(130, 0));
        Until(() => Knows(npc, second), 4, "The known hazard did not keep the counter active for another reading.");
        Decontaminate(first);
        npc.TeleportTo(RoomCenter(room) + new Vector2(-125, 0));
        Until(() => !Knows(npc, first), 6, "The NPC counter did not verify the all-clear.");
        Check(Knows(npc, second) && IsCounterOn(counter), "The all-clear erased the other source or stopped the scan.");
        Check(counter.Condition == charge, "Enhanced Reactors drained the NPC's counter.");
    }

    private object NpcCounters => Field(ModUpdate.Target, "npcCounters")!;

    private IDictionary Pickups() => (IDictionary)Field(NpcCounters, "pickups")!;

    private void RunNpcCounters(bool searchNow = false)
    {
        SetCounterField(NpcCounters, "nextUpdate", 0d);
        if (searchNow) { SetCounterField(NpcCounters, "nextSearch", 0d); }
        RunPluginUpdate();
    }

    private object RegisterCounter(Character npc)
    {
        RunNpcCounters();
        return ((IDictionary)Field(NpcCounters, "users")!)[npc] ??
            throw new InvalidOperationException("NPC did not register the counter in its inventory.");
    }

    private static bool IsCounterOn(Item counter)
    {
        var component = counter.GetComponentByName("GreaterComponent".ToIdentifier())!;
        return component.SerializableProperties["timeframe".ToIdentifier()].GetValue(component) is 1f;
    }

    private static void SetCounterField(object instance, string name, double value) =>
        instance.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(instance, value);
}
