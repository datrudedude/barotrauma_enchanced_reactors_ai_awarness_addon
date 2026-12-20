using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal enum AvoidanceMode { ContaminatedWait, IdleDetour, Withdrawal }

internal sealed class ThreatAvoidance(ResponseTasks assignments)
{
    private readonly Dictionary<Character, Task> tasks = new();
    private readonly Dictionary<(Character Npc, AvoidanceMode Mode), Dictionary<WayPoint, double>> pausedLandings = new();
    private double nextReview;
    internal RadiationRoutePlanner Planner { get; set; } = null!;
    internal Func<Character, bool>? NeedsTreatment { get; set; }

    internal bool NeedsRetreat(Character npc)
    {
        if (!Planner.HasMemory(npc)) { return false; }
        var field = Planner.For(npc);
        var current = field.Current();
        var active = tasks.GetValueOrDefault(npc);
        float threshold = active?.Goal.Plan == null ? RadiationRoutePlanner.StartWithdrawal : RadiationRoutePlanner.Safe;
        // All radiation uses one bid and one route even if the leading emitter changes.
        return current.Priority(field.RiskFactor) > threshold ||
            active?.Goal.Plan != null && (npc.IsClimbing || active.Goal.ExitingLadder) && field.Known.Length > 0;
    }

    internal bool Unsafe(Character npc, WayPoint node)
    {
        var field = Planner.For(npc);
        return field.At(node).Priority(field.RiskFactor) > RadiationRoutePlanner.StartWithdrawal;
    }

    internal bool IsResponding(Character npc) => tasks.ContainsKey(npc);

    internal Task? Get(Character npc, AvoidanceMode mode) =>
        tasks.GetValueOrDefault(npc) is { } task && task.Mode == mode ? task : null;

