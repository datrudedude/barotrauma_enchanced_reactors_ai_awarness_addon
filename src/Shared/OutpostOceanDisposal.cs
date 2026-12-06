using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class OutpostOceanDisposal(Gap exit, Hull airlock, WayPoint approach)
{
    private const float ThrowDistance = 150;
    private const float ReleaseOffset = 85;
    private bool openedExit;

    internal ISpatialEntity Approach { get; } = approach;
    internal Hull Airlock { get; } = airlock;

    internal static OutpostOceanDisposal? Find(Character npc, Submarine station, Item rod, IEnumerable<Hull> reserved)
    {
        if (npc.CurrentHull is not { } room || npc.AIController is not HumanAIController ai) { return null; }
        var connected = room.GetConnectedHulls(includingThis: true);
        foreach (Gap exit in Gap.GapList.Where(gap => gap.Submarine == station && !gap.IsRoomToRoom &&
                     gap.ConnectedDoor != null)
                 .OrderBy(gap => Vector2.DistanceSquared(rod.WorldPosition, gap.WorldPosition)))
        {
            if (exit.linkedTo.FirstOrDefault() is not Hull { IsAirlock: true } airlock ||
                !connected.Contains(airlock) || ai.UnreachableHulls.Contains(airlock) || reserved.Contains(airlock) ||
                !CanUse(exit, airlock, npc) || ReleasePosition(exit, airlock) is not { } release ||
                Hull.FindHull(release) != null)
            {
                continue;
            }
            var approach = WayPoint.WayPointList.Where(point => point.CurrentHull == airlock &&
                Vector2.DistanceSquared(point.WorldPosition, exit.WorldPosition) < 110 * 110)
                .OrderBy(point => Vector2.DistanceSquared(point.WorldPosition, exit.WorldPosition))
                .FirstOrDefault(point => room == airlock || !ai.PathSteering.PathFinder.FindPath(npc.SimPosition,
                    Submarine.GetRelativeSimPosition(npc, point), station, startHull: room,
                    nodeFilter: node => node.Waypoint.CurrentHull?.Submarine == station,
                    endNodeFilter: node => node.Waypoint.CurrentHull == airlock).Unreachable);
            if (approach != null) { return new OutpostOceanDisposal(exit, airlock, approach); }
        }
        return null;
    }

    internal bool CanUse(Character npc) => CanUse(exit, Airlock, npc) &&
        ReleasePosition(exit, Airlock) is { } release && Hull.FindHull(release) == null;

    private static bool CanUse(Gap exit, Hull room, Character npc) =>
        !exit.Removed && !exit.IsDisabled && !room.Removed && room.FireSources.Count == 0 &&
        !exit.IsRoomToRoom && exit.linkedTo.Contains(room) &&
        exit.ConnectedDoor is { Impassable: false } door &&
        (door.IsOpen || door.IsBroken || door.HasIntegratedButtons && door.ToggleWhenClicked && CanOperate(door, npc)) &&
        room.ConnectedGaps.Where(gap => gap.IsRoomToRoom && gap.Open > 0.05f)
            .All(gap => gap.ConnectedDoor is { } inner && CanOperate(inner, npc));

    private static bool CanOperate(Door door, Character npc) =>
        !door.IsStuck && !door.IsJammed && !door.IsBroken && door.Item.HasAccess(npc);

    private static Vector2? ReleasePosition(Gap gap, Hull room)
    {
        Vector2 position = gap.WorldPosition;
        int sign = gap.IsHorizontal
            ? Math.Sign(position.X - room.WorldPosition.X)
            : Math.Sign(position.Y - room.WorldPosition.Y);
        return sign == 0 ? null : position + (gap.IsHorizontal ? Vector2.UnitX : Vector2.UnitY) * sign * ReleaseOffset;
    }

    internal bool Continue(Character npc, Item rod, Action<ISpatialEntity> move, Action stop, out bool released)
    {
        released = false;
        if (npc.CurrentHull != Airlock || Vector2.DistanceSquared(npc.WorldPosition, exit.WorldPosition) >
            ThrowDistance * ThrowDistance)
        {
            move(Approach);
            return true;
        }
        stop();
        // Close the inner doors before opening the sea hatch. A blocked airlock is not a disposal point.
        var openInnerGaps = Airlock.ConnectedGaps.Where(gap => gap.IsRoomToRoom && gap.Open > 0.05f).ToArray();
        foreach (var gap in openInnerGaps)
        {
            if (gap.ConnectedDoor is not { } inner || !CanOperate(inner, npc)) { return false; }
            if (inner.IsOpen) { inner.TrySetState(false, isNetworkMessage: false, sendNetworkMessage: true); }
        }
        if (openInnerGaps.Length > 0) { return true; }

        var door = exit.ConnectedDoor;
        if (!door.IsOpen && !door.IsBroken)
        {
            door.TrySetState(true, isNetworkMessage: false, sendNetworkMessage: true);
            openedExit = door.IsOpen;
            return openedExit;
        }
        if (exit.Open < 0.9f) { return true; }
        if (ReleasePosition(exit, Airlock) is not { } release || Hull.FindHull(release) != null) { return false; }

        // Release the rod itself just beyond the open hatch, leaving any tongs with the worker.
        rod.Drop(npc);
        if (rod.ParentInventory != null) { return false; }
        // UpdateTransform handles the change from station-relative coordinates to world coordinates.
        rod.SetTransform(Submarine.GetRelativeSimPositionFromWorldPosition(release, rod.Submarine, null), 0,
            findNewHull: false);
        rod.UpdateTransform();
        if (rod.body is { } body) { body.LinearVelocity = Vector2.Normalize(release - exit.WorldPosition) * 1.5f; }
        released = true;
        return false;
    }

    internal void CloseExit()
    {
        if (openedExit && !exit.Removed && !exit.IsRoomToRoom &&
            exit.ConnectedDoor is { IsOpen: true, IsBroken: false } door)
        {
            door.TrySetState(false, isNetworkMessage: false, sendNetworkMessage: true);
        }
    }
}
