using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

// Enhanced Reactors can add the same affliction from several kinds of sources without assigning an attacker.
// These are conservative maximum ranges from the XML effects, including radiation through walls.
internal sealed class RadiationInterference
{
    private static readonly Identifier RadioactiveMaterial = "radioactivematerial".ToIdentifier();
    private static readonly Identifier ContainRadiation = "containradiation".ToIdentifier();
    private static readonly Identifier Contamination = "contaminated".ToIdentifier();
    private readonly List<Source> sources = new();

    internal static RadiationInterference Capture()
    {
        var result = new RadiationInterference();
        foreach (Item item in Item.ItemList)
        {
            if (item.Removed) { continue; }
            float range = GetRange(item);
            if (range <= 0) { continue; }
            var carrier = item.GetRootInventoryOwner() as Character;
            var position = carrier?.WorldPosition ?? item.WorldPosition;
            // A corpse emitter can spawn immediately on death. It cannot have killed its owner.
            Entity emitter = carrier is { IsDead: true } && IsCorpseEmitter(item) ? carrier : item;
            result.sources.Add(new Source(emitter, position, range * range));
        }
        foreach (Character character in Character.CharacterList)
        {
            if (!character.Removed && !character.IsDead &&
                character.CharacterHealth.GetAfflictionStrengthByIdentifier(Contamination) >= 10)
            {
                result.sources.Add(new Source(character, character.WorldPosition, 200 * 200));
            }
        }
        return result;
    }

    internal bool HasOtherSource(Character victim, Item rod) =>
        sources.Any(source => source.Emitter != victim && source.Emitter != rod &&
            Vector2.DistanceSquared(victim.WorldPosition, source.Position) < source.RangeSquared);

    private static float GetRange(Item item)
    {
        if (ExposedRod.IsExposed(item))
        {
            return ExposedRod.EmissionRange(item);
        }
        if (item.ConditionPercentage < 75 && item.OwnInventory is { } inventory &&
            item.GetComponent<Reactor>() != null && inventory.AllItems.Any(ExposedRod.IsActive))
        {
            if (item.Condition > 0) { return 1000; }
            // The remaining fuel need not match the load at the time of the radiation burst.
            if (ExposedRod.UsesVanillaRodIds &&
                item.Prefab.Identifier.Value is "reactor1" or "reactor1wrecked" or "outpostreactor") { return 4500; }
            return 3000;
        }
        if (item.HasTag(RadioactiveMaterial) &&
            (item.ParentInventory?.Owner is not Item container || !container.HasTag(ContainRadiation)))
        {
            return 150;
        }
        if (IsCorpseEmitter(item)) { return 200; }
        return item.Prefab.Identifier.Value switch
        {
            "irradiator" => 200,
            "effect_trigger_radiation_low" or "effect_trigger_radiation_medium" or "effect_trigger_radiation_high" => 1000,
            _ => 0
        };
    }

    private static bool IsCorpseEmitter(Item item) =>
        item.Prefab.Identifier.Value is "corpseirradiator1" or "corpseirradiator2" or "corpseirradiator3";

    private sealed record Source(Entity Emitter, Vector2 Position, float RangeSquared);
}