    internal void Move(Character npc, Hull refuge, AvoidanceMode mode, double until = double.PositiveInfinity,
        WayPoint? anchor = null, Func<WayPoint, bool>? allowNode = null, bool hold = false, Action? onStarted = null,
        RadiationRoutePlanner.RefugePlan? plan = null, WayPoint? avoidedNode = null)
    {
        if (plan != null) { anchor = plan.Anchor; hold = plan.Hold; }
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
                tasks[npc] = previous with { Until = until, AvoidedNode = avoidedNode };
                return;
            }
            Stop(npc, previous.Mode);
        }
        const ResponseTaskKind kind = ResponseTaskKind.RadiationAvoidance;
        assignments.Personal(npc, "refuge", kind, Relevant, Start, Priority, refuge: refuge);

        double Priority()
        {
            if (mode == AvoidanceMode.ContaminatedWait) { return 1.5; }
            if (mode == AvoidanceMode.IdleDetour) { return 2; }
            var priority = Planner.AvoidancePriority(npc, npc.CurrentHull, assignments.Radiation.Source(npc));
            return npc.IsClimbing || Get(npc, mode)?.Goal.ExitingLadder == true ? Math.Max(2, priority) : priority;
        }

        bool Relevant() => tasks.ContainsKey(npc) || npc.CurrentHull != null &&
            (mode == AvoidanceMode.ContaminatedWait ? NeedsTreatment?.Invoke(npc) == true :
                mode == AvoidanceMode.IdleDetour ? avoidedNode is { Removed: false } && Unsafe(npc, avoidedNode) :
                plan != null && npc.CurrentHull == plan.Start && NeedsRetreat(npc));

        bool Start()
        {
            if (refuge.Removed || npc.AIController is not HumanAIController ai || npc.CurrentHull == null ||
                anchor != null && (!RadiationNodeField.Usable(anchor) || Planner.Rejected(npc, anchor)) ||
                mode != AvoidanceMode.ContaminatedWait && (!IsSafeFor(npc, refuge) ||
                    (plan != null ? npc.CurrentHull != plan.Start || !Planner.Valid(npc, plan) :
                        anchor != null && Unsafe(npc, anchor)))) { return false; }
            var goal = new ThreatAvoidanceMovement(refuge, npc, ai.ObjectiveManager, mode, anchor, allowNode, hold,
                room => plan != null && room == refuge || !UnsafeBelow(npc, room))
            {
                Plan = plan,
                LandingSafe = node => node == anchor || !Unsafe(npc, node),
                Nodes = Planner.Nodes
            };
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
            tasks[npc] = new(mode, refuge, goal, until, anchor, hold, avoidedNode);
            ResponseObjectives.Activate(npc, goal);
            // ResetPath leaves the native seek cooldown running. Seed only the
            // committed endpoint so a failed point doesn't cost another idle second.
            if (plan?.Anchor is { } selected)
            {
                var target = Submarine.GetRelativeSimPosition(npc, selected);
                var path = ai.PathSteering.PathFinder.FindPath(npc.SimPosition, target, npc.Submarine,
                    startNodeFilter: ai.PathSteering.IsStartNodeOnCharactersSide,
                    endNodeFilter: node => node.Waypoint == selected,
                    nodeFilter: node => node.Waypoint.CurrentHull != null, startHull: npc.CurrentHull);
                ai.PathSteering.SetPath(target, path);
                // Don't monopolize the worker with an impossible trip while a native
                // emergency is waiting. The next response review may try another point.
                if (path.Unreachable && HasEmergencyWork(npc))
                {
                    Planner.Reject(npc, selected);
                    Stop(npc, mode, reason: "unreachable during emergency");
                    return false;
                }
            }
            if (plan != null && Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Record("refuge.selected", npc, refuge, new
                    {
                        start = plan.Start.ID, hold, plan.Level, plan.Initial, node = anchor?.ID,
                        reason = hold ? "NoImprovement" : "NearestImprovement",
                        search = Diagnostics.Detailed ? plan.Search : null
                    });
                }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            onStarted?.Invoke();
            return true;
        }
    }

    internal void Stop(Character npc, AvoidanceMode mode, bool pause = false, string? reason = null)
    {
        if (Get(npc, mode) is not { } task) { return; }
        if (task.Goal.Abandon && !task.Goal.IsCompleted && !npc.Removed && !task.HasArrived(npc))
        {
            if (task.Anchor != null) { Planner.Reject(npc, task.Anchor); }
        }
        if (!pause || task.Goal.IsCompleted || mode == AvoidanceMode.IdleDetour) { assignments.FinishPersonal(npc, "refuge"); }
        if (pause && !npc.Removed && !npc.IsDead && task.Goal.ExitingLadder && task.Goal.MissedLandings.Count != 0)
        {
            pausedLandings[(npc, mode)] = task.Goal.MissedLandings;
        }
        else { pausedLandings.Remove((npc, mode)); }
        tasks.Remove(npc);
        reason ??= task.Goal.IsCompleted || !npc.Removed && !task.Hold && task.HasArrived(npc) ? "arrived" :
            task.Goal.Abandon ? "movement abandoned" : pause ? "paused" : "danger or refuge changed";
        assignments.Reason(npc, reason);
        if (task.Goal.Plan != null && Diagnostics.Enabled)
        {
            try { DebugTelemetry.Current?.Record("refuge.end", npc, task.Refuge, new { node = task.Anchor?.ID, reason }); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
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
            nextReview = 0;
        }
    }

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        if (now < nextReview || tasks.Count == 0 && pausedLandings.Count == 0) { return; }
        nextReview = now + 0.25;
        foreach (var (key, points) in pausedLandings.ToArray())
        {
            if (key.Npc.Removed || key.Npc.IsDead || points.Values.All(t => t <= now)) { pausedLandings.Remove(key); }
        }
        foreach (var (npc, task) in tasks.ToArray())
        {
            if (npc.Removed || npc.IsIncapacitated || npc.AIController is not HumanAIController ai) { continue; }
            // Planned retreats replace failed anchors in the owning response update.
            // Dropping one here can leave a stale request between the two update clocks.
            if (task.Goal.Plan != null || task.Goal.ExitingLadder || task.Mode == AvoidanceMode.ContaminatedWait || task.Hold ||
                task.HasArrived(npc)) { continue; }
            if (!task.Goal.Abandon && ai.PathSteering.CurrentPath?.Unreachable != true) { continue; }
            if (task.Anchor != null) { Planner.Reject(npc, task.Anchor); }
            Stop(npc, task.Mode, pause: true);
        }
    }

    private bool UnsafeBelow(Character npc, Hull room)
    {
        var field = Planner.For(npc);
        return field.Near(room, npc.WorldPosition - Vector2.UnitY * 80).Priority(field.RiskFactor) >
            RadiationRoutePlanner.StartWithdrawal;
    }

    internal WayPoint? FindGroundDestination(Character npc, Hull from)
    {
        var ai = (HumanAIController)npc.AIController;
        return from.GetConnectedHulls(includingThis: true)
            .Where(room => room.Submarine == from.Submarine && IsSafeFor(npc, room) && !ai.UnreachableHulls.Contains(room))
            .SelectMany(Planner.Nodes.In)
            .Where(p => IsRefugePoint(p) && !Planner.Rejected(npc, p) && !Unsafe(npc, p))
            .MinBy(p => Vector2.DistanceSquared(npc.WorldPosition, p.WorldPosition));
    }

    internal static bool IsGroundWaypoint(WayPoint point) => point.Ladders == null && point.Stairs == null;

    internal static bool IsRefugePoint(WayPoint point) =>
        RadiationNodeField.Usable(point) && IsGroundWaypoint(point) && point.ConnectedGap == null;

    internal bool ValidRefuge(Character npc, Task task)
    {
        if (task.Goal.Plan is not { } plan || task.Goal.IsCompleted) { return false; }
        if (task.Anchor != null && !task.Goal.ExitingLadder && !task.HasArrived(npc) &&
            (task.Goal.Abandon || (npc.AIController as HumanAIController)?.PathSteering.CurrentPath?.Unreachable == true))
        {
            Planner.Reject(npc, task.Anchor);
            return false;
        }
        return !task.Goal.Abandon && IsSafeFor(npc, task.Refuge) && Planner.Valid(npc, plan) &&
            (task.Hold ? npc.CurrentHull == task.Refuge && Timing.TotalTimeUnpaused < task.Goal.ReviewAt :
                !task.HasArrived(npc));
    }

    internal RadiationRoutePlanner.RefugePlan? FindRefuge(Character npc, Hull room, bool ignoreClosedGaps = false)
    {
        var ai = (HumanAIController)npc.AIController;
        var candidates = room.GetConnectedHulls(includingThis: true, ignoreClosedGaps: ignoreClosedGaps);
        return Planner.ChooseRefuge(npc, room, candidates, hull => hull.Submarine == room.Submarine &&
            (hull == room || !ai.UnreachableHulls.Contains(hull)) && IsSafeFor(npc, hull));
    }


    internal static bool IsSafe(Hull hull) => !hull.Removed && hull.OxygenPercentage > 35 &&
        hull.WaterPercentage < 50 && hull.LethalPressure <= 0 && hull.FireSources.Count == 0;

    internal static bool IsSafeFor(Character npc, Hull hull) => IsSafe(hull) &&
        npc.AIController is HumanAIController ai && !ai.UnsafeHulls.Contains(hull) &&
        !Character.CharacterList.Any(other => other != npc && other.CurrentHull == hull &&
            !other.Removed && !other.IsIncapacitated && !ai.IsFriendly(other) && npc.CanSeeTarget(other));

    internal static bool HasFireWork(Character npc) =>
        npc.AIController is HumanAIController ai && ai.ObjectiveManager.Objectives.Any(goal =>
            goal is AIObjectiveExtinguishFires or AIObjectiveExtinguishFire && !goal.Abandon && goal.Priority > 0);

    internal static bool HasEmergencyWork(Character npc)
    {
        if (npc.Removed || npc.AIController is not HumanAIController ai) { return false; }
        var manager = ai.ObjectiveManager;
        return manager.Objectives.Any(goal =>
            !goal.Abandon && !goal.IsCompleted && goal.Priority > 0 &&
            (goal is AIObjectiveCombat or AIObjectiveRescueAll or AIObjectiveExtinguishFire or AIObjectiveExtinguishFires ||
             goal is AIObjectiveFindSafety && (goal.Priority >= AIObjectiveManager.EmergencyObjectivePriority - 1 ||
                 manager.CurrentObjective == goal && (npc.CurrentHull == null || !IsSafe(npc.CurrentHull)))));
    }

    internal sealed record Task(AvoidanceMode Mode, Hull Refuge, ThreatAvoidanceMovement Goal, double Until,
        WayPoint? Anchor, bool Hold, WayPoint? AvoidedNode)
    {
        internal bool HasArrived(Character npc) => npc.CurrentHull == Refuge && !npc.IsClimbing &&
            !Goal.ExitingLadder && (Anchor == null || Goal.AtAnchor);
    }
}

