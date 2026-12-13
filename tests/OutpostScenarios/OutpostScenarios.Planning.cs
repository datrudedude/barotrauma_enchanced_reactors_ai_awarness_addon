using System.Collections;
using System.Linq.Expressions;
using System.Reflection;
using Barotrauma;
using Microsoft.Xna.Framework;

internal sealed partial class OutpostScenarios
{
    private const BindingFlags InternalMethod = BindingFlags.Instance | BindingFlags.NonPublic;

    // Use the packaged server assembly, as for the route model tests. Supply deterministic
    // forecasts so that worker placement and native pathfinding cannot mask scheduling bugs.
    private void AssignmentModel()
    {
        var workers = Enumerable.Range(0, 4).Select(i => SpawnCharacter("assistant", i * 30)).ToArray();
        var a = workers[0];
        var b = workers[1];
        var c = workers[2];
        Type TypeOf(string name) => ModAssembly.GetType("EnhancedReactorAI." + name, true)!;
        // Spawning a fixture item advances the server. Only explicit ticks should run these bids.
        var events = Activator.CreateInstance(TypeOf("ThreatEvents"), nonPublic: true)!;
        var coordinator = Activator.CreateInstance(TypeOf("ResponseTasks"), InternalMethod, null, new[] { events }, null)!;
        var kind = Enum.ToObject(TypeOf("ResponseTaskKind"), 900);
        var routeType = TypeOf("RadiationPlan");
        var empty = Array.CreateInstance(TypeOf("RadiationRoute"), 0);
        var planType = TypeOf("TaskPlan");
        var providerType = TypeOf("ResponseTask");
        var arguments = providerType.GetConstructors().Single().GetParameters();
        object? Call(string name, params object?[] args) =>
            coordinator.GetType().GetMethod(name, InternalMethod)!.Invoke(coordinator, args);
        var owners = new Dictionary<Character, object>();
        var starts = new List<(Character, Entity)>();
        var ends = new List<Entity>();
        var obsolete = new HashSet<Entity>();
        var planned = new List<(Character Worker, Entity Target)>();
        var priorities = new Dictionary<Entity, double>();

        Delegate Adapt(int index, Func<Character, object?> callback)
        {
            var type = arguments[index].ParameterType;
            var parameters = type.GetMethod("Invoke")!.GetParameters().Select(p => Expression.Parameter(p.ParameterType)).ToArray();
            var body = Expression.Convert(Expression.Invoke(Expression.Constant(callback), parameters[0]), planType);
            return Expression.Lambda(type, body, parameters).Compile();
        }

        Entity Offer(double priority, Character[] pool, Func<Character, double?> cost, double exposure = 0,
            int desired = 1, Func<Character, Entity?>? gear = null, double cancel = 0)
        {
            var target = SpawnItem(TongsId, 0);
            priorities[target] = priority;
            object Plan(double value, Func<bool> activate, Entity? resource) => Activator.CreateInstance(planType,
                Activator.CreateInstance(routeType, empty, value, exposure), new[] { resource }, activate, null, null)!;
            var key = Activator.CreateInstance(TypeOf("TaskKey"), kind, target);
            var provider = Activator.CreateInstance(providerType, key, (Func<double>)(() => priorities[target]),
                (Func<bool>)(() => !obsolete.Contains(target)), (Func<IEnumerable<Character>>)(() => pool),
                Adapt(4, worker =>
                {
                    planned.Add((worker, target));
                    if (cost(worker) is not { } amount) { return null; }
                    return Plan(amount, () =>
                    {
                        var owner = new object();
                        if (!(bool)Call("TryStart", worker, kind, owner, (Action)(() => ends.Add(target)), null)!) { return false; }
                        owners[worker] = owner;
                        starts.Add((worker, target));
                        return true;
                    }, gear?.Invoke(worker));
                }), 1, desired, Adapt(7, _ => Plan(cancel, () => true, null)));
            Call("Offer", provider);
            return target;
        }
        void Tick()
        {
            coordinator.GetType().GetField("nextPlanning", InternalMethod)!.SetValue(coordinator, 0d);
            Call("Schedule");
        }
        void Complete(Character worker, Entity target)
        {
            obsolete.Add(target);
            Call("End", worker, owners[worker]);
            Tick();
        }
        Entity[] Queue(Character worker)
        {
            var rows = (IEnumerable?)((IDictionary)Field(coordinator, "sequences")!)[worker];
            return rows?.Cast<object>().Select(row => (Entity)Property(Property(Field(row, "Provider"), "Key"), "Target")!)
                .ToArray() ?? Array.Empty<Entity>();
        }

        int attempts = 0;
        bool needed = true;
        var personal = (IDictionary)Field(coordinator, "personal")!;
        var personalKind = Enum.Parse(TypeOf("ResponseTaskKind"), "CounterPickup");
        void Request() => Call("Personal", a, "test", personalKind, (Func<bool>)(() => needed),
            (Func<bool>)(() => { attempts++; return false; }), null, 0d);
        Request();
        Request();
        Check(personal.Count == 1, "Duplicate personal response.");
        var first = Offer(100, new[] { a }, _ => 10, 20, cancel: 6);
        var second = Offer(60, new[] { a, b }, n => n == a ? 2 : 15, 10);
        var third = Offer(60, new[] { a }, _ => 3);
        Tick();
        Check(Queue(a).SequenceEqual(new[] { first, second, third }) && starts.Count == 1,
            "A cheaper remaining sequence did not win or more than one job started.");
        var reserved = SpawnItem(TongsId, 0);
        Entity selectedGear = reserved;
        var middle = Offer(80, new[] { a }, _ => 5, 20, gear: _ => selectedGear);
        Tick();
        Check(Queue(a).SequenceEqual(new[] { first, middle, third }) && Queue(b).Single() == second,
            "The displaced jobs were not reconsidered with the aggregate exposure limit.");
        var tooLong = Offer(30, new[] { a }, _ => 150);
        Tick();
        Check(!Queue(a).Contains(tooLong), "A lower priority job exceeded the total cost limit.");
        var almost = Offer(115, new[] { a, c }, n => n == a ? 4 : 9);
        Tick();
        Check(Queue(c).Single() == almost && ends.Count == 0, "A losing cancellation mutated the running job.");
        var urgent = Offer(120, new[] { a, c }, n => n == a ? 4 : 12);
        Tick();
        Check(Queue(a).First() == urgent && ends.SequenceEqual(new[] { first }),
            "Cancellation and replacement were not committed together.");
        Check(personal.Count == 1 && attempts == 0, "Personal response interrupted work or was displaced.");
        priorities[urgent] = 1;
        Tick();
        Check(Queue(a).First() == first, "A change of priority did not restore the displaced job.");
        Check((bool)Call("Retained", a, reserved)! && (bool)Call("IsReservedForOther", reserved, b)!,
            "The queued assignment did not protect its equipment.");
        selectedGear = SpawnItem(TongsId, 0);
        Complete(a, first);
        Check((bool)Call("Retained", a, selectedGear)! && !(bool)Call("Retained", a, reserved)!,
            "Activation did not recheck newly available equipment.");
        Check(starts.Last(pair => pair.Item1 == a).Item2 == middle, "The queued head did not activate.");

        var excluded = Offer(500, workers, n => n == workers[3] ? 1 : null);
        Tick();
        Check(planned.Count(pair => pair.Target == excluded) == 3 && !Queue(workers[3]).Any(),
            "The planner exceeded its informed candidate pool.");
        var shared = SpawnItem(SuitId, 10);
        var extra = SpawnItem(SuitId, 20);
        var group = Offer(600, workers, n => Array.IndexOf(workers, n) + 1, desired: 2,
            gear: n => n == c ? extra : shared);
        Tick();
        Check(Queue(a).First() == group && Queue(c).First() == group && !Queue(b).Contains(group),
            "Two responders claimed the same suit or the third candidate was overlooked.");
        var interrupt = Offer(700, new[] { a }, _ => 1);
        Tick();
        Check(Queue(a).First() == interrupt && Queue(c).First() == group && starts.Count(p => p == (c, group)) == 1,
            "Losing one responder interrupted the other.");
        foreach (var key in priorities.Keys) { obsolete.Add(key); }
        foreach (var (worker, owner) in owners) { Call("End", worker, owner); }
        Tick();
        Check(attempts == 1 && personal.Count == 1, "A temporarily infeasible response was lost.");
        needed = false;
        Tick();
        Check(attempts == 1 && personal.Count == 0, "Obsolete response started or remained queued.");

        var running = Offer(30, new[] { a }, _ => 1);
        bool reachable = true;
        var rejected = Offer(20, new[] { a }, _ => reachable ? 1 : null);
        var ready = Offer(10, new[] { a }, _ => 1);
        Tick();
        Check(Queue(a).SequenceEqual(new[] { running, rejected, ready }), "Missing fallback sequence.");
        reachable = false;
        obsolete.Add(running);
        Call("End", a, owners[a]);
        Call("Schedule");
        Check(starts.Last() == (a, ready) && Queue(a).Single() == ready,
            "A failed activation left a ready successor waiting for another pass.");
    }

