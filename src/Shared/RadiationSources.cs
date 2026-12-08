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
    private static readonly Identifier ExtraShielding = "extrashielding".ToIdentifier();
    internal const float ContaminatedCharacterRange = 200;

    internal readonly record struct Source(Entity Entity, float Range, bool IsRod = false);

    internal static bool IsAreaEmitter(Entity? entity) => entity is Item item &&
        item.Prefab.Identifier.Value.StartsWith("effect_trigger_radiation_", System.StringComparison.Ordinal);

    // These candidates locate a signal that ER has already played. They never create a reading.
    internal static IEnumerable<Source> Capture(IReadOnlyDictionary<Item, ExposedRod> rods)
    {
        foreach (var item in Item.ItemList)
        {
            if (item.Removed) { continue; }
            if (rods.ContainsKey(item))
            {
                yield return new Source(item, item.Prefab.Identifier.Value switch
                {
                    "thoriumfuelrod_er" => 1000,
                    "fulguriumfuelrod_er" => 2000,
                    _ => 1500
                }, IsRod: true);
                continue;
            }
            float range = item.Prefab.Identifier.Value switch
            {
                "fulgurium" when item.ParentInventory?.Owner is not Item container || !container.HasTag(Shielding) => 150,
                "corpseirradiator2" or "corpseirradiator3" or "irradiator" => 200,
                "radioactivewaste" or "radioactivewastebubble" => 250,
                "effect_trigger_radiation_medium" or "effect_trigger_radiation_high"
                    when item.GetComponent<LightComponent>() is { IsOn: true, IsActive: true } => 1000,
                _ => 0
            };
            if (range > 0)
            {
                Entity emitter = item.Prefab.Identifier.Value is "corpseirradiator2" or "corpseirradiator3" &&
                    item.GetRootInventoryOwner() is Character corpse ? corpse : item;
                yield return new Source(emitter, range);
            }
            else if (item.ConditionPercentage < 75 && item.GetComponent<Reactor>() != null &&
                item.OwnInventory is { } inventory && inventory.AllItems.Any(rod =>
                    ExposedRod.IsActive(rod) && ReactorCanLeak(item, rod)))
            {
                yield return new Source(item, 1000);
            }
        }
        foreach (var character in Character.CharacterList)
        {
            if (IsContaminatedEmitter(character))
            {
                yield return new Source(character, ContaminatedCharacterRange);
            }
        }
    }

    internal static bool ReactorCanLeak(Item reactor, Item rod) => reactor.ConditionPercentage < 75 &&
        !reactor.HasTag(ExtraShielding) && (reactor.ConditionPercentage < 50 ||
            rod.Prefab.Identifier.Value is "fulguriumfuelrod_er" or "fulguriumfuelrodvolatile_er");

    internal static bool IsContaminatedEmitter(Character character) => !character.Removed && !character.IsDead &&
        Contamination(character) >= 30;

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
