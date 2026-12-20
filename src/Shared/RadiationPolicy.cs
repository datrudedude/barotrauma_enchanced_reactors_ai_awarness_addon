using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;
using Danger = EnhancedReactorAI.RadiationRoutePlanner.Danger;
using Field = EnhancedReactorAI.RadiationRoutePlanner.Field;

namespace EnhancedReactorAI;

// Work identity survives replacement of a nested GoTo, path, or native loop child.
// Blocking a target must never blacklist a compartment for the whole crew.
internal sealed partial class RadiationPolicy
{
    private readonly RadiationRoutePlanner planner;
    internal MerchantSafety Merchants { get; }
    private readonly ResponseTasks tasks;
    private readonly ProtectionGear protection;
    private readonly record struct Key(Character Worker, string Kind, Entity Target, ResponseTaskKind? Response = null);
    private readonly record struct Work(Key Key, float Priority, bool Critical)
    {
        internal Character Worker => Key.Worker;
        internal Entity Target => Key.Target;
    }
    private sealed record Exclusion(Work Work, ThreatPlace? Origin, ThreatPlace? Destination, Danger Danger,
        bool AtTarget, bool Preempted, Item? FailedSuit, Hull? FailedSuitRoom, bool SuitAvailable,
        Func<bool>? AlternativeAvailable, float InitialPriority)
    {
        internal float Required = InitialPriority;
    }
    private readonly Dictionary<Key, Exclusion> excluded = new();
    private readonly HashSet<Character> sort = new();
    private readonly Dictionary<Character, ProtectionObjective> acquiring = new();
    private readonly Dictionary<Character, (AIObjective Root, Work Job)> executing = new();
    private double nextReview;

    internal RadiationPolicy(RadiationRoutePlanner planner, ResponseTasks tasks, ProtectionGear protection, ThreatEvents events, MerchantSafety merchants)
    {
        this.planner = planner;
        Merchants = merchants;
        this.tasks = tasks;
        this.protection = protection;
        events.Raised += occurrence =>
        {
            if (occurrence is not ThreatKnowledgeChanged change) { return; }
            Invalidate(change.Npc);
            nextReview = 0;
        };
    }

    internal RadiationNodeField Nodes => planner.Nodes;
    internal object? LastExposure(Character npc) =>
        planner.LastField(npc) is { LastCurrent: { } point } field ? new
        {
            node = point.Node?.ID, point.Level, priority = point.Priority(field.RiskFactor),
            refuge = ((npc.AIController as HumanAIController)?.ObjectiveManager.CurrentObjective?
                .CurrentSubObjective as ThreatAvoidanceMovement)?.Plan?.Anchor?.ID
        } : null;

    internal bool GettingProtection(Character npc) => acquiring.ContainsKey(npc);

    internal bool OwnsReservation(Character npc, object owner) => acquiring.GetValueOrDefault(npc) == owner;

    internal bool Tracks(Character npc) => planner.HasMemory(npc) || acquiring.ContainsKey(npc) || executing.ContainsKey(npc);
    internal Entity? Source(Character npc) => executing.TryGetValue(npc, out var entry) ? entry.Job.Target : null;
    private static bool Retreat(AIObjective root) => root is ResponseRoot
        { Kind: ResponseTaskKind.RadiationAvoidance };
    private static Key Assigned(Character npc, TaskKey key) => new(npc, key.Kind.ToString(), key.Target, key.Kind);
    internal bool Blocked(Character npc, TaskKey key) => excluded.Count != 0 && excluded.ContainsKey(Assigned(npc, key));

    private static Entity? Direct(AIObjective? goal) => goal switch
    {
        AIObjectiveGoTo travel => travel.Target as Entity,
        AIObjectiveRepairItem repair => repair.Item,
        AIObjectiveCleanupItem cleanup => cleanup.item,
        AIObjectiveFixLeak repair => repair.Leak,
        AIObjectiveCombat combat => combat.Enemy,
        AIObjectiveGetItem get => get.TargetItem,
        AIObjectiveContainItem contain => contain.ItemToContain,
        AIObjectiveMoveItem move => move.TargetItem,
        AIObjectiveOperateItem operate => operate.OperateTarget ?? operate.Component?.Item,
        AIObjectiveDeconstructItem deconstruct => deconstruct.Item,
        AIObjectiveIdle idle => idle.TargetHull,
        _ => null
    };

