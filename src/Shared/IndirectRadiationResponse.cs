using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Barotrauma.Networking;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed class IndirectRadiationResponse
{
    private const float UpdateInterval = 0.25f;
    private const float HearingRange = 350;
    private const float ObservationRange = 650;
    private const float VerificationRange = 125;
    private const double SilenceDuration = 3;
    private const double RememberedEmitterSeconds = 10;
    private const double PulseTailSeconds = 0.9;
    private const double ProvisionalSignalSeconds = 1.5;
    private const float PulseConfirmationRange = RadiationSources.ContaminatedCharacterRange + 60;
    private readonly ThreatEvents events;
    private readonly RadiationThreats sources;
    private readonly ThreatAvoidance avoidance;
    private readonly Dictionary<ThreatKey, Threat> threats = new();
    private readonly Dictionary<Character, Listener> listeners = new();
    private readonly Dictionary<Item, double> nextMeasurement = new();
    private readonly Dictionary<Item, double> lastAudible = new();
    private readonly Dictionary<Item, CounterHistory> counterHistory = new();
    private RadiationSources.Source[] candidates = Array.Empty<RadiationSources.Source>();
    private GeigerReadings? readings;
    private float untilUpdate;
    private double nextSourceScan;

    internal int Samples { get; private set; }
    internal int SourceScans { get; private set; }
    internal int RefugeSearches { get; private set; }
    internal int Announcements { get; private set; }
    internal int AllClears { get; private set; }
    internal bool SupportsCounters => readings?.Available == true;
    internal Func<Character, bool>? IsAwaitingSelfTreatment { get; set; }

    internal IEnumerable<Character> KnownContamination(Character npc) =>
        listeners.TryGetValue(npc, out var listener) && listener.Scope == Scope(npc.CurrentHull)
            ? listener.Known.Values.Where(known => !known.ClearedLocation && known.LastSeen.Level >= RadiationLevel.Medium)
                .Select(known => known.Threat.Key.Entity).OfType<Character>()
            : Enumerable.Empty<Character>();

    internal bool BlocksTreatmentRoute(Character npc, Hull room, Character target) =>
        listeners.TryGetValue(npc, out var listener) && listener.Known.Values.Any(known =>
            known.Threat.Key.Entity != target && IsDangerFor(npc, known) &&
            (known.PlanningPlace.Room == room || known.Movement.Crossing(room, Timing.TotalTimeUnpaused)));

    internal Hull? KnownRodRoom(Character npc, Item rod) =>
        KnownRodPlace(npc, rod)?.Room;

    internal ThreatPlace? KnownRodPlace(Character npc, Item rod) =>
        KnownRod(npc, rod)?.PlanningPlace;

    internal bool KnowsRodAt(Character npc, Item rod, Hull? room) =>
        KnownRod(npc, rod) is { } known && known.Place.Room == room;

    internal bool RodCrossing(Character npc, Item rod, Hull room) =>
        KnownRod(npc, rod)?.Movement.Crossing(room, Timing.TotalTimeUnpaused) == true;

    private Knowledge? KnownRod(Character npc, Item rod) =>
        listeners.TryGetValue(npc, out var listener) && listener.Scope == Scope(npc.CurrentHull) &&
        listener.Known.GetValueOrDefault(new(RadiationThreatKind.ExposedRod, rod)) is { ClearedLocation: false } known
            ? known : null;

    internal void ConfirmDecontamination(Character target)
    {
        var key = new ThreatKey(RadiationThreatKind.GeigerDetected, target);
        foreach (var (npc, listener) in listeners)
        {
            if (!listener.Known.Remove(key)) { continue; }
            if (npc == target) { avoidance.Stop(npc, AvoidanceMode.ContaminatedWait); }
            if (!listener.Known.Values.Any(known => IsDangerFor(npc, known)))
            {
                avoidance.Stop(npc, AvoidanceMode.Geiger);
                avoidance.Stop(npc, AvoidanceMode.GeigerIdle);
            }
        }
        foreach (var history in counterHistory.Values.Where(history => history.Emitter == target))
        {
            history.Emitter = null;
            history.ConfirmedAt = double.NegativeInfinity;
            history.LastNearAt = double.NegativeInfinity;
            history.LastNearPlace = null;
        }
        candidates = candidates.Where(candidate => candidate.Entity != target).ToArray();
        nextSourceScan = 0;
        if (threats.Remove(key, out var threat))
        {
            events.Publish(new ThreatResolved(threat.Current));
        }
    }

    internal bool IsCounterActive(Character npc, Item counter) => readings?.Carriers.GetValueOrDefault(counter) == npc;

    internal bool WasCounterQuiet(Character npc, Item counter, double since) => IsCounterActive(npc, counter) &&
        lastAudible.GetValueOrDefault(counter, double.NegativeInfinity) < since;

    internal bool HasKnownSourceNearby(Character npc, Hull room) => listeners.TryGetValue(npc, out var listener) &&
        listener.Scope == Scope(room) && listener.Known.Values.Any(known => !known.ClearedLocation &&
            known.LastSeen.Level >= RadiationLevel.Medium && (known.Place.Room == room ||
                (known.Threat.Key.Kind == RadiationThreatKind.ExposedRod
                    ? known.Threat.Key.Entity is Item rod && ExposedRod.GetCarrier(rod) != npc &&
                      Vector2.DistanceSquared(npc.WorldPosition, known.Place.WorldPosition) <=
                          known.LastSeen.Range * known.LastSeen.Range
                    : known.Threat.Key.Entity is { Removed: false } entity && CurrentPlace(entity) is { } actual &&
                      Scope(actual.Room) == listener.Scope &&
                      Vector2.DistanceSquared(npc.WorldPosition, actual.WorldPosition) <= 250 * 250 && CanObserve(npc, entity))));

    internal IndirectRadiationResponse(ThreatEvents events, RadiationThreats sources, ThreatAvoidance avoidance)
    {
        this.events = events;
        this.sources = sources;
        this.avoidance = avoidance;
        events.Raised += Announce;
        events.Raised += ShareKnowledge;
    }

    private void ObserveRods(CleanupAssignments cleanup)
    {
        var rods = sources.Rods;
        foreach (var (key, threat) in threats.ToArray())
        {
            if (key.Kind != RadiationThreatKind.ExposedRod || key.Entity is not Item rod ||
                rods.ContainsKey(rod)) { continue; }
            foreach (var npc in listeners.Keys) { ClearKnowledge(npc, threat, threat.Place, locationOnly: false); }
            threats.Remove(key);
        }

        double now = Timing.TotalTimeUnpaused;
        foreach (var source in rods.Values)
        {
            if (source.Description.Place is not { } place || Scope(place.Room) is not { } scope) { continue; }
            var witnesses = Character.CharacterList.Where(npc => npc != source.Carrier && CanListen(npc, scope) &&
                Scope(npc.CurrentHull) == scope && source.CanBeSeenBy(npc)).ToArray();
            if (witnesses.Length == 0) { continue; }
            bool cleanupCarrier = source.Carrier is { } carrier && cleanup.IsCarryingForCleanup(source.Rod, carrier);
            Observe(source.Description.Key, place, scope, witnesses, source.Description.Level, source.Description.Range, now,
                (source, cleanupCarrier));
        }
    }

    internal void Update(float deltaTime, CleanupAssignments cleanup)
    {
        untilUpdate -= deltaTime;
        if (untilUpdate > 0) { return; }
        untilUpdate = Math.Max(0, untilUpdate + UpdateInterval);
        if (GameMain.GameSession is not { RoundEnding: false } || Level.Loaded == null) { return; }
        ObserveRods(cleanup);
        readings ??= new GeigerReadings();
        if (readings.Available)
        {
            Samples++;
            readings.Sample();
        }
        double now = Timing.TotalTimeUnpaused;
        foreach (var (counter, history) in counterHistory.ToArray())
        {
            if (counter.Removed || counter.ParentInventory?.Owner != history.Carrier ||
                now - history.ConfirmedAt > RememberedEmitterSeconds && now - history.ProvisionalAt > ProvisionalSignalSeconds)
            {
                counterHistory.Remove(counter);
            }
        }
        if (readings.Carriers.Count == 0 && threats.Count == 0 && listeners.Count == 0) { return; }
        foreach (var (counter, carrier) in readings.Carriers)
        {
            var level = readings.LevelAt(carrier);
            if (level > RadiationLevel.Quiet) { lastAudible[counter] = now; }
            if (counterHistory.TryGetValue(counter, out var history) && history.Emitter is { } emitter &&
                RadiationSources.IsContaminatedEmitter(emitter) &&
                NearbyEmitter(emitter, carrier, RadiationSources.ContaminatedCharacterRange) && CurrentPlace(emitter) is { } near)
            {
                history.LastNearAt = now;
                history.LastNearPlace = near;
            }
            if (level < RadiationLevel.Medium)
            {
                nextMeasurement.Remove(counter);
                continue;
            }
            var freshLevel = readings.FreshLevelAt(carrier);
            if (freshLevel < RadiationLevel.Medium || now < nextMeasurement.GetValueOrDefault(counter) ||
                Scope(carrier.CurrentHull) is not { } scope) { continue; }
            nextMeasurement[counter] = now + 1;
            Measure(counter, carrier, scope, freshLevel, now);
        }

        foreach (var counter in nextMeasurement.Keys.Where(counter => !readings.Carriers.ContainsKey(counter)).ToArray())
        {
            nextMeasurement.Remove(counter);
        }
        foreach (var counter in lastAudible.Keys.Where(counter => !readings.Carriers.ContainsKey(counter)).ToArray())
        {
            lastAudible.Remove(counter);
        }
        foreach (var threat in threats.Values.ToArray()) { CheckSilence(threat, now); }
        foreach (var (npc, listener) in listeners.ToArray())
        {
            if (npc.Removed || npc.IsDead ||
                (listener.Known.Count == 0 && IsAwaitingSelfTreatment?.Invoke(npc) != true &&
                    avoidance.Get(npc, AvoidanceMode.Geiger) == null &&
                    avoidance.Get(npc, AvoidanceMode.ContaminatedWait) == null &&
                    avoidance.Get(npc, AvoidanceMode.GeigerIdle) == null))
            {
                StopMovement(npc);
                listeners.Remove(npc);
                continue;
            }
            if (Scope(npc.CurrentHull) is not { } scope || !CanListen(npc, scope))
            {
                StopMovement(npc);
                continue;
            }
            if (scope != listener.Scope)
            {
                StopMovement(npc);
                listener.Scope = scope;
            }
            UpdateListener(npc, listener, now);
        }
    }

    internal void Reset()
    {
        avoidance.Reset(AvoidanceMode.Geiger);
        avoidance.Reset(AvoidanceMode.GeigerIdle);
        avoidance.Reset(AvoidanceMode.ContaminatedWait);
        listeners.Clear();
        threats.Clear();
        nextMeasurement.Clear();
        lastAudible.Clear();
        counterHistory.Clear();
        candidates = Array.Empty<RadiationSources.Source>();
        nextSourceScan = 0;
        untilUpdate = 0;
        readings = null;
    }

    private void StopMovement(Character npc)
    {
        avoidance.Stop(npc, AvoidanceMode.Geiger);
        avoidance.Stop(npc, AvoidanceMode.GeigerIdle);
        avoidance.Stop(npc, AvoidanceMode.ContaminatedWait);
    }

    private void Measure(Item counter, Character carrier, Submarine scope, RadiationLevel level, double now)
    {
        var witnesses = Character.CharacterList.Where(npc => CanListen(npc, scope) && Scope(npc.CurrentHull) == scope &&
            Vector2.DistanceSquared(npc.WorldPosition, carrier.WorldPosition) <= HearingRange * HearingRange).ToArray();
        if (witnesses.Length == 0) { return; }
        if (now >= nextSourceScan)
        {
            nextSourceScan = now + 1;
            SourceScans++;
            candidates = RadiationSources.Capture(sources.Rods).ToArray();
        }

        var matchedRods = new Dictionary<Item, (ThreatPlace Place, float Range)>();
        var matched = new Dictionary<Entity, (ThreatPlace Place, float Range)>();
        foreach (var candidate in candidates)
        {
            if (Match(candidate.Entity, candidate.Range) is not { } place) { continue; }
            if (candidate.IsRod && candidate.Entity is Item rod)
            {
                if (sources.Rods.ContainsKey(rod)) { matchedRods[rod] = (place, candidate.Range); }
                continue;
            }
            matched[candidate.Entity] = (place, candidate.Range);
        }
        bool explicitRod = matchedRods.Count != 0;
        if (!counterHistory.TryGetValue(counter, out var history))
        {
            counterHistory[counter] = history = new CounterHistory(carrier);
        }
        if (matched.Count == 0 && !explicitRod)
        {
            // Resolve a new pulse from the character's live position before creating an anonymous site.
            foreach (var character in Character.CharacterList)
            {
                if (RadiationSources.IsContaminatedEmitter(character) &&
                    Match(character, RadiationSources.ContaminatedCharacterRange) is { } exact)
                {
                    matched[character] = (exact, RadiationSources.ContaminatedCharacterRange);
                }
            }
        }
        if (matched.Count == 0 && !explicitRod && now - history.ConfirmedAt <= RememberedEmitterSeconds &&
            history.Emitter is { } previous && RadiationSources.IsContaminatedEmitter(previous) &&
            CurrentPlace(previous) is { } remembered && Scope(remembered.Room) == scope &&
            (NearbyEmitter(previous, carrier, PulseConfirmationRange) ||
             now - history.LastNearAt <= PulseTailSeconds && history.LastNearPlace is { } lastNear && SameArea(lastNear, remembered)))
        {
            // The ER sound can start just after the counter carrier steps past the emission radius.
            matched[previous] = (remembered, RadiationSources.ContaminatedCharacterRange);
        }
        if (explicitRod || matched.Count > 0 && (matched.Count != 1 ||
                matched.Keys.Single() is not Character living || !RadiationSources.IsContaminatedEmitter(living)))
        {
            history.Emitter = null;
            history.ConfirmedAt = double.NegativeInfinity;
            history.LastNearAt = double.NegativeInfinity;
        }
        foreach (var (entity, match) in matched)
        {
            var threat = Observe(new ThreatKey(RadiationThreatKind.GeigerDetected, entity), match.Place, scope, witnesses,
                level, match.Range, now);
            if (matched.Count == 1 && !explicitRod && entity is Character character && RadiationSources.IsContaminatedEmitter(character))
            {
                if (history.Emitter != character) { history.LastNearAt = double.NegativeInfinity; }
                history.Emitter = character;
                history.ConfirmedAt = now;
                if (NearbyEmitter(character, carrier, RadiationSources.ContaminatedCharacterRange))
                {
                    history.LastNearAt = now;
                    history.LastNearPlace = match.Place;
                }
                ResolveProvisional(counter, history, threat, now);
            }
        }
        if (matched.Count == 0 && matchedRods.Count == 1)
        {
            var (rod, match) = matchedRods.Single();
            var source = sources.Rods[rod];
            var threat = Observe(source.Description.Key, match.Place, scope, witnesses, level, source.Description.Range, now);
            ResolveProvisional(counter, history, threat, now);
        }
        else if (matched.Count == 0 && carrier.CurrentHull is { } hull)
        {
            var place = ThreatPlace.At(hull, carrier.WorldPosition);
            // ER can still play the tail of a reading after the emitter stops. Keep the local
            // alarm rather than logging an extra unknown source at the same measurement point.
            var nearby = threats.Values.FirstOrDefault(threat => threat.Key.Kind == RadiationThreatKind.GeigerDetected &&
                !threat.Cleared && threat.Scope == scope &&
                SameArea(threat.Place, place) && !threat.ClearedLocations.Any(old => SameArea(old, place)));
            if (nearby != null)
            {
                ObserveUnknown(nearby.Key, nearby.Place, nearby.Current.Range);
                return;
            }
            var cell = new Point((int)MathF.Floor(place.Offset.X / 150), (int)MathF.Floor(place.Offset.Y / 150));
            ObserveUnknown(new ThreatKey(RadiationThreatKind.GeigerDetected, null, hull, cell), place, 325);
        }

        ThreatPlace? Match(Entity entity, float range)
        {
            if (entity.Removed || entity is Character character &&
                !(character.IsDead ? RadiationSources.CorpseEmitters(character).Any() :
                    RadiationSources.IsContaminatedEmitter(character)))
            {
                return null;
            }
            var (room, position) = RadiationSources.Locate(entity);
            return room != null && Scope(room) == scope &&
                Vector2.DistanceSquared(position, carrier.WorldPosition) <= range * range &&
                (room == carrier.CurrentHull || carrier.CanSeeTarget(entity))
                ? ThreatPlace.At(room, position) : null;
        }

        void ObserveUnknown(ThreatKey key, ThreatPlace location, float range)
        {
            var observed = Observe(key, location, scope, witnesses, level, range, now);
            if (key.Entity != null) { return; }
            if (observed.ProvisionalCounter == null && !observed.SharedProvisional) { observed.ProvisionalCounter = counter; }
            if (observed.ProvisionalCounter != counter) { observed.SharedProvisional = true; }
            history.Provisional = observed;
            history.ProvisionalAt = now;
        }
    }

    private static bool NearbyEmitter(Character source, Character carrier, float range)
    {
        if (source.CurrentHull is not { } sourceRoom || carrier.CurrentHull is not { } carrierRoom ||
            Vector2.DistanceSquared(source.WorldPosition, carrier.WorldPosition) > range * range)
        {
            return false;
        }
        return sourceRoom == carrierRoom || carrier.CanSeeTarget(source) ||
            Gap.GapList.Any(gap => gap.IsRoomToRoom && gap.Open > 0 &&
                gap.linkedTo.Contains(sourceRoom) && gap.linkedTo.Contains(carrierRoom));
    }

    private void ResolveProvisional(Item counter, CounterHistory history, Threat identified, double now)
    {
        if (history.Provisional is not { } point || now - point.CreatedAt > ProvisionalSignalSeconds ||
            point.ProvisionalCounter != counter || point.SharedProvisional || point.Scope != identified.Scope ||
            point.Place.Room != identified.Place.Room ||
            Vector2.DistanceSquared(point.Place.Offset, identified.Place.Offset) >
                PulseConfirmationRange * PulseConfirmationRange ||
            !ReferenceEquals(threats.GetValueOrDefault(point.Key), point))
        {
            return;
        }
        threats.Remove(point.Key);
        history.Provisional = null;
        foreach (var listener in listeners.Values)
        {
            if (listener.Known.TryGetValue(point.Key, out var known) && known.Threat == point)
            {
                listener.Known.Remove(point.Key);
                listener.Known.TryAdd(identified.Key, new Knowledge(identified));
            }
        }
    }

    private Threat Observe(ThreatKey key, ThreatPlace place, Submarine scope, Character[] witnesses, RadiationLevel level,
        float range, double now, (ExposedRod Source, bool CleanupCarrier)? sighting = null)
    {
        var observation = new RadiationThreat(key, place, range, level);
        ThreatObservation? change;
        bool detectedAgain = false;
        if (threats.TryGetValue(key, out var previous) && key.Kind == RadiationThreatKind.ExposedRod &&
            previous.Current.Level > observation.Level)
        {
            observation = observation with { Level = previous.Current.Level };
        }
        if (!threats.TryGetValue(key, out var threat) || threat.Cleared)
        {
            threat = new Threat(observation, scope, now);
            threats[key] = threat;
            change = new ThreatDetected(observation);
        }
        else
        {
            detectedAgain = threat.ClearedLocations.RemoveAll(old => SameArea(old, place)) > 0;
            change = detectedAgain ? new ThreatDetected(observation) :
                !SameArea(threat.Place, place) ? new ThreatMoved(observation) : null;
        }
        threat.Scope = scope;
        threat.Current = observation;
        threat.ReportMovement.Update(place, now);
        threat.QuietCounter = null;
        if (detectedAgain) { threat.ReportedPlace = null; }
        foreach (var witness in witnesses) { Learn(witness, scope, threat); }
        if (change != null && key.Kind != RadiationThreatKind.ExposedRod) { events.Publish(change); }

        var speaker = SelectReporter(witnesses, scope);
        if (speaker == null) { return threat; }
        if (key.Kind == RadiationThreatKind.ExposedRod)
        {
            var presentation = sighting is { } seen ? (seen.Source.Carrier, seen.Source.Rod.ParentInventory != null)
                : ((Character?)null, false);
            bool changedPresentation = sighting.HasValue && threat.LastSighting is { } last && last != presentation;
            if ((threat.ReportedPlace is { } old && !changedPresentation && !detectedAgain &&
                    (old.Room == place.Room || threat.ReportMovement.Stable.Room != place.Room)) ||
                sighting is { CleanupCarrier: true })
            {
                return threat;
            }
            threat.LastSighting = sighting.HasValue ? presentation : null;
        }
        else if (threat.ReportedPlace is { } reported && (SameArea(reported, place) || now < threat.NextReport))
        {
            return threat;
        }
        ThreatObservation report = threat.ReportedPlace.HasValue ? new ThreatMoved(observation) : new ThreatDetected(observation);
        threat.ReportedPlace = place;
        threat.NextReport = now + 10;
        if (sighting is { } visual)
        {
            events.Publish(new ThreatReported(report, speaker, scope, !scope.Info.IsOutpost && ChatMessage.CanUseRadio(speaker),
                visual.Source));
        }
        else { Report(report, speaker, scope); }
        return threat;
    }

    private void CheckSilence(Threat threat, double now)
    {
        if (readings == null || now < threat.NextClearCheck) { return; }
        if (threat.Cleared && !listeners.Values.Any(listener =>
                listener.Known.TryGetValue(threat.Key, out var known) && known.Threat == threat))
        {
            threats.Remove(threat.Key);
            return;
        }
        ThreatPlace? actual = CurrentPlace(threat.Key.Entity);
        foreach (var (counter, carrier) in readings.Carriers)
        {
            if (readings.LevelAt(carrier) != RadiationLevel.Quiet || Scope(carrier.CurrentHull) is not { } scope ||
                VerificationPlace(carrier, threat, actual) is not { } verification) { continue; }
            var (place, locationOnly) = verification;

            if (threat.QuietCounter != counter || !SameArea(threat.QuietPlace, place) ||
                now - threat.QuietLastSample > UpdateInterval * 1.75 || threat.LocationOnly != locationOnly)
            {
                threat.QuietCounter = counter;
                threat.QuietPlace = place;
                threat.QuietSince = now;
                threat.LocationOnly = locationOnly;
            }
            threat.QuietLastSample = now;
            if (now - threat.QuietSince < SilenceDuration) { return; }
            var witnesses = Character.CharacterList.Where(npc => CanListen(npc, scope) && Scope(npc.CurrentHull) == scope &&
                Vector2.DistanceSquared(npc.WorldPosition, carrier.WorldPosition) <= HearingRange * HearingRange).ToArray();
            var speaker = SelectReporter(witnesses, scope);
            bool alreadyReported = locationOnly ? threat.ClearedLocations.Any(old => SameArea(old, place)) : threat.Cleared;
            if (!alreadyReported && speaker != null)
            {
                var resolved = new ThreatResolved(threat.Current with { Place = place }, locationOnly);
                events.Publish(resolved);
                Report(resolved, speaker, scope);
                if (locationOnly) { threat.ClearedLocations.Add(place); }
                else { threat.Cleared = true; }
            }
            foreach (var witness in witnesses) { ClearKnowledge(witness, threat, place, locationOnly); }
            threat.NextClearCheck = now + 1;
            return;
        }
        threat.QuietCounter = null;
    }

    private static bool CanVerify(Character carrier, ThreatPlace place) => carrier.CurrentHull == place.Room &&
        Vector2.DistanceSquared(carrier.WorldPosition, place.WorldPosition) <= VerificationRange * VerificationRange;

    private (ThreatPlace Place, bool LocationOnly)? VerificationPlace(Character carrier, Threat threat, ThreatPlace? actual)
    {
        if (threat.Key.Kind != RadiationThreatKind.ExposedRod && actual is { } current && CanVerify(carrier, current) &&
            threat.Key.Entity is ISpatialEntity entity && carrier.CanSeeTarget(entity))
        {
            return (current, false);
        }
        if (threat.Key.Kind != RadiationThreatKind.ExposedRod &&
            (threat.Key.Entity == null || threat.Key.Entity.Removed) && CanVerify(carrier, threat.Place))
        {
            return (threat.Place, false);
        }
        foreach (var listener in listeners.Values)
        {
            if (listener.Known.TryGetValue(threat.Key, out var known) && known.Threat == threat && !known.ClearedLocation &&
                CanVerify(carrier, known.Place) && (!actual.HasValue || !SameArea(actual.Value, known.Place)))
            {
                return (known.Place, true);
            }
        }
        return null;
    }

    private void Report(ThreatObservation observation, Character speaker, Submarine scope) =>
        events.Publish(new ThreatReported(observation, speaker, scope, !scope.Info.IsOutpost && ChatMessage.CanUseRadio(speaker)));

    private void Announce(ThreatEvent occurrence)
    {
        if (occurrence is not ThreatReported { Observation.Threat.Place: { } place } report)
        {
            return;
        }
        if (report.Sighting is { } rod)
        {
            if (!(report.Scope.Info.IsOutpost && rod.Carrier is { IsOnPlayerTeam: true }))
            {
                events.Publish(new RodSighted(rod, report.Speaker, report.Radio));
            }
            return;
        }
        var observation = report.Observation;
        bool clear = observation is ThreatResolved;
        if (clear) { AllClears++; }
        else { Announcements++; }
        var channel = report.Radio ? ChatMessageType.Radio : ChatMessageType.Default;
        Entity? entity = observation.Threat.Key.Entity;
        bool point = observation is ThreatResolved { LocationOnly: true } || entity == null || RadiationSources.IsAreaEmitter(entity);
        string line = clear ? (point ? "clear.location" : "clear.source") : (point ? "warning.location" : "warning.source");
        string source = entity switch { Character npc => npc.DisplayName, Item item => item.Name, _ => "" };
        report.Speaker.Speak(TextManager.Get("enhancedreactorai.radiation." + line).Value
            .Replace("[source]", source).Replace("[room]", place.Room.DisplayName.Value), channel);
    }

    private void ShareKnowledge(ThreatEvent occurrence)
    {
        if (occurrence is not ThreatReported { Observation.Threat.Place: { } place } report ||
            !threats.TryGetValue(report.Observation.Threat.Key, out var threat)) { return; }
        foreach (var npc in Character.CharacterList)
        {
            if (!CanListen(npc, report.Scope) || Scope(npc.CurrentHull) != report.Scope ||
                (npc != report.Speaker && !report.Scope.Info.IsOutpost && !CanReceive(report.Speaker, npc, report.Radio))) { continue; }
            if (report.Observation is ThreatResolved resolved) { ClearKnowledge(npc, threat, place, resolved.LocationOnly); }
            else { Learn(npc, report.Scope, threat); }
        }
    }

    private void ClearKnowledge(Character npc, Threat threat, ThreatPlace place, bool locationOnly)
    {
        if (!listeners.TryGetValue(npc, out var listener) || !listener.Known.TryGetValue(threat.Key, out var known) ||
            known.Threat != threat) { return; }
        if (!locationOnly) { listener.Known.Remove(threat.Key); }
        else if (SameArea(known.Place, place)) { known.ClearedLocation = true; }
    }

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

    private void Learn(Character npc, Submarine scope, Threat threat)
    {
        if (!listeners.TryGetValue(npc, out var listener))
        {
            listener = new Listener(scope);
            listeners.Add(npc, listener);
        }
        if (!listener.Known.TryGetValue(threat.Key, out var known) || known.Threat != threat)
        {
            listener.Known[threat.Key] = new Knowledge(threat);
        }
        else
        {
            known.LastSeen = threat.Current;
            known.ClearedLocation = false;
            known.Movement.Update(known.Place, Timing.TotalTimeUnpaused);
        }
    }

    private void UpdateListener(Character npc, Listener listener, double now)
    {
        if (npc.AIController is not HumanAIController ai || npc.CurrentHull is not { } room) { return; }
        foreach (var known in listener.Known.Values)
        {
            if (known.Threat.Key.Kind != RadiationThreatKind.ExposedRod &&
                known.Threat.Key.Entity is { } entity && CurrentPlace(entity) is { } current &&
                (current.Room != known.Place.Room || Vector2.DistanceSquared(current.Offset, known.Place.Offset) > 16 * 16) &&
                Scope(current.Room) == listener.Scope &&
                Vector2.DistanceSquared(npc.WorldPosition, current.WorldPosition) <= ObservationRange * ObservationRange &&
                CanObserve(npc, entity))
            {
                if (!SameArea(known.Place, current)) { known.ClearedLocation = false; }
                known.LastSeen = known.LastSeen with { Place = current };
            }
            if (known.Threat.Key.Entity is Character or Item && !RadiationSources.IsAreaEmitter(known.Threat.Key.Entity))
            {
                known.Movement.Update(known.Place, now);
            }
        }

        var manager = ai.ObjectiveManager;
        var objective = manager.CurrentObjective;
        var task = avoidance.Get(npc, AvoidanceMode.Geiger);
        var wait = avoidance.Get(npc, AvoidanceMode.ContaminatedWait);
        var idleDetour = avoidance.Get(npc, AvoidanceMode.GeigerIdle);
        if (npc.IsIncapacitated || npc.IsHandcuffed || manager.CurrentOrder != null ||
            ThreatAvoidance.HasEmergencyWork(npc) ||
            (objective is { Abandon: false, IsCompleted: false } && objective != task?.Goal && objective != wait?.Goal &&
                objective != idleDetour?.Goal &&
                !(objective is AIObjectiveIdle idle && (idle.Behavior != AIObjectiveIdle.BehaviorType.StayInHull || npc.IsEscorted))))
        {
            StopMovement(npc);
            return;
        }

        bool HasRod(Hull hull) => listener.Known.Values.Any(known => known.Threat.Key.Kind == RadiationThreatKind.ExposedRod &&
            IsDangerFor(npc, known) && known.PlanningPlace.Room == hull);
        bool Blocked(Hull hull) => listener.Known.Values.Any(known => IsDangerFor(npc, known) &&
                (known.PlanningPlace.Room == hull || known.Movement.Crossing(hull, Timing.TotalTimeUnpaused)));
        bool danger = listener.Known.Values.Any(known => known.Threat.Key.Kind != RadiationThreatKind.ExposedRod &&
            IsDangerFor(npc, known) && known.PlanningPlace.Room == room);
        bool knowsOwnContamination = IsAwaitingSelfTreatment?.Invoke(npc) == true ||
            listener.Known.Values.Any(known => !known.ClearedLocation &&
            known.LastSeen.Level >= RadiationLevel.Medium && known.Threat.Key.Entity == npc);
        if (knowsOwnContamination && !danger && ThreatAvoidance.IsSafeFor(npc, room) && !HasRod(room))
        {
            avoidance.Stop(npc, AvoidanceMode.Geiger);
            avoidance.Stop(npc, AvoidanceMode.GeigerIdle);
            avoidance.Move(npc, room, room, AvoidanceMode.ContaminatedWait);
            return;
        }
        avoidance.Stop(npc, AvoidanceMode.ContaminatedWait);
        if (task is { Goal: { Abandon: false, IsCompleted: false } } &&
            !task.HasArrived(npc) && ThreatAvoidance.IsSafeFor(npc, task.Refuge) && !Blocked(task.Refuge) &&
            UnsafePathRoom(ai, hull => hull != room && Blocked(hull)) == null)
        {
            return;
        }
        avoidance.Stop(npc, AvoidanceMode.Geiger);
        if (!danger)
        {
            GuardIdleRoute(npc, listener, room, ai, objective as AIObjectiveIdle, idleDetour, Blocked, now);
            return;
        }
        avoidance.Stop(npc, AvoidanceMode.GeigerIdle);
        if (now < listener.RetryAt) { return; }
        listener.RetryAt = now + 2;
        RefugeSearches++;
        var anchor = avoidance.FindGroundDestination(npc, room, Blocked, allowCurrentRoom: false);
        if (anchor?.CurrentHull is not { } refuge) { return; }
        avoidance.Move(npc, refuge, room, AvoidanceMode.Geiger, anchor: anchor,
            allowNode: point => point.CurrentHull is { } hull && (hull == npc.CurrentHull || !Blocked(hull)));
    }

    private void GuardIdleRoute(Character npc, Listener listener, Hull room, HumanAIController ai, AIObjectiveIdle? idle,
        ThreatAvoidance.Task? detour, Func<Hull, bool> blocked, double now)
    {
        if (!listener.Known.Values.Any(known => IsDangerFor(npc, known)))
        {
            avoidance.Stop(npc, AvoidanceMode.GeigerIdle);
            return;
        }
        if (detour != null)
        {
            if (detour.SourceRoom is not { } avoided || !blocked(avoided) ||
                !ThreatAvoidance.IsSafeFor(npc, detour.Refuge) || blocked(detour.Refuge))
            {
                avoidance.Stop(npc, AvoidanceMode.GeigerIdle);
                return;
            }
            if (!detour.Goal.Abandon && !detour.Goal.IsCompleted &&
                (detour.Hold ? now < detour.Until : !detour.HasArrived(npc)) &&
                UnsafePathRoom(ai, blocked) == null) { return; }
            avoidance.Stop(npc, AvoidanceMode.GeigerIdle);
            if (!detour.Hold && detour.HasArrived(npc)) { return; }
        }

        Hull? unsafeRoom = detour?.SourceRoom;
        if (idle != null)
        {
            unsafeRoom = idle.TargetHull is { } target && blocked(target) ? target : UnsafePathRoom(ai, blocked);
            // Free wandering may have no path when it reaches the lip of a ladder or an open doorway.
            if (unsafeRoom == null && ai.PathSteering.CurrentPath is not { Unreachable: false, Finished: false })
            {
                unsafeRoom = Gap.GapList.Where(gap => gap.IsRoomToRoom &&
                        Vector2.DistanceSquared(gap.WorldPosition, npc.WorldPosition) <= 100 * 100 &&
                        gap.linkedTo.Contains(room))
                    .SelectMany(gap => gap.linkedTo.OfType<Hull>())
                    .FirstOrDefault(hull => hull != room && blocked(hull));
            }
        }
        if (unsafeRoom == null) { return; }

        ai.SteeringManager.Reset();
        ai.PathSteering.ResetPath();
        idle?.Reset();
        var anchor = avoidance.FindGroundDestination(npc, room, blocked, allowCurrentRoom: false);
        bool hold = anchor == null;
        if (hold && npc.IsClimbing)
        {
            anchor = avoidance.FindGroundDestination(npc, room, blocked, allowCurrentRoom: true);
        }
        var refuge = anchor?.CurrentHull ?? room;
        if (!ThreatAvoidance.IsSafeFor(npc, refuge) || blocked(refuge)) { return; }
        avoidance.Move(npc, refuge, unsafeRoom, AvoidanceMode.GeigerIdle, hold ? now + 2 : double.PositiveInfinity,
            anchor, point => point.CurrentHull is { } hull && !blocked(hull), hold);
    }

    private static Hull? UnsafePathRoom(HumanAIController ai, Func<Hull, bool> blocked) =>
        ai.PathSteering.CurrentPath is { Unreachable: false, Finished: false } path
            ? path.Nodes.Skip(Math.Max(0, path.CurrentIndex)).Select(point => point.CurrentHull).OfType<Hull>().FirstOrDefault(blocked)
            : null;

    internal bool IsKnownDanger(Character npc, Hull room) =>
        listeners.TryGetValue(npc, out var listener) && IsKnownDanger(npc, listener, room, room.WorldPosition);

    internal bool IsPendingDanger(Character npc, Hull room) => listeners.TryGetValue(npc, out var listener) &&
        listener.Known.Values.Any(known => IsDangerFor(npc, known) && known.Movement.Crossing(room, Timing.TotalTimeUnpaused));

    private static bool IsKnownDanger(Character npc, Listener listener, Hull room, Vector2 position) =>
        listener.Known.Values.Any(known => IsDangerFor(npc, known) && known.PlanningPlace.Room == room &&
            (known.Threat.Key.Kind == RadiationThreatKind.ExposedRod ||
             Vector2.DistanceSquared(position, known.PlanningPlace.WorldPosition) <= known.LastSeen.Range * known.LastSeen.Range));

    private static bool IsDangerFor(Character npc, Knowledge known) => !known.ClearedLocation &&
        known.LastSeen.Level >= RadiationLevel.Medium && known.Threat.Key.Entity != npc &&
        (known.Threat.Key.Kind != RadiationThreatKind.ExposedRod || known.Threat.Key.Entity is not Item rod ||
         ExposedRod.GetCarrier(rod) != npc);

    private static bool CanObserve(Character observer, Entity entity) =>
        (entity is not Item { ParentInventory: not null } item ||
            item.ParentInventory.Owner is Character carrier && carrier.HeldItems.Contains(item)) &&
        observer.CanSeeTarget(entity);

    private static bool CanListen(Character npc) => npc.IsBot && !npc.Removed && !npc.IsDead && npc.AIController is HumanAIController;

    private static bool CanListen(Character npc, Submarine scope) => CanListen(npc) &&
        (scope.Info.IsOutpost || npc.IsOnFriendlyTeam(scope.TeamID));

    private static bool CanReport(Character npc) => npc.CanSpeak && !npc.IsIncapacitated && npc.SpeechImpediment < 100;

    private static Character? SelectReporter(Character[] witnesses, Submarine scope) =>
        (scope.Info.IsOutpost ? null : witnesses.FirstOrDefault(npc => CanReport(npc) && ChatMessage.CanUseRadio(npc))) ??
        witnesses.FirstOrDefault(CanReport);

    private static Submarine? Scope(Hull? hull)
    {
        if (hull?.Submarine is not { Removed: false } sub) { return null; }
        if (sub.Info.IsOutpost) { return Level.Loaded?.StartOutpost == sub ? sub : null; }
        return Submarine.MainSubs.FirstOrDefault(main => main != null && main.TeamID == sub.TeamID &&
            (main == sub || main.IsConnectedTo(sub)));
    }

    private static ThreatPlace? CurrentPlace(Entity? entity)
    {
        if (entity is not { Removed: false }) { return null; }
        var (room, position) = RadiationSources.Locate(entity);
        return room is { Removed: false } ? ThreatPlace.At(room, position) : null;
    }

    private static bool SameArea(ThreatPlace first, ThreatPlace second) => first.Room == second.Room &&
        Vector2.DistanceSquared(first.Offset, second.Offset) <= VerificationRange * VerificationRange;

    private sealed class Threat(RadiationThreat current, Submarine scope, double now)
    {
        internal ThreatKey Key => Current.Key;
        internal Submarine Scope = scope;
        internal double CreatedAt { get; } = now;
        internal RadiationThreat Current = current;
        internal ThreatPlace Place => Current.Place!.Value;
        internal ThreatPlace? ReportedPlace;
        internal readonly MovingThreatPlace ReportMovement = new(current.Place!.Value);
        internal (Character? Carrier, bool InInventory)? LastSighting;
        internal double NextReport;
        internal Item? QuietCounter;
        internal ThreatPlace QuietPlace;
        internal double QuietSince;
        internal double QuietLastSample;
        internal bool LocationOnly;
        internal bool Cleared;
        internal Item? ProvisionalCounter;
        internal bool SharedProvisional;
        internal double NextClearCheck;
        internal readonly List<ThreatPlace> ClearedLocations = new();
    }

    private sealed class CounterHistory(Character carrier)
    {
        internal Character Carrier { get; } = carrier;
        internal Character? Emitter;
        internal double ConfirmedAt = double.NegativeInfinity;
        internal double LastNearAt = double.NegativeInfinity;
        internal ThreatPlace? LastNearPlace;
        internal Threat? Provisional;
        internal double ProvisionalAt = double.NegativeInfinity;
    }

    private sealed class Knowledge(Threat threat)
    {
        internal readonly Threat Threat = threat;
        internal RadiationThreat LastSeen = threat.Current;
        internal ThreatPlace Place => LastSeen.Place!.Value;
        internal readonly MovingThreatPlace Movement = new(threat.Place);
        internal ThreatPlace PlanningPlace => Threat.Key.Entity is Character or Item && !RadiationSources.IsAreaEmitter(Threat.Key.Entity)
            ? Movement.Stable : Place;
        internal bool ClearedLocation;
    }

    private sealed class Listener(Submarine scope)
    {
        internal Submarine Scope = scope;
        internal readonly Dictionary<ThreatKey, Knowledge> Known = new();
        internal double RetryAt;
    }
}
