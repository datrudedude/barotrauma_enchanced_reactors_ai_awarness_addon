using System;
using Barotrauma;

namespace EnhancedReactorAI;

internal static class ResponseTrace
{
    internal static readonly bool Enabled = Environment.GetEnvironmentVariable("ENHANCED_REACTOR_RESPONSE_TRACE") == "1";

    internal static void Write(Func<string> message)
    {
        try { Console.WriteLine($"[response {Timing.TotalTimeUnpaused:F2}] {message()}"); }
        catch (Exception error) { Diagnostics.Fault(error); }
    }
}
