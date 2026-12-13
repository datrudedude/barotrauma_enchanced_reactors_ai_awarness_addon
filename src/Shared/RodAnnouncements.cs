using Barotrauma;
using Barotrauma.Networking;

namespace EnhancedReactorAI;

internal static class RodAnnouncements
{
    internal static void Speak(ThreatEvent occurrence)
    {
        switch (occurrence)
        {
            case RodSighted { Source: { Room: { } room, Carrier: { } carrier } } sighting:
                Say(sighting.Observer, room, "rod.carried", carrier.DisplayName, sighting.Radio);
                break;
            case RodSighted { Source.Room: { } room } sighting:
                Say(sighting.Observer, room, "rod.floor", radio: sighting.Radio);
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

    private static void Say(Character npc, Hull room, string key, string carrier = "", bool? radio = null)
    {
        if (!CanSpeak(npc) || !NpcSpeechLimiter.Allow(npc, key)) { return; }
        var channel = (radio ?? (!room.Submarine.Info.IsOutpost && ChatMessage.CanUseRadio(npc)))
            ? ChatMessageType.Radio : ChatMessageType.Default;
        npc.Speak(TextManager.Get("enhancedreactorai." + key).Value
            .Replace("[room]", room.DisplayName.Value).Replace("[carrier]", carrier), channel);
    }

}
