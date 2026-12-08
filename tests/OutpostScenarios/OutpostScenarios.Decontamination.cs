using System.Collections;
using System.Reflection;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private static readonly Identifier ShowerId = "deconshower".ToIdentifier();
    private static readonly Identifier SprayerId = "sprayer".ToIdentifier();
    private static readonly Identifier DeconsolId = "deconsoltank".ToIdentifier();

    private void ShowerDecontamination()
    {
        RemoveDecontaminationSupplies();
        var subject = SpawnCharacter("assistant", 0);
        var observer = SpawnCharacter("assistant", -100, player: true);
        HoldPosition(subject);
        var shower = SpawnItem(ShowerId, 80);
        shower.GetComponent<Holdable>().AttachToWall();
        var supplyRoom = room.GetConnectedHulls(includingThis: false, ignoreClosedGaps: true)
            .Where(hull => hull.Submarine == outpost && hull.WorldRect.Width >= 160 && hull.WaterPercentage < 5)
            .OrderBy(hull => Vector2.DistanceSquared(hull.WorldPosition, room.WorldPosition)).First();
        var cabinet = SpawnItem("mediumsteelcabinet".ToIdentifier(), 0, supplyRoom);
        var tank = SpawnItem(DeconsolId, 15, supplyRoom);
        Check(cabinet.OwnInventory.TryPutItem(tank, user: null), "Could not store the separate shower tank.");
        tank.Condition = 5f;
        var counter = CarryCounter(observer);
        Contaminate(subject, 40);
        Until(() => Knows(subject, subject), 4, "The subject did not learn of their contamination.");
        counter.Remove();
        ((HumanAIController)subject.AIController).ObjectiveManager.SetForcedOrder(null);
        Until(() => tank.Condition <= 0 && TreatmentOf(subject) == null, 45,
            "The subject did not load the shower, consume the partial tank, and release the job.");
        Check(tank.ParentInventory == shower.OwnInventory && ContaminationOf(subject) is > 1 and < 30,
            $"The partial shower did not leave a treated but contaminated subject ({ContaminationOf(subject)}).");
        Check(Announced(subject, "self.detected") && !Announced(subject, "shower.finished"),
            "A partial shower should only announce the contamination.");
        var refill = SpawnItem(DeconsolId, -85);
        Until(() => ContaminationOf(subject) <= 1 && TreatmentOf(subject) == null, 25,
            "The subject did not resume the shower after new Deconsol arrived.");
        Check(refill.Condition < refill.MaxCondition && refill.ParentInventory == shower.OwnInventory &&
            tank.ParentInventory == null && shower.GetComponent<Controller>().User == null,
            "The shower did not consume the replacement, discard the empty tank, and release the controller.");
        Check(!Knows(subject, subject), "Shower completion did not clear the source from radiation knowledge.");
        Until(() => Announced(subject, "shower.finished"), 2, "The patient did not announce a completed shower.");
        HoldPosition(subject);
        CarryCounter(observer);
        Contaminate(subject, 40);
        Until(() => Knows(subject, subject), 5, "A new contamination did not start a new alert after the shower.");
    }

    private void SprayDecontamination()
    {
        RemoveDecontaminationSupplies();
        var worker = SpawnCharacter("engineer", -85);
        var subject = SpawnCharacter("assistant", 55);
        var observer = SpawnCharacter("assistant", -135, player: true);
        HoldPosition(worker);
        HoldPosition(subject);
        var sprayer = SpawnItem(SprayerId, -55);
        var incompatible = SpawnItem("ethanol".ToIdentifier(), -75);
        Check(sprayer.OwnInventory.TryPutItem(incompatible, worker), "Could not load the incompatible scenario tank.");
        var tank = SpawnItem(DeconsolId, -100);
        tank.Condition = 5f;
        var counter = CarryCounter(observer);
        Contaminate(subject, 40);
        Until(() => Knows(worker, subject), 5, "The engineer did not learn which NPC was contaminated.");
        counter.Remove();
        ((HumanAIController)worker.AIController).ObjectiveManager.SetForcedOrder(null);
        Until(() => tank.Condition <= 0 && TreatmentOf(worker) == null, 20,
            "The engineer did not replace the first tank and suspend work when it emptied.");
        Check(incompatible.ParentInventory == null && ContaminationOf(subject) is > 0 and < 30,
            $"The first tank did not drop the incompatible load and reduce contamination ({ContaminationOf(subject)}).");
        Check(Announced(worker, "spray.started") && !Announced(worker, "spray.finished"),
            "The engineer did not give the correct announcements for a partial dose.");
        var refill = SpawnItem(DeconsolId, -85);
        Until(() => ContaminationOf(subject) <= 0 && TreatmentOf(worker) == null, 25,
            "The engineer did not complete treatment after refilling the sprayer.");
        Check(refill.Condition < refill.MaxCondition && tank.ParentInventory == null && !Knows(worker, subject) &&
            sprayer.GetRootInventoryOwner() != worker, "The completed job did not clear the threat or put equipment away.");
        Until(() => Announced(worker, "spray.finished"), 2, "The engineer did not announce completed treatment.");
    }

    private void CorpseDecontamination()
    {
        RemoveDecontaminationSupplies();
        var worker = SpawnCharacter("engineer", -85);
        var subject = SpawnCharacter("assistant", 55);
        var observer = SpawnCharacter("assistant", -130, player: true);
        HoldPosition(worker);
        subject.Kill(CauseOfDeathType.Unknown, null);
        var emitter = new Item(ItemPrefab.Prefabs["corpseirradiator2".ToIdentifier()], subject.Position, subject.Submarine);
        items.Add(emitter);
        Check(subject.Inventory.TryPutItem(emitter, subject, new[] { InvSlotType.HealthInterface }),
            "Could not put the ER emitter on the corpse.");
        var sprayer = SpawnItem(SprayerId, -55);
        var tank = SpawnItem(DeconsolId, -80);
        Check(sprayer.OwnInventory.TryPutItem(tank, worker), "Could not load the scenario sprayer.");
        var counter = CarryCounter(observer);
        Until(() => Knows(worker, subject), 5, "The engineer did not recognize the contaminated corpse.");
        counter.Remove();
        ((HumanAIController)worker.AIController).ObjectiveManager.SetForcedOrder(null);
        Until(() => emitter.Removed && TreatmentOf(worker) == null, 20,
            "The engineer did not decontaminate the radiating corpse.");
        Check(tank.Condition < tank.MaxCondition && !Knows(worker, subject),
            "The corpse was cleared without a dose or remained in radiation knowledge.");
    }

    private void MutualDecontamination()
    {
        RemoveDecontaminationSupplies();
        // This scenario starts with two complete treatment kits and tests mutual treatment in one room.
        RemoveEmergencyGear();
        var first = SpawnCharacter("engineer", -75);
        var second = SpawnCharacter("assistant", 75);
        var observer = SpawnCharacter("assistant", -155, player: true);
        HoldPosition(first);
        HoldPosition(second);
        var counter = CarryCounter(observer);
        Contaminate(first, 42);
        Until(() => Knows(second, first), 5, "The second NPC did not learn which character emitted.");
        // Give the second reading its own counter history and keep it outside the other emitter's range.
        counter.Remove();
        observer.TeleportTo(RoomCenter(room) + new Vector2(190, 0));
        Contaminate(second, 42);
        counter = CarryCounter(observer);
        Until(() => Knows(first, second), 5, "The first NPC did not learn which character emitted.");
        observer.Remove();
        counter.Remove();
        foreach (var npc in new[] { first, second })
        {
            var sprayer = SpawnItem(SprayerId, npc == first ? -75 : 75);
            var tank = SpawnItem(DeconsolId, npc == first ? -75 : 75);
            Check(sprayer.OwnInventory.TryPutItem(tank, npc) &&
                npc.Inventory.TryPutItem(sprayer, npc, new[] { InvSlotType.Any }), "Could not equip a mutual treatment kit.");
        }
        ((HumanAIController)first.AIController).ObjectiveManager.ClearForcedOrder();
        ((HumanAIController)second.AIController).ObjectiveManager.ClearForcedOrder();
        Until(() =>
        {
            KeepInTreatmentArea();
            return TreatmentOf(first) != null && TreatmentOf(second) != null;
        }, 4,
            "The contaminated NPCs waited instead of offering mutual treatment.");
        Until(() =>
        {
            KeepInTreatmentArea();
            return ContaminationOf(first) <= 0 && ContaminationOf(second) <= 0;
        }, 20, null);
        Check(ContaminationOf(first) <= 0 && ContaminationOf(second) <= 0,
            $"The two NPCs did not finish mutual treatment ({ContaminationOf(first)}, {ContaminationOf(second)} contamination remains).");

        // Keep this fixture focused on reciprocal assignments and spray effects rather than moving-target navigation.
        void KeepInTreatmentArea()
        {
            KeepInPlace(first, -75);
            KeepInPlace(second, 75);
        }

        void KeepInPlace(Character npc, float offset)
        {
            Vector2 position = RoomCenter(room) + new Vector2(offset, 0);
            if (npc.CurrentHull != room || Math.Abs(npc.WorldPosition.X - position.X) > 25 || npc.IsClimbing)
            {
                npc.TeleportTo(position);
            }
        }
    }

    private void DecontaminationHandoff()
    {
        RemoveDecontaminationSupplies();
        var engineer = SpawnCharacter("engineer", -110);
        var helper = SpawnCharacter("assistant", -65);
        var subject = SpawnCharacter("assistant", 70);
        var observer = SpawnCharacter("assistant", 120, player: true);
        foreach (var npc in new[] { engineer, helper, subject }) { HoldPosition(npc); }
        var sprayer = SpawnItem(SprayerId, -55);
        var tank = SpawnItem(DeconsolId, -55);
        Check(sprayer.OwnInventory.TryPutItem(tank, user: null), "Could not prepare the shared sprayer.");
        var counter = CarryCounter(observer);
        Contaminate(subject, 65);
        Until(() => Knows(engineer, subject) && Knows(helper, subject), 5, "The responders did not hear the warning.");
        counter.Remove();
        observer.Remove();
        ((HumanAIController)engineer.AIController).ObjectiveManager.ClearForcedOrder();
        ((HumanAIController)helper.AIController).ObjectiveManager.ClearForcedOrder();
        Until(() => TreatmentOf(engineer) != null, 5, "The available engineer did not get the treatment assignment.");
        Check(TreatmentOf(helper) == null, "Two responders accepted the same treatment.");
        HoldPosition(engineer);
        Until(() => TreatmentOf(engineer) == null && TreatmentOf(helper) != null, 8,
            "The assistant did not take over when the engineer received an order.");
        var fire = new FireSource(RoomCenter(room), room) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            Until(() => TreatmentOf(helper) == null, 2, "Fire did not interrupt the assistant's treatment.");
            Check(ContaminationOf(subject) > 0, "An interrupted treatment was reported as completed.");
        }
        finally { fire.Remove(); }
    }

    private void DecontaminationStock()
    {
        RemoveDecontaminationSupplies();
        var stock = ModAssembly.GetType("EnhancedReactorAI.OutpostEquipment", throwOnError: true)!
            .GetMethod("Stock", BindingFlags.Static | BindingFlags.NonPublic)!;
        var cabinet = SpawnItem("mediumsteelcabinet".ToIdentifier(), -70);
        cabinet.AddTag("engcab".ToIdentifier());
        var sprayer = SpawnItem(SprayerId, 0);
        Stock();
        var tanks = cabinet.OwnInventory.AllItems.Where(item => item.Prefab.Identifier == DeconsolId).ToArray();
        Check(tanks.Length == 1 && !cabinet.OwnInventory.AllItems.Any(item => item.Prefab.Identifier == SprayerId),
            "An empty sprayer should cause only a tank to be stocked.");
        sprayer.Remove();
        Stock();
        Check(cabinet.OwnInventory.AllItems.Count(item => item.Prefab.Identifier == SprayerId) == 1 &&
            cabinet.OwnInventory.AllItems.Count(item => item.Prefab.Identifier == DeconsolId) == 1,
            "An existing loose tank should cause only a sprayer to be stocked.");
        Stock();
        Check(cabinet.OwnInventory.AllItems.Count(item => item.Prefab.Identifier == SprayerId ||
            item.Prefab.Identifier == DeconsolId) == 2, "Stock duplicated the starter kit.");

        void Stock()
        {
            var supplies = cabinet.OwnInventory.AllItems.Append(cabinet).Append(sprayer).Where(item => !item.Removed).ToArray();
            stock.Invoke(null, new object[] { supplies, outpost });
            Entity.Spawner.Update(createNetworkEvents: false);
            items.AddRange(cabinet.OwnInventory.AllItems.Where(item => !items.Contains(item)));
        }
    }

    private static float ContaminationOf(Character subject) => subject.CharacterHealth.GetAfflictionStrengthByIdentifier(Contamination);

    private static bool Announced(Character speaker, string line) =>
        typeof(Character).GetField("prevAiChatMessages", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.GetValue(speaker) is IDictionary sent &&
        sent.Contains(("enhancedreactorai.decon." + line).ToIdentifier());

    private object? TreatmentOf(Character worker) =>
        (Field(Field(ModUpdate.Target, "decontamination"), "jobs") as IDictionary)?[worker];

    private void RemoveDecontaminationSupplies()
    {
        Advance(4);
        foreach (Item item in Item.ItemList.Where(item => item.Submarine == outpost &&
            (item.Prefab.Identifier == ShowerId || item.Prefab.Identifier == SprayerId ||
             item.Prefab.Identifier == DeconsolId)).ToArray())
        {
            if (!item.Removed) { item.Remove(); }
        }
    }
}
