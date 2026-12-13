using System;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed partial class DebugTelemetry
{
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

    internal static void SkipGear(Character npc, Item rod, Item item, string reason)
    {
        if (Current is not { } log) { return; }
        try
        {
            log.Record("cleanup.gearSkipped", npc, rod, new { item = item.ID, reason },
                planId: log.plans.TryGetValue((npc, rod), out var plan) ? plan.Id : null);
        }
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

    internal static void CounterTravel(Character npc, Item item, AIObjectiveGoTo goal, double remaining,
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
                remaining, target = (goal.Target as Entity)?.ID, goal.Abandon, goal.IsCompleted,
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

    internal static void ReasonForTimeout(Character npc, Item rod, double elapsed)
    {
        if (Current is not { } log) { return; }
        try { log.Record("cleanup.timeout", npc, rod, new { elapsed }); }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal static void Gear(Character npc, Item rod, Item? suit, Item? tongs, string stage)
    {
        if (Current is not { } log) { return; }
        try
        {
            log.Record("cleanup.gear", npc, rod, new
            {
                stage, suit = suit?.ID, tongs = tongs?.ID,
                suitEquipped = suit == null ? (bool?)null : npc.HasEquippedItem(suit),
                tongsEquipped = tongs == null ? (bool?)null : npc.HasEquippedItem(tongs)
            }, planId: log.plans.TryGetValue((npc, rod), out var plan) ? plan.Id : null);
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }
}
