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

internal readonly record struct RadiationThreat(ThreatKey Key, ThreatPlace? Place, float Range, RadiationLevel Level)
{
    // Range is retained for incident proximity. Planning uses the physical profile.
    internal RadiationSourceProfile Profile { get; init; } = Key.Kind == RadiationThreatKind.ExposedRod && Key.Entity is Item rod
        ? RadiationSourceProfile.Rod(rod) : RadiationSourceProfile.Band(Range, Level);
}

internal sealed record ExposedRod(Item Rod, Hull? Room, Character? Carrier, RadiationThreat Description)
{
    private static readonly Identifier FuelRod = "fuelroditem".ToIdentifier();
    private static readonly Identifier ActiveRod = "activefuelrod".ToIdentifier();
    private static readonly Identifier Cartridge = "nuclearcartridge".ToIdentifier();
    private static readonly Identifier Uranium = "fuelrod".ToIdentifier();
    private static readonly Identifier Thorium = "thoriumfuelrod".ToIdentifier();
    private static readonly Identifier Fulgurium = "fulguriumfuelrod".ToIdentifier();
    private static readonly Identifier Volatile = "fulguriumfuelrodvolatile".ToIdentifier();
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

    internal static bool IsNew(Item rod) => HasFuel(rod) && rod.IsFullCondition && !IsActive(rod);

    // A migration prefab may inherit an active tag from a save. It has no rod radiation effects.
    internal static bool IsRod(Item item) => !item.Removed && item.HasTag(FuelRod) &&
        !(item.Prefab.HideInMenus && item.Prefab.Tags.Contains(Cartridge));

    internal static bool IsActive(Item rod) => IsRod(rod) && rod.HasTag(ActiveRod);

    internal static bool HasFuel(Item rod) => IsRod(rod) && rod.Condition > 0 &&
        rod.Prefab.Identifier != "emptyfuelrod".ToIdentifier();

    internal static bool IsShielding(Item container) =>
        container.HasTag(Shielding) || container.HasTag(PressureShielding) ||
        StatusEffect.DurationList.Any(effect => effect.Timer > 0 && effect.Parent.HasTag(Shielding) &&
            effect.Targets.Contains(container));

    internal static Character? GetCarrier(Item rod) => rod.GetRootInventoryOwner() as Character;

    internal static Entity GetSource(Item rod) => GetCarrier(rod) is { } carrier ? carrier : rod.RootContainer ?? rod;

    internal static Hull? GetRoom(Item rod) => GetCarrier(rod) is { } carrier
        ? carrier.CurrentHull : (rod.RootContainer ?? rod).CurrentHull;

    // ER 1.0.36 registers the vanilla ID as a conversion stub. In 1.0.37 it is the real rod.
    internal static bool UsesVanillaRodIds => ItemPrefab.Prefabs.TryGet(Uranium, out var prefab) &&
        prefab.Tags.Contains(Uranium);

    // Use the specific tags: empty rods have all four recycling tags (fuelroduranium, etc.).
    internal static bool IsVolatile(Item rod) => rod.HasTag(Volatile);
    internal static bool IsFulgurium(Item rod) => rod.HasTag(Fulgurium) || IsVolatile(rod);

    internal static float GetRange(Item rod) => rod.Prefab.Identifier.Value == "emptyfuelrod" ? 230f :
        rod.HasTag(Thorium) ? 500f : IsFulgurium(rod) ? 750f : 650f;

    // Unlike the NPC proximity rule above, these are the physical radii of ER's effects.
    internal static float EmissionRange(Item rod)
    {
        if (rod.HasTag(Thorium)) { return 1000f; }
        if (rod.HasTag(Fulgurium)) { return 2000f; }
        if (UsesVanillaRodIds && (rod.HasTag(Uranium) || IsVolatile(rod) ||
            rod.Prefab.Identifier.Value is "emptyfuelrod" or "fuelrod_outpost")) { return 999f; }
        return 1500f;
    }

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
