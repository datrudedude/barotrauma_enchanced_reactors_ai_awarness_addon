using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

// Never clear, recreate or replace a merchant's scripted order. The priority
// and interaction hooks only read the decision made during threat observation.
internal sealed class MerchantSafety
{
    private readonly Dictionary<Character, Identifier> closed = new();

    internal bool Closed(Character npc) => closed.TryGetValue(npc, out var shop) &&
        npc.MerchantIdentifier == shop && npc.CampaignInteractionType is
            CampaignMode.InteractionType.Store or CampaignMode.InteractionType.None;

    internal bool IsMerchant(Character npc) => npc.CampaignInteractionType == CampaignMode.InteractionType.Store || Closed(npc);

    internal bool YieldsPost(AIObjective goal) => goal is AIObjectiveGoTo { IsWaitOrder: true } &&
        goal.objectiveManager.ForcedOrder == goal && Closed(goal.character);

    internal void Review(Character npc, HumanAIController ai, RadiationRoutePlanner planner, bool danger)
    {
        if (npc.CurrentHull?.Submarine?.Info.IsOutpost != true || !IsMerchant(npc))
        {
            Clear(npc);
            return;
        }
        var post = ai.ObjectiveManager.ForcedOrder as AIObjectiveGoTo;
        bool unsafePost = false;
        if (post is { IsWaitOrder: true, Target: Entity { Removed: false } target } && target != npc)
        {
            var field = planner.For(npc);
            unsafePost = field.Target(target).Priority(field.RiskFactor) >
                (Closed(npc) ? RadiationRoutePlanner.Safe : RadiationRoutePlanner.StartWithdrawal);
        }
        if (!danger && !unsafePost) { Clear(npc); return; }
        if (!closed.TryAdd(npc, npc.MerchantIdentifier)) { return; }
        Changed(npc, true, danger, unsafePost);
    }

    internal void Clear(Character npc)
    {
        if (!closed.Remove(npc, out var shop) || npc.Removed || npc.MerchantIdentifier != shop ||
            npc.CampaignInteractionType is not (CampaignMode.InteractionType.None or CampaignMode.InteractionType.Store)) { return; }
        Changed(npc, false, false, false);
    }

    private static void Changed(Character npc, bool blocked, bool danger, bool unsafePost)
    {
#if SERVER
        // Clients do not run the planner. Use the native interaction event and
        // the same state in spawn data for late joiners. Keep the store ID intact.
        npc.CampaignInteractionType = blocked ? CampaignMode.InteractionType.None : CampaignMode.InteractionType.Store;
        if (GameMain.GameSession is { RoundEnding: false })
        {
            GameMain.Server?.EntityEventManager.CreateEvent(npc, new Character.AssignCampaignInteractionEventData());
        }
#endif
        if (!npc.IsDead && !npc.IsPlayer && npc.AIController is HumanAIController ai &&
            ai.ObjectiveManager.ForcedOrder is AIObjectiveGoTo { IsWaitOrder: true } &&
            GameMain.GameSession is { RoundEnding: false }) { ai.ObjectiveManager.SortObjectives(); }
        if (!Diagnostics.Enabled) { return; }
        try { DebugTelemetry.Current?.Record("merchant.trade", npc, npc.CurrentHull, new { blocked, danger, unsafePost }); }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal void Reset()
    {
        foreach (var npc in closed.Keys.ToArray()) { Clear(npc); }
    }
}
