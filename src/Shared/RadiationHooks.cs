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

    [HarmonyPostfix, HarmonyPatch(typeof(AIObjective), nameof(AIObjective.CalculatePriority))]
    private static void Priority(AIObjective __instance, ref float __result)
    {
        if (__result > 0 && For(__instance.character)?.Suppressed(__instance, __result) == true)
        {
            __result = __instance.Priority = 0;
        }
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
        __instance.objectiveManager?.CurrentObjective != __instance ||
        For(__instance.character)?.BeginStep(__instance) != false;

    [HarmonyPrefix, HarmonyPatch(typeof(AIObjective), nameof(AIObjective.OnDeselected))]
    private static void Deselected(AIObjective __instance) =>
        For(__instance.character)?.Deselected(__instance);
}
