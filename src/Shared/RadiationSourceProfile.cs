using System;
using Barotrauma;
using Barotrauma.Items.Components;

namespace EnhancedReactorAI;

internal enum RadiationPropagation { Radial, Explosion }

// Snapshot at observation, never a lookup of live fuel, dose or position while planning.
internal readonly record struct RadiationSourceProfile(float Radius, double Intensity, RadiationPropagation Propagation)
{
    // Perceived urgency, not dose. Compress ER's dominant sickness/contamination pulse
    // so weak sources still matter. Uranium (3/3) is the old High reference of 4.
    private static double Strength(double pulse) => 4 * Math.Sqrt(pulse / 3);

    internal static RadiationSourceProfile Rod(Item rod)
    {
        double pulse = rod.Prefab.Identifier.Value == "emptyfuelrod" ? 0.5 :
            ExposedRod.IsVolatile(rod) ? 5.4 : ExposedRod.IsFulgurium(rod) ? 3.75 :
            rod.HasTag("thoriumfuelrod".ToIdentifier()) ? 1.5 : 3;
        return new(ExposedRod.EmissionRange(rod), Strength(pulse), RadiationPropagation.Explosion);
    }

    // The three one-second patient pulses (0.17 / 0.34 / 0.68) double at each band.
    // Also serves as the fallback for a report without a physical source sample.
    internal static RadiationSourceProfile Band(float range, RadiationLevel level) =>
        new(range, level == RadiationLevel.Quiet ? 0 : 1 << ((int)level - 1), RadiationPropagation.Radial);

    internal static RadiationSourceProfile Sample(Entity entity, float range, RadiationLevel level)
    {
        if (entity is not Item item) { return Band(range, level); }
        if (item.GetComponent<Reactor>() is { } reactor)
        {
            float health = item.ConditionPercentage;
            int damageBand = health >= 50 ? 1 : health >= 25 ? 2 : 3;
            bool combined = ExposedRod.UsesVanillaRodIds;
            // Only the old layout emits per working rod. Both have a separate
            // weak effect from spent/outpost rods in the reactor.
            double rods = 0;
            if (item.OwnInventory is { } contents)
            {
                foreach (var rod in contents.AllItems)
                {
                    if (!ExposedRod.IsActive(rod) || !RadiationSources.ReactorCanLeak(item, rod)) { continue; }
                    if (rod.Prefab.Identifier.Value is "emptyfuelrod" or "fuelrod_outpost") { rods += 0.05; }
                    else if (!combined)
                    {
                        rods += ExposedRod.IsVolatile(rod) ? 0.3 : ExposedRod.IsFulgurium(rod) ? 0.225 :
                            rod.HasTag("thoriumfuelrod".ToIdentifier()) ? 0.075 : 0.15;
                    }
                }
            }
            float fuel = combined ? reactor.AvailableFuel : 0;
            // ER 1.0.37 really specifies 0.1350 in the middle-fuel, broken band.
            double pulse = fuel switch
            {
                < 10 => 0,
                < 200 => health >= 50 ? 0.3 : health >= 25 ? 0.6 : 0.9,
                < 300 => health >= 50 ? 0.45 : health >= 25 ? 0.9 : 0.135,
                _ => health >= 50 ? 1.2 : health >= 25 ? 2.4 : 3.6
            };
            return Blast(pulse + damageBand * rods);
        }
        return item.Prefab.Identifier.Value switch
        {
            "effect_trigger_radiation_low" => Blast(0.15),
            "effect_trigger_radiation_medium" => Blast(0.3),
            "effect_trigger_radiation_high" => Blast(0.45),
            "radioactivewaste" => Blast(0.5),
            "radioactivewastebubble" => Nearby(0.083),
            "irradiator" => Nearby(0.2),
            "thorianite" or "brockite" or "uranium" => Nearby(0.1),
            "thorium" => Nearby(0.05),
            "uraniumore" => Nearby(0.3),
            "fulgurium" => Nearby(0.5),
            _ => Band(range, level)
        };

        RadiationSourceProfile Blast(double pulse) => new(range, Strength(pulse), RadiationPropagation.Explosion);
        RadiationSourceProfile Nearby(double pulse) => new(range, Strength(pulse), RadiationPropagation.Radial);
    }
}
