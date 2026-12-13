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
    internal static IEnumerable<Source> Capture(IReadOnlyDictionary<Item, ExposedRod> rods, bool includeWeak = false)
    {
        foreach (var item in Item.ItemList)
        {
            if (item.Removed) { continue; }
            if (rods.TryGetValue(item, out var rod))
            {
                yield return new Source(item, item.Prefab.Identifier.Value switch
                {
                    "thoriumfuelrod_er" => 1000,
                    "fulguriumfuelrod_er" => 2000,
                    _ => 1500
                }, rod.Description.Level, IsRod: true);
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
            else if (item.ConditionPercentage < 75 && item.GetComponent<Reactor>() != null &&
                item.OwnInventory is { } inventory)
            {
                RadiationLevel leak = RadiationLevel.Quiet;
                foreach (var fuel in inventory.AllItems)
                {
                    if (!ExposedRod.IsActive(fuel) || !ReactorCanLeak(item, fuel)) { continue; }
                    var band = fuel.Prefab.Identifier.Value switch
                    {
                        "emptyfuelrod" or "fuelrod_outpost" => RadiationLevel.Low,
                        "fulguriumfuelrod_er" or "fulguriumfuelrodvolatile_er" =>
                            item.ConditionPercentage < 25 ? RadiationLevel.Extreme :
                            item.ConditionPercentage < 50 ? RadiationLevel.High : RadiationLevel.Medium,
                        _ => item.ConditionPercentage < 25 ? RadiationLevel.High : RadiationLevel.Medium
                    };
                    if (band > leak) { leak = band; }
                }
                if (leak > RadiationLevel.Quiet) { yield return new Source(item, 1000, leak); }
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

    internal static bool ReactorCanLeak(Item reactor, Item rod) => reactor.ConditionPercentage < 75 &&
        !reactor.HasTag(ExtraShielding) && (reactor.ConditionPercentage < 50 ||
            rod.Prefab.Identifier.Value is "fulguriumfuelrod_er" or "fulguriumfuelrodvolatile_er");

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
