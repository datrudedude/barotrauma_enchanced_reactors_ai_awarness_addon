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
    internal const float StartWithdrawal = 3, Safe = 2;
    private const double Improvement = 0.25;
    internal readonly RadiationNodeField Nodes = new();

    internal readonly record struct Danger(double Level, WayPoint? Node)
    {
        internal float Priority(double risk) => (float)Math.Min(MaximumAvoidance, 22 * Level * risk);
    }

    internal sealed class Field(Character npc, RadiationThreat[] known, RadiationNodeField nodes, double? previewRisk = null)
    {
        internal readonly RadiationThreat[] Known = known;
        internal Character? TreatmentWorker { get; init; }
        internal readonly Item? Worn = npc.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes);
        internal readonly double RiskFactor = previewRisk ?? Risk(npc, null);
        internal Danger? LastCurrent { get; private set; }
        private bool traced;

        internal ThreatPlace? Place(Entity? source)
        {
            foreach (var t in Known)
            {
                if (t.Key.Entity == source && t.Place != null) { return t.Place; }
            }
            return null;
        }

        internal Danger Current()
        {
            bool trace = Diagnostics.Detailed && !traced;
            var result = Evaluate(nodes.Nearest(npc.CurrentHull, npc.WorldPosition), npc.WorldPosition, trace);
            LastCurrent = result;
            traced |= trace;
            return result;
        }

        internal Danger At(WayPoint node) => Evaluate(node, node.WorldPosition);
        internal Danger Near(Hull? room, Vector2 point) => Evaluate(nodes.Nearest(room, point), point);

        private Danger Evaluate(WayPoint? node, Vector2 point, bool trace = false)
        {
            double sum = 0;
            foreach (var threat in Known)
            {
                if (threat.Place is not { } place || threat.Key.Entity == npc ||
                    threat.Key.Entity is Character { IsDead: false } emitter && emitter == TreatmentWorker ||
                    threat.Level == RadiationLevel.Quiet || place.Room.Removed) { continue; }
                var item = threat.Key.Kind == RadiationThreatKind.ExposedRod ? threat.Key.Entity as Item : null;
                bool carried = item != null && item.GetRootInventoryOwner() == npc;
                var sample = carried ? new RadiationNodeField.Sample(0, 1, threat.Profile.Intensity) :
                    node == null ? nodes.Uncovered(threat, place, point) : nodes.Read(threat, place, node);
                double value = sample.Intensity;
                if (carried && item!.ParentInventory?.Owner is Item grip &&
                    grip.Prefab.Identifier == OutpostEquipment.Tongs && npc.HasEquippedItem(grip))
                {
                    value *= 1 - TongsProtection;
                }
                sum += value;
                if (trace)
                {
                    try { DebugTelemetry.Current?.NodeContribution(npc, node, threat, sample, carried, value); }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
            }
            return new(sum, node);
        }

        internal Danger Target(Entity target)
        {
            if (target is WayPoint node) { return At(node); }
            if (target == npc || target is Item held && held.GetRootInventoryOwner() == npc) { return Current(); }
            if (Place(target) is { } place) { return Near(place.Room, place.WorldPosition); }
            var access = target is Item item ? AccessPoint(item) : target;
            return Near(RoomOf(access), access.WorldPosition);
        }

        internal bool NeedsProtection(Entity target, float priority) =>
            Known.Length > 0 && Target(target).Priority(RiskFactor) > priority;

        internal double Penalty(WayPoint first, WayPoint second)
        {
            double sum = At(first).Level + At(second).Level;
            if (sum == 0) { return 0; }
            double length = ConvertUnits.ToSimUnits(Vector2.Distance(first.WorldPosition, second.WorldPosition));
            bool ladder = first.Ladders != null || second.Ladders != null;
            double seconds = length * 0.5 * (1 / Speed(first.CurrentHull) + 1 / Speed(second.CurrentHull));
            return RiskFactor * sum * 0.5 * seconds;

            double Speed(Hull? room) => Math.Max(0.1, room == null || room.WaterPercentage >= 50 ?
                npc.AnimController.GetSpeed(AnimationType.SwimSlow) : ladder ?
                npc.AnimController.WalkParams.ClimbSpeed : npc.AnimController.GetSpeed(AnimationType.Walk));
        }
    }

    internal bool HasMemory(Character npc) => knowledge.HasMemory(npc);

    private readonly Dictionary<Character, Field> fields = new();
    private double nextSample;

    internal void Refresh()
    {
        if (Timing.TotalTimeUnpaused < nextSample) { return; }
        fields.Clear();
        Nodes.Refresh();
        if (failed.Count > 0)
        {
            foreach (var key in failed.Keys.Where(k => k.Npc.Removed || k.Node.Removed || failed[k] <= Timing.TotalTimeUnpaused).ToArray())
            {
                failed.Remove(key);
            }
        }
        nextSample = Timing.TotalTimeUnpaused + 0.25;
    }

    internal void Reset() { fields.Clear(); Nodes.Reset(); failed.Clear(); nextSample = 0; }
    internal Field? LastField(Character npc) => fields.GetValueOrDefault(npc);
    internal void Invalidate(Character npc) => fields.Remove(npc);

    internal Field For(Character npc)
    {
        if (!fields.TryGetValue(npc, out var field) || field.Worn != npc.Inventory.GetItemInLimbSlot(InvSlotType.OuterClothes))
        {
            fields[npc] = field = new(npc, knowledge.PlanningKnowledge(npc, npc.CurrentHull?.Submarine), Nodes)
            {
                TreatmentWorker = knowledge.AssignedWorker(npc)
            };
        }
        return field;
    }

    internal bool Knows(Character npc, Item rod, Hull room) => knowledge.KnowsRodAt(npc, rod, room);

    internal bool CanExtract(Character npc, Item rod, bool tongs)
    {
        var field = For(npc);
        double background = field.Current().Level;
        double carried = RadiationSourceProfile.Rod(rod).Intensity * (tongs ? 1 - TongsProtection : 1);
        double risk = Risk(npc, null);
        float avoid = new Danger(background + carried, null).Priority(risk);
        bool allowed = avoid <= ResponseObjectives.CleanupPriority;
        if (Diagnostics.Detailed)
        {
            try { DebugTelemetry.Current?.Record("reactor.forecast", npc, rod,
                new { background, carried, tongs, risk, avoid, allowed }, true, "Calculated", response: ResponseTaskKind.RodCleanup); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return allowed;
    }

    internal float AvoidancePriority(Character npc, Hull? room, Entity? source)
    {
        var field = For(npc);
        var danger = field.Current();
        float priority = danger.Priority(field.RiskFactor);
        if (Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("avoidance.priority", npc, room, new
                {
                    source = source?.ID, danger.Level, node = danger.Node?.ID,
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
        double rank = field.RiskFactor * field.Target(source).Level;
        if (Diagnostics.Detailed)
        {
            try { DebugTelemetry.Current?.Rank(npc, source, rank); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return rank;
    }

    internal sealed record RefugePlan(Hull Start, Hull Destination, WayPoint? Anchor, double Level, double Initial)
    {
        internal bool Hold => Anchor == null;
        internal RefugeSearch? Search { get; init; }
    }

    internal sealed class RefugeSearch
    {
        public ushort? CurrentNode { get; init; }
        public int Rooms { get; set; }
        public int AllowedRooms { get; set; }
        public int Indexed { get; set; }
        public int Evaluated { get; set; }
        public int Insufficient { get; set; }
        public object? StartIndex { get; set; }
    }

    private readonly Dictionary<(Character Npc, WayPoint Node), double> failed = new();

    internal void Reject(Character npc, WayPoint node) => failed[(npc, node)] = Timing.TotalTimeUnpaused + 12;

    internal bool Rejected(Character npc, WayPoint node) =>
        failed.TryGetValue((npc, node), out double until) && until > Timing.TotalTimeUnpaused;

    internal bool Valid(Character npc, RefugePlan plan)
    {
        var field = For(npc);
        var current = field.Current();
        if (plan.Anchor is not { } anchor)
        {
            return npc.CurrentHull == plan.Start && current.Level >= plan.Initial * (1 - Improvement) &&
                current.Level <= plan.Initial * (1 + Improvement);
        }
        if (!RadiationNodeField.Usable(anchor) || anchor.CurrentHull != plan.Destination || Rejected(npc, anchor)) { return false; }
        var destination = field.At(anchor);
        // Do not discard an improving waypoint just because we are now closer to it.
        return destination.Priority(field.RiskFactor) <= Safe ||
            destination.Level <= plan.Initial * (1 - Improvement) && destination.Level <= current.Level;
    }

    internal RefugePlan? ChooseRefuge(Character npc, Hull start, IEnumerable<Hull> rooms, Func<Hull, bool> canEnter)
    {
        var field = For(npc);
        var current = field.Current();
        bool stay = false;
        WayPoint? best = null;
        double bestLevel = 0;
        float closest = float.PositiveInfinity;
        var search = Diagnostics.Detailed ? new RefugeSearch { CurrentNode = current.Node?.ID } : null;
        foreach (var room in rooms)
        {
            if (search != null) { search.Rooms++; }
            if (!canEnter(room)) { continue; }
            if (search != null) { search.AllowedRooms++; }
            if (room == start)
            {
                stay = true;
                if (current.Priority(field.RiskFactor) <= Safe) { break; }
            }
            foreach (var node in Nodes.In(room))
            {
                if (search != null) { search.Indexed++; }
                if (node == current.Node || !ThreatAvoidance.IsRefugePoint(node) ||
                    node.CurrentHull != room || Rejected(npc, node)) { continue; }
                float distance = Vector2.DistanceSquared(npc.WorldPosition, node.WorldPosition);
                if (distance > closest || distance == closest && node.ID >= best?.ID) { continue; }
                var value = field.At(node);
                if (search != null) { search.Evaluated++; }
                if (value.Priority(field.RiskFactor) > Safe && value.Level > current.Level * (1 - Improvement))
                {
                    if (search != null) { search.Insufficient++; }
                    continue;
                }
                best = node;
                closest = distance;
                bestLevel = value.Level;
            }
        }
        if (stay && (best == null || current.Priority(field.RiskFactor) <= Safe))
        {
            if (search != null && current.Node == null && Diagnostics.Level == LogLevel.Diagnostic)
            {
                try { search.StartIndex = Nodes.InspectIndex(start); }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            return new(start, start, null, current.Level, current.Level) { Search = search };
        }
        return best == null ? null : new(start, best.CurrentHull, best, bestLevel, current.Level) { Search = search };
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
