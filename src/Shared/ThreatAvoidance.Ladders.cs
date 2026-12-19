using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed partial class ThreatAvoidanceMovement
{
    private readonly Hull destination;
    private readonly Func<WayPoint, bool>? allowed;
    private readonly Func<Hull, bool> radiationSafe;
    private readonly Dictionary<WayPoint, double> missed = new();
    internal Dictionary<WayPoint, double> MissedLandings => missed;
    private LandingTravel? travel;
    private double nextSearch;
    private double nextSafetyCheck;
    private bool descend;
    internal Func<WayPoint, bool>? LandingSafe { get; init; }
    internal bool ExitingLadder { get; private set; }

    // Keep the original personal objective and its priority during the last few steps.
    protected override void Act(float deltaTime)
    {
        if (!ExitingLadder && (!character.IsClimbing || character.CurrentHull != destination))
        {
            if (Plan != null && character.CurrentHull == destination && (Plan.Hold || AtAnchor))
            {
                PathSteering.ResetPath();
                SteeringManager.Reset();
                return;
            }
            // Native steering may finish on the near side of a doorway. Close the
            // last few steps on clear, level ground; never force a blocked crossing.
            if (anchorPoint is { Removed: false } point &&
                PathSteering.CurrentPath is { Finished: true, Unreachable: false } path &&
                path.Nodes.Count > 0 && path.Nodes[^1] == point && !character.IsClimbing && !AtAnchor)
            {
                Vector2 delta = point.WorldPosition - character.WorldPosition;
                if (Math.Abs(delta.X) is > 1 and < 110 && Math.Abs(delta.Y) < 45 &&
                    Submarine.CheckVisibility(character.SimPosition, point.SimPosition) == null)
                {
                    SteeringManager.SteeringManual(deltaTime, new Vector2(Math.Sign(delta.X), 0));
                }
                else { Abandon = true; }
                return;
            }
            base.Act(deltaTime);
            return;
        }
        if (character.IsPlayer || !ResponseEligibility.CanWork(character) || character.CurrentHull is not { } room) { return; }
        if (!character.IsClimbing && character.AnimController.OnGround)
        {
            TraceLanding("grounded", travel?.Point);
            ExitingLadder = descend = false;
            travel = null;
            nextSafetyCheck = nextSearch = 0;
            PathSteering.ResetPath();
            SteeringManager.Reset();
            return;
        }
        ExitingLadder = true;
        double now = Timing.TotalTimeUnpaused;
        if (now >= nextSafetyCheck)
        {
            nextSafetyCheck = now + 0.25;
            if (travel != null && !Usable(travel.Point))
            {
                TraceLanding("unsafe", travel.Point);
                travel = null;
                nextSearch = 0;
            }
            bool search = travel == null && now >= nextSearch;
            if (search)
            {
                nextSearch = now + 2;
                PathSteering.ResetPath();
                if (FindLanding(room, now) is { } point)
                {
                    travel = new LandingTravel(character, point, node =>
                        (node.CurrentHull == room || node.CurrentHull == point.CurrentHull) && UsableRoute(node));
                    TraceLanding(point.CurrentHull == room ? "local" : "adjacent", point);
                }
            }
            bool down = travel == null && character.IsClimbing && CanDescend(room);
            if (travel == null && (down != descend || search))
            {
                TraceLanding(down ? "descend" : "retry", null);
            }
            descend = down;
        }
        if (travel != null)
        {
            travel.TryComplete(deltaTime);
            if (travel.Abandon || travel.IsCompleted && character.IsClimbing)
            {
                TraceLanding("reselect", travel.Point);
                missed[travel.Point] = now + 12;
                travel = null;
                nextSearch = 0;
            }
            return;
        }
        SteeringManager.Reset();
        // Downward input alone can pin a bot to the last rung after native rescue
        // interrupts a descent. Only dismount above a confirmed, solid floor.
        if (descend && character.IsClimbing)
        {
            if (AtSolidFloor(room))
            {
                TraceLanding("dismount", null);
                character.StopClimbing();
                character.AnimController.IgnorePlatforms = false;
            }
            else if (CanDescend(room)) { SteeringManager.SteeringManual(deltaTime, -Vector2.UnitY); }
            else
            {
                descend = false;
                TraceLanding("retry", null);
            }
        }
    }

    private bool Safe(Hull room) => room.Submarine == destination.Submarine && radiationSafe(room) &&
        ThreatAvoidance.IsSafeFor(character, room);

    private bool UsableRoute(WayPoint point) => point.CurrentHull is { } room &&
        (room == destination || Mode == AvoidanceMode.ContaminatedWait &&
            destination.ConnectedGaps.Any(gap => gap.linkedTo.Contains(room))) &&
        !HumanAIController.UnreachableHulls.Contains(room) && Safe(room) && allowed?.Invoke(point) != false;

    private bool Usable(WayPoint point) => !point.Removed && ThreatAvoidance.IsGroundWaypoint(point) &&
        UsableRoute(point) && LandingSafe?.Invoke(point) != false;

    private WayPoint? FindLanding(Hull from, double now)
    {
        return WayPoint.WayPointList.Where(p => RadiationNodeField.Usable(p) &&
            p.Submarine == from.Submarine && missed.GetValueOrDefault(p) <= now && Usable(p))
            .OrderBy(p => p != anchorPoint).ThenBy(p => p.CurrentHull != from)
            .ThenBy(p => Vector2.DistanceSquared(character.WorldPosition, p.WorldPosition)).FirstOrDefault();
    }

    private bool AtSolidFloor(Hull room)
    {
        var position = character.WorldPosition;
        // WorldPosition is the centre, not the feet. Use native collider-to-floor
        // clearance; during descent the collider bottom can dip below the floor.
        if (!Safe(room) ||
            room.ConnectedGaps.Any(gap => !gap.IsHorizontal && gap.Open > 0 && gap.WorldPosition.Y <= position.Y &&
                position.X >= gap.WorldRect.Left && position.X <= gap.WorldRect.Right)) { return false; }
        return character.AnimController.GetHeightFromFloor() is >= -0.4f and <= 0.1f;
    }

    private bool CanDescend(Hull room)
    {
        if (!Safe(room)) { return false; }
        // A high rung can be well above the hatch. Check the room under the ladder
        // before building downward momentum, even while the short probe is in this room.
        var position = character.WorldPosition;
        foreach (var gap in room.ConnectedGaps)
        {
            if (gap.IsHorizontal || gap.WorldPosition.Y >= position.Y ||
                position.X < gap.WorldRect.Left || position.X > gap.WorldRect.Right) { continue; }
            foreach (var other in gap.linkedTo)
            {
                if (other is Hull lower && lower != room && !Safe(lower)) { return false; }
            }
        }
        var below = Hull.FindHull(character.WorldPosition - Vector2.UnitY * 80, room);
        // A solid floor can be less than 80 units below the character. Let the native controller
        // reach it, but never descend through an opening into an unsafe or exterior space.
        if (below == room || below == null && !room.ConnectedGaps.Any(gap => !gap.IsHorizontal && gap.Open > 0 &&
            gap.WorldPosition.Y < character.WorldPosition.Y && gap.WorldPosition.Y >= character.WorldPosition.Y - 80 &&
            character.WorldPosition.X >= gap.WorldRect.Left && character.WorldPosition.X <= gap.WorldRect.Right))
        {
            return true;
        }
        return below != null && Safe(below) &&
            (below == destination || destination.ConnectedGaps.Any(gap => gap.linkedTo.Contains(below))) &&
            room.ConnectedGaps.Any(gap => gap.linkedTo.Contains(below));
    }

    private void TraceLanding(string reason, WayPoint? point)
    {
        if (!Diagnostics.Enabled) { return; }
        try
        {
            DebugTelemetry.Current?.Record("avoidance.landing", character, point, new
            {
                reason, mode = Mode.ToString(), from = character.CurrentHull?.ID, to = point?.CurrentHull?.ID,
                refuge = destination.ID, character.IsClimbing, character.AnimController.OnGround,
                height = character.AnimController.GetHeightFromFloor(), y = character.WorldPosition.Y,
                bottom = character.CurrentHull is { } h ? h.WorldRect.Y - h.WorldRect.Height : (int?)null
            });
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    private sealed class LandingTravel : AIObjectiveGoTo
    {
        internal readonly WayPoint Point;

        internal LandingTravel(Character npc, WayPoint point, Func<WayPoint, bool> allowed)
            : base(point, npc, ((HumanAIController)npc.AIController).ObjectiveManager, getDivingGearIfNeeded: false)
        {
            Point = point;
            AllowGoingOutside = false;
            SpeakIfFails = false;
            CloseEnough = 20;
            ExtraNodeFilter = node => allowed(node.Waypoint);
            endNodeFilter = node => node.Waypoint == point;
        }
    }
}
