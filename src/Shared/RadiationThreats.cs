using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal enum RadiationThreatKind { ExposedRod, GeigerDetected }

internal readonly record struct ThreatKey(RadiationThreatKind Kind, Entity? Entity, Hull? Site = null, Point Cell = default);

internal readonly record struct ThreatPlace(Hull Room, Vector2 Offset)
{
    internal Vector2 WorldPosition => Room.WorldPosition + Offset;
    internal static ThreatPlace At(Hull room, Vector2 worldPosition) => new(room, worldPosition - room.WorldPosition);
}

internal readonly record struct RadiationThreat(ThreatKey Key, ThreatPlace? Place, float Range, RadiationLevel Level);

internal sealed record ExposedRod(Item Rod, Hull? Room, Character? Carrier, RadiationThreat Description)
{
    private static readonly Identifier FuelRod = "fuelroditem".ToIdentifier();
    private static readonly Identifier ActiveRod = "activefuelrod".ToIdentifier();
    private static readonly Identifier Shielding = "containradiation".ToIdentifier();
    private static readonly Identifier PressureShielding = "deepdivinglarge".ToIdentifier();

    internal static ExposedRod Capture(Item rod)
    {
        var carrier = GetCarrier(rod);
        var source = carrier as Entity ?? rod.RootContainer ?? rod;
        var room = carrier != null ? carrier.CurrentHull : ((Item)source).CurrentHull;
        var description = new RadiationThreat(new(RadiationThreatKind.ExposedRod, rod),
            room == null ? null : ThreatPlace.At(room, source.WorldPosition), GetRange(rod), RadiationLevel.High);
        return new(rod, room, carrier, description);
    }

    internal static Item? HeldBy(Character carrier)
    {
        foreach (var item in carrier.HeldItems)
        {
            if (IsExposed(item)) { return item; }
            if (item.Prefab.Identifier == OutpostEquipment.Tongs &&
                item.OwnInventory?.AllItems.FirstOrDefault(IsExposed) is { } rod) { return rod; }
        }
        return null;
    }

    internal static bool IsExposed(Item rod)
    {
        if (!IsActive(rod)) { return false; }
        return rod.ParentInventory?.Owner is not Item container ||
            (container.GetComponent<Reactor>() == null && !IsShielding(container));
    }

    internal static bool IsActive(Item rod) => !rod.Removed && rod.HasTag(FuelRod) && rod.HasTag(ActiveRod);

    internal static bool HasFuel(Item rod) => rod.HasTag(FuelRod) && rod.Condition > 0 &&
        rod.Prefab.Identifier != "emptyfuelrod".ToIdentifier();

    internal static bool IsShielding(Item container) =>
        container.HasTag(Shielding) || container.HasTag(PressureShielding) ||
        StatusEffect.DurationList.Any(effect => effect.Timer > 0 && effect.Parent.HasTag(Shielding) &&
            effect.Targets.Contains(container));

    internal static Character? GetCarrier(Item rod) => rod.GetRootInventoryOwner() as Character;

    internal static Entity GetSource(Item rod) => GetCarrier(rod) is { } carrier ? carrier : rod.RootContainer ?? rod;

    internal static Hull? GetRoom(Item rod) => GetCarrier(rod) is { } carrier
        ? carrier.CurrentHull : (rod.RootContainer ?? rod).CurrentHull;

    internal static float GetRange(Item rod) => rod.Prefab.Identifier.Value switch
    {
        "emptyfuelrod" => 230f,
        "thoriumfuelrod_er" => 500f,
        "fulguriumfuelrod_er" or "fulguriumfuelrodvolatile_er" => 750f,
        _ => 650f
    };

    internal static bool IsNear(Character npc, Item rod, float fraction = 1f)
    {
        Entity source = GetSource(rod);
        float radius = GetRange(rod) * fraction;
        return Vector2.DistanceSquared(npc.WorldPosition, source.WorldPosition) < radius * radius &&
            (npc.CurrentHull == (source is Character holder ? holder.CurrentHull : ((Item)source).CurrentHull) ||
             npc.CanSeeTarget(source));
    }

    internal bool CanBeSeenBy(Character npc)
    {
        Item visibleItem = Rod.RootContainer ?? Rod;
        bool visible = Carrier is { } carrier
            ? carrier.HeldItems.Contains(visibleItem) &&
                (visibleItem == Rod || visibleItem.Prefab.Identifier == OutpostEquipment.Tongs ||
                 visibleItem.Prefab.Identifier == OutpostEquipment.Crate)
            : Rod.ParentInventory == null || visibleItem.Prefab.Identifier == OutpostEquipment.Crate;
        const float sightRange = 650;
        Entity target = Carrier as Entity ?? visibleItem;
        return visible && Vector2.DistanceSquared(npc.WorldPosition, target.WorldPosition) <= sightRange * sightRange &&
            npc.CanSeeTarget(target);
    }
}

// A single lazy sample serves all consumers on the same simulation update.
internal sealed class RadiationThreats(ThreatEvents events)
{
    private Dictionary<Item, ExposedRod> rods = new();
    private readonly HashSet<Item> excludedFromHousekeeping = new();
    private double sampledAt = double.NaN;

    internal IReadOnlyDictionary<Item, ExposedRod> Rods
    {
        get
        {
            double now = Timing.TotalTimeUnpaused;
            if (sampledAt == now) { return rods; }
            sampledAt = now;
            var previous = rods;
            rods = Item.ItemList.Where(ExposedRod.IsExposed).ToDictionary(rod => rod, ExposedRod.Capture);
            foreach (var item in excludedFromHousekeeping.Where(item =>
                !rods.TryGetValue(item, out var source) || !UsesAddonCleanup(source)).ToArray())
            {
                excludedFromHousekeeping.Remove(item);
                if (!item.Removed) { item.DontCleanUp = false; }
            }
            foreach (var (item, rod) in rods)
            {
                // Vanilla tidying can place a loose rod into an ordinary, unshielded cabinet.
                if (UsesAddonCleanup(rod) && !item.DontCleanUp)
                {
                    item.DontCleanUp = true;
                    excludedFromHousekeeping.Add(item);
                }
                if (!previous.TryGetValue(item, out var old)) { events.Publish(new ThreatDetected(rod.Description)); }
                else if (old.Room != rod.Room || old.Carrier != rod.Carrier) { events.Publish(new ThreatMoved(rod.Description)); }
            }
            foreach (var (item, old) in previous)
            {
                if (!rods.ContainsKey(item)) { events.Publish(new ThreatResolved(old.Description)); }
            }
            return rods;
        }
    }

    private static bool UsesAddonCleanup(ExposedRod rod) =>
        rod.Room?.Submarine is { Removed: false } sub &&
        (sub == Level.Loaded?.StartOutpost || SubmarineRodResponse.IsPlayerSubmarine(sub));

    internal void Reset()
    {
        foreach (var item in excludedFromHousekeeping)
        {
            if (!item.Removed) { item.DontCleanUp = false; }
        }
        excludedFromHousekeeping.Clear();
        rods.Clear();
        sampledAt = double.NaN;
    }
}
