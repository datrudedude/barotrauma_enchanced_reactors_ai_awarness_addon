using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using FarseerPhysics;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal readonly record struct RouteProfile(double Weight, double Limit, bool Decontamination = false)
{
    internal static readonly RouteProfile Shower = new(0.5, 27, Decontamination: true);
    internal static readonly RouteProfile Spray = new(0.5, 24, Decontamination: true);
    internal static readonly RouteProfile Cleanup = new(0.5, 45);
}

internal readonly record struct RadiationTravel(ISpatialEntity Target, Item? SuitAfter = null,
    bool CarrySourceAfter = false, float CloseEnough = 0);

internal sealed record RadiationRoute(RadiationTravel Travel, SteeringPath? Path, Vector2 Arrival, double Cost, double Exposure,
    bool OverridePath = false);

internal sealed record RadiationPlan(RadiationRoute[] Routes, double Cost, double Exposure);

internal sealed class RadiationRoutePlanner(IndirectRadiationResponse knowledge)
{
    private static readonly Identifier Sickness = "radiationsickness".ToIdentifier();
    private const double DecontaminationProtection = 0.95;
    private const double TongsProtection = 0.5;
    private const int VariantLimit = 20;
    private const int NativeQueryLimit = 80;

    internal readonly record struct Variant<T>(T Choice, RadiationTravel[] Steps, Item? Tongs = null);

    internal double Rank(Character npc, Entity source, Hull? room, Item? tongs = null)
    {
        var field = new ThreatField(knowledge.PlanningKnowledge(npc, room?.Submarine), source);
        double rank = Risk(npc, null) * field.Level(room, false, tongs != null && npc.HasEquippedItem(tongs));
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Rank(npc, source, rank);
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        if (ResponseTrace.Enabled) { ResponseTrace.Write(() => $"candidate={npc.ID} source={source.ID} rank={rank:F3} tongs={tongs?.ID}"); }
        return rank;
    }

