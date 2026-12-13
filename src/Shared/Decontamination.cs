using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed partial class Decontamination(IndirectRadiationResponse radiation, ProtectionGear protection,
    CleanupAssignments cleanup, ResponseTasks tasks, RadiationRoutePlanner planner)
{
    internal static readonly Identifier ShowerId = "deconshower".ToIdentifier();
    internal static readonly Identifier SprayerId = "sprayer".ToIdentifier();
    internal static readonly Identifier TankId = "deconsoltank".ToIdentifier();
    private static readonly Identifier Deconsol = "deconsol".ToIdentifier();
    private const float SprayApproachFraction = 0.45f;
    private readonly IndirectRadiationResponse radiation = radiation;
    private readonly ProtectionGear protection = protection;
    private readonly CleanupAssignments cleanup = cleanup;
    private readonly RadiationRoutePlanner planner = planner;
    private readonly Dictionary<Character, Episode> episodes = new();
    private readonly Dictionary<Character, Treatment> jobs = new();
    private readonly Dictionary<(Character Worker, Item Device), double> retries = new();
    private double nextSearch;

    private static string PatientState(Character target) =>
        $"{(target.IsPlayer ? "player" : "NPC")} {(target.IsDead ? "dead" : target.IsUnconscious ? "unconscious" : "awake")} team={target.TeamID}";
    internal static TravelTimer? DebugTimer(object owner) => (owner as Treatment)?.Timer;
    internal static RadiationPlan? DebugRoute(object owner) => (owner as Treatment)?.DebugPlan;
    private void DebugStep(Character npc, string step) => tasks.Step(npc, step);

    internal static bool IsSprayer(Item item) => !item.Removed && item.Condition > 0 && item.Prefab.Identifier == SprayerId;
    internal static bool IsChargedTank(Item item) => !item.Removed && item.Condition > 0 && item.HasTag(Deconsol);
    private static Item? LoadedTank(Item device) => device.OwnInventory?.AllItems.FirstOrDefault(IsChargedTank);
    internal bool IsResponding(Character npc) => jobs.ContainsKey(npc);
    internal bool IsAwaitingSelfTreatment(Character npc) =>
        episodes.TryGetValue(npc, out var episode) && episode.Partial && episode.Informed.Contains(npc) &&
        RadiationSources.Contamination(npc) > 1;

    internal void RequestReview() => nextSearch = 0;

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        foreach (var job in jobs.Values.ToArray())
        {
            if (job.Abandon || job.IsCompleted || !job.CanContinue)
            {
                if (!job.IsCompleted && !job.Target.Removed) { job.ObserveTreatment(); }
                if (!job.Abandon && !job.IsCompleted && TryReplacePlan(job)) { continue; }
                // A rejected route is already filtered by Evaluate. Keep the device
                // available if a different supply becomes reachable at the next search.
                Stop(job, retry: job.Abandon && !job.RouteRejected);
            }
        }
        if (now < nextSearch) { return; }
        nextSearch = now + 1;

        foreach (var key in retries.Keys.Where(key => retries[key] <= now || key.Worker.Removed || key.Device.Removed).ToArray())
        {
            retries.Remove(key);
        }
        foreach (var episode in episodes.Values) { episode.Informed.RemoveWhere(npc => npc.Removed || npc.IsDead); }
        foreach (var npc in Character.CharacterList.Where(IsNpc))
        {
            foreach (var target in radiation.KnownContamination(npc))
            {
                bool patient = IsPatient(target);
                // The entry threshold must not interrupt an active or partially completed treatment.
                bool needed = patient && NeedsTreatment(target) &&
                    (target.IsDead || episodes.ContainsKey(target) || RadiationSources.Contamination(target) >= RadiationSources.AlertDose);
                if (Diagnostics.Enabled && (!needed || !episodes.ContainsKey(target)))
                {
                    try
                    {
                        DebugTelemetry.Current?.Record("treatment.preconditions", npc, target, new
                        {
                            patient, needed = patient ? needed : (bool?)null, target.IsDead, target.IsPlayer,
                            target.IsUnconscious, target.IsHuman, target.Removed
                        }, true);
                    }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
                if (!needed) { continue; }
                if (!episodes.TryGetValue(target, out var episode))
                {
                    episodes.Add(target, episode = new Episode(target));
                }
                episode.Informed.Add(npc);
            }
        }
        foreach (var (target, episode) in episodes.ToArray())
        {
            if (!jobs.Values.Any(job => job.Target == target) &&
                (!NeedsTreatment(target) || !episode.Partial && !episode.Informed.Any(npc => Knows(npc, episode))))
            {
                episodes.Remove(target);
                continue;
            }
            if (IsNpc(target) && !target.IsDead && Knows(target, episode) && !episode.SelfAnnounced)
            {
                episode.SelfAnnounced = Say(target, "self.detected", target);
            }
        }
        if (episodes.Count == 0) { return; }

        foreach (var episode in episodes.Values.OrderBy(episode => episode.Target.ID))
        {
            var target = episode.Target;
            if (jobs.Values.Any(job => job.Target == target)) { continue; }
            var key = new TaskKey(ResponseTaskKind.Treatment, target);
            foreach (var npc in episode.Informed) { tasks.ReviewAfterOrder(key, npc); }
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Begin(target, ResponseTaskKind.Treatment, "no eligible worker");
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            var workers = episode.Informed.Where(npc =>
            {
                string? reason = !Knows(npc, episode) ? "no current knowledge" :
                    episode.SprayRetryAfter.GetValueOrDefault(npc) > Timing.TotalTimeUnpaused ? "No reachable spray position" :
                    AssignmentBlocker(npc) is { } blocked ? blocked :
                    RadiationBlocker(npc, target, report: true) is { } hazard ? hazard :
                    (npc == target ? !target.IsDead && RadiationSources.Contamination(target) > 1 : IsFriendly(npc, target))
                        ? null : target.IsPlayer && npc.TeamID != target.TeamID ? "player outside crew" : "ineligible patient or faction";
                if (Diagnostics.Enabled)
                {
                    try
                    {
                        if (reason != null) { DebugTelemetry.Current?.Reject(npc, target, $"{reason} ({PatientState(target)})"); }
                    }
                    catch (System.Exception error) { Diagnostics.Fault(error); }
                }
                return reason == null;
            })
                .OrderBy(npc => planner.Rank(npc, target, target.CurrentHull)).ThenBy(npc => npc.ID);
            tasks.Offer(new ResponseTask(key,
                () => episode.Informed.Select(n => planner.Level(n, target)).DefaultIfEmpty().Max(),
                () => episodes.GetValueOrDefault(target) == episode && NeedsTreatment(target),
                () => workers, (worker, state) =>
                {
                    bool shower = worker == target;
                    if (FindPlan(worker, target, shower, state: state) is not { } selected) { return null; }
                    var plan = selected.Choice;
                    return new TaskPlan(selected.Plan,
                        new Entity?[] { plan.Device, plan.Tank, plan.Suit, state.Suit },
                        () => Assign(worker, episode, plan, shower),
                        projection =>
                        {
                            projection.Resolved.Add(target);
                            projection.Consumed.Add(plan.Tank);
                        }, () => jobs.GetValueOrDefault(worker) is { } active && active.Tank is { } tank
                            ? Evaluate(worker, target, shower, new[] { new Plan(active.Device, tank, active.Suit) })?.Plan : null);
                }) { RouteSettings = worker => worker == target ? RouteProfile.Shower : RouteProfile.Spray });
        }
    }

    private static bool IsNpc(Character npc) => !npc.IsPlayer && npc.IsBot && !npc.Removed && npc.AIController is HumanAIController;

    private static bool IsPatient(Character target) => !target.Removed && target.IsHuman &&
        (target.IsPlayer || target.IsDead || IsNpc(target));

    private bool NeedsTreatment(Character target) => !target.Removed &&
        (RadiationSources.Contamination(target) > 0 || target.IsDead &&
            (RadiationSources.CorpseEmitters(target).Any() || radiation.AwaitingCorpseEmitter(target)));

    private static bool IsFriendly(Character worker, Character target) =>
        IsPatient(target) && worker.AIController is HumanAIController workerAi && workerAi.IsFriendly(target) &&
        (target.IsPlayer || target.AIController is not HumanAIController targetAi
            ? worker.TeamID == target.TeamID
            : targetAi.IsFriendly(worker));

    private bool Knows(Character npc, Episode episode) =>
        episode.Informed.Contains(npc) && (episode.Partial || radiation.KnownContamination(npc).Contains(episode.Target));

    private string? RadiationBlocker(Character worker, Character patient, bool report = false)
    {
        if (patient.Removed || patient.CurrentHull is not { } room) { return null; }
        var held = ExposedRod.HeldBy(patient);
        var levels = radiation.TreatmentLevels(worker, room);
        string? reason = held != null ? "patient carrying exposed rod" :
            levels.Environment > RadiationLevel.Medium ? "patient compartment above Medium" : null;
        if (report && Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("treatment.environment", worker, patient, new
                {
                    room = room.ID, task = levels.Task.ToString(), environment = levels.Environment.ToString(),
                    source = levels.Source?.ID, rod = held?.ID, tongs = held?.ParentInventory?.Owner is Item, reason
                });
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        return reason;
    }

    private string? AssignmentBlocker(Character npc) =>
        !IsNpc(npc) ? "not a bot" :
        !ResponseEligibility.CanWork(npc) || npc.CurrentHull == null ? "unavailable" :
        !tasks.Managed(npc) && ThreatAvoidance.HasEmergencyWork(npc) ? "emergency" :
        npc.AIController is not HumanAIController ai || ResponseTasks.IsFeasible(ai.ObjectiveManager.CurrentOrder)
            ? "current order" : null;

    private (Plan Choice, RadiationPlan Plan)? FindPlan(Character npc, Character target, bool shower, Treatment? current = null, PlanningState? state = null)
    {
        if (RadiationBlocker(npc, target) != null) { return null; }
        if (target.CurrentHull == null || !shower && !ThreatAvoidance.IsSafeFor(npc, target.CurrentHull))
        {
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Reject(npc, target, "patient location unsafe");
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            return null;
        }
        var supplies = Item.ItemList.Where(item => (IsChargedTank(item) || (shower ?
                 item.Prefab.Identifier == ShowerId : item.Prefab.Identifier == SprayerId)) && !IsReserved(item, current) &&
            tasks.CanPlan(item, npc) && state?.Consumed.Contains(item) != true).ToArray();
        var tanks = supplies.Where(item => IsChargedTank(item) && IsLooseTank(item)).ToArray();
        var suits = OutpostEquipment.FindSuits(Item.ItemList, npc, tasks)
            .Where(item => !IsReserved(item, current) && !npc.HasEquippedItem(item) &&
                OutpostEquipment.HasPickupRoute(npc, item)).ToArray();
        var devices = supplies.Where(item => !retries.ContainsKey((npc, item)) &&
            (shower ? CanUseShower(npc, item) : IsSprayer(item)) &&
            (LoadedTank(item) is not { } installed || (!IsReserved(installed, current) && state?.Consumed.Contains(installed) != true))).OrderBy(item =>
            Vector2.DistanceSquared(AccessPoint(item).WorldPosition, npc.WorldPosition)).ThenBy(item => item.ID);
        var choices = devices.SelectMany(device => (LoadedTank(device) is { } loaded
                ? new[] { loaded }
                : tanks.OrderBy(tank => Vector2.DistanceSquared(AccessPoint(tank).WorldPosition, npc.WorldPosition))
                    .ThenBy(tank => tank.ID).GroupBy(tank => OutpostEquipment.SupplyTier(tank, npc))
                    .SelectMany(group => group.Take(4)))
            .Select(tank => new Plan(device, tank, null))).ToArray();
        if (choices.Length == 0)
        {
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Reject(npc, target, "no available device and tank");
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            return null;
        }
        var gear = suits.GroupBy(item => OutpostEquipment.SupplyTier(item, npc))
            .SelectMany(group => group.Take(2)).ToArray();
        var variants = choices.SelectMany(choice => gear.Select(suit => choice with { Suit = suit }).Prepend(choice));
        foreach (var tier in SupplyTiers(npc, variants))
        {
            if (Evaluate(npc, target, shower, tier, state) is { } selected) { return selected; }
        }
        return null;
    }

    // A loaded sprayer is one pickup even though its tank is reserved separately.
    private static IEnumerable<IGrouping<int, Plan>> SupplyTiers(Character npc, IEnumerable<Plan> plans)
    {
        // One voluntary handoff costs more than all three pickups from bodies.
        return plans.GroupBy(plan => Cost(plan.Device) + Cost(plan.Suit) +
            (plan.Tank.ParentInventory?.Owner == plan.Device ? 0 : Cost(plan.Tank))).OrderBy(group => group.Key);

        int Cost(Item? item) => OutpostEquipment.SupplyTier(item, npc) switch { 2 => 4, 1 => 1, _ => 0 };
    }

    private bool TryReplacePlan(Treatment job)
    {
        var npc = job.Worker;
        if (!job.CanWork || !NeedsTreatment(job.Target) || FindPlan(npc, job.Target, job.Shower, job)?.Choice is not { } replacement ||
            replacement == job.CurrentPlan || !tasks.Reserve(npc, job, replacement.Device, replacement.Tank, replacement.Suit))
        {
            return false;
        }
        var previous = job.CurrentPlan;
        if (previous.Device != replacement.Device) { job.Release(); }
        foreach (var item in new[] { previous.Device, previous.Tank, previous.Suit })
        {
            if (item != replacement.Device && item != replacement.Tank && item != replacement.Suit)
            {
                tasks.ReleaseItem(job, item);
            }
        }
        job.ReplacePlan(replacement);
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Log(job.Worker, job.Target, $"Replan device #{replacement.Device.ID}, tank #{replacement.Tank.ID}");
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"replan npc={npc.ID} device={replacement.Device.ID} tank={replacement.Tank.ID}"); }
        return true;
    }

    private Item? FindRefill(Treatment job) => SupplyTiers(job.Worker,
        Item.ItemList.Where(item => IsChargedTank(item) && IsLooseTank(item) && !IsReserved(item, job) &&
            tasks.CanPlan(item, job.Worker))
        .OrderBy(item => Vector2.DistanceSquared(AccessPoint(item).WorldPosition, job.Worker.WorldPosition))
        .ThenBy(item => item.ID).Select(item => new Plan(job.Device, item, null)))
        .Select(tier => Evaluate(job.Worker, job.Target, job.Shower, tier)?.Choice.Tank).FirstOrDefault(item => item != null);

    private (Plan Choice, RadiationPlan Plan)? Evaluate(Character npc, Character target, bool shower,
        IEnumerable<Plan> choices, PlanningState? state = null) => planner.Choose(npc, target, npc.CurrentHull?.Submarine,
        shower ? RouteProfile.Shower : RouteProfile.Spray, choices.Select(choice =>
            new RadiationRoutePlanner.Variant<Plan>(choice, Steps(choice, npc, target, shower).ToArray())),
        room => ThreatAvoidance.IsSafeFor(npc, room), state: state);

    private static IEnumerable<RadiationTravel> Steps(Plan choice, Character worker, Character target, bool shower)
    {
        if (choice.Suit is { } suit && !worker.HasEquippedItem(suit))
        {
            yield return new RadiationTravel(AccessPoint(suit), TravelStep.Suit, suit, SuitAfter: suit, Pickup: true);
        }
        if (LoadedTank(choice.Device) == null && choice.Tank.GetRootInventoryOwner() != worker)
        {
            yield return new RadiationTravel(AccessPoint(choice.Tank), TravelStep.Tank, choice.Tank, Pickup: true);
        }
        yield return new RadiationTravel(AccessPoint(choice.Device), shower ? TravelStep.Shower : TravelStep.Sprayer, choice.Device, Pickup: !shower);
        if (!shower)
        {
            yield return new RadiationTravel(target, TravelStep.Patient, target, CloseEnough: choice.Device.GetComponent<RepairTool>()?.Range * SprayApproachFraction ?? 0);
        }
    }

    private bool IsReserved(Item item, Treatment? except = null) => tasks.IsReserved(item, except);

    private static bool IsLooseTank(Item item) => item.ParentInventory?.Owner is not Item container ||
        container.Prefab.Identifier != SprayerId && container.Prefab.Identifier != ShowerId;

    private static bool CanUseShower(Character npc, Item item) => item.Prefab.Identifier == ShowerId &&
        item.Condition > 0 && item.ParentInventory == null && item.GetComponent<Holdable>() is { Attached: true } &&
        !item.InWater && item.GetComponent<Controller>() is { } controller &&
        (controller.User == null || controller.User == npc) && controller.HasRequiredItems(npc, addMessage: false);

    private static Entity AccessPoint(Item item) => item.GetRootInventoryOwner() as Character ??
        (Entity)(item.RootContainer ?? item);

    private static Hull? Room(Entity entity) =>
        entity is Character npc ? npc.CurrentHull : ((Item)entity).CurrentHull;

    private bool Assign(Character npc, Episode episode, Plan plan, bool shower)
    {
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        if (RadiationBlocker(npc, episode.Target) != null) { return false; }
        var job = new Treatment(this, npc, manager, episode, plan, shower);
        if (!tasks.Reserve(npc, job, plan.Device, plan.Tank, plan.Suit))
        {
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Reject(npc, episode.Target, "resource reserved");
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            return false;
        }
        if (!tasks.TryStart(npc, ResponseTaskKind.Treatment, job, () =>
            {
                if (!job.IsCompleted && !job.Target.Removed) { job.ObserveTreatment(); }
                Stop(job);
            }, () => job.CanContinue))
        {
            tasks.Release(job);
            return false;
        }
        jobs.Add(npc, job);
        // Treatment checks device access when the native manager sorts the new objective.
        tasks.ReviewPickups(npc);
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Log(npc, episode.Target, $"Patient {PatientState(episode.Target)}");
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        tasks.Describe(npc, episode.Target, shower ? "Prepare shower" : "Prepare sprayer");
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"assign npc={npc.ID} patient={job.Target.ID} tank={job.Tank?.ID}"); }
        ResponseObjectives.Activate(npc, job);
        return true;
    }

    private void Stop(Treatment job, bool retry = false)
    {
        if (!jobs.Remove(job.Worker)) { return; }
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"stop npc={job.Worker.ID} room={job.Worker.CurrentHull?.ID} retry={retry} abandoned={job.Abandon} complete={job.IsCompleted}"); }
        var hazard = job.IsCompleted || job.Worker.Removed ? null : RadiationBlocker(job.Worker, job.Target, report: true);
        tasks.Reason(job.Worker, hazard ?? (job.IsCompleted ? "completed" : job.NoSprayPosition ? "No reachable spray position" :
            job.RouteRejected ? "route rejected" :
            job.FailureReason ?? (retry ? "abandoned, device cooldown" : "treatment conditions invalid")));
        // Give consecutive patients a chance to reuse the equipment before the end-of-update drop.
        if (job.IsCompleted) { nextSearch = 0; }
        tasks.End(job.Worker, job);
        tasks.Release(job);
        job.Release();
        job.Manager.Objectives.Remove(job);
        if (!job.Worker.Removed && !job.Worker.IsDead) { job.Manager.SortObjectives(); }
        if (hazard != null) { return; }
        if (job.NoSprayPosition && episodes.TryGetValue(job.Target, out var episode))
        {
            episode.SprayRetryAfter[job.Worker] = Timing.TotalTimeUnpaused + 5;
        }
        else if (retry) { retries[(job.Worker, job.Device)] = Timing.TotalTimeUnpaused + 5; }
    }

    private bool Reserve(Treatment job, Item item) => tasks.Reserve(job.Worker, job, item);

    private void ReviewPickups(Character worker) => tasks.ReviewPickups(worker);

    private void Release(Treatment job, Item? item) => tasks.ReleaseItem(job, item);

    private void Inspect(Character npc, Inventory? inventory) => radiation.InspectInventory(npc, inventory);

    internal void Reset()
    {
        foreach (var job in jobs.Values.ToArray()) { Stop(job); }
        episodes.Clear();
        retries.Clear();
        nextSearch = 0;
    }

    private void Complete(Treatment job)
    {
        Say(job.Worker, job.Shower ? "shower.finished" : "spray.finished", job.Target);
        radiation.ConfirmDecontamination(job.Target);
        episodes.Remove(job.Target);
    }

    private static bool Say(Character speaker, string key, Character target)
    {
        if (!speaker.CanSpeak || speaker.IsIncapacitated || speaker.SpeechImpediment >= 100) { return false; }
        // A rate-limited line is consumed, so the next update cannot retry it.
        if (!NpcSpeechLimiter.Allow(speaker, key)) { return true; }
        var channel = speaker.CurrentHull?.Submarine.Info.IsOutpost == false && ChatMessage.CanUseRadio(speaker)
            ? ChatMessageType.Radio : ChatMessageType.Default;
        var line = ("enhancedreactorai.decon." + key).ToIdentifier();
        speaker.Speak(TextManager.Get(line).Value.Replace("[target]", target.DisplayName), channel, identifier: line);
        return true;
    }

    private sealed class Episode(Character target)
    {
        internal Character Target { get; } = target;
        internal HashSet<Character> Informed { get; } = new();
        internal Dictionary<Character, double> SprayRetryAfter { get; } = new();
        internal readonly List<(Vector2 Worker, Vector2 Patient, double Until)> Misses = new();
        internal bool SelfAnnounced;
        internal bool SprayAnnounced;
        internal bool Partial;
    }

    private readonly record struct Plan(Item Device, Item Tank, Item? Suit);
}
