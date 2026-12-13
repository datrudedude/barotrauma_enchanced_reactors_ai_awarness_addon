using Barotrauma;

namespace EnhancedReactorAI;

// Tracks the last known deck for movement decisions without delaying reports.
internal sealed class MovingThreatPlace(ThreatPlace initial)
{
    private ThreatPlace? candidate;
    private double changedAt;
    private Hull? crossingRoom;
    private double crossingUntil;

    internal ThreatPlace Stable { get; private set; } = initial;

    internal void Relocate(ThreatPlace place)
    {
        Stable = place;
        candidate = null;
        crossingRoom = null;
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
        crossingRoom = observed.Room;
        crossingUntil = now + 1;
        if (now - changedAt >= 1)
        {
            Stable = observed;
            candidate = null;
            crossingRoom = null;
        }
    }

    internal bool Crossing(Hull room, double now) =>
        now < crossingUntil && crossingRoom != null && (Stable.Room == room || crossingRoom == room);
}
