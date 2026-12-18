using Barotrauma;
using System.Collections;
using System.Reflection;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    // Opt in explicitly. These are observations, not assertions about which route should win.
    private IEnumerable<(string Name, Action Run)> PickupStudyCases()
    {
        foreach (string storage in new[] { "floor", "reactorcab", "supplies" })
        {
            if (storage == "reactorcab")
            {
                foreach (string control in new[] { "card", "open" })
                {
                    yield return ($"pickup study access {control}", () => PickupStudy(storage, control, "counter"));
                }
            }
            foreach (string start in new[] { "local", "adjacent", "remote", "idle" })
            {
                yield return ($"pickup study counter {storage} {start}", () => PickupStudy(storage, start, "counter"));
            }
            yield return ($"pickup study spray {storage}", () => PickupStudy(storage, "local", "spray"));
            if (storage == "supplies") { continue; }
            foreach (string route in new[] { "short", "long", "onpath" })
            foreach (string gear in new[] { "suit", "tongs", "both" })
            {
                yield return ($"pickup study cleanup {storage} {route} {gear}", () => PickupStudy(storage, route, gear));
            }
        }
    }

    private void PickupStudy(string storage, string start, string kind, string? regression = null)
    {
        Advance(1);
        var cabinet = Item.ItemList.Single(i => i.Submarine == Submarine.MainSub && i.HasTag("reactorcab".ToIdentifier()));
        var hull = cabinet.CurrentHull;
        if (storage == "supplies")
        {
            cabinet = Item.ItemList.Single(i => i.CurrentHull == hull && i.Prefab.Identifier == "suppliescabinet".ToIdentifier());
        }
        bool timedTreatment = regression == "timed";
        bool study = regression is "remote" or "remote-crate" || timedTreatment;
        var remote = study ? Item.ItemList.Single(i => i.Submarine == hull.Submarine &&
            i.Prefab.Identifier == "medcabinet".ToIdentifier()).CurrentHull : hull;
        var ids = new[] { SuitId, TongsId, CrateId, GeigerId, DeconsolId, SprayerId, ShowerId, "hazmatsuit2".ToIdentifier() };
        var hidden = Item.ItemList.Where(i => i.Submarine == Submarine.MainSub && (ids.Contains(i.Prefab.Identifier) ||
            study && i.Prefab.Identifier == "deconstructor".ToIdentifier())
            && !i.NonInteractable).ToArray();
        var door = Gap.GapList.Single(g => g.Submarine == hull.Submarine && g.IsRoomToRoom &&
            g.IsHorizontal && g.ConnectedDoor != null && g.linkedTo.Contains(hull) && g.WorldPosition.X > hull.WorldPosition.X).ConnectedDoor;
        var original = (door.ShouldBeOpen, door.IsOpen, door.OpenState);
        foreach (var i in hidden) { i.NonInteractable = true; }
        try
        {
            // Use geometry so a closed door cannot hide the neighboring compartment.
            var origin = start switch
            {
                "adjacent" or "card" or "open" => Hull.HullList.Single(h => h.Submarine == hull.Submarine &&
                    h.WorldRect.Left == hull.WorldRect.Right && h.WorldRect.Bottom == hull.WorldRect.Bottom),
                "remote" => Item.ItemList.Single(i => i.Submarine == hull.Submarine &&
                    i.Prefab.Identifier == "medcabinet".ToIdentifier()).CurrentHull,
                _ => hull
            };
            float offset = start == "onpath" || study && !timedTreatment ? 220 : origin == hull ? -220 : 0;
            var worker = SpawnCharacter("engineer", offset, compartment: origin);
            HoldPosition(worker);
            if (start == "card" || study)
            {
                var card = SpawnItem("idcard".ToIdentifier(), 0, origin);
                Check(worker.Inventory.TryPutItem(card, worker, card.AllowedSlots), "Could not give the worker an ID card.");
            }
            if (start == "open")
            {
                door.ShouldBeOpen = door.IsOpen = true;
                door.OpenState = 1;
            }
            void Release() => ((HumanAIController)worker.AIController).ObjectiveManager.ClearForcedOrder();
            Item Supply(Identifier id)
            {
                if (timedTreatment || regression == "remote") { return SpawnItem(id, 0, remote); }
                var item = SpawnItem(id, cabinet.WorldPosition.X - hull.WorldPosition.X, hull);
                if (storage != "floor")
                {
                    Check(cabinet.OwnInventory.TryPutItem(item, user: null), $"Cannot store {id} in {storage}.");
                }
                return item;
            }
            Console.WriteLine($"STUDY {kind} {storage} {start} npc={worker.ID} room={origin.ID} cabinet={cabinet.ID}");
            if (kind == "counter" && storage != "floor" && origin != hull)
            {
                // Compare coordinate frames independently of the AI. Do not run another path search.
                var pickupPoint = Submarine.GetRelativeSimPositionFromWorldPosition(cabinet.WorldPosition,
                    origin.Submarine, hull.Submarine);
                var plannerPoint = Submarine.GetRelativeSimPositionFromWorldPosition(cabinet.WorldPosition,
                    origin.Submarine, null);
                Console.WriteLine($"FRAME cabinet={cabinet.SimPosition} pickup={pickupPoint} planner={plannerPoint} " +
                    $"pickupError={Vector2.Distance(cabinet.SimPosition, pickupPoint):F2} " +
                    $"plannerError={Vector2.Distance(cabinet.SimPosition, plannerPoint):F2}");
            }
            if (kind == "counter")
            {
                if (start == "idle")
                {
                    SpawnItem("antibleeding1".ToIdentifier(), -190, hull);
                    SpawnItem("ethanol".ToIdentifier(), -185, hull);
                    Release();
                    Advance(1);
                }
                var counter = Supply(GeigerId);
                double begin = Timing.TotalTimeUnpaused;
                if (start != "idle") { Release(); }
                if (regression != null)
                {
                    Until(() => Pickups().Contains(worker), 10, "Counter was never assigned.");
                    var assignment = Pickups()[worker];
                    Check(Property(assignment, "Item") == counter, "Different counter reserved.");
                    var reservations = (IDictionary)Field(Field(ModUpdate.Target, "tasks"), "reservations")!;
                    if (regression == "deny")
                    {
                        counter.NonInteractable = true;
                        Advance(0.5f);
                        Check(!Pickups().Contains(worker) && !reservations.Contains(counter) &&
                            counter.ParentInventory == cabinet.OwnInventory, "Inaccessible counter retained or taken.");
                        return;
                    }
                    if (regression == "move")
                    {
                        var other = Item.ItemList.Single(i => i.CurrentHull == hull &&
                            i.Prefab.Identifier == "suppliescabinet".ToIdentifier());
                        Check(other.OwnInventory.TryPutItem(counter, user: null), "Could not move the reserved counter.");
                        Advance(Step);
                        Check(Pickups()[worker] == assignment && Property(Property(assignment, "Goal"), "Target") == other,
                            "The goal did not follow the item within the same attempt.");
                    }
                    Until(() => !Pickups().Contains(worker) || Pickups()[worker] != assignment, 30,
                        "The initial attempt kept its reservation.");
                    Check(counter.ParentInventory == worker.Inventory && !reservations.Contains(counter),
                        "The first approach failed to collect the stored counter.");
                    return;
                }
                Until(() => counter.GetRootInventoryOwner() == worker, 32, null);
                Console.WriteLine($"COUNTER id={counter.ID} acquired={counter.GetRootInventoryOwner() == worker} elapsed={Timing.TotalTimeUnpaused - begin:F2} " +
                    $"holder={(counter.GetRootInventoryOwner() as Entity)?.ID} container={counter.Container?.ID}");
                if (counter.ParentInventory == cabinet.OwnInventory)
                {
                    counter.Drop(null);
                    bool restowed = false;
                    Until(() =>
                    {
                        restowed |= counter.Container == cabinet;
                        return counter.GetRootInventoryOwner() == worker;
                    }, 20, null);
                    Console.WriteLine($"DROP id={counter.ID} acquired={counter.GetRootInventoryOwner() == worker} restowed={restowed}");
                }
                return;
            }
            if (kind == "shower")
            {
                var witness = SpawnCharacter("assistant", -130, player: true, compartment: hull);
                var shower = SpawnItem(ShowerId, 150, hull);
                shower.GetComponent<Barotrauma.Items.Components.Holdable>().AttachToWall();
                var refill = Supply(DeconsolId);
                var meter = CarryCounter(witness);
                Contaminate(worker, 40);
                Until(() => IsDetecting(meter), 3, "Shower fixture counter did not start.");
                Advance(0.75f);
                var pulse = AfflictionPrefab.Prefabs["radiationsoundmedium".ToIdentifier()].Effects
                    .SelectMany(effect => effect.StatusEffects).Single(effect => effect.Duration == 0.6f);
                StatusEffect.DurationList.Add(new DurationListElement(pulse, witness, new[] { witness }, pulse.Duration, null));
                Until(() => Knows(worker, worker), 5, "No self-contamination report.");
                meter.Remove();
                Release();
                CheckTreatmentTrips(worker, worker, refill, "Tank", "Shower");
                return;
            }
            if (kind == "spray")
            {
                var patient = SpawnCharacter("assistant", -60, compartment: hull);
                HoldPosition(patient);
                var observer = SpawnCharacter("assistant", -130, player: true, compartment: hull);
                var device = Supply(SprayerId);
                var tank = Supply(DeconsolId);
                var counter = CarryCounter(observer);
                Contaminate(patient, 40);
                Until(() => IsDetecting(counter), 3, "Pickup fixture counter did not start.");
                Advance(0.75f);
                var pulse = AfflictionPrefab.Prefabs["radiationsoundmedium".ToIdentifier()].Effects
                    .SelectMany(effect => effect.StatusEffects).Single(effect => effect.Duration == 0.6f);
                StatusEffect.DurationList.Add(new DurationListElement(pulse, observer, new[] { observer }, pulse.Duration, null));
                Until(() => Knows(worker, patient), 5, "No contamination warning in pickup fixture.");
                counter.Remove();
                Release();
                if (timedTreatment)
                {
                    CheckTreatmentTrips(worker, patient, tank, "Tank", "Patient");
                    return;
                }
                Until(() => tank.Condition < tank.MaxCondition && ContaminationOf(patient) < 40, 25, null);
                Console.WriteLine($"SPRAY device={device.ID} tank={tank.ID} charge={tank.Condition} contamination={ContaminationOf(patient)}");
                return;
            }
            var suit = kind == "tongs" ? null : Supply(SuitId);
            if (suit != null && !suit.OwnInventory.AllItems.Any())
            {
                Entity.Spawner.AddItemToSpawnQueue(ItemPrefab.Prefabs["oxygentank".ToIdentifier()],
                    suit.OwnInventory, spawnIfInventoryFull: false);
                Entity.Spawner.Update(createNetworkEvents: false);
            }
            var grip = kind == "suit" ? null : Supply(TongsId);
            bool carry = start == "carry";
            var crate = study ? SpawnItem(regression == "remote-crate" ? CrateId : "deconstructor".ToIdentifier(),
                0, remote) : SpawnItem(carry ? "deconstructor".ToIdentifier() : CrateId,
                start == "short" ? -150 : start == "onpath" ? -300 : 300, hull);
            if (study || regression == "lose suit")
            {
                // Keep native idle item cleanup from taking the rod before the first hazard scan.
                var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
                manager.AddObjective(new AIObjectiveGoTo(worker, worker, manager, repeat: true)
                {
                    OverridePriority = AIObjectiveManager.HighestOrderPriority
                });
            }
            if (regression == "lose suit")
            {
                Check(suit!.Container == cabinet, "No suit in the test cabinet.");
                suit.NonInteractable = true;
            }
            var rod = SpawnItem(SpentRodId, -180, hull);
            if (study || regression == "lose suit")
            {
                Until(() => Knows(worker, rod), 3, "The worker did not witness the test rod.");
            }
            Release();
            if (regression == "lose suit")
            {
                var jobs = (IDictionary)Field(Field(ModUpdate.Target, "cleanup"), "jobs")!;
                Until(() => jobs.Contains(rod), 5, "No cleanup assignment.");
                var job = jobs[rod];
                Until(() => rod.GetRootInventoryOwner() == worker, 10, "Cleanup stalled after losing an optional suit.");
                Check(jobs[rod] == job && !worker.HasEquippedItem(suit!), "Loss of optional gear cancelled cleanup.");
                return;
            }
            bool wore = false, held = false, manual = false, used = false;
            Until(() =>
            {
                wore |= suit != null && worker.HasEquippedItem(suit);
                held |= grip != null && worker.HasEquippedItem(grip);
                manual |= rod.ParentInventory == worker.Inventory;
                used |= grip != null && rod.ParentInventory == grip.OwnInventory;
                return rod.ParentInventory == crate.OwnInventory;
            }, study ? 65 : 25, study ? "Remote delivery failed." : null);
            Console.WriteLine($"ROD id={rod.ID} suit={suit?.ID} tongs={grip?.ID} wore={wore} held={held} manual={manual} used={used} delivered={rod.ParentInventory == crate.OwnInventory}");
        }
        finally
        {
            if (start == "open") { (door.ShouldBeOpen, door.IsOpen, door.OpenState) = original; }
            foreach (var i in hidden.Where(i => !i.Removed)) { i.NonInteractable = false; }
        }
    }

    private void CheckTreatmentTrips(Character worker, Character patient, Item tank, params string[] expected)
    {
        var visited = new HashSet<Hull>();
        var start = worker.CurrentHull;
        var supply = tank.CurrentHull;
        Until(() =>
        {
            visited.Add(worker.CurrentHull);
            return tank.Condition < tank.MaxCondition && ContaminationOf(patient) < 40;
        }, 55, $"No treatment after travel ({string.Join(",", expected)}).");
        Check(visited.Contains(supply) && worker.CurrentHull == start, "The worker did not visit the supply and return.");
    }
}
