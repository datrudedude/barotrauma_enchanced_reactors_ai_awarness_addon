using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;

namespace EnhancedReactorAI;

internal sealed class ThreatReports
{
    private readonly ThreatEvents events;
    private readonly HashSet<Character> announcedThisSample = new();

    internal ThreatReports(ThreatEvents events)
    {
        this.events = events;
        events.Raised += Announce;
    }

    internal int Announcements { get; private set; }
    internal int AllClears { get; private set; }
    internal void BeginSample() => announcedThisSample.Clear();

    internal static Character? SelectReporter(IEnumerable<Character> witnesses, Submarine scope) =>
        (scope.Info.IsOutpost ? null : witnesses.FirstOrDefault(npc => CanSpeak(npc) && ChatMessage.CanUseRadio(npc))) ??
        witnesses.FirstOrDefault(CanSpeak);

    internal void Publish(ThreatObservation observation, Character speaker, Submarine scope, ExposedRod? sighting = null,
        bool announce = true)
    {
        if (!CanSpeak(speaker)) { return; }
        bool radio = !scope.Info.IsOutpost && ChatMessage.CanUseRadio(speaker);
        bool speak = announce && (observation is ThreatResolved || observation.Threat.Key.Kind == RadiationThreatKind.ExposedRod ||
            announcedThisSample.Add(speaker));
        events.Publish(new ThreatReported(observation, speaker, scope, radio, sighting, speak));
    }

    internal static IEnumerable<Character> Recipients(ThreatReported report, Func<Character, bool> inScope) =>
        Character.CharacterList.Where(npc => inScope(npc) &&
            (npc == report.Speaker || report.Scope.Info.IsOutpost || CanReceive(report.Speaker, npc, report.Radio)));

    private static bool CanSpeak(Character npc) =>
        !npc.Removed && !npc.IsDead && npc.CanSpeak && !npc.IsIncapacitated && npc.SpeechImpediment < 100;

    private static bool CanReceive(Character speaker, Character listener, bool radio)
    {
        float range = ChatMessage.SpeakRange * (1 - speaker.SpeechImpediment / 100);
        if (ChatMessage.GetGarbleAmount(listener, speaker, range, obstructionMultiplier: 3) < 1) { return true; }
        if (!radio || speaker.Inventory == null || listener.Inventory == null) { return false; }
        foreach (var sender in speaker.Inventory.AllItems)
        {
            if (sender.GetComponent<WifiComponent>() is not { LinkToChat: true } transmitter ||
                !speaker.HasEquippedItem(sender) || !transmitter.CanTransmit()) { continue; }
            foreach (var receiver in listener.Inventory.AllItems)
            {
                if (receiver.GetComponent<WifiComponent>() is { LinkToChat: true } receiving &&
                    listener.HasEquippedItem(receiver) && receiving.CanReceive(transmitter) &&
                    ChatMessage.GetGarbleAmount(receiver, sender, transmitter.Range, obstructionMultiplier: 0) < 1) { return true; }
            }
        }
        return false;
    }

    private void Announce(ThreatEvent occurrence)
    {
        if (occurrence is not ThreatReported { Announce: true, Observation.Threat.Place: { } place } report) { return; }
        if (report.Sighting is { } rod)
        {
            if (report.Scope.Info.IsOutpost && rod.Carrier is { IsOnPlayerTeam: true }) { return; }
            if (rod.Carrier != null || rod.Rod.ParentInventory == null ||
                (rod.Rod.RootContainer ?? rod.Rod).Prefab.Identifier == OutpostEquipment.Crate)
            {
                events.Publish(new RodSighted(rod, report.Speaker, report.Radio));
                return;
            }
        }

        bool clear = report.Observation is ThreatResolved;
        if (clear) { AllClears++; }
        else { Announcements++; }
        var channel = report.Radio ? ChatMessageType.Radio : ChatMessageType.Default;
        Entity? entity = report.Observation.Threat.Key.Entity;
        bool point = report.Observation is ThreatResolved { LocationOnly: true } ||
            entity == null || RadiationSources.IsAreaEmitter(entity);
        string line = clear ? (point ? "clear.location" : "clear.source") : (point ? "warning.location" : "warning.source");
        if (!NpcSpeechLimiter.Allow(report.Speaker, line)) { return; }
        string source = entity switch { Character npc => npc.DisplayName, Item item => item.Name, _ => "" };
        report.Speaker.Speak(TextManager.Get("enhancedreactorai.radiation." + line).Value
            .Replace("[source]", source).Replace("[room]", place.Room.DisplayName.Value), channel);
    }
}
