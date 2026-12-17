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
    private sealed class MinorLeak(Character worker, AIObjectiveManager manager) : AIObjectiveFixLeaks(worker, manager)
    {
        protected override float GetPriority() => 5;
    }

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
        var kind = Enum.Parse(TypeOf("ResponseTaskKind"), "Treatment");
        var routeType = TypeOf("RadiationPlan");
        var empty = Array.CreateInstance(TypeOf("RadiationRoute"), 0);
        var planType = TypeOf("TaskPlan");
        var providerType = TypeOf("ResponseTask");
        var arguments = providerType.GetConstructors().Single().GetParameters();
        object? Call(string name, params object?[] args) =>
            coordinator.GetType().GetMethod(name, InternalMethod)!.Invoke(coordinator, args);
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
            int desired = 1, Func<Character, Entity?>? gear = null)
        {
            var target = SpawnItem(TongsId, 0);
            priorities[target] = priority;
            object Plan(double value, Func<bool> activate, Entity? resource) => Activator.CreateInstance(planType,
                Activator.CreateInstance(routeType, empty, value, exposure), new[] { resource }, activate, null)!;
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
                        starts.Add((worker, target));
                        return true;
                    }, gear?.Invoke(worker));
                }), 1, desired);
            var settings = providerType.GetProperty("RouteSettings", InternalMethod)!;
            var profile = Activator.CreateInstance(TypeOf("RouteProfile"), 0.5d, 30d, false);
            settings.SetValue(provider, Expression.Lambda(settings.PropertyType, Expression.Constant(profile),
                Expression.Parameter(typeof(Character))).Compile());
            Call("Offer", provider);
            return target;
        }
        void Tick()
        {
            coordinator.GetType().GetField("nextPlanning", InternalMethod)!.SetValue(coordinator, 0d);
            Call("Schedule");
        }
        object[] Assigned(Character worker) => ((IDictionary)Field(coordinator, "assignments")!).Values
            .Cast<object>().Where(row => Field(row, "Worker") == worker).ToArray();
        Entity Target(object row) => (Entity)Property(Property(Field(row, "Provider"), "Key"), "Target")!;
        var manager = ((HumanAIController)a.AIController).ObjectiveManager;
        var routine = new AIObjectiveGoTo(a, a, manager, repeat: true) { OverridePriority = 55 };
        manager.AddObjective(routine);
        manager.SortObjectives();
        var gear = SpawnItem(TongsId, 0);
        var first = Offer(1, new[] { a }, _ => 100, 25, gear: _ => gear);
        var second = Offer(2, new[] { a, b }, n => n == a ? 95 : 110, 25);
        var unsafeJob = Offer(1, new[] { a }, _ => 1, exposure: 31);
        var conflict = Offer(1, new[] { b }, _ => 1, gear: _ => gear);
        Tick();
        Check(Assigned(a).Length == 2 && Assigned(b).Length == 0 && starts.Count == 0,
            "Independent bids, reservation or waiting selection failed.");
        var root = manager.Objectives.Single(o => o.GetType().Name == "ResponseRoot");
        var initial = Assigned(a).Single(row => Target(row) == first);
        for (int i = 0; i < 20; i++) { root.CalculatePriority(); Tick(); }
        Check(Assigned(a).Contains(initial) && manager.CurrentObjective == routine && starts.Count == 0 &&
            gear.ParentInventory == null && (bool)Call("IsReservedForOther", gear, b)!,
            "Waiting or priority evaluation changed ownership.");
        Check(planned.Any(p => p.Target == unsafeJob) && Assigned(a).All(row => Target(row) != unsafeJob),
            "The individual exposure limit was not applied.");
        manager.Objectives.Remove(root);
        Tick();
        root = manager.Objectives.Single(o => o.GetType().Name == "ResponseRoot");
        Check(Assigned(a).Contains(initial) && ((Array)Property(root, "Targets")!).Length == 2,
            "Native root recreation lost pending assignments.");
        priorities[second] = 100;
        Tick();
        Check(root.Priority == 48 && manager.CurrentObjective == routine, "Treatment exceeded its cap.");
        routine.OverridePriority = 1;
        manager.SortObjectives();
        Tick();
        Check(starts.Single() == (a, second), "Manager did not activate the highest target.");
        priorities[second] = 0;
        Tick();
        Check(starts.Last() == (a, first) && ends.Single() == second && Assigned(a).Length == 2,
            "Target change lost an assignment or failed to stop the previous attempt.");
        var leak = new MinorLeak(a, manager);
        manager.AddObjective(leak);
        leak.CalculatePriority();
        manager.SortObjectives();
        Tick();
        Check(manager.CurrentObjective == leak && root.Priority == 0 && Assigned(a).Contains(initial),
            "Minor contamination displaced hull repair or lost its reservation.");
        manager.Objectives.Remove(leak);
        routine.OverridePriority = 55;
        manager.SortObjectives();
        Tick();
        Check(Assigned(a).Contains(initial) && ends.Last() == first, "Deselection revoked the job.");
        obsolete.Add(first);
        obsolete.Add(conflict);
        Tick();
        Check(Assigned(a).Select(Target).Single() == second && !(bool)Call("IsReservedForOther", gear, b)!,
            "Revocation did not release just the obsolete reservation.");
        var excluded = Offer(1, workers, _ => null);
        var group = Offer(3, new[] { a, b, c }, n => n == b ? 7 : 2, desired: 2);
        Tick();
        Check(planned.Count(p => p.Target == excluded) == 3 && !Assigned(workers[3]).Any(), "Candidate cap changed.");
        Check(Assigned(a).Any(row => Target(row) == group) && Assigned(c).Any(row => Target(row) == group) &&
            !Assigned(b).Any(row => Target(row) == group), "Team selection failed.");
        Call("Reset");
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
            Until(() => manager.Objectives.Any(o => o.Identifier == "enhancedreactorai.rodavoidance".ToIdentifier()), 2, "No rod goal.");
            Check(manager.CurrentObjective == routine && RodAvoidance(worker) == null, "Forced out higher priority travel.");
            routine.OverridePriority = 10;
            manager.SortObjectives();
            Until(() => RodAvoidance(worker) != null, 2, "Retreat did not resume.");
        }
        else
        {
            var source = SpawnCharacter("assistant", 55, player: true, compartment: hull);
            CarryCounter(carrier);
            Contaminate(source, 40);
            Until(() => Knows(worker, source), 3, "No warning.");
        }
        Until(() => IsAvoidingThreat(manager.CurrentObjective, mode) && ai.PathSteering.CurrentPath != path, 2,
            "Retreat did not take control of background travel after selection.");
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
        var registry = (IDictionary)Field(tasks, "assignments")!;
        object[] Entries() => registry.Values.Cast<object>().Where(a => Field(a, "Worker") == worker).ToArray();
        Until(() => Entries().Length == 2, 2, "Missing independent rod assignments.");
        var entries = Entries();
        Check(entries.All(a => Property(a, "Cost") is double && Property(a, "Exposure") is double),
            "Missing assignment estimates.");
        Check(entries.Count(a => (bool)Field(a, "Running")!) == 1 &&
            entries.Select(a => Property(Property(Field(a, "Provider"), "Key"), "Target")).Distinct().Count() == 2,
            "Two active objectives or a duplicate rod assignment.");
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        Until(() => first.ParentInventory?.Owner == crate && next.ParentInventory?.Owner == crate,
            35, "The same worker did not finish both deliveries.", () =>
            {
                Check(manager.Objectives.Count(o => o.Identifier == "enhancedreactorai.rodcleanup".ToIdentifier()) <= 1 &&
                    Entries().Count(a => (bool)Field(a, "Running")!) <= 1, "Duplicate root or concurrent attempts.");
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

    private void InterruptCarrierWithFire(bool repair)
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
        var manager = ((HumanAIController)worker.AIController).ObjectiveManager;
        AIObjectiveRepairItem? routine = null;
        if (repair)
        {
            var box = SpawnItem("junctionbox".ToIdentifier(), 100, hull);
            box.Condition = 15;
            routine = new AIObjectiveRepairItem(worker, box, manager);
            manager.AddObjective(routine);
            manager.SortObjectives();
            Check(manager.CurrentObjective == routine, "The engineer did not begin routine repair.");
        }
        var rod = SpawnItem(SpentRodId, -45, hull);
        Until(() => rod.GetRootInventoryOwner() == worker, 8, "The worker never carried the rod.");
        var assignments = (IDictionary)Field(Field(ModUpdate.Target, "tasks"), "assignments")!;
        object? RodAssignment() => assignments.Values.Cast<object>().SingleOrDefault(a =>
            Field(a, "Worker") == worker && Property(Property(a, "Key"), "Target") == rod);
        var original = RodAssignment();
        Check(original != null, "No assignment for the carried rod.");
        var fire = new FireSource(RoomCenter(hull), hull) { DamagesCharacters = false, DamagesItems = false };
        try
        {
            RunPluginUpdate();
            Until(() => HasPreferredFirefighterObjective(worker), 2, "The carrier did not switch to fire response.");
            Check(RodAssignment() == original && !(bool)Field(original, "Running")!,
                "Fire erased the cleanup assignment instead of suspending it.");
            Check(rod.ParentInventory == null && CleanupObjective(worker) == null && worker.HasEquippedItem(suit),
                "Fire preemption lost the suit, kept the source or left two active jobs.");
        }
        finally { fire.Remove(); }
        Until(() => rod.ParentInventory?.Owner == crate, 25, "Cleanup did not resume after the fire.");
        if (routine != null)
        {
            Until(() => manager.CurrentObjective == routine && !routine.Abandon, 6,
                "The manager did not return to the original repair after containment.");
        }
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
            var original = manager.CurrentObjective.CurrentSubObjective as AIObjectiveExtinguishFire;
            responders[0].Kill(CauseOfDeathType.Drowning, null, log: false);
            Until(() => !HasPreferredFirefighterObjective(responders[0]), 2, "Dead worker kept a fire assignment.");
            Check(manager.CurrentObjective.CurrentSubObjective == original && !original.Abandon, "Surviving firefighter restarted.");
        }
        finally { fire.Remove(); }
    }
}
