using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class RodAnnouncements(ThreatEvents events, RadiationThreats threats, CleanupAssignments cleanup)
{
    private readonly Dictionary<Item, Sighting> reported = new();
    private double nextUpdate;

    internal void Update()
    {
        double now = Timing.TotalTimeUnpaused;
        if (now < nextUpdate) { return; }
        nextUpdate = now + 0.25;
        var rods = threats.Rods;
        foreach (var rod in reported.Keys.Where(rod => !rods.ContainsKey(rod)).ToArray()) { reported.Remove(rod); }
        if (rods.Count == 0) { return; }

        var station = Level.Loaded?.StartOutpost;
        var residents = station?.Info.GetOutpostNPCs().ToHashSet();
        foreach (var source in rods.Values)
        {
            if (source.Room?.Submarine is not { Removed: false } scope) { continue; }
            bool outpost = scope == station;
            if (!outpost && !SubmarineRodResponse.IsPlayerSubmarine(scope)) { continue; }
            var sighting = new Sighting(scope, source.Carrier);
            if (reported.TryGetValue(source.Rod, out var previous))
            {
                if (previous == sighting) { continue; }
                reported.Remove(source.Rod);
            }
            if (source.Carrier is { } carrier && (outpost || !carrier.HeldItems.Contains(source.Rod.RootContainer ?? source.Rod) ||
                cleanup.IsCarryingForCleanup(source.Rod, carrier))) { continue; }
            if (source.Carrier == null && source.Rod.ParentInventory != null) { continue; }
            var target = ExposedRod.GetSource(source.Rod);
            var observer = Character.CharacterList.Where(npc => npc != source.Carrier &&
                    npc.CurrentHull?.Submarine == scope && CanSpeak(npc) &&
                    (outpost ? OutpostResponse.IsStaff(npc, scope, residents!) : SubmarineRodResponse.CanRespond(npc)) &&
                    ExposedRod.IsNear(npc, source.Rod) && npc.CanSeeTarget(target))
                .OrderBy(npc => Vector2.DistanceSquared(npc.WorldPosition, target.WorldPosition)).FirstOrDefault();
            if (observer == null) { continue; }
            reported[source.Rod] = sighting;
            events.Publish(new RodSighted(source, observer));
        }
    }

    internal void Reset()
    {
        reported.Clear();
        nextUpdate = 0;
    }

    internal static void Speak(ThreatEvent occurrence)
    {
        switch (occurrence)
        {
            case RodSighted { Source: { Room: { } room, Carrier: { } carrier } } sighting:
                Say(sighting.Observer, room, "rod.carried", carrier.DisplayName);
                break;
            case RodSighted { Source.Room: { } room } sighting:
                Say(sighting.Observer, room, "rod.floor");
                break;
            case RodCleanupStarted cleanup:
                Say(cleanup.Responder, cleanup.Room, "rod.cleanup.start");
                break;
            case RodCleanupFinished cleanup:
                Say(cleanup.Responder, cleanup.Room, "rod.cleanup.finish");
                break;
        }
    }

    private static bool CanSpeak(Character npc) => !npc.Removed && !npc.IsDead && !npc.IsIncapacitated &&
        npc.CanSpeak && npc.SpeechImpediment < 100;

    private static void Say(Character npc, Hull room, string key, string carrier = "")
    {
        if (!CanSpeak(npc)) { return; }
        var channel = !room.Submarine.Info.IsOutpost && ChatMessage.CanUseRadio(npc)
            ? ChatMessageType.Radio : ChatMessageType.Default;
        npc.Speak(TextManager.Get("enhancedreactorai." + key).Value
            .Replace("[room]", room.DisplayName.Value).Replace("[carrier]", carrier), channel);
    }

    private readonly record struct Sighting(Submarine Scope, Character? Carrier);
}
