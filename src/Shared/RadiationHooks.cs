using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

[HarmonyPatch]
internal static class RadiationHooks
{
    internal static FuelHandling? Fuel { get; set; }
    internal static RadiationPolicy? Active { get; set; }
    internal static IndirectRadiationResponse? Reports { get; set; }
    internal static void Detach(RadiationPolicy policy)
    {
        if (Active == policy) { Active = null; Reports = null; Fuel = null; }
    }

    // AddOrder returns false when refreshing an existing marker. That is still a new report.
    [HarmonyPostfix, HarmonyPatch(typeof(CrewManager), nameof(CrewManager.AddOrder))]
    private static void Report(Order order)
    {
        if (Reports == null || order.Identifier != "reporterairadiation" ||
            order.OrderGiver is not { IsPlayer: true, Removed: false, IsDead: false } player ||
            order.TargetEntity is not Hull room || GameMain.GameSession is not { RoundEnding: false }) { return; }
        Reports.ReportRoom(player, room);
    }

    internal static RadiationPolicy? For(Character? npc, bool requireMemory = true)
    {
        if (Active == null) { return null; }
#if CLIENT
        if (GameMain.Client != null || Screen.Selected != GameMain.GameScreen || GameMain.Instance.LoadingScreenOpen) { return null; }
#endif
        return npc is { Removed: false, IsBot: true, IsPlayer: false, IsDead: false,
            AIController: HumanAIController } && GameMain.GameSession is { RoundEnding: false } &&
            (!requireMemory || Active.Tracks(npc)) ? Active : null;
    }

    // The native nullable penalty represents a forbidden edge when absent.
    [HarmonyPostfix, HarmonyPatch(typeof(IndoorsSteeringManager), "GetNodePenalty")]
    private static void Penalty(Character ___character, PathNode __0, PathNode __1, ref float? __result)
    {
        if (__result.HasValue && For(___character) is { } policy)
        {
            __result += policy.Penalty(___character, __0.Waypoint, __1.Waypoint);
        }
    }

    // A newly accepted path can be advanced in the same call that calculated it.
    [HarmonyPrefix, HarmonyPatch(typeof(IndoorsSteeringManager), "GetDiffAndAdvance")]
    private static bool BeforeMovement(Character ___character, SteeringPath? ___currentPath, ref Vector2 __result)
    {
        if (___currentPath is not { Unreachable: false, Finished: false } path ||
            For(___character)?.Follow(___character, path) != false) { return true; }
        __result = Vector2.Zero;
        return false;
    }