    private static Entity? Target(AIObjective root, AIObjective? child)
    {
        if (root is ResponseRoot response) { return response.Target?.Key.Target ?? response.PersonalTarget ?? Direct(child); }
        if (Direct(root) is { } target) { return target; }
        if (child == null) { return null; }
        if (Direct(child) is { } entity) { return entity; }
        return root switch
        {
            AIObjectiveLoop<Item> items => Find(items, child),
            AIObjectiveLoop<Hull> rooms => Find(rooms, child),
            AIObjectiveLoop<Character> people => Find(people, child),
            AIObjectiveLoop<Gap> leaks => Find(leaks, child),
            AIObjectiveLoop<PowerContainer> batteries => Find(batteries, child)?.Item,
            AIObjectiveLoop<Pump> pumps => Find(pumps, child)?.Item,
            _ => Direct(child.GetActiveObjective())
        };

        static T? Find<T>(AIObjectiveLoop<T> loop, AIObjective goal) where T : class
        {
            foreach (var pair in loop.Objectives) { if (pair.Value == goal) { return pair.Key; } }
            return null;
        }
    }

    private static Key Identity(AIObjective root, Entity target) => root is ResponseRoot response
        ? Assigned(root.character, new(response.Kind, target)) : new(root.character, root.GetType().Name, target);

    private static bool DivingTrip(AIObjective root) => root is AIObjectiveFindDivingGear ||
        root.GetActiveObjective() is AIObjectiveGoTo { IsFindDivingGearSubObjective: true } or
            AIObjectiveFindDivingGear or AIObjectiveGetItem { IsFindDivingGearSubObjective: true } or
            AIObjectiveContainItem { IsFindDivingGearSubObjective: true };

    private static Work? Current(AIObjective root, Entity? fallback = null)
    {
        if (root.Priority <= 0 || Retreat(root) || DivingTrip(root)) { return null; }
        var target = Target(root, root.CurrentSubObjective) ?? fallback;
        return target is not { Removed: false } ? null :
            new Work(Identity(root, target), root.Priority, ResponseObjectives.Critical(root));
    }

    internal static bool IsLoop(AIObjective goal) => goal is AIObjectiveLoop<Item> or AIObjectiveLoop<Hull> or
        AIObjectiveLoop<Gap> or AIObjectiveLoop<Character> or AIObjectiveLoop<PowerContainer> or AIObjectiveLoop<Pump>;

    // Called after the root has a real bid, before vanilla ranks individual children.
    // Keep reports and children: they can be used again without recreating the order.
    internal List<AIObjective>? ReviewTargets(AIObjective root)
    {
        if (root.Priority is <= 0 or >= RadiationRoutePlanner.MaximumAvoidance || acquiring.ContainsKey(root.character)) { return null; }
        var field = planner.For(root.character);
        if (field.Known.Length == 0) { return null; }
        List<AIObjective>? skipped = null;
        foreach (var child in root.SubObjectives)
        {
            if (Target(root, child) is not { Removed: false } target) { continue; }
            var key = Identity(root, target);
            if (excluded.TryGetValue(key, out var block) ? root.Priority < block.Required :
                !Evaluate(new(key, root.Priority, ResponseObjectives.Critical(root)), field))
            {
                (skipped ??= new()).Add(child);
            }
        }
        return skipped;
    }

    internal bool TargetBlocked(AIObjective goal, Entity target, float priority) =>
        excluded.Count != 0 && excluded.TryGetValue(Identity(goal, target), out var block) && priority < block.Required;

    // Priority reads only inspect existing decisions. Never search for gear or mutate a loop here.
    internal bool Suppressed(AIObjective goal, float priority)
    {
        if (excluded.Count == 0 || Retreat(goal) || goal is AIObjectiveIdle) { return false; }
        if (IsLoop(goal))
        {
            bool any = false;
            foreach (var item in goal.SubObjectives)
            {
                if (Target(goal, item) is not { } target || !TargetBlocked(goal, target, priority)) { return false; }
                any = true;
            }
            return any;
        }
        return Target(goal, goal.CurrentSubObjective) is { } direct && TargetBlocked(goal, direct, priority);
    }

    internal bool Eligible(Character npc, TaskKey key, float priority)
    {
        if (Blocked(npc, key)) { return false; }
        var work = new Work(Assigned(npc, key), priority, key.Kind != ResponseTaskKind.Treatment);
        return Evaluate(work, planner.For(npc));
    }

    private bool Evaluate(Work work, Field field)
    {
        var npc = work.Worker;
        var key = work.Key;
        float priority = work.Priority;
        var danger = field.Target(key.Target);
        float avoid = danger.Priority(field.RiskFactor);
        // Air alone is not a radiation exclusion: the selected job can still
        // use the native diving objective. Only preflight a mandatory suit.
        var room = avoid > priority ? Room(field, key.Target) : null;
        bool allowed = avoid <= priority || FindSuit(work, field, danger, BreathingFor(work, room)) != null;
        if (Diagnostics.Detailed)
        {
            try { DebugTelemetry.Current?.Evaluated(npc, key.Target, priority, danger.Level * field.RiskFactor,
                avoid, allowed ? avoid > priority ? "ProtectionRequired" : "Eligible" : "ProtectionUnavailable"); }
            catch (Exception e) { Diagnostics.Fault(e); }
        }
        if (!allowed) { Block(work, field, room, danger, avoid, "ProtectionUnavailable"); }
        return allowed;
    }

