using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal enum RadiationLevel { Quiet, Low, Medium, High, Extreme }

internal sealed class GeigerReadings
{
    private static readonly Identifier CounterTag = "hasgeigercounter".ToIdentifier();
    private static readonly Identifier CounterId = "geigercounter".ToIdentifier();
    private static readonly Identifier CounterSwitch = "GreaterComponent".ToIdentifier();
    private static readonly Identifier TimeFrame = "timeframe".ToIdentifier();
    private readonly Dictionary<StatusEffect, RadiationLevel> sounds = new();
    private readonly Dictionary<Character, RadiationLevel> audible = new();
    private readonly Dictionary<Character, RadiationLevel> fresh = new();
    private readonly Dictionary<Item, Character> carriers = new();
    private Dictionary<DurationListElement, float> previous = new();
    private Dictionary<DurationListElement, float> current = new();

    internal GeigerReadings()
    {
        // ER schedules these duration effects on the server even when no audio is rendered.
        // The combined affliction clears its strength as it starts the sound.
        var combined = Effects("radiationsounds");
        if (combined.Length == 4)
        {
            for (int i = 0; i < combined.Length; i++) { sounds[combined[i]] = RadiationLevel.Low + i; }
        }
        Add("radiationsoundlow", RadiationLevel.Low);
        Add("radiationsoundmedium", RadiationLevel.Medium);
        Add("radiationsoundhigh", RadiationLevel.High);
        Add("radiationsoundextreme", RadiationLevel.Extreme);
    }

    internal bool Available => sounds.Count == 8;
    internal IReadOnlyDictionary<Item, Character> Carriers => carriers;

    internal void Sample()
    {
        audible.Clear();
        fresh.Clear();
        carriers.Clear();
        current.Clear();
        foreach (var active in StatusEffect.DurationList)
        {
            if (active.Timer <= 0) { continue; }
            if (sounds.TryGetValue(active.Parent, out RadiationLevel level))
            {
                current[active] = active.Timer;
                bool started = !previous.TryGetValue(active, out float oldTimer) || active.Timer > oldTimer;
                foreach (var target in active.Targets)
                {
                    if (target is not Character { Removed: false, IsDead: false } character) { continue; }
                    if (LevelAt(character) < level) { audible[character] = level; }
                    if (started && FreshLevelAt(character) < level) { fresh[character] = level; }
                }
            }
            else if (active.Entity is Item { Removed: false, Condition: > 0 } item && item.Prefab.Identifier == CounterId &&
                active.Parent.HasTag(CounterTag) &&
                item.ParentInventory is CharacterInventory { Owner: Character { Removed: false, IsDead: false } owner } &&
                IsSwitchedOn(item) && active.Targets.Contains(owner))
            {
                carriers[item] = owner;
            }
        }
        (previous, current) = (current, previous);
    }

    internal RadiationLevel LevelAt(Character character) => audible.GetValueOrDefault(character);
    internal RadiationLevel FreshLevelAt(Character character) => fresh.GetValueOrDefault(character);

    private static bool IsSwitchedOn(Item counter) => counter.GetComponentByName(CounterSwitch) is { } component &&
        component.SerializableProperties.TryGetValue(TimeFrame, out var setting) && setting.GetValue(component) is 1f;

    private void Add(string identifier, RadiationLevel level)
    {
        var effects = Effects(identifier);
        if (effects.Length == 1) { sounds[effects[0]] = level; }
    }

    private static StatusEffect[] Effects(string identifier) =>
        AfflictionPrefab.Prefabs.TryGet(identifier.ToIdentifier(), out var prefab)
            ? prefab.Effects.SelectMany(effect => effect.StatusEffects).Where(effect => effect.Duration == 0.6f).ToArray()
            : System.Array.Empty<StatusEffect>();
}