    [HarmonyPostfix, HarmonyPatch(typeof(AIObjective), nameof(AIObjective.CalculatePriority))]
    private static void Priority(AIObjective __instance, ref float __result)
    {
        if (__result <= 0) { return; }
        bool fire = __instance is AIObjectiveExtinguishFires or AIObjectiveExtinguishFire;
        if (For(__instance.character, requireMemory: !fire) is not { } policy) { return; }
        // A stable floor beats cleanup (80) even before assignment. Changing
        // the fire bid with ownership would bounce cleanup between responders.
        const float firePriority = 85;
        if (fire && __result < firePriority)
        {
            float native = __result;
            __result = __instance.Priority = firePriority;
            if (Diagnostics.Detailed)
            {
                try { DebugTelemetry.Current?.Record("fire.priority", __instance.character, null,
                    new { native, priority = firePriority }, true, "Calculated"); }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
        }
        if (__instance is AIObjectiveRepairItems repairs && repairs.Targets.Count > 0 &&
            repairs.Targets.All(item => Reports?.RepairBlocked(repairs.character, item) == true))
        {
            __result = __instance.Priority = 0;
            return;
        }
        if (__result < 78 && __instance is AIObjectiveRepairItem or AIObjectiveRepairItems)
        {
            RaiseRepair(__instance, policy, ref __result);
        }
        if (policy.Merchants.YieldsPost(__instance) || policy.Suppressed(__instance, __result))
        {
            __result = __instance.Priority = 0;
        }
    }

    // Both the autonomous loop and its repair child use this score. Give just
    // this item the skill cutoff of an explicit repair order, not a new skill
    // level or an override of the actual repair or its tool requirements.
    [HarmonyPrefix, HarmonyPatch(typeof(AIObjectiveRepairItems), nameof(AIObjectiveRepairItems.GetTargetPriority),
        new[] { typeof(Item), typeof(Character), typeof(float) })]
    private static bool RepairSkill(Item __0, Character __1, ref float __2, ref float __result)
    {
        if (For(__1) == null) { return true; }
        if (Reports?.RepairBlocked(__1, __0) == true)
        {
            __result = 0;
            return false;
        }
        if (__2 != AIObjectiveRepairItems.RequiredSuccessFactor || Reports?.KnowsLeak(__1, __0) != true) { return true; }
        __2 = 0;
        if (Diagnostics.Detailed)
        {
            try { DebugTelemetry.Current?.Record("reactor.repairSkill", __1, __0,
                new { native = AIObjectiveRepairItems.RequiredSuccessFactor, threshold = __2 }, true, "Calculated"); }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        return true;
    }

    // A prioritized child can bypass the ordinary target score. Do not abandon its order.
    [HarmonyPrefix, HarmonyPatch(typeof(AIObjectiveRepairItem), "Act")]
    private static bool BeforeRepair(AIObjectiveRepairItem __instance) =>
        For(__instance.character) == null || Reports?.RepairBlocked(__instance.character, __instance.Item) != true;

    // The native sorter reads child.GetPriority directly, then compares child.Priority.
    [HarmonyPostfix, HarmonyPatch(typeof(AIObjectiveRepairItem), "GetPriority")]
    private static void RepairTarget(AIObjectiveRepairItem __instance, ref float __result)
    {
        if (__result <= 0 || For(__instance.character) is not { } policy) { return; }
        if (Reports?.RepairBlocked(__instance.character, __instance.Item) == true)
        {
            __result = __instance.Priority = 0;
        }
        else if (__result < 78)
        {
            RaiseRepair(__instance, policy, ref __result);
        }
    }

    private static void RaiseRepair(AIObjective objective, RadiationPolicy policy, ref float priority)
    {
        bool loop = objective is AIObjectiveRepairItems;
        var repair = (loop ? objective.CurrentSubObjective : objective) as AIObjectiveRepairItem;
        if (repair is { Abandon: true }) { return; }
        Item? reactor = repair?.Item;
        if (objective is AIObjectiveRepairItems repairs && (repair == null || repair.Priority <= 0))
        {
            // Only the winning root sorts its children. Selection then resets
            // them, sometimes for more than one priority pass. The native
            // target set survives and identifies a sole positive bid unambiguously.
            if (repairs.Targets.Count != 1) { return; }
            var only = repairs.Targets.First();
            if (reactor != null && reactor != only) { return; }
            reactor = only;
        }
        if (reactor == null || Reports?.KnowsLeak(objective.character, reactor) != true ||
            Reports.RepairBlocked(objective.character, reactor) ||
            loop && repair != null && policy.Suppressed(repair, 78) ||
            policy.TargetBlocked(objective, reactor, 78)) { return; }
        float native = priority;
        priority = objective.Priority = 78;
        if (Diagnostics.Detailed)
        {
            try { DebugTelemetry.Current?.Record("reactor.priority", objective.character, reactor,
                new { native, priority = 78, loop }, true, "Calculated"); }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(HumanAIController), nameof(HumanAIController.AllowCampaignInteraction))]
    private static void Trade(HumanAIController __instance, ref bool __result)
    {
        if (!__result) { return; }
        var npc = __instance.Character;
#if CLIENT
        // On multiplayer clients the native interaction event removes the store
        // prompt. End an already open trade with that merchant as well.
        if (GameMain.Client != null)
        {
            if (npc.CampaignInteractionType == CampaignMode.InteractionType.None &&
                !npc.MerchantIdentifier.IsEmpty) { __result = false; }
            return;
        }
#endif
        if (Active?.Merchants.Closed(npc) == true) { __result = false; }
    }

    // Native subobjective sorting calls GetPriority directly, bypassing CalculatePriority.
    // Temporarily hide blocked siblings, but keep the loop's own targets and reports intact.
    private sealed record Filter(List<AIObjective> Skipped, AIObjective? NewlyFirst);

    [HarmonyPrefix, HarmonyPatch(typeof(AIObjective), "SortSubObjectives")]
    private static void FilterTargets(AIObjective __instance, List<AIObjective> ___subObjectives, out Filter? __state)
    {
        __state = null;
        if (!RadiationPolicy.IsLoop(__instance) || __instance.objectiveManager?.CurrentObjective != __instance ||
            For(__instance.character) is not { } policy) { return; }
        var skipped = policy.ReviewTargets(__instance);
        if (skipped == null || skipped.Count == ___subObjectives.Count) { return; }
        var old = __instance.CurrentSubObjective;
        bool replaced = skipped.Contains(old);
        if (replaced) { old.OnDeselected(); }
        ___subObjectives.RemoveAll(skipped.Contains);
        __state = new(skipped, replaced ? __instance.CurrentSubObjective : null);
    }

    [HarmonyFinalizer, HarmonyPatch(typeof(AIObjective), "SortSubObjectives")]
    private static void RestoreTargets(AIObjective __instance, List<AIObjective> ___subObjectives, Filter? __state)
    {
        if (__state == null) { return; }
        ___subObjectives.AddRange(__state.Skipped);
        // If the native sort already changed the first child it dispatched the callback itself.
        if (__state.NewlyFirst is { } first && first == __instance.CurrentSubObjective) { first.OnSelected(); }
    }

    // Manual steering (e.g. a final approach) does not necessarily have a SteeringPath.
    [HarmonyPrefix, HarmonyPatch(typeof(SteeringManager), nameof(SteeringManager.SteeringManual))]
    private static bool Manual(object ___host, Vector2 __1) =>
        ___host is not HumanAIController ai || For(ai.Character)?.Manual(ai, __1) != false;

    [HarmonyPrefix, HarmonyPatch(typeof(AIObjective), nameof(AIObjective.TryComplete))]
    private static bool BeforeWork(AIObjective __instance) =>
        !FuelOrders.Blocked(__instance) && (__instance.objectiveManager?.CurrentObjective != __instance ||
        For(__instance.character)?.BeginStep(__instance) != false);

    [HarmonyPrefix, HarmonyPatch(typeof(AIObjective), nameof(AIObjective.OnDeselected))]
    private static void Deselected(AIObjective __instance) =>
        For(__instance.character)?.Deselected(__instance);
}