// Keep a single avoidance objective per NPC and leave vanilla GoTo orders intact.
internal sealed partial class ThreatAvoidanceMovement : ResponseTravel
{
    internal AvoidanceMode Mode { get; }
    private readonly WayPoint? anchorPoint;
    internal RadiationNodeField? Nodes { get; init; }
    internal bool AtAnchor => anchorPoint != null && character.CurrentHull == destination &&
        Vector2.DistanceSquared(character.WorldPosition, anchorPoint.WorldPosition) < 45 * 45 &&
        (Nodes == null || Nodes.Nearest(destination, character.WorldPosition) == anchorPoint);
    internal RadiationRoutePlanner.RefugePlan? Plan { get; set; }
    internal double ReviewAt { get; set; } = Timing.TotalTimeUnpaused + 2;

    internal ThreatAvoidanceMovement(Hull refuge, Character npc, AIObjectiveManager manager, AvoidanceMode mode,
        WayPoint? anchor, Func<WayPoint, bool>? allowNode, bool hold, Func<Hull, bool> safeRoom)
        : base((mode == AvoidanceMode.ContaminatedWait || hold) && anchor == null ? npc : (ISpatialEntity?)anchor ?? refuge,
            npc, manager, repeat: true)
    {
        Mode = mode;
        destination = refuge;
        anchorPoint = anchor;
        allowed = allowNode;
        radiationSafe = safeRoom;
        IsWaitOrder = hold;
        if (allowNode != null) { ExtraNodeFilter = node => allowNode(node.Waypoint); }
        if (anchor != null) { CloseEnough = 20; endNodeFilter = node => node.Waypoint == anchor; }
        if (mode == AvoidanceMode.ContaminatedWait) { IsWaitOrder = true; }
        PriorityGetter = () => manager.CurrentObjective is ResponseRoot root ? root.Priority : OverridePriority ?? 0;
    }
}
