using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal enum AvoidanceMode { ContaminatedWait, GeigerIdle, Geiger, SubmarineRod, OutpostRod }

internal sealed class ThreatAvoidance(ResponseTasks assignments)
{
    private readonly Dictionary<Character, Task> tasks = new();
    private readonly Dictionary<(Character Npc, Hull Refuge), double> retries = new();
    private readonly Dictionary<(Character Npc, AvoidanceMode Mode), Dictionary<WayPoint, double>> pausedLandings = new();
    private double nextReview;
    internal RadiationRoutePlanner Planner { get; set; } = null!;
    internal Func<Character, bool>? NeedsTreatment { get; set; }
    internal Func<Character, Hull, bool>? IsKnownDanger { get; set; }
    internal Func<Character, Hull, bool>? IsPendingDanger { get; set; }
    internal bool IsResponding(Character npc) => tasks.ContainsKey(npc);

    internal Task? Get(Character npc, AvoidanceMode mode) =>
        tasks.GetValueOrDefault(npc) is { } task && task.Mode == mode ? task : null;

    internal bool HasTasks(AvoidanceMode mode) => tasks.Values.Any(task => task.Mode == mode);

    internal IEnumerable<Character> Responders(AvoidanceMode mode) =>
        tasks.Where(pair => pair.Value.Mode == mode).Select(pair => pair.Key);

    internal void Move(Character npc, Hull refuge, Hull? sourceRoom, AvoidanceMode mode, double until = double.PositiveInfinity,
        WayPoint? anchor = null, Func<WayPoint, bool>? allowNode = null, bool hold = false, Action? onStarted = null,
        RadiationRoutePlanner.RefugePlan? plan = null)
    {
        if (tasks.TryGetValue(npc, out var previous))
        {
            if (previous.Mode == mode && previous.Refuge == refuge && previous.Anchor == anchor && previous.Hold == hold &&
                !previous.Goal.Abandon && !previous.Goal.IsCompleted)
            {
                if (plan != null)
                {
                    previous.Goal.Plan = plan;
                    previous.Goal.ReviewAt = Timing.TotalTimeUnpaused + 2;
                }
                tasks[npc] = previous with { SourceRoom = sourceRoom, Until = until };
                return;
            }
            Stop(npc, previous.Mode);
        }
        var kind = mode is AvoidanceMode.OutpostRod or AvoidanceMode.SubmarineRod
            ? ResponseTaskKind.RodAvoidance : ResponseTaskKind.GeigerAvoidance;
        assignments.Personal(npc, "refuge", kind, Relevant, Start, Priority, refuge: refuge);

        double Priority()
        {
            if (mode == AvoidanceMode.ContaminatedWait) { return 1.5; }
            if (mode == AvoidanceMode.GeigerIdle) { return 2; }
            // Holding a refuge away from the source is not an emergency.
            if (npc.CurrentHull == refuge && refuge != sourceRoom &&
                (hold || !npc.IsClimbing && Get(npc, mode)?.Goal.ExitingLadder != true)) { return 2; }
            return Planner.AvoidancePriority(npc, npc.CurrentHull, assignments.Radiation.Source(npc));
        }

        bool Relevant() => tasks.ContainsKey(npc) || npc.CurrentHull != null &&
            (mode == AvoidanceMode.ContaminatedWait ? NeedsTreatment?.Invoke(npc) == true :
                sourceRoom is { Removed: false } && (Planner.For(npc).Known.Any(t => t.Place?.Room == sourceRoom) ||
                IsPendingDanger?.Invoke(npc, sourceRoom) == true) &&
                (mode is AvoidanceMode.GeigerIdle or AvoidanceMode.OutpostRod || npc.CurrentHull == (plan?.Start ?? sourceRoom)));

        bool Start()
        {
            if (refuge.Removed || retries.ContainsKey((npc, refuge)) ||
                npc.AIController is not HumanAIController ai || anchor?.Removed == true ||
                mode != AvoidanceMode.ContaminatedWait && (!IsSafeFor(npc, refuge) ||
                    (plan != null ? npc.CurrentHull != plan.Start || Planner.KnowledgeChanged(npc, plan) :
                        IsKnownDanger?.Invoke(npc, refuge) == true || npc.CurrentHull == null))) { return false; }
            var goal = new ThreatAvoidanceMovement(refuge, npc, ai.ObjectiveManager, mode, anchor, allowNode, hold,
                room => plan != null && room == refuge ||
                    IsKnownDanger?.Invoke(npc, room) != true && IsPendingDanger?.Invoke(npc, room) != true)
                { Plan = plan };
            if (!assignments.TryStart(npc, kind, goal, () => Stop(npc, mode, pause: true),
                () => !goal.Abandon && !goal.IsCompleted && !refuge.Removed &&
                    ResponseEligibility.CanWork(npc) && (mode == AvoidanceMode.ContaminatedWait || IsSafeFor(npc, refuge))))
            {
                return false;
            }
            // A native rescue or order may briefly win during a dismount. Do not retry
            // points already rejected by the same patient when the wait resumes.
            if (pausedLandings.Remove((npc, mode), out var missed))
            {
                foreach (var (point, expiry) in missed)
                {
                    if (!point.Removed && expiry > Timing.TotalTimeUnpaused) { goal.MissedLandings[point] = expiry; }
                }
            }
            assignments.Describe(npc, refuge, mode.ToString());
            tasks[npc] = new(mode, refuge, sourceRoom, goal, until, anchor, hold);
            ResponseObjectives.Activate(npc, goal);
            if (plan != null && Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Record("refuge.selected", npc, refuge, new
                    {
                        start = plan.Start.ID, hold, plan.Level
                    });
                }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            onStarted?.Invoke();
            return true;
        }
    }

