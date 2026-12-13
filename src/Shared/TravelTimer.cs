using System;
using Barotrauma;

namespace EnhancedReactorAI;

internal enum TravelStep { Suit, Tongs, Crate, Rod, Delivery, Airlock, Tank, Sprayer, Shower, Patient, Landing, Fire, Refuge }

// The access point and the steering objective may change during a single trip.
internal sealed class TravelTimer(Character worker)
{
    private const double MinimumSeconds = 5;
    private const double Margin = 1.5;
    private double started;
    private RadiationRoute? active;
    internal MovementProgress Progress { get; private set; } = new();
    internal double Limit => active == null ? 0 : Allowance(active.Seconds);
    internal double Elapsed => active == null ? 0 : Timing.TotalTimeUnpaused - started;
    internal bool Expired => active != null && Elapsed >= Limit;
    internal TravelStep? Step => active?.Travel.Step;
    internal Entity? Resource => active?.Travel.Resource;
    internal static double Allowance(double seconds) => Math.Max(MinimumSeconds, seconds * Margin);
    internal bool Matches(RadiationTravel travel) => Step == travel.Step && Resource == travel.Resource;

    internal void Start(RadiationRoute leg)
    {
        if (Matches(leg.Travel)) { return; }
        End("changed");
        started = Timing.TotalTimeUnpaused;
        active = leg;
        Progress = new MovementProgress();
        Report("started");
    }

    internal void End(string reason)
    {
        if (active == null) { return; }
        Report(reason);
        active = null;
    }

    internal object? Snapshot() => active == null ? null : new
    {
        step = Step.ToString(), resource = Resource?.ID, started, predicted = active.Seconds, limit = Limit,
        elapsed = Elapsed, remaining = Limit - Elapsed,
        ratio = active.Seconds > 0 ? Elapsed / active.Seconds : (double?)null, active.Cost, active.Exposure
    };

    private void Report(string outcome)
    {
        if (DebugTelemetry.Current is not { } log) { return; }
        try
        {
            log.Record("movement.transition", worker, Resource, new
            {
                step = Step.ToString(), outcome, elapsed = Elapsed,
                timing = Diagnostics.Detailed ? Snapshot() : null
            });
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }
}
