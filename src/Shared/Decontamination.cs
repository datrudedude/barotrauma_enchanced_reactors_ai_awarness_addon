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
    private readonly ProtectionGear protection = protection;
    private readonly CleanupAssignments cleanup = cleanup;
    private readonly RadiationRoutePlanner planner = planner;
    private readonly Dictionary<Character, Episode> episodes = new();
    private readonly Dictionary<Character, Treatment> jobs = new();
    private readonly Dictionary<(Character Worker, Item Device), double> retries = new();
    private double nextSearch;

#if CLIENT && DEBUG
    internal static RadiationPlan? DebugRoute(object owner) => (owner as Treatment)?.DebugPlan;
    private void DebugStep(Character npc, string step) => tasks.Step(npc, step);

#endif
    internal static bool IsSprayer(Item item) => !item.Removed && item.Condition > 0 && item.Prefab.Identifier == SprayerId;
    internal static bool IsChargedTank(Item item) => !item.Removed && item.Condition > 0 && item.HasTag(Deconsol);
    private static Item? LoadedTank(Item device) => device.OwnInventory?.AllItems.FirstOrDefault(IsChargedTank);
    internal bool IsResponding(Character npc) => jobs.ContainsKey(npc);
    internal bool IsAwaitingSelfTreatment(Character npc) =>
        episodes.TryGetValue(npc, out var episode) && episode.Partial && episode.Informed.Contains(npc) &&
        RadiationSources.Contamination(npc) > 1;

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
            foreach (var target in radiation.KnownContamination(npc).Where(target => IsNpc(target) && NeedsTreatment(target)))
            {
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
            if (!target.IsDead && Knows(target, episode) && !episode.SelfAnnounced)
            {
                episode.SelfAnnounced = Say(target, "self.detected", target);
            }
        }
        if (episodes.Count == 0) { return; }

        foreach (var episode in episodes.Values.OrderBy(episode => episode.Target.ID))
        {
            var target = episode.Target;
            if (jobs.Values.Any(job => job.Target == target)) { continue; }
#if CLIENT && DEBUG
            DebugTelemetry.Current?.Begin(target, ResponseTaskKind.Treatment, "no eligible worker");
#endif
            var workers = episode.Informed.Where(npc =>
            {
                string? reason = !Knows(npc, episode) ? "no current knowledge" :
                    AssignmentBlocker(npc) is { } blocked ? blocked :
                    (npc == target ? !target.IsDead && RadiationSources.Contamination(target) > 1 : IsFriendly(npc, target))
                        ? null : "ineligible patient or faction";
#if CLIENT && DEBUG
                if (reason != null) { DebugTelemetry.Current?.Reject(npc, target, reason); }
#endif
                return reason == null;
            })
                .OrderBy(npc => planner.Rank(npc, target, target.CurrentHull)).ThenBy(npc => npc.ID);
            foreach (var worker in workers)
            {
                bool shower = worker == target;
                if (FindPlan(worker, target, shower) is { } plan && Assign(worker, episode, plan, shower)) { break; }
            }
        }
    }

    private static bool IsNpc(Character npc) => npc.IsBot && !npc.Removed && npc.AIController is HumanAIController;

    private static bool NeedsTreatment(Character target) => !target.Removed &&
        (RadiationSources.Contamination(target) > 0 || target.IsDead && RadiationSources.CorpseEmitters(target).Any());

    private static bool IsFriendly(Character worker, Character target) =>
        worker.AIController is HumanAIController workerAi && workerAi.IsFriendly(target) &&
        target.AIController is HumanAIController targetAi && targetAi.IsFriendly(worker);

    private bool Knows(Character npc, Episode episode) =>
        episode.Informed.Contains(npc) && (episode.Partial || radiation.KnownContamination(npc).Contains(episode.Target));

    private string? AssignmentBlocker(Character npc) =>
        jobs.ContainsKey(npc) ? "already treating" : tasks.Blocker(npc, ResponseTaskKind.Treatment) is { } reason ? reason :
        !ResponseEligibility.CanWork(npc) || npc.CurrentHull == null ? "unavailable" :
        ThreatAvoidance.HasEmergencyWork(npc) ? "emergency" : cleanup.IsResponding(npc) ? "cleanup" :
        npc.AIController is not HumanAIController ai || ResponseTasks.IsFeasible(ai.ObjectiveManager.CurrentOrder)
            ? "current order" : null;

    private Plan? FindPlan(Character npc, Character target, bool shower, Treatment? current = null)
    {
        if (target.CurrentHull == null || !shower && !ThreatAvoidance.IsSafeFor(npc, target.CurrentHull))
        {
#if CLIENT && DEBUG
            DebugTelemetry.Current?.Reject(npc, target, "patient location unsafe");
#endif
            return null;
        }
        var supplies = Item.ItemList.Where(item => (IsChargedTank(item) || (shower ?
                 item.Prefab.Identifier == ShowerId : item.Prefab.Identifier == SprayerId)) && !IsReserved(item, current) &&
            OutpostEquipment.IsAvailableTo(item, npc)).ToArray();
        var tanks = supplies.Where(item => IsChargedTank(item) && IsLooseTank(item)).ToArray();
        var suits = OutpostEquipment.FindSuits(Item.ItemList, npc)
            .Where(item => !IsReserved(item, current) && !npc.HasEquippedItem(item)).Take(2).ToArray();
        var devices = supplies.Where(item => !retries.ContainsKey((npc, item)) &&
            (shower ? CanUseShower(npc, item) : IsSprayer(item))).OrderBy(item =>
            Vector2.DistanceSquared(AccessPoint(item).WorldPosition, npc.WorldPosition)).ThenBy(item => item.ID);
        var choices = devices.SelectMany(device => (LoadedTank(device) is { } loaded && !IsReserved(loaded, current)
                ? new[] { loaded }
                : tanks.OrderBy(tank => Vector2.DistanceSquared(AccessPoint(tank).WorldPosition, npc.WorldPosition))
                    .ThenBy(tank => tank.ID).Take(4))
            .Select(tank => new Plan(device, tank, null))).ToArray();
        if (choices.Length == 0)
        {
#if CLIENT && DEBUG
            DebugTelemetry.Current?.Reject(npc, target, "no available device and tank");
#endif
            return null;
        }
        var ordered = choices.Take(1).Concat(suits.Select(suit => choices[0] with { Suit = suit }))
            .Concat(choices.Skip(1)).Concat(suits.SelectMany(suit => choices.Skip(1).Select(choice => choice with { Suit = suit })));
        return Evaluate(npc, target, shower, ordered)?.Choice;
    }

    private bool TryReplacePlan(Treatment job)
    {
        var npc = job.Worker;
        if (!job.CanWork || !NeedsTreatment(job.Target) || FindPlan(npc, job.Target, job.Shower, job) is not { } replacement ||
            replacement == job.CurrentPlan || !tasks.Reserve(job, replacement.Device, replacement.Tank, replacement.Suit))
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
#if CLIENT && DEBUG
        DebugTelemetry.Current?.Log(job.Worker, job.Target, $"Replan device #{replacement.Device.ID}, tank #{replacement.Tank.ID}");
#endif
        if (ResponseTrace.Enabled) { ResponseTrace.Write($"replan npc={npc.ID} device={replacement.Device.ID} tank={replacement.Tank.ID}"); }
        return true;
    }

    private Item? FindRefill(Treatment job) => Evaluate(job.Worker, job.Target, job.Shower,
        Item.ItemList.Where(item => IsChargedTank(item) && IsLooseTank(item) && !IsReserved(item, job) &&
            OutpostEquipment.IsAvailableTo(item, job.Worker))
        .OrderBy(item => Vector2.DistanceSquared(AccessPoint(item).WorldPosition, job.Worker.WorldPosition))
        .ThenBy(item => item.ID).Select(item => new Plan(job.Device, item, null)))?.Choice.Tank;

    private (Plan Choice, RadiationPlan Plan)? Evaluate(Character npc, Character target, bool shower,
        IEnumerable<Plan> choices) => planner.Choose(npc, target, npc.CurrentHull?.Submarine,
        shower ? RouteProfile.Shower : RouteProfile.Spray, choices.Select(choice =>
            new RadiationRoutePlanner.Variant<Plan>(choice, Steps(choice, npc, target, shower).ToArray())),
        room => ThreatAvoidance.IsSafeFor(npc, room));

    private static IEnumerable<RadiationTravel> Steps(Plan choice, Character worker, Character target, bool shower)
    {
        if (choice.Suit is { } suit && !worker.HasEquippedItem(suit))
        {
            yield return new RadiationTravel(AccessPoint(suit), SuitAfter: suit);
        }
        if (LoadedTank(choice.Device) == null && choice.Tank.GetRootInventoryOwner() != worker)
        {
            yield return new RadiationTravel(AccessPoint(choice.Tank));
        }
        yield return new RadiationTravel(AccessPoint(choice.Device));
        if (!shower)
        {
            yield return new RadiationTravel(target, CloseEnough: choice.Device.GetComponent<RepairTool>()?.Range * SprayApproachFraction ?? 0);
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
        var job = new Treatment(this, npc, manager, episode, plan, shower);
        if (!tasks.Reserve(job, plan.Device, plan.Tank, plan.Suit))
        {
#if CLIENT && DEBUG
            DebugTelemetry.Current?.Reject(npc, episode.Target, "resource reserved");
#endif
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
#if CLIENT && DEBUG
        tasks.Describe(npc, episode.Target, shower ? "Prepare shower" : "Prepare sprayer");
#endif
        if (ResponseTrace.Enabled) { ResponseTrace.Write($"assign npc={npc.ID} patient={job.Target.ID} tank={job.Tank?.ID}"); }
        manager.AddObjective(job);
        manager.SortObjectives();
        return true;
    }

    private void Stop(Treatment job, bool retry = false)
    {
        if (!jobs.Remove(job.Worker)) { return; }
        if (ResponseTrace.Enabled) { ResponseTrace.Write($"stop npc={job.Worker.ID} room={job.Worker.CurrentHull?.ID} retry={retry} abandoned={job.Abandon} complete={job.IsCompleted}"); }
#if CLIENT && DEBUG
        tasks.Reason(job.Worker, job.IsCompleted ? "completed" : job.RouteRejected ? "route rejected" :
            retry ? "abandoned, device cooldown" : "treatment conditions invalid");
#endif
        tasks.End(job.Worker, job);
        tasks.Release(job);
        job.Release();
        job.Manager.Objectives.Remove(job);
        if (!job.Worker.Removed && !job.Worker.IsDead) { job.Manager.SortObjectives(); }
        if (retry) { retries[(job.Worker, job.Device)] = Timing.TotalTimeUnpaused + 5; }
    }

    private bool Reserve(Treatment job, Item item) => tasks.Reserve(job, item);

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
        internal bool SelfAnnounced;
        internal bool Partial;
    }

    private readonly record struct Plan(Item Device, Item Tank, Item? Suit);
}
