using Barotrauma;

namespace EnhancedReactorAI;

// Tracks the last known deck for movement decisions without delaying reports.
internal sealed class MovingThreatPlace(ThreatPlace initial)
{
    private ThreatPlace? candidate;
    private double changedAt;

    internal ThreatPlace Stable { get; private set; } = initial;

    internal void Relocate(ThreatPlace place)
    {
        Stable = place;
        candidate = null;
    }

    internal void Update(ThreatPlace observed, double now)
    {
        if (observed.Room == Stable.Room)
        {
            Stable = observed;
            candidate = null;
            return;
        }
        if (candidate?.Room != observed.Room) { changedAt = now; }
        candidate = observed;
        // Stabilize the deck label for reports, not the observed source coordinates.
        Stable = ThreatPlace.At(Stable.Room, observed.WorldPosition);
        if (now - changedAt >= 1)
        {
            Stable = observed;
            candidate = null;
        }
    }
}
