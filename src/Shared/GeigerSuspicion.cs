using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class GeigerSuspicion
{
    private const float NearbyRange = 250;
    private static readonly Identifier Nausea = "nausea".ToIdentifier();
    private readonly HashSet<StatusEffect> vomitingEffects = new();
    private readonly HashSet<Character> vomiting = new();
    private readonly List<Item> reactors = new();
    private readonly List<Item> crates = new();
    private readonly List<Character> protectedCharacters = new();

    internal void Sample()
    {
        // Vanilla nausea's periodic vomiting animation remains observable for two seconds.
        if (vomitingEffects.Count == 0 && AfflictionPrefab.Prefabs.TryGet(Nausea, out var nausea))
        {
            foreach (var effect in nausea.PeriodicEffects.SelectMany(period => period.StatusEffects).Where(effect => effect.Duration == 2))
            {
                vomitingEffects.Add(effect);
            }
        }
        vomiting.Clear();
        foreach (var effect in StatusEffect.DurationList)
        {
            if (effect.Timer <= 0 || !vomitingEffects.Contains(effect.Parent)) { continue; }
            foreach (var npc in effect.Targets.OfType<Character>()) { vomiting.Add(npc); }
        }
        reactors.Clear();
        crates.Clear();
        foreach (var item in Item.ItemList)
        {
            if (item.Removed || item.CurrentHull == null || item.ParentInventory != null) { continue; }
            if (item.GetComponent<Reactor>() != null) { reactors.Add(item); }
            if (item.Prefab.Identifier == OutpostEquipment.Crate) { crates.Add(item); }
        }
        protectedCharacters.Clear();
        protectedCharacters.AddRange(Character.CharacterList.Where(npc => !npc.Removed && !npc.IsDead &&
            npc.Inventory?.GetItemInLimbSlot(InvSlotType.OuterClothes) is { } suit && OutpostEquipment.IsSuit(suit)));
    }

    internal bool HasEnvironmentalCue(Character npc, Hull room) => reactors.Any(item => item.CurrentHull == room) ||
        crates.Any(item => IsVisibleNearby(npc, item, item.CurrentHull)) ||
        protectedCharacters.Any(other => other != npc && IsVisibleNearby(npc, other, other.CurrentHull));

    internal void ObserveUrgentCues(Character npc, HashSet<Entity> cues)
    {
        cues.Clear();
        if (npc.CharacterHealth.GetAfflictionStrengthByIdentifier(Nausea) > 0) { cues.Add(npc); }
        foreach (var other in vomiting)
        {
            if (other != npc && !other.Removed && !other.IsDead && IsVisibleNearby(npc, other, other.CurrentHull)) { cues.Add(other); }
        }
        foreach (var reactor in reactors)
        {
            if (reactor.ConditionPercentage < 50 && IsVisibleNearby(npc, reactor, reactor.CurrentHull)) { cues.Add(reactor); }
        }
    }

    internal void Reset()
    {
        vomitingEffects.Clear();
        vomiting.Clear();
        reactors.Clear();
        crates.Clear();
        protectedCharacters.Clear();
    }

    private static bool IsVisibleNearby(Character npc, Entity target, Hull? room) => room != null &&
        npc.CurrentHull?.Submarine == room.Submarine &&
        Vector2.DistanceSquared(npc.WorldPosition, target.WorldPosition) <= NearbyRange * NearbyRange && npc.CanSeeTarget(target);
}
