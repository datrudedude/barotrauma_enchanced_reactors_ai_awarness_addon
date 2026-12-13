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
    private double nextProgressCheck;
    internal Func<Character, bool>? NeedsTreatment { get; set; }
    internal Func<Character, Hull, bool>? IsKnownDanger { get; set; }
    internal Func<Character, Hull, bool>? IsPendingDanger { get; set; }
    internal bool Busy(Character npc) => assignments.Managed(npc);
    internal bool IsResponding(Character npc) => tasks.ContainsKey(npc);

    internal Task? Get(Character npc, AvoidanceMode mode) =>
        tasks.GetValueOrDefault(npc) is { } task && task.Mode == mode ? task : null;

    internal bool HasTasks(AvoidanceMode mode) => tasks.Values.Any(task => task.Mode == mode);

    internal IEnumerable<Character> Responders(AvoidanceMode mode) =>
        tasks.Where(pair => pair.Value.Mode == mode).Select(pair => pair.Key);

    internal void Move(Character npc, Hull refuge, Hull? sourceRoom, AvoidanceMode mode, double until = double.PositiveInfinity,
        WayPoint? anchor = null, Func<WayPoint, bool>? allowNode = null, bool hold = false, Action? onStarted = null)
    {
        if (tasks.TryGetValue(npc, out var previous))
        {
            if (previous.Mode > mode && !previous.Goal.Abandon && !previous.Goal.IsCompleted) { return; }
            if (previous.Mode == mode && previous.Refuge == refuge && previous.Anchor == anchor && previous.Hold == hold &&
                !previous.Goal.Abandon && !previous.Goal.IsCompleted)
            {
                tasks[npc] = previous with { SourceRoom = sourceRoom, Until = until };
                return;
            }
            Stop(npc, previous.Mode);
        }
        var kind = mode is AvoidanceMode.OutpostRod or AvoidanceMode.SubmarineRod
            ? ResponseTaskKind.RodAvoidance : ResponseTaskKind.GeigerAvoidance;
        assignments.Personal(npc, "refuge", kind, Relevant, Start, priority: 1);

        bool Relevant() => tasks.ContainsKey(npc) || npc.CurrentHull != null &&
            (mode == AvoidanceMode.ContaminatedWait ? NeedsTreatment?.Invoke(npc) == true :
                sourceRoom is { Removed: false } && (IsKnownDanger?.Invoke(npc, sourceRoom) == true ||
                IsPendingDanger?.Invoke(npc, sourceRoom) == true) &&
                (mode is AvoidanceMode.GeigerIdle or AvoidanceMode.OutpostRod || npc.CurrentHull == sourceRoom));

        bool Start()
        {
            if (HasEmergencyWork(npc) || refuge.Removed || retries.ContainsKey((npc, refuge)) ||
                npc.AIController is not HumanAIController ai || anchor?.Removed == true ||
                mode != AvoidanceMode.ContaminatedWait && (!IsSafeFor(npc, refuge) ||
                    IsKnownDanger?.Invoke(npc, refuge) == true || npc.CurrentHull is not { } current ||
                    current != refuge && !HasRoute(npc, ai, current, refuge))) { return false; }
            var manager = ai.ObjectiveManager;
            var goal = new ThreatAvoidanceMovement(refuge, npc, manager, mode, anchor, allowNode, hold);
            if (!assignments.TryStart(npc, kind, goal, () => Stop(npc, mode, pause: true),
                () => !goal.Abandon && !goal.IsCompleted && !refuge.Removed &&
                    ResponseEligibility.CanWork(npc) && (mode == AvoidanceMode.ContaminatedWait || IsSafeFor(npc, refuge))))
            {
                return false;
            }
            assignments.Describe(npc, refuge, mode.ToString());
            tasks[npc] = new(mode, refuge, sourceRoom, goal, until, new MovementProgress(), anchor, hold);
            ResponseObjectives.Activate(npc, goal);
            onStarted?.Invoke();
            return true;
        }
    }

    internal void Stop(Character npc, AvoidanceMode mode, bool pause = false)
    {
        if (Get(npc, mode) is not { } task) { return; }
        if (!pause || task.Goal.IsCompleted) { assignments.FinishPersonal(npc, "refuge"); }
        tasks.Remove(npc);
        assignments.Reason(npc, task.Goal.IsCompleted ? "arrived" : task.Goal.Abandon ? "movement abandoned" :
            "danger or refuge changed");
        assignments.End(npc, task.Goal);
        // GoTo.OnAbandon can face the destination and needs the NPC's live collider.
        if (npc.Removed) { return; }
        if (!task.Goal.Abandon && !task.Goal.IsCompleted) { task.Goal.Abandon = true; }
        if (npc.AIController is HumanAIController ai)
        {
            ai.ObjectiveManager.Objectives.Remove(task.Goal);
            ai.ObjectiveManager.SortObjectives();
        }
    }

    internal void Reset(AvoidanceMode? mode = null)
    {
        foreach (var (npc, task) in tasks.ToArray())
        {
            if (HasEmergencyWork(npc))
            {
                Stop(npc, task.Mode);
                continue;
            }
            if (mode == null || task.Mode == mode) { Stop(npc, task.Mode); }
        }
        if (mode == null)
        {
            retries.Clear();
            nextProgressCheck = 0;
        }
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        if (now < nextProgressCheck || tasks.Count == 0 && retries.Count == 0) { return; }
        nextProgressCheck = now + 0.25;
        foreach (var key in retries.Keys.Where(key => key.Npc.Removed || key.Refuge.Removed || retries[key] <= now).ToArray())
        {
            retries.Remove(key);
        }
        foreach (var (npc, task) in tasks.ToArray())
        {
            if (task.Mode == AvoidanceMode.ContaminatedWait || task.Hold || task.HasArrived(npc) ||
                npc.Removed || npc.IsIncapacitated || npc.AIController is not HumanAIController ai) { continue; }
            if (!task.Goal.Abandon && !task.Progress.IsStalled(npc, (ISpatialEntity?)task.Anchor ?? task.Refuge,
                ai.ObjectiveManager.CurrentObjective == task.Goal, now)) { continue; }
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
            var path = ai.PathSteering.PathFinder.FindPath(npc.SimPosition, Submarine.GetRelativeSimPosition(npc, room),
                from.Submarine, startHull: from,
                nodeFilter: node => node.Waypoint.CurrentHull is { } hull && hull.Submarine == from.Submarine &&
                    (hull == from || SafeOnRoute(hull)),
                endNodeFilter: node => node.Waypoint.CurrentHull == room && IsGroundWaypoint(node.Waypoint));
            if (!path.Unreachable && path.Nodes.LastOrDefault() is { } end) { return end; }
            retries[(npc, room)] = Timing.TotalTimeUnpaused + 4;
        }
        return null;

        bool SafeOnRoute(Hull room)
        {
            if (routeSafety.TryGetValue(room, out bool safe)) { return safe; }
            return routeSafety[room] = !blocked(room) && IsSafeFor(npc, room);
        }
    }

    internal static bool IsGroundWaypoint(WayPoint point) => point.Ladders == null && point.Stairs == null;

    internal Hull? FindRefuge(Character npc, Hull room, Func<Hull, bool> exposed,
        bool ignoreClosedGaps = false, Func<Hull, float>? clearance = null)
    {
        var ai = (HumanAIController)npc.AIController;
        return room.GetConnectedHulls(includingThis: false, ignoreClosedGaps: ignoreClosedGaps)
            .Where(hull => hull.Submarine == room.Submarine && IsSafeFor(npc, hull) &&
                !ai.UnreachableHulls.Contains(hull) && !exposed(hull) && IsKnownDanger?.Invoke(npc, hull) != true &&
                IsPendingDanger?.Invoke(npc, hull) != true && !retries.ContainsKey((npc, hull)))
            .OrderBy(hull => clearance == null ? 0 : Math.Min(1, clearance(hull)) * -1)
            .ThenBy(hull => Vector2.DistanceSquared(npc.WorldPosition, hull.WorldPosition))
            .FirstOrDefault(hull =>
            {
                if (HasRoute(npc, ai, room, hull)) { return true; }
                retries[(npc, hull)] = Timing.TotalTimeUnpaused + 4;
                return false;
            });
    }

    private static bool HasRoute(Character npc, HumanAIController ai, Hull from, Hull to) =>
        !ai.PathSteering.PathFinder.FindPath(npc.SimPosition, Submarine.GetRelativeSimPosition(npc, to),
            from.Submarine, startHull: from, nodeFilter: node => node.Waypoint.CurrentHull?.Submarine == from.Submarine,
            endNodeFilter: node => node.Waypoint.CurrentHull == to).Unreachable;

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

    internal sealed record Task(AvoidanceMode Mode, Hull Refuge, Hull? SourceRoom, AIObjective Goal, double Until,
        MovementProgress Progress, WayPoint? Anchor, bool Hold)
    {
        internal bool HasArrived(Character npc) => npc.CurrentHull == Refuge && (Anchor == null ||
            !npc.IsClimbing && Vector2.DistanceSquared(npc.WorldPosition, Anchor.WorldPosition) < 70 * 70);
    }
}