    internal void Stop(Character npc, AvoidanceMode mode, bool pause = false)
    {
        if (Get(npc, mode) is not { } task) { return; }
        if (task.Goal.Abandon && !task.Goal.IsCompleted && !npc.Removed && !task.HasArrived(npc))
        {
            retries[(npc, task.Refuge)] = Timing.TotalTimeUnpaused + 12;
        }
        if (!pause || task.Goal.IsCompleted || mode == AvoidanceMode.GeigerIdle) { assignments.FinishPersonal(npc, "refuge"); }
        if (pause && !npc.Removed && !npc.IsDead && task.Goal.ExitingLadder && task.Goal.MissedLandings.Count != 0)
        {
            pausedLandings[(npc, mode)] = task.Goal.MissedLandings;
        }
        else { pausedLandings.Remove((npc, mode)); }
        tasks.Remove(npc);
        assignments.Reason(npc, task.Goal.IsCompleted ? "arrived" : task.Goal.Abandon ? "movement abandoned" :
            "danger or refuge changed");
        assignments.End(npc, task.Goal);
        // GoTo.OnAbandon can face the destination and needs the NPC's live collider.
        if (npc.Removed) { return; }
        if (!task.Goal.Abandon && !task.Goal.IsCompleted) { task.Goal.Abandon = true; }
    }

    internal void Reset(AvoidanceMode? mode = null)
    {
        foreach (var (npc, task) in tasks.ToArray())
        {
            if (mode == null || task.Mode == mode) { Stop(npc, task.Mode); }
        }
        if (mode == null)
        {
            pausedLandings.Clear();
            retries.Clear();
            nextReview = 0;
        }
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        if (now < nextReview || tasks.Count == 0 && retries.Count == 0 && pausedLandings.Count == 0) { return; }
        nextReview = now + 0.25;
        foreach (var (key, points) in pausedLandings.ToArray())
        {
            if (key.Npc.Removed || key.Npc.IsDead || points.Values.All(t => t <= now)) { pausedLandings.Remove(key); }
        }
        foreach (var key in retries.Keys.Where(key => key.Npc.Removed || key.Refuge.Removed || retries[key] <= now).ToArray())
        {
            retries.Remove(key);
        }
        foreach (var (npc, task) in tasks.ToArray())
        {
            if (npc.Removed || npc.IsIncapacitated || npc.AIController is not HumanAIController ai) { continue; }
            if (task.Goal.ExitingLadder || task.Mode == AvoidanceMode.ContaminatedWait || task.Hold ||
                task.HasArrived(npc)) { continue; }
            if (!task.Goal.Abandon && ai.PathSteering.CurrentPath?.Unreachable != true) { continue; }
            retries[(npc, task.Refuge)] = now + 12;
            Stop(npc, task.Mode, pause: true);
        }
    }

    internal WayPoint? FindGroundDestination(Character npc, Hull from, Func<Hull, bool> blocked,
        bool allowCurrentRoom)
    {
        var ai = (HumanAIController)npc.AIController;
        var routeSafety = new Dictionary<Hull, bool>();
        foreach (var room in from.GetConnectedHulls(includingThis: allowCurrentRoom)
            .Where(room => room.Submarine == from.Submarine && SafeOnRoute(room) &&
                !ai.UnreachableHulls.Contains(room) && !retries.ContainsKey((npc, room)))
            .OrderBy(room => Vector2.DistanceSquared(npc.WorldPosition, room.WorldPosition)))
        {
            var end = WayPoint.WayPointList.Where(p => p.SpawnType == SpawnType.Path &&
                p.CurrentHull == room && IsGroundWaypoint(p) && !p.Removed)
                .MinBy(p => Vector2.DistanceSquared(npc.WorldPosition, p.WorldPosition));
            if (end != null) { return end; }
        }
        return null;

        bool SafeOnRoute(Hull room)
        {
            if (routeSafety.TryGetValue(room, out bool safe)) { return safe; }
            return routeSafety[room] = !blocked(room) && IsSafeFor(npc, room);
        }
    }

    internal static bool IsGroundWaypoint(WayPoint point) => point.Ladders == null && point.Stairs == null;

