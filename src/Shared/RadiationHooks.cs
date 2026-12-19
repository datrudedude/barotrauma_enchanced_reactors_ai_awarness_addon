using System.Collections.Generic;
using Barotrauma;
using HarmonyLib;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

[HarmonyPatch]
internal static class RadiationHooks
{
    internal static RadiationPolicy? Active { get; set; }
    internal static void Detach(RadiationPolicy policy)
    {
        if (Active == policy) { Active = null; }
    }

    private static RadiationPolicy? For(Character? npc)
    {
        if (Active == null) { return null; }
#if CLIENT
        if (GameMain.Client != null || Screen.Selected != GameMain.GameScreen || GameMain.Instance.LoadingScreenOpen) { return null; }
#endif
        return npc is { Removed: false, IsBot: true, IsPlayer: false, IsDead: false,
            AIController: HumanAIController } && GameMain.GameSession is { RoundEnding: false } &&
            Active.Tracks(npc) ? Active : null;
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

    // The native loop rounds a positive aggregate below 1 down to zero before
    // CalculatePriority returns. Keep a small remaining opening competitive,
    // but preserve a genuine zero (no valid target or another bot on the job).
    [HarmonyPostfix, HarmonyPatch(typeof(AIObjectiveFixLeaks), "GetTargetPriority")]
    private static void OpenLeak(AIObjectiveFixLeaks __instance, ref float __result)
    {
        // Do not divert an unequipped bystander to fetch tools for a seep that
        // vanilla would ignore. A worker with a welder can finish sealing it.
        if (__result is > 0 and < 1 && For(__instance.character) != null &&
            __instance.character.Inventory.FindItemByTag(ResponseHands.WeldingEquipment, recursive: true) != null)
        {
            __result = 1;
        }
    }

    [HarmonyPostfix, HarmonyPatch(typeof(AIObjective), nameof(AIObjective.CalculatePriority))]
    private static void Priority(AIObjective __instance, ref float __result)
    {
        if (__result <= 0 || For(__instance.character) is not { } policy) { return; }
        // A positive native repair bid can be as low as 1, below even a
        // contamination wait. Do not revive a zero bid (e.g. another bot owns it).
        if (__result < 59 && __instance is AIObjectiveFixLeaks or AIObjectiveFixLeak)
        {
            float severity = 0;
            if (__instance is AIObjectiveFixLeak single) { severity = Severity(single.Leak); }
            else if (__instance is AIObjectiveFixLeaks loop)
            {
                foreach (var leak in loop.Targets) { severity = System.Math.Max(severity, Severity(leak)); }
            }
            if (severity > 0)
            {
                __result = __instance.Priority = System.Math.Max(__result, System.Math.Clamp(severity, 22, 59));
            }
        }
        if (policy.Suppressed(__instance, __result))
        {
            __result = __instance.Priority = 0;
        }

        static float Severity(Gap? leak) => leak is { Removed: false, Open: > 0, ConnectedWall: not null } ?
            AIObjectiveFixLeaks.GetLeakSeverity(leak) : 0;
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

    // Vanilla TakeItem clears every allowed hand, including the other hand of
    // a one-handed tool. Only intercept the actual emergency tool interaction.
    [HarmonyPrefix, HarmonyPatch(typeof(AIController), nameof(AIController.TakeItem))]
    private static bool EmergencyTool(AIController __instance, Item item, CharacterInventory targetInventory,
        bool equip, bool wear, ref bool __result)
    {
        if (!equip || wear || __instance is not HumanAIController ai || targetInventory != ai.Character.Inventory ||
            For(ai.Character) == null) { return true; }
        var root = ai.ObjectiveManager.CurrentObjective;
        bool tool = root switch
        {
            ResponseRoot { Kind: ResponseTaskKind.Firefighting } or AIObjectiveExtinguishFires or AIObjectiveExtinguishFire =>
                item.HasTag(Tags.FireExtinguisher),
            AIObjectiveFixLeaks or AIObjectiveFixLeak => item.HasTag(ResponseHands.WeldingEquipment),
            _ => false
        };
        if (!tool) { return true; }
        __result = ResponseHands.Equip(ai.Character, item);
        DebugTelemetry.Received(ai.Character, item, "emergency tool", __result);
        return false;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(AIObjective), nameof(AIObjective.TryComplete))]
    private static bool BeforeWork(AIObjective __instance)
    {
        var root = __instance.objectiveManager?.CurrentObjective;
        if (root == __instance) { return For(__instance.character)?.BeginStep(__instance) != false; }

        // A welder already in the inventory bypasses TakeItem. Vanilla OperateItem
        // would displace the first allowed slot even if the other hand is free.
        if (root is AIObjectiveFixLeaks or AIObjectiveFixLeak &&
            __instance is AIObjectiveOperateItem { OperateTarget: Gap { Open: > 0 }, Component.Item: { } tool } &&
            tool.HasTag(ResponseHands.WeldingEquipment) && tool.GetRootInventoryOwner() == __instance.character &&
            !__instance.character.HasEquippedItem(tool) && For(__instance.character) != null)
        {
            bool equipped = ResponseHands.Equip(__instance.character, tool);
            DebugTelemetry.Received(__instance.character, tool, "welder", equipped);
            if (!equipped) { __instance.Abandon = true; }
            return false;
        }
        return true;
    }

    [HarmonyPrefix, HarmonyPatch(typeof(AIObjective), nameof(AIObjective.OnDeselected))]
    private static void Deselected(AIObjective __instance) =>
        For(__instance.character)?.Deselected(__instance);
}
