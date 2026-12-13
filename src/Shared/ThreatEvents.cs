using System;
using System.Collections.Generic;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed class ThreatEvents
{
    internal event Action<ThreatEvent>? Raised;
    internal void Publish(ThreatEvent occurrence)
    {
        try { DebugTelemetry.Current?.Observe(occurrence); }
        catch (Exception error) { Diagnostics.Fault(error); }
        Raised?.Invoke(occurrence);
    }
}

internal abstract record ThreatEvent;
internal abstract record ThreatObservation(RadiationThreat Threat) : ThreatEvent;
internal sealed record ThreatDetected(RadiationThreat Threat) : ThreatObservation(Threat);
internal sealed record ThreatMoved(RadiationThreat Threat) : ThreatObservation(Threat);
internal sealed record ThreatSourceIdentified(RadiationThreat Threat, ThreatKey Previous) : ThreatObservation(Threat);
internal sealed record ThreatResolved(RadiationThreat Threat, bool LocationOnly = false) : ThreatObservation(Threat);
internal sealed record ThreatReported(ThreatObservation Observation, Character Speaker, Submarine Scope, bool Radio,
    ExposedRod? Sighting = null, bool Announce = true) : ThreatEvent;
internal sealed record ThreatKnowledgeChanged(Character Npc, ThreatObservation Observation) : ThreatEvent;
internal sealed record ThreatSourceEliminated(ThreatKey Key) : ThreatEvent;
internal sealed record ThreatWitnessed(ThreatKey Threat, Character Observer) : ThreatEvent;
internal sealed record RodSighted(ExposedRod Source, Character Observer, bool Radio) : ThreatEvent;
internal sealed record RodCleanupStarted(Item Rod, Character Responder, Hull Room) : ThreatEvent;
internal sealed record RodCleanupFinished(Item Rod, Character Responder, Hull Room) : ThreatEvent;
internal sealed record ViolationConfirmed(ThreatIncident Incident, Character Responsible, CampaignMode? Campaign) : ThreatEvent;
internal sealed record ThreatDeathAttributed(ThreatIncident Incident, Character Responsible, Character Victim,
    CampaignMode? Campaign) : ThreatEvent;

// An incident has its own lifetime. Knowledge of a source may be reported, cleared, or reacquired separately.
internal sealed class ThreatIncident(ThreatKey key, ThreatEvents events)
{
    private readonly HashSet<Character> confirmed = new();
    private readonly HashSet<Character> victims = new();
    internal ThreatKey Key { get; } = key;

    internal bool IsConfirmed(Character responsible) => confirmed.Contains(responsible);

    internal void Confirm(Character responsible, CampaignMode? campaign)
    {
        if (confirmed.Add(responsible)) { events.Publish(new ViolationConfirmed(this, responsible, campaign)); }
    }

    internal void AttributeDeath(Character responsible, Character victim, CampaignMode? campaign)
    {
        if (!victims.Add(victim)) { return; }
        Confirm(responsible, campaign);
        events.Publish(new ThreatDeathAttributed(this, responsible, victim, campaign));
    }
}

internal static class ThreatReputation
{
    internal static void React(ThreatEvent occurrence)
    {
        var campaign = occurrence switch
        {
            ViolationConfirmed violation => violation.Campaign,
            ThreatDeathAttributed death => death.Campaign,
            _ => null
        };
        if (campaign != null && !Level.IsLoadedTeam1Outpost)
        {
            campaign.Map?.CurrentLocation?.Reputation?.AddReputation(-5f, Reputation.MaxReputationLossFromNPCDamage);
        }
    }
}
