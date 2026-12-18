using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

// One personal field for target checks, native steering and withdrawal.
// The field never queries the pathfinder or the physical source catalogue.
internal sealed class RadiationRoutePlanner(IndirectRadiationResponse knowledge)
{
    private static readonly Identifier Sickness = "radiationsickness".ToIdentifier();
    internal const float MaximumAvoidance = 81;
    private const double TongsProtection = 0.5;
    internal readonly record struct Danger(double Level, double Proximity)
    {
        internal double Weight => (18 + 4 * Proximity) * Level;
        internal float Priority(double risk) => (float)Math.Min(MaximumAvoidance, Weight * risk);
    }

    internal sealed class Field(Character npc, RadiationThreat[] known)
    {
        internal readonly RadiationThreat[] Known = known;
        internal readonly Item? Worn = npc.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes);
        internal readonly double RiskFactor = Risk(npc, null);

        internal ThreatPlace? Place(Entity? source)
        {
            foreach (var t in Known)
            {
                if (t.Key.Entity == source && t.Place != null) { return t.Place; }
            }
            return null;
        }

        // Only the rod actually in our own hands follows us between rooms.
        internal Danger At(Entity? source, Hull? room, Vector2 point, Vector2? end = null)
        {
            double task = 0, environment = 0, taskNear = 0, envNear = 0;
            foreach (var threat in Known)
            {
                if (threat.Place is not { } place || threat.Key.Entity == npc ||
                    threat.Level == RadiationLevel.Quiet) { continue; }
                bool carried = threat.Key.Kind == RadiationThreatKind.ExposedRod &&
                    threat.Key.Entity is Item rod && rod.GetRootInventoryOwner() == npc;
                if (!carried && place.Room != room) { continue; }
                double level = 1 << ((int)threat.Level - 1);
                double near = carried ? 1 : Proximity(place.WorldPosition, threat.Range, point, end ?? point);
                if (carried && threat.Key.Entity is Item { ParentInventory.Owner: Item grip } &&
                    grip.Prefab.Identifier == OutpostEquipment.Tongs && npc.HasEquippedItem(grip))
                {
                    level *= 1 - TongsProtection;
                }
                if (threat.Key.Entity == source && source != null)
                {
                    Include(ref task, ref taskNear, level, near);
                }
                else { Include(ref environment, ref envNear, level, near); }
            }
            return new(task + environment, Math.Max(taskNear, envNear));

            static void Include(ref double max, ref double closest, double level, double near)
            {
                if (level < max) { return; }
                closest = level == max ? Math.Max(near, closest) : near;
                max = level;
            }
        }

        private static double Proximity(Vector2 source, float range, Vector2 a, Vector2 b)
        {
            if (range <= 0) { return 0; }
            Vector2 delta = b - a;
            float t = a == b ? 0 : Math.Clamp(Vector2.Dot(source - a, delta) / delta.LengthSquared(), 0, 1);
            return 1 - Math.Min(1, Vector2.Distance(source, a + delta * t) / range);
        }

        internal Danger Target(Entity target, Entity? source)
        {
            var place = Place(target);
            return At(source, place?.Room ?? RoomOf(target), place?.WorldPosition ?? target.WorldPosition);
        }

