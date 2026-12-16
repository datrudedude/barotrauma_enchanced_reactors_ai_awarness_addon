using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal static class RadiationSources
{
    internal static readonly Identifier Contaminated = "contaminated".ToIdentifier();
    private static readonly Identifier Shielding = "containradiation".ToIdentifier();
    private static readonly Identifier RadioactiveMaterial = "radioactivematerial".ToIdentifier();
    private static readonly Identifier ExtraShielding = "extrashielding".ToIdentifier();
    internal const float ContaminatedCharacterRange = 200;
    internal const float AlertDose = 10;

    internal readonly record struct Source(Entity Entity, float Range, RadiationLevel Level, bool IsRod = false)
    {
        internal ThreatKey Key => new(IsRod ? RadiationThreatKind.ExposedRod : RadiationThreatKind.GeigerDetected, Entity);
    }

    // ER's contaminated affliction produces three pulse bands, also used by its corpse items.
    internal static RadiationLevel Emission(float contamination) => contamination switch
    {
        >= 70 => RadiationLevel.High,
        >= 30 => RadiationLevel.Medium,
        >= AlertDose => RadiationLevel.Low,
        _ => RadiationLevel.Quiet
    };

    private static RadiationLevel ItemLevel(Item item) => item.Prefab.Identifier.Value switch
    {
        "corpseirradiator3" or "radioactivewaste" or "effect_trigger_radiation_high" => RadiationLevel.High,
        "corpseirradiator2" or "irradiator" or "radioactivewastebubble" or "fulgurium" or
            "effect_trigger_radiation_medium" => RadiationLevel.Medium,
        _ => RadiationLevel.Low
    };

    internal static bool IsAreaEmitter(Entity? entity) => entity is Item item &&
        item.Prefab.Identifier.Value.StartsWith("effect_trigger_radiation_", System.StringComparison.Ordinal);

    // A catalogue entry alone never triggers an observation.
    internal static IEnumerable<Source> Capture(IReadOnlyDictionary<Item, ExposedRod> rods, bool includeWeak = false,
        bool recordLeaks = true)
    {
        foreach (var item in Item.ItemList)
        {
            if (item.Removed) { continue; }
            if (rods.TryGetValue(item, out var rod))
            {
                yield return new Source(item, ExposedRod.EmissionRange(item), rod.Description.Level, IsRod: true);
                continue;
            }
            float range = item.Prefab.Identifier.Value switch
            {
                "corpseirradiator1" when includeWeak => 200,
                "effect_trigger_radiation_low" when includeWeak &&
                    item.GetComponent<LightComponent>() is { IsOn: true, IsActive: true } => 1000,
                "fulgurium" when item.ParentInventory?.Owner is not Item container || !container.HasTag(Shielding) => 150,
                "corpseirradiator2" or "corpseirradiator3" or "irradiator" => 200,
                "radioactivewaste" or "radioactivewastebubble" => 250,
                "effect_trigger_radiation_medium" or "effect_trigger_radiation_high"
                    when item.GetComponent<LightComponent>() is { IsOn: true, IsActive: true } => 1000,
                _ when includeWeak && item.HasTag(RadioactiveMaterial) &&
                    (item.ParentInventory?.Owner is not Item holder || !holder.HasTag(Shielding)) => 150,
                _ => 0
            };
            if (range > 0)
            {
                Entity emitter = IsCorpseEmitter(item) &&
                    item.GetRootInventoryOwner() is Character corpse ? corpse : item;
                yield return new Source(emitter, range, ItemLevel(item));
            }
            else if (item.ConditionPercentage < 75 && item.GetComponent<Reactor>() is { } reactor &&
                item.OwnInventory is { } inventory)
            {
                float fuel = reactor.AvailableFuel;
                var leak = ReactorLeak(item, fuel, inventory.AllItems);
                if (leak == RadiationLevel.Quiet) { continue; }
                if (recordLeaks && Diagnostics.Detailed) { DebugTelemetry.ReactorLeak(item, fuel, leak); }
                yield return new Source(item, 1000, leak);
            }
        }
        foreach (var character in Character.CharacterList)
        {
            if (character.Removed || character.IsDead) { continue; }
            var level = Emission(Contamination(character));
            if (level >= (includeWeak ? RadiationLevel.Low : RadiationLevel.Medium))
            {
                yield return new Source(character, ContaminatedCharacterRange, level);
            }
        }
    }

    // Cleanup projects a fueled rod into an empty reactor. Its current AvailableFuel is not the forecast.
    internal static bool ReactorCanLeak(Item reactor, Item rod) => reactor.ConditionPercentage < 75 &&
        (ExposedRod.UsesVanillaRodIds || !reactor.HasTag(ExtraShielding) &&
            (reactor.ConditionPercentage < 50 || ExposedRod.IsFulgurium(rod)));

    private static RadiationLevel ReactorLeak(Item item, float availableFuel, IEnumerable<Item> contents)
    {
        var leak = RadiationLevel.Quiet;
        bool fuelBands = ExposedRod.UsesVanillaRodIds;
        foreach (var rod in contents)
        {
            if (!ExposedRod.IsActive(rod)) { continue; }
            if (fuelBands)
            {
                // ER 1.0.37: at 50 to <75% condition and 10 to <200 fuel the sound strength is 2.
                // All higher fuel or damage bands produce at least 4 (Extreme starts at 3).
                if (availableFuel >= 10)
                {
                    return availableFuel >= 200 || item.ConditionPercentage < 50
                        ? RadiationLevel.Extreme : RadiationLevel.High;
                }
                // Spent and outpost rods retain their own weak effect even without reactor fuel.
                if (rod.Prefab.Identifier.Value is "emptyfuelrod" or "fuelrod_outpost") { leak = RadiationLevel.Low; }
                continue;
            }
            if (!ReactorCanLeak(item, rod)) { continue; }
            var band = rod.Prefab.Identifier.Value switch
            {
                "emptyfuelrod" or "fuelrod_outpost" => RadiationLevel.Low,
                _ when ExposedRod.IsFulgurium(rod) => item.ConditionPercentage < 25 ? RadiationLevel.Extreme :
                    item.ConditionPercentage < 50 ? RadiationLevel.High : RadiationLevel.Medium,
                _ => item.ConditionPercentage < 25 ? RadiationLevel.High : RadiationLevel.Medium
            };
            if (band > leak) { leak = band; }
        }
        return leak;
    }

    internal static bool IsContaminatedEmitter(Character character) => !character.Removed && !character.IsDead &&
        Emission(Contamination(character)) >= RadiationLevel.Medium;

    internal static float Contamination(Character character) =>
        character.CharacterHealth.GetAfflictionStrengthByIdentifier(Contaminated);

    internal static bool IsCorpseEmitter(Item item) => !item.Removed &&
        item.Prefab.Identifier.Value is "corpseirradiator1" or "corpseirradiator2" or "corpseirradiator3";

    internal static IEnumerable<Item> CorpseEmitters(Character character) =>
        character.Inventory?.AllItems.Where(IsCorpseEmitter) ?? Enumerable.Empty<Item>();

    internal static (Hull? Room, Vector2 Position) Locate(Entity entity)
    {
        if (entity is Item item)
        {
            if (item.GetRootInventoryOwner() is Character owner) { return (owner.CurrentHull, owner.WorldPosition); }
            var root = item.RootContainer ?? item;
            return (root.CurrentHull, root.WorldPosition);
        }
        var character = (Character)entity;
        return (character.CurrentHull, character.WorldPosition);
    }
}