    internal bool ValidRefuge(Character npc, Task task) =>
        task.Goal is { Abandon: false, IsCompleted: false, Plan: { } plan } &&
        IsSafeFor(npc, task.Refuge) && (!task.Hold || npc.CurrentHull == task.Refuge &&
            Timing.TotalTimeUnpaused < task.Goal.ReviewAt) &&
        !Planner.KnowledgeChanged(npc, plan) &&
        (task.Refuge == npc.CurrentHull || IsPendingDanger?.Invoke(npc, task.Refuge) != true) &&
        (npc.AIController as HumanAIController)?.PathSteering.CurrentPath?.Unreachable != true;

    internal RadiationRoutePlanner.RefugePlan? FindRefuge(Character npc, Hull room, bool ignoreClosedGaps = false)
    {
        var ai = (HumanAIController)npc.AIController;
        var safe = new Dictionary<Hull, bool>();
        bool CanEnter(Hull hull)
        {
            if (hull == room) { return true; }
            if (safe.TryGetValue(hull, out bool allowed)) { return allowed; }
            return safe[hull] = hull.Submarine == room.Submarine && IsSafeFor(npc, hull);
        }
        var candidates = room.GetConnectedHulls(includingThis: true, ignoreClosedGaps: ignoreClosedGaps)
            .Where(hull => hull == room ? IsSafeFor(npc, room) :
                CanEnter(hull) && !ai.UnreachableHulls.Contains(hull) &&
                IsPendingDanger?.Invoke(npc, hull) != true && !retries.ContainsKey((npc, hull)));
        return Planner.ChooseRefuge(npc, room, candidates, CanEnter);
    }


    internal static bool IsSafe(Hull hull) => !hull.Removed && hull.OxygenPercentage > 35 &&
        hull.WaterPercentage < 50 && hull.LethalPressure <= 0 && hull.FireSources.Count == 0;

    internal static bool IsSafeFor(Character npc, Hull hull) => IsSafe(hull) &&
        npc.AIController is HumanAIController ai && !ai.UnsafeHulls.Contains(hull) &&
        !Character.CharacterList.Any(other => other != npc && other.CurrentHull == hull &&
            !other.Removed && !other.IsIncapacitated && !ai.IsFriendly(other) && npc.CanSeeTarget(other));

    internal static bool HasEmergencyWork(Character npc)
    {
        if (npc.Removed || npc.AIController is not HumanAIController ai) { return false; }
        var manager = ai.ObjectiveManager;
        return FirefighterPreference.HasFireWork(manager) || manager.Objectives.Any(goal =>
            !goal.Abandon && !goal.IsCompleted && goal.Priority > 0 &&
            (goal is AIObjectiveCombat or AIObjectiveRescueAll ||
             goal is AIObjectiveFindSafety && (goal.Priority >= AIObjectiveManager.EmergencyObjectivePriority - 1 ||
                 manager.CurrentObjective == goal && (npc.CurrentHull == null || !IsSafe(npc.CurrentHull)))));
    }

    internal sealed record Task(AvoidanceMode Mode, Hull Refuge, Hull? SourceRoom, ThreatAvoidanceMovement Goal, double Until,
        WayPoint? Anchor, bool Hold)
    {
        internal bool HasArrived(Character npc) => npc.CurrentHull == Refuge && !npc.IsClimbing &&
            !Goal.ExitingLadder && (Anchor == null || Vector2.DistanceSquared(npc.WorldPosition, Anchor.WorldPosition) < 70 * 70);
    }
}

// Keep a single avoidance objective per NPC and leave vanilla GoTo orders intact.
internal sealed partial class ThreatAvoidanceMovement : AIObjectiveGoTo
{
    internal AvoidanceMode Mode { get; }
    internal RadiationRoutePlanner.RefugePlan? Plan { get; set; }
    internal double ReviewAt { get; set; } = Timing.TotalTimeUnpaused + 2;

    internal ThreatAvoidanceMovement(Hull refuge, Character npc, AIObjectiveManager manager, AvoidanceMode mode,
        WayPoint? anchor, Func<WayPoint, bool>? allowNode, bool hold, Func<Hull, bool> safeRoom)
        : base((mode == AvoidanceMode.ContaminatedWait || hold) && anchor == null ? npc : (ISpatialEntity?)anchor ?? refuge,
            npc, manager, repeat: true, getDivingGearIfNeeded: false)
    {
        Mode = mode;
        destination = refuge;
        allowed = allowNode;
        radiationSafe = safeRoom;
        AllowGoingOutside = false;
        SpeakIfFails = false;
        IsWaitOrder = hold;
        if (allowNode != null) { ExtraNodeFilter = node => allowNode(node.Waypoint); }
        if (anchor != null) { endNodeFilter = node => node.Waypoint == anchor; }
        if (mode == AvoidanceMode.ContaminatedWait) { IsWaitOrder = true; }
        PriorityGetter = () => manager.CurrentObjective is ResponseRoot root ? root.Priority : OverridePriority ?? 0;
    }
}
