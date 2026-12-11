using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed partial class Decontamination(IndirectRadiationResponse radiation, ProtectionGear protection,
    CleanupAssignments cleanup, ResponseTasks tasks)
{
    internal static readonly Identifier ShowerId = "deconshower".ToIdentifier();
    internal static readonly Identifier SprayerId = "sprayer".ToIdentifier();
    internal static readonly Identifier TankId = "deconsoltank".ToIdentifier();
    private static readonly Identifier Deconsol = "deconsol".ToIdentifier();
    private readonly ProtectionGear protection = protection;
    private readonly CleanupAssignments cleanup = cleanup;
    private readonly Dictionary<Character, Episode> episodes = new();
    private readonly Dictionary<Character, Treatment> jobs = new();
    private readonly Dictionary<(Character Worker, Item Device), double> retries = new();
    private double nextSearch;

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
            if (job.Abandon || job.IsCompleted || !job.CanContinue || job.Manager.CurrentObjective != job &&
                job.Manager.CurrentObjective is not AIObjectiveIdle && job.Manager.CurrentObjective is not ThreatAvoidanceMovement
                    { Mode: AvoidanceMode.ContaminatedWait or AvoidanceMode.GeigerIdle or AvoidanceMode.Geiger })
            {
                if (!job.IsCompleted && !job.Target.Removed) { job.ObserveTreatment(); }
                Stop(job, retry: job.Abandon);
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

        // Self-treatment gets first choice of supplies.
        foreach (var episode in episodes.Values)
        {
            var npc = episode.Target;
            if (Knows(npc, episode) && CanAssign(npc, selfTreatment: true) && RadiationSources.Contamination(npc) > 1 &&
                FindPlan(npc, episode.Target, shower: true) is { } plan)
            {
                var helper = jobs.Values.FirstOrDefault(job => job.Target == npc && !job.Shower);
                if (helper != null) { Stop(helper); }
                Assign(npc, episode, plan, shower: true);
            }
        }
        var workers = episodes.Values.SelectMany(episode => episode.Informed).Distinct()
            .Where(npc => CanAssign(npc, selfTreatment: false))
            .OrderByDescending(npc => npc.HasJob("engineer")).ThenBy(npc => npc.ID).ToArray();
        foreach (var worker in workers)
        {
            var chosen = episodes.Values.Where(episode => episode.Target != worker && Knows(worker, episode) &&
                    IsFriendly(worker, episode.Target) && !jobs.Values.Any(job => job.Target == episode.Target))
                .OrderBy(episode => Vector2.DistanceSquared(episode.Target.WorldPosition, worker.WorldPosition))
                .Select(episode => (Episode: episode, Plan: FindPlan(worker, episode.Target, shower: false)))
                .FirstOrDefault(candidate => candidate.Plan != null);
            if (chosen.Plan is { } plan) { Assign(worker, chosen.Episode, plan, shower: false); }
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

    private bool CanAssign(Character npc, bool selfTreatment) => !jobs.ContainsKey(npc) &&
        tasks.CanStart(npc, ResponseTaskKind.Treatment) &&
        (selfTreatment || !npc.IsEscorted) && ResponseEligibility.CanWork(npc) &&
        npc.CurrentHull != null && !ThreatAvoidance.HasEmergencyWork(npc) && !cleanup.IsResponding(npc) &&
        npc.AIController is HumanAIController ai && !ResponseTasks.IsFeasible(ai.ObjectiveManager.CurrentOrder) &&
        (ai.ObjectiveManager.CurrentObjective is null or
            ThreatAvoidanceMovement { Mode: AvoidanceMode.ContaminatedWait or AvoidanceMode.GeigerIdle or AvoidanceMode.Geiger } ||
         ai.ObjectiveManager.CurrentObjective is AIObjectiveIdle idle &&
            (idle.Behavior != AIObjectiveIdle.BehaviorType.StayInHull || npc.IsEscorted && selfTreatment));

    private Plan? FindPlan(Character npc, Character target, bool shower)
    {
        if (target.CurrentHull == null || !shower && !Safe(npc, target.CurrentHull, target)) { return null; }
        var supplies = Item.ItemList.Where(item => (IsChargedTank(item) || (shower ?
                 item.Prefab.Identifier == ShowerId : item.Prefab.Identifier == SprayerId)) && !IsReserved(item) &&
            OutpostEquipment.IsAvailableTo(item, npc)).ToArray();
        var tanks = supplies.Where(item => IsChargedTank(item) && IsLooseTank(item)).ToArray();
        Plan? best = null;
        foreach (var device in supplies.Where(item => !retries.ContainsKey((npc, item)) &&
                     (shower ? CanUseShower(npc, item) : IsSprayer(item))))
        {
            float? onward = shower ? 0 : RouteLength(npc, AccessPoint(device), target, target);
            if (onward is null) { continue; }
            if (LoadedTank(device) is { } loaded)
            {
                Consider(loaded, RouteLength(npc, npc, AccessPoint(device), target));
                continue;
            }
            foreach (var tank in tanks)
            {
                var pickup = RouteLength(npc, npc, AccessPoint(tank), target);
                if (pickup is null || pickup >= best?.Cost) { continue; }
                var delivery = RouteLength(npc, AccessPoint(tank), AccessPoint(device), target);
                if (delivery is { } distance) { Consider(tank, pickup + distance); }
            }

            void Consider(Item tank, float? cost)
            {
                if (cost + onward is { } distance && (best == null || distance < best.Value.Cost))
                {
                    best = new Plan(device, tank, distance);
                }
            }
        }
        return best;
    }

    private Item? FindRefill(Treatment job) => Item.ItemList.Where(item => IsChargedTank(item) && IsLooseTank(item) &&
            !IsReserved(item, job) && OutpostEquipment.IsAvailableTo(item, job.Worker))
        .Select(item => (Item: item, Pickup: RouteLength(job.Worker, job.Worker, AccessPoint(item), job.Target),
            Delivery: RouteLength(job.Worker, AccessPoint(item), AccessPoint(job.Device), job.Target)))
        .Where(candidate => candidate.Pickup.HasValue && candidate.Delivery.HasValue)
        .OrderBy(candidate => candidate.Pickup + candidate.Delivery).Select(candidate => candidate.Item).FirstOrDefault();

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

    private bool Safe(Character npc, Hull room, Character target) =>
        ThreatAvoidance.IsSafeFor(npc, room) && !radiation.BlocksTreatmentRoute(npc, room, target);

    private float? RouteLength(Character npc, Entity from, Entity to, Character target)
    {
        Hull? start = Room(from);
        Hull? end = Room(to);
        if (start == null || end == null || !Safe(npc, start, target) || !Safe(npc, end, target)) { return null; }
        if (start == end) { return Vector2.Distance(from.WorldPosition, to.WorldPosition); }
        var ai = (HumanAIController)npc.AIController;
        if (ai.UnreachableHulls.Contains(end)) { return null; }
        var path = ai.PathSteering.PathFinder.FindPath(Relative(from), Relative(to), start.Submarine, startHull: start,
            nodeFilter: node => node.Waypoint.CurrentHull is { } room && Safe(npc, room, target),
            endNodeFilter: node => node.Waypoint.CurrentHull == end);
        if (path.Unreachable) { return null; }
        var last = from.WorldPosition;
        float length = 0;
        foreach (var point in path.Nodes)
        {
            length += Vector2.Distance(last, point.WorldPosition);
            last = point.WorldPosition;
        }
        return length + Vector2.Distance(last, to.WorldPosition);

        Vector2 Relative(Entity entity) => Submarine.GetRelativeSimPositionFromWorldPosition(
            entity.WorldPosition, start.Submarine, entity.Submarine);
    }

    private void Assign(Character npc, Episode episode, Plan plan, bool shower)
    {
        var manager = ((HumanAIController)npc.AIController).ObjectiveManager;
        var job = new Treatment(this, npc, manager, episode, plan, shower);
        if (!tasks.Reserve(job, plan.Device, plan.Tank)) { return; }
        if (!tasks.TryStart(npc, ResponseTaskKind.Treatment, job, () =>
            {
                if (!job.IsCompleted && !job.Target.Removed) { job.ObserveTreatment(); }
                Stop(job);
            }, () => job.CanContinue))
        {
            tasks.Release(job);
            return;
        }
        jobs.Add(npc, job);
        manager.AddObjective(job);
        manager.SortObjectives();
    }

    private void Stop(Treatment job, bool retry = false)
    {
        if (!jobs.Remove(job.Worker)) { return; }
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

    private readonly record struct Plan(Item Device, Item Tank, float Cost);
}