    internal (T Choice, RadiationPlan Plan)? Choose<T>(Character npc, Entity source, Submarine? scope,
        RouteProfile profile, IEnumerable<Variant<T>> variants, Func<Hull, bool> canEnter, bool carrying = false)
    {
        if (npc.AIController is not HumanAIController ai) { return null; }
        var field = new ThreatField(knowledge.PlanningKnowledge(npc, scope), source, profile);
        var choices = variants.Take(VariantLimit).ToArray();
        var seen = new HashSet<(T, string)>();
        var queries = new Dictionary<RouteQuery, RadiationRoute?>();
        var allowedRooms = new Dictionary<Hull, bool>();
        (T Choice, RadiationPlan Plan)? best = null;
        int found = 0;
        int remainingQueries = NativeQueryLimit;
        RadiationPlan? rejected = null;
        Entity? blocked = null;

        // Every equipment and disposal seed gets an initial search before alternate paths.
        foreach (Search search in Enum.GetValues<Search>())
        {
            if (search != Search.Base && !field.HasThreats) { break; }
            foreach (var variant in choices)
            {
                Consider(variant, search);
                if (found == VariantLimit) { return Finish(); }
            }
        }
        if (field.HasThreats)
        {
            foreach (var variant in choices.Where(choice => choice.Steps.Length > 1))
            {
                for (int step = 0; step < variant.Steps.Length; step++)
                {
                    Consider(variant, Search.LowExposure, step);
                    if (found == VariantLimit) { return Finish(); }
                }
            }
        }
        return Finish();

        (T Choice, RadiationPlan Plan)? Finish()
        {
            if (Diagnostics.Enabled)
            {
                try
                {
                    if (Diagnostics.Detailed)
                    {
                        DebugTelemetry.Current?.Record("route.search", npc, source, new
                        {
                            found, variants = choices.Length, remainingQueries, NativeQueryLimit, VariantLimit,
                            profile.Weight, profile.Limit, profile.Decontamination, carrying
                        });
                    }
                    DebugTelemetry.Current?.Route(npc, source, best?.Plan, rejected, profile.Limit, blocked,
                        choices.Length == 0 ? "no resources" : remainingQueries == 0 ? "search limit" : "no safe path");
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
            return best;
        }

        void Consider(Variant<T> variant, Search search, int alternateStep = -1)
        {
            var plan = Evaluate(variant, search, alternateStep);
            if (plan == null || !seen.Add((variant.Choice, Signature(plan)))) { return; }
            found++;
            if (Diagnostics.Detailed)
            {
                try
                {
                    DebugTelemetry.Current?.Record("route.alternative", npc, source, new
                    {
                        search = search.ToString(), alternateStep, plan.Cost, plan.Exposure, profile.Limit,
                        feasible = plan.Exposure <= profile.Limit, previousBestCost = best?.Plan.Cost,
                        tongs = variant.Tongs?.ID, steps = variant.Steps.Select(step => (step.Target as Entity)?.ID)
                    }, confidence: "Calculated");
                }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            if (DebugTelemetry.Current != null && plan.Exposure > profile.Limit &&
                (rejected == null || rejected.Exposure > plan.Exposure)) { rejected = plan; }
            if (ResponseTrace.Enabled)
            {
                ResponseTrace.Write(() => $"npc={npc.ID} source={source.ID} cost={plan.Cost:F2} exposure={plan.Exposure:F2}/{profile.Limit} " +
                    $"steps={string.Join(",", plan.Routes.Select(r => (r.Travel.Target as Entity)?.ID))} tongs={variant.Tongs?.ID}");
            }
            if (plan.Exposure <= profile.Limit && (best == null || plan.Cost < best.Value.Plan.Cost))
            {
                best = (variant.Choice, plan);
            }
        }

        RadiationPlan? Evaluate(Variant<T> variant, Search search, int alternateStep)
        {
            var from = PositionOf(npc);
            var routes = new List<RadiationRoute>();
            Item? suit = null;
            bool held = carrying;
            for (int index = 0; index < variant.Steps.Length; index++)
            {
                var step = variant.Steps[index];
                var mode = alternateStep < 0 || index == alternateStep ? search : Search.Base;
                var to = step.Target == npc ? from : PositionOf(step.Target);
                var key = new RouteQuery(from, to, step, suit, held, held && variant.Tongs != null, mode);
                if (!queries.TryGetValue(key, out var route))
                {
                    int searches = mode == Search.Detour ? 2 : 1;
                    if (remainingQueries < searches) { return null; }
                    remainingQueries -= searches;
                    route = FindRoute(ai, npc, field, profile, key, CouldEnter);
                    queries[key] = route;
                }
                if (route == null)
                {
                    blocked ??= step.Target as Entity;
                    return null;
                }
                routes.Add(route);
                if (step.Target != npc)
                {
                    from = route.Arrival == to.World ? to : new Position(route.Arrival, to.Submarine, Hull.FindHull(route.Arrival));
                }
                suit = step.SuitAfter ?? suit;
                held |= step.CarrySourceAfter;
            }
            return new RadiationPlan(routes.ToArray(), routes.Sum(route => route.Cost),
                routes.Sum(route => route.Exposure));
        }

        bool CouldEnter(Hull room)
        {
            if (!allowedRooms.TryGetValue(room, out bool allowed)) { allowedRooms[room] = allowed = canEnter(room); }
            return allowed;
        }
    }

    internal static Hull? RoomOf(ISpatialEntity target) => target switch
    {
        Character npc => npc.CurrentHull,
        Item item => item.CurrentHull,
        WayPoint point => point.CurrentHull,
        Hull hull => hull,
        _ => null
    };

    internal static ISpatialEntity AccessPoint(Item item) =>
        item.GetRootInventoryOwner() as Character ?? (ISpatialEntity)(item.RootContainer ?? item);

    internal static void Install(HumanAIController ai, Character npc, RadiationRoute route)
    {
        if (!route.OverridePath || route.Path is not { } path) { return; }
        var steering = ai.PathSteering;
        if (steering.CurrentPath is { Unreachable: false } current &&
            SameRemainingPath(current, path)) { return; }
        var target = route.Travel.Target;
        steering.SetPath(Submarine.GetRelativeSimPositionFromWorldPosition(target.WorldPosition,
            npc.Submarine, target.Submarine), path);
    }

    internal bool CheckNativePath(HumanAIController ai, Character npc, Entity source, RouteProfile profile,
        RadiationPlan plan, RadiationRoute approved, bool carrying = false, bool usingTongs = false)
    {
        if (ai.PathSteering.CurrentPath is not { Unreachable: false } current ||
            approved.Path is { } path && SameRemainingPath(current, path)) { return true; }
        var field = new ThreatField(knowledge.PlanningKnowledge(npc, npc.CurrentHull?.Submarine), source, profile);
        double risk = Risk(npc, null);
        double exposure = plan.Exposure - approved.Exposure;
        var position = npc.WorldPosition;
        WayPoint? previous = null;
        foreach (var point in current.Nodes.Skip(current.CurrentIndex))
        {
            exposure += Exposure(npc, field, risk, carrying, usingTongs, position, point.WorldPosition, previous, point);
            position = point.WorldPosition;
            previous = point;
        }
        exposure += Exposure(npc, field, risk, carrying, usingTongs, position,
            StopShort(position, approved.Travel.Target.WorldPosition, approved.Travel.CloseEnough), previous, null);
        bool accepted = !approved.OverridePath && exposure <= profile.Limit;
        if (Diagnostics.Detailed)
        {
            try
            {
                DebugTelemetry.Current?.Record("route.native", npc, source, new
                {
                    accepted, approved.OverridePath, exposure, profile.Limit, current.CurrentIndex,
                    nodes = current.Nodes.Select(p => p.ID), planned = approved.Path?.Nodes.Select(p => p.ID)
                }, true, "Calculated");
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        if (accepted) { return true; }
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Log(npc, source, $"Native path rejected: {(approved.OverridePath ? "override" : "limit")} {exposure:F1}/{profile.Limit}");
            }
            catch (System.Exception error) { Diagnostics.Fault(error); }
        }
        ai.SteeringManager.Reset();
        if (approved.Path != null) { Install(ai, npc, approved with { OverridePath = true }); }
        else { ai.PathSteering.ResetPath(); }
        return false;
    }

    private static bool SameRemainingPath(SteeringPath current, SteeringPath approved) =>
        current == approved || current.Nodes.Skip(current.CurrentIndex)
            .SequenceEqual(approved.Nodes.Skip(approved.CurrentIndex));

    private static Position PositionOf(ISpatialEntity target) => new(target.WorldPosition, target.Submarine, RoomOf(target));

    private static string Signature(RadiationPlan plan) => string.Join("|", plan.Routes.Select(route =>
        route.Path == null ? "" : string.Join(",", route.Path.Nodes.Select(node => node.ID))));

    private static RadiationRoute? FindRoute(HumanAIController ai, Character npc, ThreatField field, RouteProfile profile,
        RouteQuery query, Func<Hull, bool> canEnter)
    {
        var (from, to, step, suit, carrying, usingTongs, search) = query;
        if ((from.Room != null && !canEnter(from.Room)) || (to.Room != null && !canEnter(to.Room))) { return null; }
        double risk = Risk(npc, suit);
        var start = from.World;
        var end = to.World;
        if (from == to) { return new RadiationRoute(step, null, start, 0, 0); }
        if (step.Target is not WayPoint && from.Room == to.Room && from.Room != null && Submarine.CheckVisibility(
                Relative(start, from.Submarine), Relative(end, from.Submarine)) == null)
        {
            var arrival = StopShort(start, end, step.CloseEnough);
            double exposure = Measure(start, arrival, null, null);
            double length = ConvertUnits.ToSimUnits(Vector2.Distance(start, arrival));
            return new RadiationRoute(step, null, arrival, length + exposure * profile.Weight, exposure);
        }

        var finder = ai.PathSteering.PathFinder;
        var vanilla = finder.GetNodePenalty;
        var costs = new Dictionary<(WayPoint From, WayPoint To), double>();
        WayPoint? excluded = null;
        SteeringPath path;
        try
        {
            finder.GetNodePenalty = (first, second) =>
            {
                float? penalty = vanilla == null ? 0 : vanilla(first, second);
                if (!penalty.HasValue) { return null; }
                var a = first.Waypoint;
                var b = second.Waypoint;
                costs[(a, b)] = penalty.Value + Vector2.Distance(first.TempPosition, second.TempPosition);
                double weight = search switch
                {
                    Search.Base => 0,
                    Search.LowExposure => Math.Max(100, profile.Weight),
                    _ => profile.Weight
                };
                return weight == 0 ? penalty : penalty + (float)(weight * Measure(a.WorldPosition, b.WorldPosition, a, b));
            };
            path = Query();
            if (search == Search.Detour && !path.Unreachable && path.Nodes.Count > 2)
            {
                excluded = path.Nodes.Skip(1).SkipLast(1).MaxBy(node =>
                    field.Level(node.CurrentHull, carrying, usingTongs));
                path = Query();
            }
        }
        finally { finder.GetNodePenalty = vanilla; }
        if (path.Unreachable || path.Nodes.Count == 0) { return null; }

        var previous = path.Nodes[0];
        double dose = Measure(start, previous.WorldPosition, null, previous);
        double nativeCost = 0;
        foreach (var next in path.Nodes.Skip(1))
        {
            if (!costs.TryGetValue((previous, next), out double edgeCost)) { return null; }
            nativeCost += edgeCost;
            dose += Measure(previous.WorldPosition, next.WorldPosition, previous, next);
            previous = next;
        }
        var finish = StopShort(previous.WorldPosition, end, step.CloseEnough);
        dose += Measure(previous.WorldPosition, finish, previous, null);
        return new RadiationRoute(step, path, finish, nativeCost + profile.Weight * dose, dose, search != Search.Base);

        SteeringPath Query() => finder.FindPath(Relative(start, from.Submarine), Relative(end, from.Submarine),
            from.Submarine, startHull: from.Room,
            startNodeFilter: from == PositionOf(npc) ? ai.PathSteering.IsStartNodeOnCharactersSide :
                node => node.Waypoint.CurrentHull == from.Room,
            endNodeFilter: node => step.Target is WayPoint anchor ? node.Waypoint == anchor : node.Waypoint.CurrentHull == to.Room,
            nodeFilter: node => node.Waypoint != excluded &&
                (node.Waypoint.CurrentHull is { } hull ? canEnter(hull) : from.Room == null || to.Room == null));

        double Measure(Vector2 a, Vector2 b, WayPoint? first, WayPoint? second) =>
            Exposure(npc, field, risk, carrying, usingTongs, a, b, first, second);
    }

    private static double Exposure(Character npc, ThreatField field, double risk, bool carrying, bool usingTongs,
        Vector2 a, Vector2 b, WayPoint? first, WayPoint? second)
    {
        if (!field.HasThreats || a == b) { return 0; }
        double dose = 0;
        double length = ConvertUnits.ToSimUnits(Vector2.Distance(a, b));
        bool ladder = first?.Ladders != null || second?.Ladders != null;
        foreach (var (room, portion) in Split(a, b))
        {
            double level = field.Level(room, carrying, usingTongs);
            if (level == 0) { continue; }
            bool swimming = room == null || room.WaterPercentage >= 50;
            float speed = swimming ? npc.AnimController.GetSpeed(AnimationType.SwimSlow) :
                ladder ? npc.AnimController.WalkParams.ClimbSpeed : npc.AnimController.GetSpeed(AnimationType.Walk);
            double contribution = risk * level * length * portion / Math.Max(0.1, speed);
            dose += contribution;
            if (Diagnostics.Detailed)
            {
                try
                {
                    DebugTelemetry.Current?.Record("risk.segment", npc, room, new
                    {
                        first = first?.ID, second = second?.ID, risk, level, carrying, usingTongs, length,
                        portion, swimming, ladder, speed, contribution, dose, factors = field.Factors(room, carrying, usingTongs)
                    }, true, "Calculated");
                }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
        }
        return dose;
    }

    private static IEnumerable<(Hull? Room, double Portion)> Split(Vector2 a, Vector2 b)
    {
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
            yield return (Hull.FindHull(Vector2.Lerp(a, b, (previous + next) / 2)), next - previous);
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

    private static Vector2 Relative(Vector2 point, Submarine? reference) =>
        Submarine.GetRelativeSimPositionFromWorldPosition(point, reference, null);

    private static Vector2 StopShort(Vector2 start, Vector2 end, float distance)
    {
        float length = Vector2.Distance(start, end);
        return distance > 0 && length > 0 ? Vector2.Lerp(start, end, Math.Max(0, 1 - distance / length)) : end;
    }

    internal static double DebugRisk(Character npc) => Risk(npc, null);

    private static double Risk(Character npc, Item? replacementSuit)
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
        if (Diagnostics.Detailed)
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

    private static double CombineThreat(double environment, double task, double toolProtection) =>
        environment + task * (1 - toolProtection);

    private static double GearProtection(Item item, AfflictionPrefab? sickness) =>
        sickness == null || item.GetComponent<Wearable>() is not { } wearable ? 0 :
            wearable.DamageModifiers.Where(modifier => modifier.MatchesAffliction(sickness.Identifier, sickness.AfflictionType))
                .Select(modifier => (double)Math.Clamp(1 - modifier.DamageMultiplier, 0, 1)).DefaultIfEmpty().Max();

    private sealed class ThreatField
    {
        private readonly Dictionary<Hull, (double Task, double Environment)> rooms = new();
        private readonly double sourceLevel;
        private readonly bool decontamination;

        // Rank workers before applying the virtual protection used for treatment travel.
        internal ThreatField(IEnumerable<RadiationThreat> threats, Entity source)
            : this(threats, source, default) { }

        internal ThreatField(IEnumerable<RadiationThreat> threats, Entity source, RouteProfile profile)
        {
            decontamination = profile.Decontamination;
            foreach (var threat in threats)
            {
                if (threat.Level == RadiationLevel.Quiet || threat.Place is not { } place) { continue; }
                double level = 1 << ((int)threat.Level - 1);
                var (task, environment) = rooms.GetValueOrDefault(place.Room);
                if (threat.Key.Entity == source || (decontamination && threat.Key.Entity is Character))
                {
                    task = Math.Max(task, level);
                    sourceLevel = Math.Max(sourceLevel, level);
                }
                else { environment = Math.Max(environment, level); }
                rooms[place.Room] = (task, environment);
                if (Diagnostics.Detailed)
                {
                    try
                    {
                        DebugTelemetry.Current?.Record("risk.source", null, source, new
                        {
                            emitter = threat.Key.Entity?.ID, room = place.Room.ID, level, task, environment, decontamination
                        }, true, "Calculated");
                    }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
            }
        }

        internal bool HasThreats => rooms.Count > 0;

        internal object Factors(Hull? room, bool carrying, bool usingTongs)
        {
            var (task, environment) = room == null ? default : rooms.GetValueOrDefault(room);
            return new { task = carrying ? sourceLevel : task, environment, decontamination,
                toolProtection = decontamination ? DecontaminationProtection : usingTongs ? TongsProtection : 0 };
        }

        internal double Level(Hull? room, bool carrying, bool usingTongs)
        {
            var (task, environment) = room == null ? default : rooms.GetValueOrDefault(room);
            double toolProtection = decontamination ? DecontaminationProtection : usingTongs ? TongsProtection : 0;
            return CombineThreat(environment, carrying ? sourceLevel : task, toolProtection);
        }
    }

    private enum Search { Base, Weighted, LowExposure, Detour }
    private readonly record struct Position(Vector2 World, Submarine? Submarine, Hull? Room);
    private readonly record struct RouteQuery(Position From, Position To, RadiationTravel Step, Item? Suit,
        bool Carrying, bool UsingTongs, Search Search);
}