    private static Hull? Room(Field field, Entity target) =>
        field.Place(target)?.Room ?? RadiationRoutePlanner.RoomOf(target);

    private static ThreatPlace? Destination(Field field, Entity target) => field.Place(target) ??
        (RadiationRoutePlanner.RoomOf(target) is { } room ? ThreatPlace.At(room, target.WorldPosition) : null);

    private void Block(Work work, Field field, Hull? room, Danger danger, float required, string reason, Item? failed = null)
    {
        var npc = work.Worker;
        bool atTarget = danger.Node == field.Target(work.Target).Node && room == Room(field, work.Target);
        var origin = npc.CurrentHull is { } hull ? ThreatPlace.At(hull, npc.WorldPosition) : (ThreatPlace?)null;
        if (!excluded.TryAdd(work.Key, new(work, origin, Destination(field, work.Target), danger, atTarget,
            reason == "AvoidancePreempted", failed, failed?.CurrentHull,
            failed != null && OutpostEquipment.IsAvailableTo(failed, npc),
            atTarget ? null : tasks.AlternativeFor(npc, work.Target), required))) { return; }
        Wake(work);
        if (Diagnostics.Enabled)
        {
            try { DebugTelemetry.Current?.Record("target.blocked", npc, work.Target, new
                { work.Key.Kind, reason, work.Priority, required, room = room?.ID, node = danger.Node?.ID, failed = failed?.ID }, response: work.Key.Response); }
            catch (Exception e) { Diagnostics.Fault(e); }
        }
    }

    private void Wake(Work work)
    {
        sort.Add(work.Worker);
        if (work.Key.Response is { } kind) { tasks.Wake(new(kind, work.Target)); }
    }

    internal void Invalidate(Character npc)
    {
        planner.Invalidate(npc);
        paths.Remove(npc);
        reviewed.Remove(npc);
        tasks.Reconsider();
    }

    internal void Update()
    {
        planner.Refresh();
        if (acquiring.Count != 0) { ReviewPickups(); }
        if (Timing.TotalTimeUnpaused >= nextReview)
        {
            nextReview = Timing.TotalTimeUnpaused + 0.25;
            if (failedAirTrips.Count > 0)
            {
                foreach (var (key, until) in failedAirTrips.ToArray())
                {
                    if (key.Worker.Removed || key.Suit.Removed || Timing.TotalTimeUnpaused >= until) { failedAirTrips.Remove(key); }
                }
            }
            ReviewExclusions();
        }
        if (sort.Count == 0) { return; }
        foreach (var npc in sort.ToArray())
        {
            sort.Remove(npc);
            if (!npc.Removed && !npc.IsDead && npc.AIController is HumanAIController ai)
            {
                ai.ObjectiveManager.SortObjectives();
            }
        }
    }

