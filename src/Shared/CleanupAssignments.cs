using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

// Keep reservations for the lifetime of the job, including travel and gear preparation.
internal sealed class CleanupAssignments(ProtectionGear protection, ThreatEvents events, ResponseTasks tasks,
    Action<Character, Inventory?> inspect, RadiationRoutePlanner planner)
{
    private readonly Dictionary<Item, EngineerCleanup> jobs = new();
    private readonly Dictionary<Character, CleanupObjective> active = new();
    private readonly HashSet<EngineerCleanup> confirming = new();
    private readonly Dictionary<(Item Rod, Character Responder), double> failed = new();
    private readonly Dictionary<(Item Rod, Item Destination), double> failedDestinations = new();

    internal bool IsAssigned(Item rod) => jobs.ContainsKey(rod);
    internal bool IsResponding(Character npc) => active.ContainsKey(npc);
    internal bool IsCarryingForCleanup(Item rod, Character npc) => active.GetValueOrDefault(npc)?.Job.Rod == rod;
    internal bool IsConfirming(Item rod) => jobs.GetValueOrDefault(rod)?.IsConfirming == true;
    internal CleanupObjective? Get(Character npc) => active.GetValueOrDefault(npc);
    internal IEnumerable<CleanupObjective> In(Submarine sub) => active.Values.Where(objective => objective.Submarine == sub);
    internal IEnumerable<CleanupObjective> InOutposts(bool outposts) =>
        active.Values.Where(objective => objective.Submarine.Info.IsOutpost == outposts);

    internal void Assign(Item rod, Submarine submarine, IEnumerable<Character> candidates,
        double now, bool allowOcean = false, Action<Character>? prepare = null)
    {
        if (IsAssigned(rod)) { return; }
        foreach (var key in failed.Keys.Where(key => key.Rod.Removed || key.Responder.Removed || failed[key] <= now).ToArray())
        {
            failed.Remove(key);
        }
        foreach (var key in failedDestinations.Keys.Where(key => key.Rod.Removed || key.Destination.Removed ||
            failedDestinations[key] <= now).ToArray())
        {
            failedDestinations.Remove(key);
        }
        var responders = candidates.Where(responder =>
        {
            string? reason = !ResponseEligibility.CanWork(responder) ? "unavailable" :
                (!tasks.Managed(responder) && ThreatAvoidance.HasEmergencyWork(responder)) ? "emergency" :
                failed.ContainsKey((rod, responder)) ? "retry cooldown" : null;
            if (Diagnostics.Enabled)
            {
                try
                {
                    if (reason != null) { DebugTelemetry.Current?.Reject(responder, rod, reason); }
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            return reason == null;
        })
            .OrderBy(npc => planner.Rank(npc, rod, ExposedRod.GetRoom(rod),
                npc.GetEquippedItem(OutpostEquipment.Tongs))).ThenBy(npc => npc.ID);
        bool Relevant() => jobs.ContainsKey(rod) || ExposedRod.IsExposed(rod) &&
            ExposedRod.GetRoom(rod)?.Submarine == submarine &&
            (allowOcean ? ExposedRod.GetCarrier(rod) is not { IsIncapacitated: false, IsHandcuffed: false } :
                rod.ParentInventory == null && !SubmarineRodResponse.PlayerPresent(ExposedRod.GetRoom(rod)));
        tasks.Offer(new ResponseTask(new(ResponseTaskKind.RodCleanup, rod),
            () => 2 * candidates.Where(n => !n.Removed).Select(n => planner.Level(n, rod)).DefaultIfEmpty().Max(),
            Relevant, () => responders, EvaluateCandidate) { RouteSettings = _ => RouteProfile.Cleanup });

        TaskPlan? EvaluateCandidate(Character responder, PlanningState state)
        {
            if (jobs.ContainsKey(rod) || responder.CurrentHull?.Submarine != submarine ||
                ExposedRod.GetRoom(rod) is not { } room || !planner.Knows(responder, rod, room) ||
                room.FireSources.Count > 0 && !state.Resolved.Contains(room)) { return null; }
            var items = Item.ItemList.Where(item => !item.Removed && OutpostEquipment.IsInSubmarine(item, submarine) &&
                !tasks.IsReserved(item) &&
                !state.Consumed.Contains(item) && !failedDestinations.ContainsKey((rod, item))).ToArray();
            if (FindPlan(responder, rod, submarine, items, allowOcean, state: state) is not { } selected) { return null; }
            EngineerCleanup? job = null;
            return new(selected.Plan, selected.Choice.Resources.Append(state.Suit).ToArray(), Activate,
                projection =>
                {
                    projection.Resolved.Add(rod);
                    if (selected.Choice.Destination is { } destination) { projection.Deposit(destination); }
                }, () => job == null ? null :
                    Evaluate(responder, rod, submarine, new[] { job.CurrentChoice }, job)?.Plan);

            bool Activate()
            {
                if (jobs.ContainsKey(rod) || room.FireSources.Count > 0) { return false; }
                job = new EngineerCleanup(responder, rod, submarine, selected.Choice, Timing.TotalTimeUnpaused)
                {
                    Protection = protection, Inspect = inspect, Route = selected.Plan
                };
                if (!tasks.Reserve(responder, job, selected.Choice.Resources)) { return false; }
                jobs.Add(rod, job);
                prepare?.Invoke(responder);
                Start(job, submarine);
                return active.ContainsKey(responder);
            }
        }
    }

    private (EngineerCleanup.Choice Choice, RadiationPlan Plan)? FindPlan(Character npc, Item rod, Submarine submarine,
        Item[] items, bool allowOcean, EngineerCleanup? job = null, PlanningState? state = null)
    {
        var available = items.Where(item => job?.Skipped(item) != true && tasks.CanPlan(item, npc)).ToArray();
        var choices = available.Where(item => (!submarine.Info.IsOutpost || item.GetComponent<Reactor>() == null) &&
                EngineerCleanup.AcceptsRod(item, rod, npc))
            .OrderBy(item => Vector2.DistanceSquared(item.WorldPosition, rod.WorldPosition)).ThenBy(item => item.ID)
            .Select(item => new EngineerCleanup.Choice(item, null, null, null)).ToList();
        if (allowOcean)
        {
            var reserved = jobs.Values.Where(other => other != job).Select(other => other.Airlock).OfType<Hull>();
            choices.AddRange(OutpostOceanDisposal.Find(npc, submarine, rod, reserved)
                .Where(ocean => !tasks.IsReserved(ocean.Airlock, job))
                .Select(ocean => new EngineerCleanup.Choice(null, ocean, null, null)));
        }
        var suit = OutpostEquipment.FindSuits(available, npc, tasks).FirstOrDefault(item =>
            !npc.HasEquippedItem(item) && OutpostEquipment.HasPickupRoute(npc, item));
        var pressure = OutpostEquipment.FindSuits(available, npc, tasks).FirstOrDefault(item =>
            item.Prefab.Identifier == OutpostEquipment.PressureSuit && !npc.HasEquippedItem(item) &&
            OutpostEquipment.HasPickupRoute(npc, item));
        var tongs = available.Where(item => item.Prefab.Identifier == OutpostEquipment.Tongs &&
                (job?.UsesTongs(item) == true || item.OwnInventory?.CanBePut(rod) == true))
            .OrderByDescending(item => npc.HasEquippedItem(item))
            .ThenBy(item => OutpostEquipment.SupplyTier(item, npc))
            .ThenBy(item => Vector2.DistanceSquared(item.WorldPosition, npc.WorldPosition))
            .ThenBy(item => item.ID).FirstOrDefault(item => OutpostEquipment.HasPickupRoute(npc, item));
        if (tongs != null && npc.HasEquippedItem(tongs))
        {
            for (int index = 0; index < choices.Count; index++) { choices[index] = choices[index] with { Tongs = tongs }; }
        }
        foreach (var tier in choices.GroupBy(choice => OutpostEquipment.SupplyTier(choice.Destination, npc))
            .OrderBy(group => group.Key))
        {
            if (EvaluateTier(tier) is { } selected) { return selected; }
        }
        return null;

        (EngineerCleanup.Choice Choice, RadiationPlan Plan)? EvaluateTier(IEnumerable<EngineerCleanup.Choice> tier)
        {
            var groups = tier.GroupBy(choice => (choice.Ocean != null,
                choice.Destination?.GetComponent<Reactor>() != null,
                choice.Destination?.Prefab.Identifier == OutpostEquipment.Crate)).ToArray();
            var primary = groups.Select(group => group.First()).ToArray();
            var alternates = groups.SelectMany(group => group.Skip(1)).ToArray();
            var ordered = primary.Concat(primary.SelectMany(Gear))
                .Concat(alternates.SelectMany(choice => Gear(choice).Prepend(choice)));
            if (job?.IsCarrying == true)
            {
                ordered = tier.Select(choice => choice with { Tongs = tongs != null && job.UsesTongs(tongs) ? tongs : null });
            }
            return Evaluate(npc, rod, submarine, ordered, job, state);
        }

        IEnumerable<EngineerCleanup.Choice> Gear(EngineerCleanup.Choice choice)
        {
            var protection = choice.Ocean == null ? suit : pressure ?? suit;
            if (protection != null) { yield return choice with { Suit = protection }; }
            if (tongs != null && choice.Tongs == null)
            {
                yield return choice with { Tongs = tongs };
                if (protection != null) { yield return choice with { Suit = protection, Tongs = tongs }; }
            }
        }
    }

    private (EngineerCleanup.Choice Choice, RadiationPlan Plan)? Evaluate(Character npc, Item rod, Submarine submarine,
        IEnumerable<EngineerCleanup.Choice> choices, EngineerCleanup? job, PlanningState? state = null) =>
        planner.Choose(npc, rod, submarine, RouteProfile.Cleanup,
            choices.Select(choice => job?.AvailableGear(choice) ?? choice).Distinct().Select(choice =>
            new RadiationRoutePlanner.Variant<EngineerCleanup.Choice>(choice,
                job?.Remaining(choice) ?? EngineerCleanup.Travel(npc, rod, choice), choice.Tongs)),
            room => room.Submarine == submarine && (state?.Resolved.Contains(room) == true || room.FireSources.Count == 0 &&
                !((HumanAIController)npc.AIController).UnsafeHulls.Contains(room)), job?.IsCarrying == true, state);

    private bool ReviewRoute(EngineerCleanup job, double now)
    {
        var current = job.CurrentChoice;
        var station = active[job.Responder].Submarine;
        if (!job.CanChangeChoice) { return true; }
        if (job.CanUseChoice && Evaluate(job.Responder, job.Rod, station, new[] { current }, job) is { } plan)
        {
            if (!job.IsCarrying)
            {
                if (current.Suit is { } suit && plan.Choice.Suit == null) { job.SkipGear(suit, "suit excluded on review"); }
                if (current.Tongs is { } grip && plan.Choice.Tongs == null) { job.SkipGear(grip, "tongs excluded on review"); }
            }
            job.Route = plan.Plan;
            return true;
        }
        if (current.Destination is { } unavailable && !job.CanUseChoice)
        {
            failedDestinations[(job.Rod, unavailable)] = now + 12;
        }
        var items = Item.ItemList.Where(item => OutpostEquipment.IsInSubmarine(item, station) &&
            !tasks.IsReserved(item, job) && !failedDestinations.ContainsKey((job.Rod, item))).ToArray();
        if (FindPlan(job.Responder, job.Rod, station, items, station.Info.IsOutpost, job) is not { } replacement ||
            !tasks.Reserve(job.Responder, job, replacement.Choice.Resources))
        {
            active[job.Responder].DebugReason = "no acceptable replacement route or resources";
            return false;
        }
        foreach (var item in current.Resources.Except(replacement.Choice.Resources)) { tasks.ReleaseResource(job, item); }
        job.ChangeChoice(replacement.Choice);
        job.Route = replacement.Plan;
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Log(job.Responder, job.Rod, $"Replan destination #{job.Destination?.ID}");
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        return true;
    }

    internal void Start(EngineerCleanup job, Submarine sub)
    {
        var ai = (HumanAIController)job.Responder.AIController;
        var objective = new CleanupObjective(job, sub, ai, this);
        if (!tasks.TryStart(job.Responder, ResponseTaskKind.RodCleanup, job, objective.Cancel,
            () => ResponseEligibility.CanWork(job.Responder) && !job.Responder.BothHandsDisabled))
        {
            Finish(job);
            return;
        }
        active.Add(job.Responder, objective);
        tasks.Describe(job.Responder, job.Rod, "Prepare cleanup");
        ai.ObjectiveManager.AddObjective(objective);
        ai.ObjectiveManager.SortObjectives();
    }

    internal void FinishDispatch()
    {
        if (active.Count == 0) { return; }
        foreach (var objective in active.Values.ToArray())
        {
            if (objective.Job.IsConfirming || ExposedRod.GetRoom(objective.Job.Rod)?.FireSources.Count is not > 0) { continue; }
            objective.DebugReason = "fire in source room";
            objective.Cancel();
        }
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        foreach (var job in confirming.ToArray())
        {
            if (!job.ConfirmTransfer(now)) { Finish(job); }
        }
    }

    internal bool Continue(EngineerCleanup job, double now, Action<ISpatialEntity> move, Action stop)
    {
        tasks.ReviewPickups(job.Responder);
        return ResponseEligibility.CanWork(job.Responder) && !ThreatAvoidance.HasEmergencyWork(job.Responder) &&
        ReviewRoute(job, now) && job.Continue(now, move, stop, () =>
        {
            if (ExposedRod.GetRoom(job.Rod) is { } room)
            {
                events.Publish(new RodCleanupStarted(job.Rod, job.Responder, room));
            }
        });
    }

    internal void DebugStep(EngineerCleanup job) => tasks.Step(job.Responder, job.DebugStep);
    internal IEnumerable<EngineerCleanup> DebugConfirming => confirming;

    internal bool CheckNativePath(EngineerCleanup job, HumanAIController ai, RadiationRoute route) =>
        planner.CheckNativePath(ai, job.Responder, job.Rod, RouteProfile.Cleanup, job.Route!, route, job.IsCarrying,
            job.Tongs is { } tongs && job.UsesTongs(tongs));

    internal void Release(CleanupObjective objective)
    {
        var job = objective.Job;
        if (active.GetValueOrDefault(job.Responder) != objective) { return; }
        active.Remove(job.Responder);
        tasks.Reason(job.Responder, job.Completed ? "completed" : job.IsConfirming ? "confirming transfer" :
            job.FailedDestination != null ? "destination failed" : job.Failed ? "delivery failed" : objective.DebugReason);
        tasks.End(job.Responder, job);
        if (job.IsConfirming && !job.Completed && !job.Failed && job.FailedDestination == null)
        {
            confirming.Add(job);
            tasks.Release(job, keep: job.Destination);
            job.Release();
            return;
        }
        Finish(job);
    }

    private void Finish(EngineerCleanup job)
    {
        if (jobs.GetValueOrDefault(job.Rod) != job) { return; }
        jobs.Remove(job.Rod);
        bool detached = confirming.Remove(job);
        if (Diagnostics.Enabled)
        {
            try
            {
                if (detached) { DebugTelemetry.Current?.Log(job.Responder, job.Rod, job.Completed ? "Transfer confirmed" : "Transfer failed"); }
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        tasks.Release(job);
        if (job.Failed && !job.Rod.Removed) { failed[(job.Rod, job.Responder)] = Timing.TotalTimeUnpaused + 12; }
        if (job.FailedDestination is { } destination && !job.Rod.Removed)
        {
            failedDestinations[(job.Rod, destination)] = Timing.TotalTimeUnpaused + 12;
        }
        if (!detached) { job.Release(); }
        if (!job.Completed) { return; }
        if (!job.Responder.Removed && (job.Responder.CurrentHull ?? job.Destination?.CurrentHull) is { } room)
        {
            events.Publish(new RodCleanupFinished(job.Rod, job.Responder, room));
        }
        events.Publish(new ThreatSourceEliminated(new(RadiationThreatKind.ExposedRod, job.Rod)));
    }

    internal void ResetFailures()
    {
        foreach (var objective in active.Values.ToArray()) { objective.Cancel(); }
        foreach (var job in confirming.ToArray())
        {
            jobs.Remove(job.Rod);
            tasks.Release(job);
        }
        confirming.Clear();
        failed.Clear();
        failedDestinations.Clear();
    }
}