        internal double Penalty(Entity? source, WayPoint first, WayPoint second)
        {
            Vector2 a = first.WorldPosition, b = second.WorldPosition;
            double length = ConvertUnits.ToSimUnits(Vector2.Distance(a, b));
            double penalty = 0;
            bool ladder = first.Ladders != null || second.Ladders != null;
            foreach (var (room, start, end) in Split(a, b, first.CurrentHull, second.CurrentHull))
            {
                double level = At(source, room, a).Level;
                if (level == 0) { continue; }
                float speed = room == null || room.WaterPercentage >= 50 ? npc.AnimController.GetSpeed(AnimationType.SwimSlow) :
                    ladder ? npc.AnimController.WalkParams.ClimbSpeed : npc.AnimController.GetSpeed(AnimationType.Walk);
                penalty += RiskFactor * level * length * (end - start) / Math.Max(0.1, speed);
            }
            return penalty;
        }
    }

    internal bool HasMemory(Character npc) => knowledge.HasMemory(npc);

    private readonly Dictionary<Character, Field> fields = new();
    private double nextSample;

    internal void Refresh()
    {
        if (Timing.TotalTimeUnpaused < nextSample) { return; }
        fields.Clear();
        nextSample = Timing.TotalTimeUnpaused + 0.25;
    }

    internal void Reset() { fields.Clear(); nextSample = 0; }
    internal void Invalidate(Character npc) => fields.Remove(npc);

    internal Field For(Character npc)
    {
        if (!fields.TryGetValue(npc, out var field) || field.Worn != npc.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes))
        {
            fields[npc] = field = new(npc, knowledge.PlanningKnowledge(npc, npc.CurrentHull?.Submarine));
        }
        return field;
    }

    internal bool Knows(Character npc, Item rod, Hull room) => knowledge.KnowsRodAt(npc, rod, room);
    internal bool KnowsFireHazard(Character npc, Hull room) => For(npc).Known.Any(t =>
        t.Key.Kind == RadiationThreatKind.ExposedRod && t.Place?.Room == room);

    internal float AvoidancePriority(Character npc, Hull? room, Entity? source)
    {
        var field = For(npc);
        var danger = field.At(source, room, npc.WorldPosition);
        float priority = danger.Priority(field.RiskFactor);
        if (Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("avoidance.priority", npc, room, new
                {
                    source = source?.ID, danger.Level, danger.Proximity,
                    subjective = danger.Level * field.RiskFactor, priority
                }, true, "Calculated");
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return priority;
    }

    internal double Rank(Character npc, Entity source)
    {
        var field = For(npc);
        double rank = field.RiskFactor * field.Target(source, source).Level;
        if (Diagnostics.Detailed)
        {
            try { DebugTelemetry.Current?.Rank(npc, source, rank); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return rank;
    }

    internal sealed record RefugePlan(Hull Start, Hull Destination, double Level, RadiationThreat[] Threats);

    internal bool KnowledgeChanged(Character npc, RefugePlan plan)
    {
        var current = knowledge.PlanningKnowledge(npc, plan.Start.Submarine);
        return current.Length != plan.Threats.Length || current.Where((t, i) =>
            t.Key != plan.Threats[i].Key || t.Level != plan.Threats[i].Level ||
            t.Place?.Room != plan.Threats[i].Place?.Room).Any();
    }

    internal RefugePlan? ChooseRefuge(Character npc, Hull start, IEnumerable<Hull> rooms, Func<Hull, bool> canEnter)
    {
        var field = For(npc);
        var best = rooms.Where(canEnter)
            .Select(room => (Room: room, Level: field.At(null, room, room.WorldPosition).Level))
            .OrderBy(candidate => candidate.Level)
            .ThenBy(candidate => candidate.Room == start ? 0 : Vector2.DistanceSquared(npc.WorldPosition, candidate.Room.WorldPosition))
            .ThenBy(candidate => candidate.Room.ID).FirstOrDefault();
        return best.Room == null ? null : new(start, best.Room, best.Level, field.Known);
    }

    internal static Hull? RoomOf(ISpatialEntity target) => target switch
    {
        Character npc => npc.CurrentHull,
        Item item => item.CurrentHull,
        WayPoint point => point.CurrentHull,
        Hull hull => hull,
        Gap gap => gap.FlowTargetHull,
        _ => null
    };

    internal static ISpatialEntity AccessPoint(Item item) =>
        item.GetRootInventoryOwner() as Character ?? (ISpatialEntity)(item.RootContainer ?? item);

    internal static IEnumerable<(Hull? Room, float Start, float End)> Split(Vector2 a, Vector2 b, Hull? from, Hull? to)
    {
        // Compartments are convex rectangles. The common case needs no world scan.
        if (from != null && from == to)
        {
            yield return (from, 0, 1);
            yield break;
        }
        var bounds = new SortedSet<float> { 0, 1 };
        foreach (var hull in Hull.HullList)
        {
            var rect = hull.WorldRect;
            float start = 0, end = 1;
            if (Clip(a.X, b.X - a.X, rect.Left, rect.Right, ref start, ref end) &&
                Clip(a.Y, b.Y - a.Y, rect.Y - rect.Height, rect.Y, ref start, ref end))
            {
                bounds.Add(start);
                bounds.Add(end);
            }
        }
        float previous = 0;
        foreach (float next in bounds.Skip(1))
        {
            yield return (Hull.FindHull(Vector2.Lerp(a, b, (previous + next) / 2)), previous, next);
            previous = next;
        }
    }

    private static bool Clip(float origin, float delta, float lower, float upper, ref float start, ref float end)
    {
        if (delta == 0) { return origin >= lower && origin <= upper; }
        float first = (lower - origin) / delta, second = (upper - origin) / delta;
        start = Math.Max(start, Math.Min(first, second));
        end = Math.Min(end, Math.Max(first, second));
        return start < end;
    }

    internal static double DebugRisk(Character npc) => Risk(npc, null, record: false);

    internal static double Risk(Character npc, Item? replacementSuit, bool record = true)
    {
        var health = npc.CharacterHealth;
        var sickness = AfflictionPrefab.Prefabs.Find(prefab => prefab.Identifier == Sickness);
        double condition = Math.Clamp(health.Vitality / Math.Max(health.MaxVitality, 1), 0, 1);
        double severity = sickness == null ? 0 :
            Math.Clamp(health.GetAfflictionStrengthByIdentifier(Sickness) / sickness.MaxStrength, 0, 1);
        double vulnerability = Math.Clamp((1 - condition) * 2 + severity * 2, 0, 0.9);
        double state = sickness == null ? 0 : Math.Clamp(health.GetResistance(sickness, LimbType.Torso), 0, 1);
        Item? replaced = replacementSuit == null ? null : npc.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes);
        double gear = npc.Inventory.AllItems.Where(item => item != replaced && npc.HasEquippedItem(item,
                predicate: static slot => slot is not (InvSlotType.LeftHand or InvSlotType.RightHand)))
            .Append(replacementSuit).OfType<Item>().Select(item => GearProtection(item, sickness)).DefaultIfEmpty().Max();
        double role = npc.IsEscorted ? 2 : npc.HasJob("assistant") ? 0.6 : npc.HasJob("engineer") ? 0.7 :
            npc.IsSecurity || npc.HasJob("mechanic") ? 0.8 : 1;
        double factor = ProtectionFactor(gear, state, vulnerability, role);
        if (record && Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("risk.protection", npc, replacementSuit, new
                {
                    condition, severity, vulnerability, role, gear, state, replaced = replaced?.ID, factor
                }, true, "Calculated");
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return factor;
    }

    private static double ProtectionFactor(double gear, double state, double vulnerability, double role) =>
        (1 - gear) * (1 - state) / (1 - vulnerability) * role;

    private static double GearProtection(Item item, AfflictionPrefab? sickness) =>
        sickness == null || item.GetComponent<Wearable>() is not { } wearable ? 0 :
            wearable.DamageModifiers.Where(modifier => modifier.MatchesAffliction(sickness.Identifier, sickness.AfflictionType))
                .Select(modifier => (double)Math.Clamp(1 - modifier.DamageMultiplier, 0, 1)).DefaultIfEmpty().Max();
}
