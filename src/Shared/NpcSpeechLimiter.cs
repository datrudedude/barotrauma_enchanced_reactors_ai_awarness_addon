using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Barotrauma;

namespace EnhancedReactorAI;

internal static class NpcSpeechLimiter
{
    private static readonly ConditionalWeakTable<Character, Queue<double>> recent = new();

    internal static void Reset() => recent.Clear();

    internal static bool Allow(Character npc, string line)
    {
        double now = Timing.TotalTimeUnpaused;
        var times = recent.GetOrCreateValue(npc);
        while (times.TryPeek(out double oldest) && now - oldest >= 5) { times.Dequeue(); }
        bool allowed = times.Count < 3;
        if (allowed) { times.Enqueue(now); }
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Record(allowed ? "speech.allowed" : "speech.dropped", npc, null,
                    new { line, count = times.Count });
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        return allowed;
    }
}