// Keep a single avoidance objective per NPC and leave vanilla GoTo orders intact.
internal sealed class ThreatAvoidanceMovement : AIObjectiveGoTo
{
    internal AvoidanceMode Mode { get; }

    internal ThreatAvoidanceMovement(Hull refuge, Character npc, AIObjectiveManager manager, AvoidanceMode mode,
        WayPoint? anchor, Func<WayPoint, bool>? allowNode, bool hold)
        : base(mode == AvoidanceMode.ContaminatedWait || hold && anchor == null ? npc : (ISpatialEntity?)anchor ?? refuge,
            npc, manager, repeat: true, getDivingGearIfNeeded: false)
    {
        Mode = mode;
        AllowGoingOutside = false;
        SpeakIfFails = false;
        if (allowNode != null) { ExtraNodeFilter = node => allowNode(node.Waypoint); }
        if (anchor != null) { endNodeFilter = node => node.Waypoint == anchor; }
        switch (mode)
        {
            case AvoidanceMode.ContaminatedWait:
                IsWaitOrder = true;
                PriorityGetter = () => ResponseObjectives.Priority(npc, manager, 1.5f);
                break;
            case AvoidanceMode.OutpostRod:
                ForceHighestPriority = true;
                break;
            case AvoidanceMode.SubmarineRod:
                PriorityGetter = () => FirefighterPreference.HasFireWork(manager) ? 0f : ResponseObjectives.Priority(npc, manager, 2f);
                break;
            case AvoidanceMode.Geiger:
            case AvoidanceMode.GeigerIdle:
                IsWaitOrder = hold;
                PriorityGetter = () => ResponseObjectives.Priority(npc, manager, 1.5f);
                break;
        }
    }

    protected override float GetPriority() =>
        ResponseTasks.HasPlayerOrder(character) ? Priority = 0 : base.GetPriority();
}
