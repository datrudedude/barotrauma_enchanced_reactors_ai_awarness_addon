using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal enum RadiationLevel { Quiet, Low, Medium, High, Extreme }

internal sealed class GeigerReadings
{
    private const double StartupSeconds = 0.6;
    private static readonly Identifier CounterTag = "hasgeigercounter".ToIdentifier();
    private readonly Dictionary<StatusEffect, RadiationLevel> sounds = new();
    private readonly Dictionary<Character, RadiationLevel> audible = new();
    private readonly List<(Character Owner, RadiationLevel Level, double Start)> pulses = new();
    private readonly Dictionary<Item, (RadiationLevel Level, double Start)> fresh = new();
    private readonly Dictionary<Item, (Character Owner, double Since)> sessions = new();
    private readonly Dictionary<Item, Character> powered = new();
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
        double now = Timing.TotalTimeUnpaused;
        pulses.Clear();
        powered.Clear();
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
                    // A pulse first sampled after stabilization may have started during it.
                    if (started) { pulses.Add((character, level, now - (active.Parent.Duration - active.Timer))); }
                }
            }
            else if (active.Entity is Item item && GeigerCounter.IsCharged(item) &&
                active.Parent.HasTag(CounterTag) &&
                item.ParentInventory is CharacterInventory { Owner: Character { Removed: false, IsDead: false } owner } &&
                GeigerCounter.IsSwitchedOn(item) && active.Targets.Contains(owner))
            {
                powered[item] = owner;
            }
        }
        (previous, current) = (current, previous);
        foreach (var (item, session) in sessions)
        {
            if (powered.GetValueOrDefault(item) == session.Owner) { continue; }
            sessions.Remove(item);
            carriers.Remove(item);
            Transition(item, session.Owner, "Stopped", session.Since);
        }
        foreach (var (item, owner) in powered)
        {
            if (!sessions.TryGetValue(item, out var session))
            {
                sessions[item] = session = (owner, now);
                Transition(item, owner, "Started", now);
            }
            double readyAt = session.Since + StartupSeconds;
            if (now >= readyAt && carriers.TryAdd(item, owner))
            {
                Transition(item, owner, "Ready", session.Since);
            }
            foreach (var pulse in pulses)
            {
                if (pulse.Owner != owner || pulse.Level < RadiationLevel.Medium) { continue; }
                if (pulse.Start < readyAt)
                {
                    if (Diagnostics.Detailed)
                    {
                        try
                        {
                            DebugTelemetry.Current?.RecordGeiger(item, owner, pulse.Level, "StartupStabilization",
                                now - pulse.Start);
                        }
                        catch (System.Exception error) { Diagnostics.Fault(error); }
                    }
                    continue;
                }
                if (fresh.GetValueOrDefault(item).Level < pulse.Level) { fresh[item] = (pulse.Level, pulse.Start); }
            }
        }
    }

    private static void Transition(Item item, Character owner, string state, double since)
    {
        if (!Diagnostics.Enabled || Diagnostics.Level != LogLevel.Diagnostic) { return; }
        try { DebugTelemetry.Current?.Record("geiger.state", owner, item, new { state, elapsed = Timing.TotalTimeUnpaused - since, startupSeconds = StartupSeconds }); }
        catch (System.Exception error) { Diagnostics.Fault(error); }
    }

    internal RadiationLevel LevelAt(Character character) => audible.GetValueOrDefault(character);
    internal RadiationLevel FreshLevelAt(Item item) => fresh.GetValueOrDefault(item).Level;
    internal double? PulseAge(Item item, double now) => fresh.TryGetValue(item, out var pulse) ? now - pulse.Start : null;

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
