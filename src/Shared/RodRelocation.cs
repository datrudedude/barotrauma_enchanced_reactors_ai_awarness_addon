using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

// A last resort on board, not disposal. Score the rod where it would be left,
// not the (usually quiet) background at that waypoint before it is moved.
internal sealed record RodRelocation(RadiationThreat Source, WayPoint Point, WayPoint ReturnPoint, double Before, double After)
{
    private const double Residual = RadiationRoutePlanner.Safe / 22.0;

    internal static RodRelocation? Find(Character worker, RadiationThreat source, RadiationRoutePlanner planner,
        ResponseTasks tasks, WayPoint? required = null)
    {
        if (source.Place is not { } origin || origin.Room.Removed || worker.AIController is not HumanAIController ai)
        {
            return null;
        }
        if (planner.Nodes.Nearest(origin.Room, origin.WorldPosition) is not { } pickup) { return null; }
        var sub = origin.Room.Submarine;
        var receivers = new Dictionary<WayPoint, double>();
        double peak = 0;
        foreach (var person in Character.CharacterList)
        {
            if (person == worker || person.Removed || person.IsDead || !person.IsHuman ||
                person.CurrentHull?.Submarine != sub) { continue; }
            // Don't send a source through an unmapped occupied compartment.
            if (planner.Nodes.Nearest(person.CurrentHull, person.WorldPosition) is not { } node) { return null; }
            Include(node);
        }
        // Clearing access to a damaged reactor matters even after the crew have fled.
        foreach (var item in Item.ItemList)
        {
            if (!item.Removed && item.CurrentHull == origin.Room && item.ConditionPercentage < 75 &&
                item.GetComponent<Reactor>() != null && planner.Nodes.Nearest(origin.Room, item.WorldPosition) is { } repair)
            {
                Include(repair);
            }
        }
        if (peak <= Residual) { return null; }
        WayPoint? best = null;
        double bestPeak = double.PositiveInfinity, bestSum = double.PositiveInfinity;
        float bestDistance = float.PositiveInfinity;
        foreach (var room in origin.Room.GetConnectedHulls(includingThis: true, searchDepth: 1))
        {
            if (room.Submarine != sub || room.IsAirlock || ai.UnreachableHulls.Contains(room) ||
                !ThreatAvoidance.IsSafeFor(worker, room)) { continue; }
            foreach (var point in planner.Nodes.In(room))
            {
                if (required != null && point != required || !ThreatAvoidance.IsRefugePoint(point) ||
                    point.CurrentHull != room || required == null && tasks.IsReserved(point)) { continue; }
                float distance = Vector2.DistanceSquared(origin.WorldPosition, point.WorldPosition);
                if (distance < 150 * 150) { continue; }
                var proposed = ThreatPlace.At(room, point.WorldPosition);
                double worst = 0, sum = 0;
                foreach (var (receiver, previous) in receivers)
                {
                    double amount = planner.Nodes.Read(source, proposed, receiver).Intensity;
                    if (amount > Math.Max(previous, Residual))
                    {
                        worst = double.PositiveInfinity;
                        break;
                    }
                    worst = Math.Max(worst, amount);
                    sum += amount;
                }
                if (worst > peak * 0.75 || worst > bestPeak ||
                    worst == bestPeak && (sum > bestSum || sum == bestSum && distance >= bestDistance)) { continue; }
                best = point;
                bestPeak = worst;
                bestSum = sum;
                bestDistance = distance;
            }
        }
        return best == null ? null : new(source, best, pickup, peak, bestPeak);

        void Include(WayPoint node)
        {
            double value = planner.Nodes.Read(source, origin, node).Intensity;
            receivers[node] = value;
            peak = Math.Max(peak, value);
        }
    }
}
