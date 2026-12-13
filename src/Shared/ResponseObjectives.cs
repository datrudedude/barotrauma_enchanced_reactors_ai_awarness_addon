using System;
using Barotrauma;

namespace EnhancedReactorAI;

internal static class ResponseObjectives
{
    // Classify the root, never a GoTo nested under an order or an emergency.
    internal static bool Background(Character npc, AIObjectiveManager manager, AIObjective goal)
    {
        if (manager.CurrentOrder == goal || manager.IsOrder(goal) || goal.ForceHighestPriority ||
            goal.GetType().Assembly != typeof(AIObjective).Assembly) { return false; }
        return goal switch
        {
            AIObjectiveIdle idle => idle.Behavior != AIObjectiveIdle.BehaviorType.StayInHull || npc.IsEscorted,
            AIObjectiveGoTo travel => !travel.IsWaitOrder,
            AIObjectiveCleanupItem or AIObjectiveCleanupItems or AIObjectiveRepairItem or AIObjectiveRepairItems or
            AIObjectiveChargeBatteries or AIObjectiveContainItem or AIObjectiveDeconstructItem or AIObjectiveDeconstructItems or
            AIObjectiveGardening or AIObjectiveGardeningSpecificPlant or AIObjectiveGetItem or AIObjectiveGetItems or
            AIObjectiveLoadItem or AIObjectiveLoadItems or AIObjectiveMoveItem or AIObjectiveOperateItem or AIObjectivePrepare => true,
            _ => false
        };
    }

    internal static float Priority(Character npc, AIObjectiveManager manager, float normal)
    {
        if (normal <= 0 || manager.CurrentOrder != null || manager.ForcedOrder != null ||
            ThreatAvoidance.HasEmergencyWork(npc)) { return normal; }
        float priority = normal;
        foreach (var other in manager.Objectives)
        {
            if (other.Priority >= priority && !other.Abandon && Background(npc, manager, other))
            {
                // A standalone GoTo can have an order-sized override without belonging to an order.
                priority = Math.Min(other.Priority + 0.5f, AIObjectiveManager.HighestOrderPriority + 0.5f);
            }
        }
        return priority;
    }

    internal static void Activate(Character npc, AIObjective goal)
    {
        var ai = (HumanAIController)npc.AIController;
        var manager = ai.ObjectiveManager;
        var previous = manager.CurrentObjective;
        var previousPath = ai.PathSteering?.CurrentPath;
        bool background = previous != null && Background(npc, manager, previous);
        manager.AddObjective(goal);
        manager.SortObjectives();
        bool selected = manager.CurrentObjective == goal;
        bool reset = selected && background && previousPath != null && ai.PathSteering?.CurrentPath == previousPath;
        if (selected && background)
        {
            ai.SteeringManager.Reset();
            if (reset) { ai.PathSteering?.ResetPath(); }
        }
        if (!Diagnostics.Enabled) { return; }
        try
        {
            DebugTelemetry.Current?.Record("objective.selection", npc, null, new
            {
                previous = previous?.GetType().Name, requested = goal.GetType().Name,
                current = manager.CurrentObjective?.GetType().Name, selected, background
            });
            if (Diagnostics.Detailed)
            {
                DebugTelemetry.Current?.Record("objective.travel", npc, null, new
                {
                    previousPriority = previous?.Priority, requestedPriority = goal.Priority,
                    currentPriority = manager.CurrentObjective?.Priority, manager.WaitTimer,
                    hadPath = previousPath != null, reset, pathChanged = previousPath != ai.PathSteering?.CurrentPath
                });
            }
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }
}
