using System;
using System.Collections.Generic;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

// Shared by listeners, but only for exactly the same observation. No NPC or live
// emitter state belongs in this cache. A new round also rebuilds the waypoint index.
internal sealed class RadiationNodeField(RadiationNodeField? observed = null)
{
    private readonly Dictionary<Hull, List<WayPoint>> index = new();
    private readonly Dictionary<(ThreatKey, ThreatPlace, RadiationSourceProfile, WayPoint), Sample> samples = new();
    private int indexedCount = -1;
    internal long Hits { get; private set; }
    internal long Evaluations { get; private set; }
    internal long Rays { get; private set; }

    internal readonly record struct Sample(float Distance, float Cover, double Intensity);

    internal void Refresh() => samples.Clear();

    internal void Reset()
    {
        Refresh();
        index.Clear();
        indexedCount = -1;
        Hits = Evaluations = Rays = 0;
    }

    internal IReadOnlyList<WayPoint> In(Hull room)
    {
        if (indexedCount != WayPoint.WayPointList.Count)
        {
            index.Clear();
            foreach (var node in WayPoint.WayPointList)
            {
                if (node.SpawnType != SpawnType.Path || node.CurrentHull is not { } hull) { continue; }
                if (!index.TryGetValue(hull, out var points)) { index[hull] = points = new(); }
                points.Add(node);
            }
            indexedCount = WayPoint.WayPointList.Count;
        }
        return index.TryGetValue(room, out var result) ? result : Array.Empty<WayPoint>();
    }

    // Read the raw index, not In(): diagnostics must never rebuild it.
    internal object InspectIndex(Hull room)
    {
        index.TryGetValue(room, out var points);
        int live = 0, matched = 0, disabled = 0, removed = 0;
        foreach (var node in WayPoint.WayPointList)
        {
            if (node.SpawnType != SpawnType.Path || node.CurrentHull != room) { continue; }
            live++;
            if (points?.Contains(node) == true) { matched++; }
            if (node.IsDisabled) { disabled++; }
            if (node.Removed) { removed++; }
        }
        return new { indexedCount, liveCount = WayPoint.WayPointList.Count, indexed = points?.Count ?? 0,
            live, matched, disabled, removed };
    }

    internal static bool Usable(WayPoint node) =>
        !node.Removed && !node.IsDisabled && node.SpawnType == SpawnType.Path;

    internal WayPoint? Nearest(Hull? room, Vector2 position)
    {
        if (room == null || room.Removed) { return null; }
        WayPoint? nearest = null;
        float best = float.PositiveInfinity;
        var options = In(room);
        for (int i = 0; i < options.Count; i++)
        {
            WayPoint node = options[i];
            if (node.CurrentHull != room || !Usable(node)) { continue; }
            float distance = Vector2.DistanceSquared(position, node.WorldPosition);
            if (distance < best || distance == best && node.ID < nearest?.ID)
            {
                nearest = node;
                best = distance;
            }
        }
        return nearest;
    }

    internal Sample Read(RadiationThreat threat, ThreatPlace place, WayPoint node)
    {
        var key = (threat.Key, place, threat.Profile, node);
        if (samples.TryGetValue(key, out var sample))
        {
            Hits++;
            return sample;
        }
        // Debug previews reuse evaluated samples, but never populate gameplay state.
        if (observed != null && observed.samples.TryGetValue(key, out sample)) { return sample; }
        Evaluations++;
        return samples[key] = Calculate(threat.Profile, place.WorldPosition, node.WorldPosition, node);
    }

    // No path node (e.g. a tiny modded room): assume no cover, never infer safety
    // from a missing waypoint or borrow a node on the other side of a wall.
    internal Sample Uncovered(RadiationThreat threat, ThreatPlace place, Vector2 position) =>
        Calculate(threat.Profile, place.WorldPosition, position, null);

    private Sample Calculate(RadiationSourceProfile profile, Vector2 source, Vector2 target, WayPoint? node)
    {
        float squared = Vector2.DistanceSquared(source, target);
        if (profile.Radius <= 0 || squared >= profile.Radius * profile.Radius) { return default; }
        float distance = MathF.Sqrt(squared);
        if (profile.Propagation == RadiationPropagation.Radial) { return new(distance, 1, profile.Intensity); }
        float cover = 1;
        if (node != null && distance > 0.01f)
        {
            Rays++;
            cover = Cover(source, node);
        }
        return new(distance, cover, profile.Intensity * (1 - distance / profile.Radius) * cover);
    }

    // Match Explosion's ray direction, target submarine frame and section selection.
    // PickBodies uses shared game scratch storage: consume it immediately on the game thread.
    private static float Cover(Vector2 source, WayPoint node)
    {
        var origin = FarseerPhysics.ConvertUnits.ToSimUnits(source - (node.Submarine?.Position ?? Vector2.Zero));
        float multiplier = 1;
        foreach (var body in Submarine.PickBodies(node.SimPosition, origin, collisionCategory:
            Physics.CollisionItem | Physics.CollisionItemBlocking | Physics.CollisionWall))
        {
            if (body.UserData is Item item)
            {
                if (item.GetComponent<Door>() is { IsOpen: false, IsBroken: false }) { multiplier *= 0.01f; }
            }
            else if (body.UserData is Structure wall)
            {
                int section = wall.FindSectionIndex(source, world: true, clamp: true);
                if (!wall.SectionBodyDisabled(section)) { multiplier *= wall.SectionIsLeaking(section) ? 0.1f : 0.01f; }
            }
            else { multiplier *= 0.1f; }
        }
        return multiplier;
    }
}
