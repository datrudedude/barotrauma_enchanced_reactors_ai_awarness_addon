using System;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed partial class DebugTelemetry
{
    // Observe vanilla's own gear objective, including a switch from mask to suit.
    // Never request gear or recalculate a path for the report.
    internal static void ObserveDivingGear(AIObjectiveGoTo trip, AIObjectiveFindDivingGear gear)
    {
        if (Current is not { } log) { return; }
        try
        {
            var npc = trip.character;
            if (!log.active.TryGetValue(npc, out var attempt)) { return; }
            var room = trip.GetTargetHull();
            Trace("started");
            gear.Completed += () => Trace("completed");
            gear.Abandoned += () => Trace("abandoned");

            void Trace(string action)
            {
                if (Current != log || !log.active.TryGetValue(npc, out var current) || current.Attempt != attempt.Attempt) { return; }
                try
                {
                    log.Record("travel.gear", npc, trip.Target as Entity, new
                    {
                        action, gear = gear.DebugTag, room = room?.ID, room?.OxygenPercentage, room?.LethalPressure
                    }, taskId: attempt.Task);
                }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal static void TravelAbandoned(AIObjectiveGoTo trip)
    {
        if (!Diagnostics.Enabled || Current is not { } log) { return; }
        try
        {
            var npc = trip.character;
            if (npc.Removed || npc.AIController is not HumanAIController ai ||
                !log.active.TryGetValue(npc, out var attempt)) { return; }
            var job = log.tasks.DebugJobs.FirstOrDefault(j => j.Npc == npc);
            if (job == null) { return; }
            var room = trip.GetTargetHull();
            var path = ai.PathSteering.CurrentPath;
            log.Record("travel.abandoned", npc, job.Target, new
            {
                kind = job.Kind.ToString(), job.Step, destination = (trip.Target as Entity)?.ID,
                from = npc.CurrentHull?.ID, to = room?.ID, hasPath = path != null, path?.Unreachable,
                unsafeTarget = room != null && ai.UnsafeHulls.Contains(room),
                unreachableTarget = room != null && ai.UnreachableHulls.Contains(room),
                child = trip.CurrentSubObjective?.Identifier.Value,
                route = Diagnostics.Detailed ? path?.Nodes.Select(p => p.CurrentHull).OfType<Hull>()
                    .Distinct().Select(h => new { h.ID, unsafeRoom = ai.UnsafeHulls.Contains(h),
                        unreachable = ai.UnreachableHulls.Contains(h) }).ToArray() : null
            }, taskId: attempt.Task);
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    private static object Location(Character npc, Item item)
    {
        var target = RadiationRoutePlanner.AccessPoint(item);
        return new
        {
            item = item.ID, container = item.Container?.ID, root = item.RootContainer?.ID,
            access = (target as Entity)?.ID, room = RadiationRoutePlanner.RoomOf(target)?.ID,
            x = target.WorldPosition.X, y = target.WorldPosition.Y,
            distance = Vector2.Distance(npc.WorldPosition, target.WorldPosition)
        };
    }

    internal static void Approach(Character npc, Entity? target, string reason)
    {
        if (Current is not { } log) { return; }
        try { log.Record("pickup.approach", npc, target, new { reason }); }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal static void RouteCheck(Character npc, Item item, string reason, bool allowed)
    {
        if (!Diagnostics.Detailed || Current is not { } log) { return; }
        try
        {
            log.Record("pickup.route", npc, item, new { reason, allowed, location = Location(npc, item) }, true);
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal static void Reach(Character npc, Item item, bool available, bool? interact, bool reached)
    {
        if (!Diagnostics.Detailed || Current is not { } log) { return; }
        try
        {
            log.Record("pickup.reach", npc, item, new
            {
                available, interact, reached, location = Location(npc, item),
                room = npc.CurrentHull?.ID, before = InventoryItem(item, npc)
            }, true);
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal static void CounterTravel(Character npc, Item item, AIObjectiveGoTo goal,
        string? stop)
    {
        if (Current is not { } log || stop == null && !Diagnostics.Detailed) { return; }
        try
        {
            if (stop != null) { log.Record("pickup.stopped", npc, item, new { reason = stop }); }
            if (!Diagnostics.Detailed || item.Removed || npc.Removed) { return; }
            var ai = npc.AIController as HumanAIController;
            log.Record("pickup.travel", npc, item, new
            {
                target = (goal.Target as Entity)?.ID, goal.Abandon, goal.IsCompleted,
                current = ai?.ObjectiveManager.CurrentObjective == goal,
                location = Location(npc, item), room = npc.CurrentHull?.ID
            });
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal static void Received(Character npc, Item item, string action, bool returned)
    {
        if (Current is not { } log) { return; }
        try
        {
            log.Record("pickup.result", npc, item, new
            {
                interactionId = log.Interaction(), action, returned,
                heldByWorker = item.GetRootInventoryOwner() == npc, equipped = npc.HasEquippedItem(item),
                after = Diagnostics.Detailed ? InventoryItem(item, npc) : null
            });
            if (!returned && Diagnostics.Level == LogLevel.Diagnostic)
            {
                log.Snapshot("pickup failed", log.active.TryGetValue(npc, out var a) ? a.Task : null);
            }
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

}