    private void RoutineWorkRetreat(bool repair)
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -25, compartment: hull);
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var carrier = SpawnCharacter("assistant", 0, player: true, compartment: hull);
        var target = SpawnItem((repair ? "junctionbox" : "wrench").ToIdentifier(), 80, hull);
        if (repair) { target.Condition = 15; }
        var rod = SpawnItem(SpentRodId, 0, hull);
        Check(carrier.Inventory.TryPutItem(rod, carrier, Hands), "Could not carry the rod.");
        AIObjective routine = repair ? new AIObjectiveRepairItem(worker, target, manager) :
            new AIObjectiveCleanupItem(target, worker, manager);
        manager.AddObjective(routine);
        manager.SortObjectives();
        Check(manager.CurrentObjective == routine && routine.Priority > 2,
            $"Expected competing autonomous work, got {manager.CurrentObjective} with routine priority {routine.Priority}.");
        rod.AddTag(Active);
        RunPluginUpdate();
        Check(IsAvoidingThreat(manager.CurrentObjective, "SubmarineRod") && !routine.Abandon,
            "Autonomous work did not yield to the rod warning.");
    }

    private void BackgroundRetreat(bool rod)
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("assistant", -25, compartment: hull);
        var ai = (HumanAIController)worker.AIController;
        var manager = ai.ObjectiveManager;
        var routine = new AIObjectiveGoTo(worker, worker, manager, repeat: true)
        {
            OverridePriority = rod ? AIObjectiveManager.HighestOrderPriority : 10
        };
        manager.AddObjective(routine);
        manager.SortObjectives();
        Check(manager.CurrentObjective == routine, "Background objective never selected.");
        var carrier = SpawnCharacter("assistant", 0, player: true, compartment: hull);
        string mode = rod ? "SubmarineRod" : "Geiger";
        var path = new SteeringPath();
        path.AddNode(WayPoint.WayPointList.First(p => p.CurrentHull == hull));
        ai.PathSteering.SetPath(path.Nodes.Last().SimPosition, path);
        if (rod)
        {
            var item = SpawnItem(SpentRodId, 0, hull);
            Check(carrier.Inventory.TryPutItem(item, carrier, Hands), "Rod pickup failed.");
            item.AddTag(Active);
            Until(() => RodAvoidance(worker) != null, 2, "No rod goal.");
        }
        else
        {
            var source = SpawnCharacter("assistant", 55, player: true, compartment: hull);
            CarryCounter(carrier);
            Contaminate(source, 40);
            Until(() => Knows(worker, source), 3, "No warning.");
        }
        Check(IsAvoidingThreat(manager.CurrentObjective, mode) && ai.PathSteering.CurrentPath != path,
            "Retreat did not take control of background travel on activation.");
        manager.SortObjectives();
        Check(IsAvoidingThreat(manager.CurrentObjective, mode) && !routine.Abandon && manager.Objectives.Contains(routine),
            "Background work reclaimed movement or was permanently discarded.");
        if (rod) { return; }
        var order = HoldPosition(worker);
        RunPluginUpdate();
        Check(manager.CurrentObjective == order, "Retreat prevented the forced order.");
        manager.ClearForcedOrder();
        RunPluginUpdate();
        Check(IsAvoidingThreat(manager.CurrentObjective, mode), "Successful refuge search delayed retreat after the order.");
    }

    private void RodSequence()
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -110, compartment: hull);
        worker.GodMode = true;
        SuspendNativeEvacuation(worker);
        var crate = SpawnItem(CrateId, 85, hull);
        var first = SpawnItem(SpentRodId, 100, hull);
        var next = SpawnItem(SpentRodId, 120, hull);
        first.AddTag(Active);
        next.AddTag(Active);
        var tasks = Field(ModUpdate.Target, "tasks")!;
        var sequences = (IDictionary)Field(tasks, "sequences")!;
        Until(() => ((IList?)sequences[worker])?.Count == 2, 2, "The second rod did not enter the queue.");
        var entries = ((IList)sequences[worker]!).Cast<object>().ToArray();
        Check(entries.Count(a => (bool)Field(a, "Running")!) == 1 &&
            entries.Select(a => Property(Property(Field(a, "Provider"), "Key"), "Target")).Distinct().Count() == 2,
            "Two active objectives or a duplicate rod assignment.");
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        Until(() => first.ParentInventory?.Owner == crate && next.ParentInventory?.Owner == crate,
            35, "The same worker did not finish both deliveries.", () =>
            {
                Check(manager.CurrentObjective != null && manager.CurrentObjective == CleanupObjective(worker),
                    "A background objective ran between queued deliveries.");
            });
    }

    private static void ReportFire(Character worker, Hull hull)
    {
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        var loop = manager.GetObjective<AIObjectiveExtinguishFires>();
        if (loop == null)
        {
            loop = new AIObjectiveExtinguishFires(worker, manager);
            manager.AddObjective(loop);
        }
        loop.AddTarget(hull);
    }

    private void ReportFireAndRod(Character worker, Hull hull, Item rod)
    {
        ReportFire(worker, hull);
        Type TypeOf(string name) => ModAssembly.GetType("EnhancedReactorAI." + name, true)!;
        var key = Activator.CreateInstance(TypeOf("ThreatKey"), Enum.Parse(TypeOf("RadiationThreatKind"), "ExposedRod"),
            rod, null, Point.Zero);
        var place = Activator.CreateInstance(TypeOf("ThreatPlace"), hull, rod.WorldPosition - hull.WorldPosition);
        RadiationResponse!.GetType().GetMethod("Observe", InternalMethod)!.Invoke(RadiationResponse, new object?[]
        {
            key, place, hull.Submarine, new[] { worker }, Enum.Parse(TypeOf("RadiationLevel"), "High"),
            200f, Timing.TotalTimeUnpaused, null
        });
        Check(Knows(worker, rod), "The firefighter missed the separate rod report.");
    }

    private void UnknownFireRadiation()
    {
        var start = GetSubmarineRoom();
        var remote = Hull.HullList.Where(h => h.Submarine == start.Submarine && h.WaterPercentage < 5)
            .MaxBy(h => Vector2.DistanceSquared(h.WorldPosition, start.WorldPosition))!;
        var worker = SpawnCharacter("engineer", 0, compartment: start);
        var suit = SpawnItem(SuitId, 0, start);
        Check(worker.Inventory.TryPutItem(suit, worker, new[] { InvSlotType.OuterClothes }), "No fire suit.");
        var rod = SpawnItem(SpentRodId, 0, remote);
        rod.AddTag(Active);
        var fire = new FireSource(RoomCenter(remote), remote) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            RunPluginUpdate();
            Check(!HasPreferredFirefighterObjective(worker), "Unknown fire triggered dispatch.");
            ReportFire(worker, remote);
            Advance(1.5f);
            Check(!Knows(worker, rod) && !HasPreferredFirefighterObjective(worker),
                "A vanilla fire report revealed an unseen rod.");
        }
        finally { fire.Remove(); }
    }

    private void InterruptCarrierWithFire()
    {
        var hull = GetSubmarineRoom();
        var worker = SpawnCharacter("engineer", -40, compartment: hull);
        worker.GodMode = true;
        SuspendNativeEvacuation(worker);
        var suit = SpawnItem(SuitId, 0, hull);
        if (!suit.OwnInventory.AllItems.Any())
        {
            Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0, hull), null), "No oxygen.");
        }
        Check(worker.Inventory.TryPutItem(suit, worker, new[] { InvSlotType.OuterClothes }), "No fire suit.");
        var tongs = SpawnItem(TongsId, -40, hull);
        tongs.UnequipAutomatically = false;
        Check(worker.Inventory.TryPutItem(tongs, worker, Hands), "Could not equip the carrier.");
        var crate = SpawnItem(CrateId, 95, hull);
        var rod = SpawnItem(SpentRodId, -45, hull);
        Until(() => rod.GetRootInventoryOwner() == worker, 8, "The worker never carried the rod.");
        var fire = new FireSource(RoomCenter(hull), hull) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            RunPluginUpdate();
            Until(() => HasPreferredFirefighterObjective(worker), 2, "The carrier did not switch to fire response.");
            Check(rod.ParentInventory == null && CleanupObjective(worker) == null && worker.HasEquippedItem(suit),
                "Fire preemption lost the suit, kept the source or left two active jobs.");
        }
        finally { fire.Remove(); }
        Until(() => rod.ParentInventory?.Owner == crate, 25, "Cleanup did not resume after the fire.");
    }

    private void FireTeam()
    {
        var hull = GetSubmarineRoom();
        var responders = new[] { SpawnCharacter("engineer", -40, compartment: hull),
            SpawnCharacter("assistant", 40, compartment: hull) };
        foreach (var worker in responders)
        {
            var suit = SpawnItem(SuitId, 0, hull);
            if (!suit.OwnInventory.AllItems.Any())
            {
                Check(suit.OwnInventory.TryPutItem(SpawnItem("oxygentank".ToIdentifier(), 0, hull), null), "No oxygen.");
            }
            Check(worker.Inventory.TryPutItem(suit, worker, new[] { InvSlotType.OuterClothes }), "No fire suit.");
        }
        var rod = SpawnItem(SpentRodId, 0, hull);
        rod.AddTag(Active);
        var fire = new FireSource(RoomCenter(hull), hull) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            Until(() => responders.All(HasPreferredFirefighterObjective), 2, "Two equipped responders did not start together.");
            var manager = ((HumanAIController)responders[1].AIController).ObjectiveManager;
            var original = manager.Objectives.OfType<AIObjectiveExtinguishFire>().Single();
            responders[0].Kill(CauseOfDeathType.Drowning, null, log: false);
            Until(() => !HasPreferredFirefighterObjective(responders[0]), 2, "Dead worker kept a fire assignment.");
            Check(manager.Objectives.Contains(original) && !original.Abandon, "Surviving firefighter restarted.");
        }
        finally { fire.Remove(); }
    }
}