    private void ReviewPickups()
    {
        foreach (var (npc, request) in acquiring.ToArray())
        {
            if (npc.Removed || npc.IsDead || npc.IsPlayer || request.Root != request.objectiveManager.CurrentObjective ||
                !request.Parent.SubObjectives.Contains(request) || !request.Root.GetSubObjectivesRecursive(false).Contains(request) ||
                request.Abandon)
            {
                Finish(request, false, "cancelled");
            }
            else if (request.Job.Target.Removed || request.Root.Priority >= request.Required ||
                npc.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes) != request.OriginalSuit ||
                !StillNeedsProtection(request))
            {
                Finish(request, false, "no longer needed");
            }
            else if (!OutpostEquipment.IsUsableSuit(request.Suit) || !OutpostEquipment.IsAvailableTo(request.Suit, npc))
            {
                Finish(request, false, "item unavailable");
            }
        }
    }

    private bool StillNeedsProtection(ProtectionObjective request)
    {
        var field = planner.For(request.Job.Worker);
        var danger = request.Danger.Node is { Removed: false } node ? field.At(node) : field.Target(request.Job.Target);
        return danger.Priority(field.RiskFactor) > request.Job.Priority;
    }

    private void ReviewExclusions()
    {
        if (excluded.Count > 0)
        {
            foreach (var (key, block) in excluded.ToArray())
            {
                string? reason = Changed(key, block);
                if (reason == null) { continue; }
                excluded.Remove(key);
                if (!key.Worker.Removed && !key.Worker.IsDead) { Wake(block.Work); }
                if (Diagnostics.Enabled)
                {
                    try { DebugTelemetry.Current?.Record("target.unblocked", key.Worker, key.Target,
                        new { key.Kind, reason, node = block.Danger.Node?.ID, block.Required, original = block.InitialPriority }, response: key.Response); }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
            }
        }
        foreach (var npc in executing.Keys.Where(n => n.Removed || n.IsDead || n.IsPlayer || !planner.HasMemory(n)).ToArray())
        {
            executing.Remove(npc);
            paths.Remove(npc);
            reviewed.Remove(npc);
        }
    }

    private string? Changed(Key key, Exclusion block)
    {
        var npc = key.Worker;
        if (npc.Removed || npc.IsDead || npc.IsPlayer || key.Target.Removed) { return "TargetResolved"; }
        var field = planner.For(npc);
        // The exclusion belongs to the failed target/approach, not the node the
        // worker happened to occupy. Compare in the vessel's frame, never world drift.
        var destination = Destination(field, key.Target);
        bool mobileTarget = key.Target != npc && (key.Target is not Item item || item.GetRootInventoryOwner() != npc);
        if (mobileTarget && (destination?.Room != block.Destination?.Room ||
            destination is { } current && block.Destination is { } previous &&
            Vector2.DistanceSquared(current.Offset, previous.Offset) >= 125 * 125)) { return "target moved"; }
        var point = block.Danger.Node;
        if (point?.Removed == true || field.Known.Length == 0) { return "hazard removed"; }
        var at = block.Preempted ? field.Current() : block.AtTarget || point == null ? field.Target(key.Target) : field.At(point);
        block.Required = at.Priority(field.RiskFactor);
        if (block.Required <= block.Work.Priority) { return "exposure acceptable"; }
        // A trip can become different after a genuine relocation. Never restart
        // it just because a step of the same withdrawal changed hull or waypoint.
        if (!block.AtTarget && !block.Preempted && block.Origin is { } origin &&
            npc.CurrentHull is { } here && here != origin.Room &&
            (npc.AIController as HumanAIController)?.ObjectiveManager.CurrentObjective is not
                ResponseRoot { Kind: ResponseTaskKind.RadiationAvoidance } &&
            Vector2.DistanceSquared(npc.WorldPosition, origin.WorldPosition) >= 300 * 300)
        {
            return "new approach";
        }
        if (block.FailedSuit is { } failed && !failed.Removed &&
            (failed.CurrentHull != block.FailedSuitRoom || OutpostEquipment.IsAvailableTo(failed, npc) != block.SuitAvailable))
        {
            return "pickup changed";
        }
        if (block.AlternativeAvailable?.Invoke() == true) { return "different supply"; }
        var needs = block.AtTarget && !block.Preempted ? BreathingFor(block.Work, destination?.Room) : default;
        return FindSuit(block.Work, field, at, needs, skip: block.FailedSuit) == null ? null : "protection available";
    }

    internal void Deselected(AIObjective root)
    {
        var npc = root.character;
        if (Retreat(root) || root.objectiveManager.CurrentObjective == root) { return; }
        var job = executing.TryGetValue(npc, out var entry) && entry.Root == root ? entry.Job : Current(root);
        if (entry.Root != root && !root.objectiveManager.Objectives.Contains(root) &&
            !root.objectiveManager.IsOrder(root)) { return; }
        if (entry.Root == root) { executing.Remove(npc); }
        if (acquiring.TryGetValue(npc, out var request)) { Finish(request, false, "deselected"); }
        paths.Remove(npc);
        reviewed.Remove(npc);
        if (job is not { } previous || excluded.ContainsKey(previous.Key) ||
            root.objectiveManager.CurrentObjective is not ResponseRoot next || !Retreat(next) ||
            next.Priority <= 2 || next.Priority < root.Priority || root.Abandon || root.IsCompleted || previous.Target.Removed) { return; }
        var field = planner.For(npc);
        var danger = field.Current();
        if (danger.Level <= 0) { return; }
        if (Diagnostics.Enabled)
        {
            try { DebugTelemetry.Current?.Record("avoidance.preempted", npc, previous.Target, new
            {
                previous.Key.Kind, work = root.Priority, avoidance = next.Priority, initiator = next.Kind.ToString(),
                subjective = danger.Level * field.RiskFactor
            }); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        Block(previous, field, npc.CurrentHull, danger, next.Priority, "AvoidancePreempted");
    }

    internal void Reset()
    {
        foreach (var request in acquiring.Values.ToArray()) { Finish(request, false, "reset"); }
        excluded.Clear();
        failedAirTrips.Clear();
        executing.Clear();
        paths.Clear();
        reviewed.Clear();
        sort.Clear();
        planner.Reset();
        nextReview = 0;
    }
}
