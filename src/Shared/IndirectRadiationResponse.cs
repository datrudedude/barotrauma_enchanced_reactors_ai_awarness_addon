using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Items.Components;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed partial class IndirectRadiationResponse
{
    private const float UpdateInterval = 0.25f;
    private const float HearingRange = 350;
    private const float ObservationRange = 650;
    private const float VerificationRange = 125;
    private const double SilenceDuration = 3;
    private const double RememberedEmitterSeconds = 10;
    private const double PulseTailSeconds = 0.9;
    private const double AnonymousLifetimeSeconds = 15;
    private const float PulseConfirmationRange = RadiationSources.ContaminatedCharacterRange + 60;
    private readonly ThreatEvents events;
    private readonly RadiationThreats sources;
    private readonly ThreatAvoidance avoidance;
    private readonly Dictionary<ThreatKey, Threat> threats = new();
    private readonly Dictionary<Character, Listener> listeners = new();
    private readonly Dictionary<Item, double> nextMeasurement = new();
    private readonly Dictionary<Item, double> lastAudible = new();
    private readonly Dictionary<Item, CounterHistory> counterHistory = new();
    private readonly HashSet<(Character Observer, Item Rod, Inventory Inventory)> inspected = new();
    private readonly ThreatReports reports;
    private RadiationSources.Source[] candidates = Array.Empty<RadiationSources.Source>();
    private GeigerReadings? readings;
    private float untilUpdate;
    private double nextSourceScan;

    internal IEnumerable<RadiationThreat> DebugThreats =>
        threats.Values.Where(t => !t.Cleared).Select(t => t.Current);

    internal readonly MerchantSafety Merchants = new();
    internal int Samples { get; private set; }
    internal int SourceScans { get; private set; }
    internal int RefugeSearches { get; private set; }
    internal int Announcements => reports.Announcements;
    internal int AllClears => reports.AllClears;
    internal bool SupportsCounters => readings?.Available == true;
    internal Func<Character, bool>? IsAwaitingSelfTreatment { get; set; }
    internal Func<Character, Character?> AssignedWorker { get; set; } = _ => null;

    internal bool NeedsSelfTreatment(Character npc) => IsAwaitingSelfTreatment?.Invoke(npc) == true ||
        listeners.TryGetValue(npc, out var listener) && listener.Scope == Scope(npc.CurrentHull) &&
        listener.Known.TryGetValue(new ThreatKey(RadiationThreatKind.GeigerDetected, npc), out var own) &&
        !own.ClearedLocation && (own.LastSeen.Level >= RadiationLevel.Medium ||
            RadiationSources.Contamination(npc) >= RadiationSources.AlertDose);

    internal IEnumerable<Character> KnownContamination(Character npc) =>
        listeners.TryGetValue(npc, out var listener) && listener.Scope == Scope(npc.CurrentHull)
            ? listener.Known.Values.Where(known => !known.ClearedLocation && !known.Threat.AwaitingSighting)
                .Select(known => known.Threat.Key.Entity).OfType<Character>()
            : Enumerable.Empty<Character>();

    internal bool HasMemory(Character npc) => listeners.TryGetValue(npc, out var listener) && listener.Known.Count > 0;

    internal RadiationThreat[] PlanningKnowledge(Character npc, Submarine? taskScope)
    {
        var scope = Scope(npc.CurrentHull) ?? taskScope;
        if (!listeners.TryGetValue(npc, out var listener) || listener.Scope != scope)
        {
            return Array.Empty<RadiationThreat>();
        }
        return listener.Known.Values.Where(known => !known.ClearedLocation && known.LastSeen.Level != RadiationLevel.Quiet &&
                !known.PlanningPlace.Room.Removed)
            .Select(known => known.LastSeen with { Place = known.PlanningPlace }).ToArray();
    }

    internal bool KnowsRodAt(Character npc, Item rod, Hull? room) =>
        KnownRod(npc, rod) is { } known && known.Place.Room == room;

    private Knowledge? KnownRod(Character npc, Item rod) =>
        listeners.TryGetValue(npc, out var listener) && listener.Scope == Scope(npc.CurrentHull) &&
        listener.Known.GetValueOrDefault(new(RadiationThreatKind.ExposedRod, rod)) is { ClearedLocation: false } known
            ? known : null;

    // ER spawns the corpse item after the living affliction can already be gone.
    private const double CorpseGraceSeconds = 2;

    internal bool AwaitingCorpseEmitter(Character target) => target.IsDead &&
        threats.TryGetValue(new ThreatKey(RadiationThreatKind.GeigerDetected, target), out var threat) &&
        !threat.Cleared && threat.WasLiving && !threat.CorpseConfirmed &&
        (threat.DiedAt == null || Timing.TotalTimeUnpaused - threat.DiedAt < CorpseGraceSeconds) &&
        !RadiationSources.CorpseEmitters(target).Any();

    private bool UpdateCorpse(Threat threat, double now)
    {
        if (!threat.WasLiving || threat.Cleared || threat.CorpseConfirmed ||
            threat.Key.Entity is not Character { IsDead: true } body) { return false; }
        bool first = threat.DiedAt == null;
        threat.DiedAt ??= now;
        bool emitter = !body.Removed && RadiationSources.CorpseEmitters(body).Any();
        if (body.Removed || !emitter && RadiationSources.Contamination(body) <= 0 &&
            now - threat.DiedAt >= CorpseGraceSeconds)
        {
            RecordTransition("Expired");
            events.Publish(new ThreatSourceEliminated(threat.Key));
            return true;
        }
        if ((first || emitter || !threat.BodyLocated) && CurrentPlace(body) is { } place &&
            Scope(place.Room) is { } scope)
        {
            threat.Scope = scope;
            threat.Current = threat.Current with { Place = place };
            threat.ReportMovement.Relocate(place);
            threat.QuietCounter = null;
            threat.ClearedLocations.Clear();
            threat.BodyLocated = true;
            threat.AwaitingSighting = false;
            threat.CorpseConfirmed = emitter;
            events.Publish(new ThreatMoved(threat.Current));
            foreach (var (npc, listener) in listeners)
            {
                if (npc.Removed || npc.IsDead || !listener.Known.TryGetValue(threat.Key, out var known) ||
                    known.Threat != threat || known.ClearedLocation) { continue; }
                known.Movement.Relocate(place);
                Learn(npc, listener.Scope, threat);
            }
            RecordTransition(emitter ? "EmitterConfirmed" : "AwaitingEmitter");
        }
        return !threat.CorpseConfirmed && now - threat.DiedAt < CorpseGraceSeconds;

        void RecordTransition(string state)
        {
            if (!Diagnostics.Enabled) { return; }
            try { DebugTelemetry.Current?.CorpseTransition(threat.Key, body, state); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
    }

    internal void ConfirmDecontamination(Character target)
    {
        ClearExposure(target);
        var key = new ThreatKey(RadiationThreatKind.GeigerDetected, target);
        if (threats.TryGetValue(key, out var current))
        {
            foreach (var (npc, listener) in listeners)
            {
                if (!ClearKnowledge(npc, current, current.Place, locationOnly: false)) { continue; }
                if (npc == target) { avoidance.Stop(npc, AvoidanceMode.ContaminatedWait); }
                if (!listener.Known.Values.Any(known => IsDangerFor(npc, known)))
                {
                    avoidance.Stop(npc, AvoidanceMode.Withdrawal);
                    avoidance.Stop(npc, AvoidanceMode.IdleDetour);
                }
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
            known.LastSeen.Level >= RadiationLevel.Low && (known.Place.Room == room ||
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
        reports = new ThreatReports(events);
        events.Raised += ShareKnowledge;
        events.Raised += occurrence =>
        {
            if (occurrence is ThreatSourceEliminated eliminated) { ClearSource(eliminated.Key); }
            // A pending bid may still point straight at a newly reported source.
            if (occurrence is ThreatKnowledgeChanged change && listeners.TryGetValue(change.Npc, out var listener))
            {
                listener.RetryAt = 0;
            }
        };
    }

    internal void InspectInventory(Character observer, Inventory? inventory)
    {
        if (inventory?.Owner is not Item container || !CanListen(observer) || observer.IsIncapacitated ||
            ExposedRod.IsShielding(container) || !observer.CanAccessInventory(inventory)) { return; }
        foreach (var rod in inventory.AllItems.Where(ExposedRod.IsExposed))
        {
            inspected.Add((observer, rod, inventory));
            if (Diagnostics.Detailed)
            {
                try { DebugTelemetry.Current?.Record("knowledge.inspect", observer, rod, new { container = container.ID }); }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
        }
    }

    private void ClearSource(ThreatKey key)
    {
        if (!threats.Remove(key, out var threat)) { return; }
        foreach (var npc in listeners.Keys) { ClearKnowledge(npc, threat, threat.Place, locationOnly: false); }
    }

    private bool SawInventory(Character npc, Item rod)
    {
        if (rod.ParentInventory is { Owner: Item container } inventory &&
            (inspected.Contains((npc, rod, inventory)) || npc.IsAnySelectedItem(container) &&
                !ExposedRod.IsShielding(container) && npc.CanAccessInventory(inventory)))
        {
            return true;
        }
        return rod.GetRootInventoryOwner() == npc && inspected.Any(entry => entry.Observer == npc && entry.Rod == rod);
    }

    internal bool RepairBlocked(Character npc, Item item)
    {
        if (item.CurrentHull is not { } room || item.GetComponent<Reactor>() == null ||
            !listeners.TryGetValue(npc, out var listener) || listener.Scope != Scope(room) ||
            listener.Scope != Scope(npc.CurrentHull)) { return false; }
        foreach (var known in listener.Known.Values)
        {
            if (known.ClearedLocation || known.Threat.Key.Kind != RadiationThreatKind.ExposedRod ||
                known.Place.Room != room || known.LastSeen.Level == RadiationLevel.Quiet) { continue; }
            if (Diagnostics.Enabled)
            {
                try { DebugTelemetry.Current?.Record("reactor.repairBlocked", npc, item,
                    new { room = room.ID, rod = known.Threat.Key.Entity?.ID }, repeat: true); }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
            return true;
        }
        return false;
    }

    internal bool KnowsLeak(Character npc, Item reactor) =>
        listeners.TryGetValue(npc, out var listener) && listener.Scope == Scope(npc.CurrentHull) &&
        listener.Known.GetValueOrDefault(new(RadiationThreatKind.GeigerDetected, reactor)) is { } known &&
        known.LeakingReactor(listener.Scope) != null;

    private void ObserveReactors()
    {
        foreach (var component in Powered.PoweredList)
        {
            if (component is not Reactor reactor || reactor.Item is not
                { Removed: false, ParentInventory: null, CurrentHull: { } room, OwnInventory: not null } item ||
                Scope(room) is not { } scope) { continue; }
            var key = new ThreatKey(RadiationThreatKind.GeigerDetected, item);
            threats.TryGetValue(key, out var previous);
            var level = item.ConditionPercentage < 75
                ? RadiationSources.ReactorLeak(item, reactor.AvailableFuel, item.OwnInventory.AllItems)
                : RadiationLevel.Quiet;
            if (level == RadiationLevel.Quiet && previous == null) { continue; }
            var witnesses = Character.CharacterList.Where(npc => CanListen(npc, scope) && !npc.IsIncapacitated &&
                GeigerSuspicion.IsVisibleNearby(npc, item, room)).ToArray();
            if (witnesses.Length == 0) { continue; }
            if (level != RadiationLevel.Quiet)
            {
                var observation = new RadiationThreat(key, ThreatPlace.At(room, item.WorldPosition), 1000, level)
                    { Profile = RadiationSourceProfile.Sample(item, 1000, level) };
                RecordObservation(observation, scope, witnesses, Timing.TotalTimeUnpaused, ObservationMethod.Visual);
                continue;
            }

            // A witness can verify the repair without a counter. Losing sight is not an all-clear.
            if (previous == null) { continue; }
            foreach (var npc in witnesses) { ClearKnowledge(npc, previous, previous.Place, false); }
            if (previous.Cleared || ThreatReports.SelectReporter(witnesses, scope) is not { } speaker) { continue; }
            previous.Cleared = true;
            var resolved = new ThreatResolved(previous.Current);
            events.Publish(resolved);
            reports.Publish(resolved, speaker, scope);
        }
    }

    private void ObserveRods(CleanupAssignments cleanup)
    {
        var rods = sources.Rods;
        foreach (var key in threats.Keys.ToArray())
        {
            if (key.Kind != RadiationThreatKind.ExposedRod || key.Entity is not Item rod ||
                rods.ContainsKey(rod) || cleanup.IsConfirming(rod)) { continue; }
            ClearSource(key);
        }

        double now = Timing.TotalTimeUnpaused;
        foreach (var source in rods.Values)
        {
            if (source.Description.Place is not { } place || Scope(place.Room) is not { } scope) { continue; }
            var witnesses = Character.CharacterList.Where(npc => CanListen(npc, scope) && !npc.IsIncapacitated &&
                Scope(npc.CurrentHull) == scope && (npc != source.Carrier && source.CanBeSeenBy(npc) ||
                    SawInventory(npc, source.Rod))).ToArray();
            if (witnesses.Length == 0) { continue; }
            bool cleanupCarrier = source.Carrier is { } carrier && cleanup.IsCarryingForCleanup(source.Rod, carrier);
            Observe(source.Description.Key, place, scope, witnesses, source.Description.Level, source.Description.Range, now,
                (source, cleanupCarrier));
        }
        inspected.Clear();
    }

    internal void Update(float deltaTime, CleanupAssignments cleanup, Action reviewTasks)
    {
        untilUpdate -= deltaTime;
        if (untilUpdate > 0) { return; }
        untilUpdate = Math.Max(0, untilUpdate + UpdateInterval);
        if (GameMain.GameSession is not { RoundEnding: false } || Level.Loaded == null) { return; }
        reports.BeginSample();
        ObserveRods(cleanup);
        ObserveReactors();
        readings ??= new GeigerReadings();
        if (readings.Available)
        {
            Samples++;
            readings.Sample();
        }
        double now = Timing.TotalTimeUnpaused;
        foreach (var (counter, history) in counterHistory.ToArray())
        {
            if (!IsCounterActive(history.Carrier, counter) ||
                now - history.ConfirmedAt > RememberedEmitterSeconds)
            {
                counterHistory.Remove(counter);
            }
        }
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
            if (level == RadiationLevel.Quiet)
            {
                nextMeasurement.Remove(counter);
                continue;
            }
            var freshLevel = readings.FreshLevelAt(counter);
            if (freshLevel == RadiationLevel.Quiet || now < nextMeasurement.GetValueOrDefault(counter) ||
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
        ObserveHealth(now);
        if (readings.Carriers.Count == 0 && threats.Count == 0 && listeners.Count == 0) { return; }
        foreach (var threat in threats.Values.ToArray())
        {
            if (!UpdateCorpse(threat, now)) { CheckSilence(threat, now); }
        }
        reviewTasks();
        foreach (var (npc, listener) in listeners.ToArray())
        {
            if (npc.Removed || npc.IsDead ||
                (listener.Known.Count == 0 && IsAwaitingSelfTreatment?.Invoke(npc) != true &&
                    avoidance.Get(npc, AvoidanceMode.Withdrawal) == null &&
                    avoidance.Get(npc, AvoidanceMode.ContaminatedWait) == null &&
                    avoidance.Get(npc, AvoidanceMode.IdleDetour) == null))
            {
                Merchants.Clear(npc);
                StopMovement(npc);
                listeners.Remove(npc);
                continue;
            }
            if (Scope(npc.CurrentHull) is not { } scope || !CanListen(npc, scope))
            {
                Merchants.Clear(npc);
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
        avoidance.Reset(AvoidanceMode.Withdrawal);
        avoidance.Reset(AvoidanceMode.IdleDetour);
        avoidance.Reset(AvoidanceMode.ContaminatedWait);
        Merchants.Reset();
        listeners.Clear();
        awareness.Clear();
        sicknessMaximum = null;
        threats.Clear();
        nextMeasurement.Clear();
        lastAudible.Clear();
        counterHistory.Clear();
        inspected.Clear();
        reports.BeginSample();
        candidates = Array.Empty<RadiationSources.Source>();
        nextSourceScan = 0;
        untilUpdate = 0;
        readings = null;
    }

    private void StopMovement(Character npc)
    {
        avoidance.Stop(npc, AvoidanceMode.Withdrawal);
        avoidance.Stop(npc, AvoidanceMode.IdleDetour);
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

        var matchedRods = new Dictionary<Item, ThreatPlace>();
        var matched = new Dictionary<Entity, (ThreatPlace Place, float Range, RadiationLevel Level)>();
        int checks = 0;
        float closest = float.PositiveInfinity;
        float closestRange = 0;
        Entity? nearest = null;
        bool rememberedMatch = false;
        foreach (var candidate in candidates)
        {
            if (Match(candidate.Entity, candidate.Range) is not { } place) { continue; }
            if (candidate.IsRod && candidate.Entity is Item rod)
            {
                if (sources.Rods.ContainsKey(rod)) { matchedRods[rod] = place; }
                continue;
            }
            matched[candidate.Entity] = (place, candidate.Range, candidate.Level);
        }
        bool explicitRod = matchedRods.Count != 0;
        counterHistory.TryGetValue(counter, out var history);
        if (matched.Count == 0 && !explicitRod)
        {
            // Resolve a new pulse from the character's live position between source scans.
            foreach (var character in Character.CharacterList)
            {
                if (RadiationSources.IsContaminatedEmitter(character) &&
                    Match(character, RadiationSources.ContaminatedCharacterRange) is { } exact)
                {
                    matched[character] = (exact, RadiationSources.ContaminatedCharacterRange,
                        RadiationSources.Emission(RadiationSources.Contamination(character)));
                }
            }
        }
        if (matched.Count == 0 && !explicitRod && history != null && now - history.ConfirmedAt <= RememberedEmitterSeconds &&
            history.Emitter is { } previous && RadiationSources.IsContaminatedEmitter(previous) &&
            CurrentPlace(previous) is { } remembered && Scope(remembered.Room) == scope &&
            (NearbyEmitter(previous, carrier, PulseConfirmationRange) ||
             now - history.LastNearAt <= PulseTailSeconds && history.LastNearPlace is { } lastNear && SameArea(lastNear, remembered)))
        {
            // The ER sound can start just after the counter carrier steps past the emission radius.
            rememberedMatch = true;
            matched[previous] = (remembered, RadiationSources.ContaminatedCharacterRange,
                RadiationSources.Emission(RadiationSources.Contamination(previous)));
        }
        if (explicitRod || matched.Count > 0 && (matched.Count != 1 ||
                matched.Keys.Single() is not Character living || !RadiationSources.IsContaminatedEmitter(living)))
        {
            counterHistory.Remove(counter);
        }
        foreach (var (entity, match) in matched)
        {
            // A loud overlapping pulse must not amplify each identified emitter.
            var reading = new RadiationThreat(new(RadiationThreatKind.GeigerDetected, entity), match.Place,
                match.Range, level > match.Level ? level : match.Level)
                { Profile = RadiationSourceProfile.Sample(entity, match.Range, match.Level) };
            RecordObservation(reading, scope, witnesses, now, ObservationMethod.Geiger);
            if (matched.Count == 1 && !explicitRod && entity is Character character && RadiationSources.IsContaminatedEmitter(character))
            {
                if (history == null) { counterHistory[counter] = history = new CounterHistory(carrier); }
                if (history.Emitter != character) { history.LastNearAt = double.NegativeInfinity; }
                history.Emitter = character;
                history.ConfirmedAt = now;
                if (NearbyEmitter(character, carrier, RadiationSources.ContaminatedCharacterRange))
                {
                    history.LastNearAt = now;
                    history.LastNearPlace = match.Place;
                }
            }
        }
        foreach (var (rod, place) in matchedRods)
        {
            var source = sources.Rods[rod];
            Observe(source.Description.Key, place, scope, witnesses, level > source.Description.Level ? level :
                source.Description.Level, source.Description.Range, now);
        }
        if (Diagnostics.Detailed)
        {
            try
            {
                var keys = matched.Keys.Select(entity => new ThreatKey(RadiationThreatKind.GeigerDetected, entity))
                    .Concat(matchedRods.Keys.Select(rod => sources.Rods[rod].Description.Key)).ToArray();
                string reason = rememberedMatch ? "RememberedEmitter" : keys.Length > 0 ? "SourceIdentified" :
                    nearest != null ? "OutsideEmissionRange" : "NoMatchingSource";
                DebugTelemetry.Current?.RecordGeiger(counter, carrier, level, reason, readings?.PulseAge(counter, now),
                    checks, keys, nearest, closest, closestRange);
            }
            catch (Exception error) { Diagnostics.Fault(error); }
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
            // ER already produced a pulse. A bulkhead can block sight without blocking the reading.
            if (room == null || Scope(room) != scope) { return null; }
            float distanceSquared = Vector2.DistanceSquared(position, carrier.WorldPosition);
            if (Diagnostics.Detailed)
            {
                checks++;
                if (distanceSquared < closest)
                {
                    closest = distanceSquared;
                    closestRange = range;
                    nearest = entity;
                }
            }
            return distanceSquared <= range * range ? ThreatPlace.At(room, position) : null;
        }
    }

    private static bool NearbyEmitter(Character source, Character carrier, float range) =>
        Vector2.DistanceSquared(source.WorldPosition, carrier.WorldPosition) <= range * range &&
        Scope(carrier.CurrentHull) is { } scope && Scope(source.CurrentHull) == scope;

    internal void ReportRoom(Character player, Hull room)
    {
        if (Scope(room) is not { } scope) { return; }
        var crew = Character.CharacterList.Where(npc => CanListen(npc) && npc.TeamID == player.TeamID &&
            Scope(npc.CurrentHull) == scope).ToArray();
        int count = 0;
        var rods = sources.Rods;
        foreach (var source in RadiationSources.Capture(rods))
        {
            if (CurrentPlace(source.Entity) is not { } place || place.Room != room) { continue; }
            var observation = source.IsRod ? rods[(Item)source.Entity].Description :
                new RadiationThreat(source.Key, place, source.Range, source.Level)
                { Profile = RadiationSourceProfile.Sample(source.Entity, source.Range, source.Level) };
            RecordObservation(observation, scope, crew, Timing.TotalTimeUnpaused, ObservationMethod.PlayerReport);
            count++;
        }
        // Use the native AI report path, not a second crew order or map marker.
        bool fireReportSent = OrderPrefab.Prefabs.TryGet("reportfire".ToIdentifier(), out var fire);
        if (fireReportSent)
        {
            HumanAIController.ReportProblem(player, new Order(fire, room, targetItem: null, orderGiver: player), room);
        }
        if (Diagnostics.Enabled)
        {
            try
            {
                DebugTelemetry.Current?.Record("radiation.playerReport", player, room,
                    new { sources = count, recipients = crew.Length, fireReportSent, fires = room.FireSources.Count });
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
    }

    private Threat Observe(ThreatKey key, ThreatPlace place, Submarine scope, Character[] witnesses, RadiationLevel level,
        float range, double now, (ExposedRod Source, bool CleanupCarrier)? sighting = null) =>
        RecordObservation(new RadiationThreat(key, place, range, level), scope, witnesses, now,
            sighting.HasValue ? ObservationMethod.Visual : ObservationMethod.Geiger, sighting);

    private Threat RecordObservation(RadiationThreat observation, Submarine scope, Character[] witnesses, double now,
        ObservationMethod method, (ExposedRod Source, bool CleanupCarrier)? sighting = null, bool delayed = false)
    {
        var key = observation.Key;
        var place = observation.Place!.Value;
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
                !SameArea(threat.Place, place) || threat.Current.Level != observation.Level ||
                threat.Current.Profile != observation.Profile ? new ThreatMoved(observation) : null;
        }
        threat.Scope = scope;
        // Spray planning needs the live patient. A historical report only provides a search location.
        threat.AwaitingSighting = delayed;
        threat.Current = observation;
        threat.LastConfirmedAt = now;
        threat.ReportMovement.Update(place, now);
        threat.QuietCounter = null;
        if (detectedAgain) { threat.ReportedPlace = null; }
        foreach (var witness in witnesses)
        {
            Learn(witness, scope, threat);
            if (Diagnostics.Enabled)
            {
                try
                {
                    DebugTelemetry.Current?.Learn(witness, threat.Key, method);
                }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }
        }
        if (change != null && key.Kind != RadiationThreatKind.ExposedRod) { events.Publish(change); }

        if (method == ObservationMethod.PlayerReport) { return threat; }
        var speaker = ThreatReports.SelectReporter(witnesses, scope);
        if (speaker == null) { return threat; }
        bool announce;
        if (key.Kind == RadiationThreatKind.ExposedRod)
        {
            var presentation = sighting is { } seen ? (seen.Source.Carrier, seen.Source.Rod.ParentInventory != null)
                : ((Character?)null, false);
            bool changedPresentation = sighting.HasValue && threat.LastSighting is { } last && last != presentation;
            if (sighting is { CleanupCarrier: true }) { return threat; }
            announce = threat.ReportedPlace is not { } old || changedPresentation || detectedAgain ||
                old.Room != place.Room && threat.ReportMovement.Stable.Room == place.Room;
            if (announce) { threat.LastSighting = sighting.HasValue ? presentation : null; }
        }
        else
        {
            announce = threat.ReportedPlace is not { } reported || !SameArea(reported, place) && now >= threat.NextReport;
        }
        if (!announce && change == null) { return threat; }
        ThreatObservation report = change ?? new ThreatMoved(observation);
        if (announce)
        {
            threat.ReportedPlace = place;
            threat.NextReport = now + 10;
        }
        // The patient has a dedicated decontamination line.
        reports.Publish(report, speaker, scope, sighting?.Source, announce && method != ObservationMethod.KnownExposure);
        return threat;
    }

    private void CheckSilence(Threat threat, double now)
    {
        // A quiet personal dose is a treatment record. Silence cannot verify its removal.
        if (threat.Current.Level == RadiationLevel.Quiet) { return; }
        if (threat.Key.Entity == null && now - threat.LastConfirmedAt >= AnonymousLifetimeSeconds)
        {
            events.Publish(new ThreatSourceEliminated(threat.Key));
            return;
        }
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
            var speaker = ThreatReports.SelectReporter(witnesses, scope);
            bool alreadyReported = locationOnly ? threat.ClearedLocations.Any(old => SameArea(old, place)) : threat.Cleared;
            if (!alreadyReported && speaker != null)
            {
                var resolved = new ThreatResolved(threat.Current with { Place = place }, locationOnly);
                events.Publish(resolved);
                reports.Publish(resolved, speaker, scope);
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

    private void ShareKnowledge(ThreatEvent occurrence)
    {
        if (occurrence is not ThreatReported { Observation.Threat.Place: { } place } report ||
            !threats.TryGetValue(report.Observation.Threat.Key, out var threat)) { return; }
        foreach (var npc in ThreatReports.Recipients(report, npc =>
            CanListen(npc, report.Scope) && Scope(npc.CurrentHull) == report.Scope))
        {
            if (report.Observation is ThreatResolved resolved) { ClearKnowledge(npc, threat, place, resolved.LocationOnly); }
            else
            {
                Learn(npc, report.Scope, threat);
                if (Diagnostics.Enabled)
                {
                    try
                    {
                        if (npc != report.Speaker)
                        {
                            DebugTelemetry.Current?.Learn(npc, threat.Key, ObservationMethod.Report, report);
                        }
                    }
                    catch (System.Exception error) { Diagnostics.Fault(error); }
                }
            }
        }
    }

    private bool ClearKnowledge(Character npc, Threat threat, ThreatPlace place, bool locationOnly)
    {
        if (!listeners.TryGetValue(npc, out var listener) || !listener.Known.TryGetValue(threat.Key, out var known) ||
            known.Threat != threat || locationOnly && (known.ClearedLocation || !SameArea(known.Place, place))) { return false; }
        if (!locationOnly) { listener.Known.Remove(threat.Key); }
        else { known.ClearedLocation = true; }
        events.Publish(new ThreatKnowledgeChanged(npc, new ThreatResolved(threat.Current with { Place = place }, locationOnly)));
        return true;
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
            events.Publish(new ThreatKnowledgeChanged(npc, new ThreatDetected(threat.Current)));
        }
        else
        {
            bool rediscovered = known.ClearedLocation;
            bool moved = !SameArea(known.Place, threat.Place) || known.LastSeen.Level != threat.Current.Level ||
                known.LastSeen.Profile != threat.Current.Profile;
            known.LastSeen = threat.Current;
            known.ClearedLocation = false;
            known.Movement.Update(known.Place, Timing.TotalTimeUnpaused);
            if (rediscovered || moved)
            {
                events.Publish(new ThreatKnowledgeChanged(npc, rediscovered
                    ? new ThreatDetected(threat.Current) : new ThreatMoved(threat.Current)));
            }
        }
    }

    private void UpdateListener(Character npc, Listener listener, double now)
    {
        if (npc.AIController is not HumanAIController ai || npc.CurrentHull is not { } room) { return; }
        // A native repair keeps running independently of the objective's next priority pass.
        if (npc.SelectedItem is { } selected && AIObjectiveRepairItem.IsRepairing(npc, selected) &&
            RepairBlocked(npc, selected))
        {
            foreach (var component in selected.Repairables)
            {
                if (component.CurrentFixer == npc) { component.StopRepairing(npc); }
            }
        }
        foreach (var known in listener.Known.Values)
        {
            // Autonomous repair loops require a report. Vanilla only reports below
            // half the repair threshold. Offer the known leak to this listener's
            // own loops, including ones created after the sighting. AddTarget
            // deduplicates and can reject a room with fire until a later update.
            if (known.LeakingReactor(listener.Scope) is { } reactor)
            {
                foreach (var goal in ai.ObjectiveManager.Objectives)
                {
                    if (goal is not AIObjectiveRepairItems { Abandon: false } repairs) { continue; }
                    bool added = repairs.AddTarget(reactor);
                    if (added && Diagnostics.Enabled)
                    {
                        try
                        {
                            DebugTelemetry.Current?.Record("reactor.repairReport", npc, reactor, new
                            {
                                room = known.Place.Room.ID, objective = repairs.Identifier.Value,
                                electrical = Diagnostics.Detailed ? npc.GetSkillLevel("electrical".ToIdentifier()) : (float?)null
                            });
                        }
                        catch (Exception error) { Diagnostics.Fault(error); }
                    }
                }
            }
            // Only alert this listener. A stale sighting must not reveal a rod's new room.
            if (known.Threat.Key.Kind == RadiationThreatKind.ExposedRod && !known.ClearedLocation &&
                known.Place.Room is { FireSources.Count: > 0 } fireRoom && Scope(fireRoom) == listener.Scope &&
                known.Threat.Key.Entity is Item rod && sources.Rods.TryGetValue(rod, out var source) &&
                source.Room == fireRoom)
            {
                bool added = ai.ObjectiveManager.GetObjective<AIObjectiveExtinguishFires>()?.AddTarget(fireRoom) == true;
                if (added && Diagnostics.Enabled)
                {
                    try { DebugTelemetry.Current?.Record("fire.rodAlert", npc, rod, new { room = fireRoom.ID }); }
                    catch (Exception error) { Diagnostics.Fault(error); }
                }
            }
            if (known.Threat.Key.Kind != RadiationThreatKind.ExposedRod &&
                known.Threat.Key.Entity is { } entity && CurrentPlace(entity) is { } current &&
                (current.Room != known.Place.Room || Vector2.DistanceSquared(current.Offset, known.Place.Offset) > 16 * 16) &&
                Scope(current.Room) == listener.Scope &&
                Vector2.DistanceSquared(npc.WorldPosition, current.WorldPosition) <= ObservationRange * ObservationRange &&
                CanObserve(npc, entity))
            {
                bool moved = !SameArea(known.Place, current);
                if (moved) { known.ClearedLocation = false; }
                known.LastSeen = known.LastSeen with { Place = current };
                if (Diagnostics.Enabled)
                {
                    try
                    {
                        DebugTelemetry.Current?.Learn(npc, known.Threat.Key, ObservationMethod.Visual);
                    }
                    catch (System.Exception error) { Diagnostics.Fault(error); }
                }
                if (moved) { events.Publish(new ThreatKnowledgeChanged(npc, new ThreatMoved(known.LastSeen))); }
            }
            if (known.Threat.Key.Entity is Character or Item && !RadiationSources.IsAreaEmitter(known.Threat.Key.Entity))
            {
                known.Movement.Update(known.Place, now);
            }
        }

        var objective = ResponseObjectives.Executor(ai.ObjectiveManager);
        var task = avoidance.Get(npc, AvoidanceMode.Withdrawal);
        var wait = avoidance.Get(npc, AvoidanceMode.ContaminatedWait);
        var idleDetour = avoidance.Get(npc, AvoidanceMode.IdleDetour);
        bool danger = avoidance.NeedsRetreat(npc);
        Merchants.Review(npc, ai, avoidance.Planner, danger);
        if (!ResponseEligibility.CanWork(npc))
        {
            StopMovement(npc);
            return;
        }

        bool Blocked(WayPoint point) => avoidance.Unsafe(npc, point);
        if (NeedsSelfTreatment(npc) && !danger && ThreatAvoidance.IsSafeFor(npc, room))
        {
            avoidance.Stop(npc, AvoidanceMode.Withdrawal);
            avoidance.Stop(npc, AvoidanceMode.IdleDetour);
            if (wait?.Goal is { ExitingLadder: true, Abandon: false }) { return; }
            avoidance.Move(npc, room, AvoidanceMode.ContaminatedWait,
                allowNode: point => point.CurrentHull != null && !Blocked(point));
            return;
        }
        avoidance.Stop(npc, AvoidanceMode.ContaminatedWait);
        if (danger && task != null && avoidance.ValidRefuge(npc, task))
        {
            return;
        }
        avoidance.Stop(npc, AvoidanceMode.Withdrawal);
        if (!danger)
        {
            GuardIdleRoute(npc, listener, room, ai, objective as AIObjectiveIdle, idleDetour, Blocked, now);
            return;
        }
        avoidance.Stop(npc, AvoidanceMode.IdleDetour);
        if (now < listener.RetryAt) { return; }
        // Throttle failed searches and pending requests. A successful start must not delay a later restart.
        listener.RetryAt = now + 2;
        RefugeSearches++;
        bool station = room.Submarine.Info.IsOutpost;
        var plan = avoidance.FindRefuge(npc, room, ignoreClosedGaps: station || npc.IsEscorted);
        if (station && (plan == null || plan.Hold) && Merchants.IsMerchant(npc))
        {
            plan = avoidance.FindRefuge(npc, room) ?? plan;
        }
        if (plan == null) { return; }
        avoidance.Move(npc, plan.Destination, AvoidanceMode.Withdrawal,
            onStarted: () => listener.RetryAt = 0, plan: plan);
    }

    private void GuardIdleRoute(Character npc, Listener listener, Hull room, HumanAIController ai, AIObjectiveIdle? idle,
        ThreatAvoidance.Task? detour, Func<WayPoint, bool> blocked, double now)
    {
        if (!listener.Known.Values.Any(known => IsDangerFor(npc, known)))
        {
            avoidance.Stop(npc, AvoidanceMode.IdleDetour);
            return;
        }
        if (detour != null)
        {
            if (detour.AvoidedNode is not { Removed: false } avoided || !blocked(avoided) ||
                !ThreatAvoidance.IsSafeFor(npc, detour.Refuge) || detour.Anchor != null && blocked(detour.Anchor))
            {
                avoidance.Stop(npc, AvoidanceMode.IdleDetour);
                return;
            }
            if (!detour.Goal.Abandon && !detour.Goal.IsCompleted &&
                (detour.Hold ? now < detour.Until || detour.Goal.ExitingLadder : !detour.HasArrived(npc)) &&
                UnsafePathNode(ai, blocked) == null) { return; }
            avoidance.Stop(npc, AvoidanceMode.IdleDetour);
            if (!detour.Hold && detour.HasArrived(npc)) { return; }
        }

        WayPoint? unsafeNode = detour?.AvoidedNode;
        if (idle != null)
        {
            unsafeNode = UnsafePathNode(ai, blocked);
            if (unsafeNode == null && ai.PathSteering.CurrentPath is not { Unreachable: false, Finished: false })
            {
                if (idle.TargetHull is { } target &&
                    avoidance.Planner.Nodes.Nearest(target, target.WorldPosition) is { } end && blocked(end))
                {
                    unsafeNode = end;
                }
                // Free wandering may not have a path at a doorway or ladder.
                unsafeNode ??= Gap.GapList.Where(gap => gap.IsRoomToRoom &&
                        Vector2.DistanceSquared(gap.WorldPosition, npc.WorldPosition) <= 100 * 100 &&
                        gap.linkedTo.Contains(room))
                    .SelectMany(gap => gap.linkedTo.OfType<Hull>().Where(h => h != room)
                        .Select(h => avoidance.Planner.Nodes.Nearest(h, gap.WorldPosition)))
                    .OfType<WayPoint>().FirstOrDefault(blocked);
            }
        }
        if (unsafeNode == null) { return; }

        var anchor = avoidance.FindGroundDestination(npc, room);
        bool hold = anchor == null || anchor == avoidance.Planner.For(npc).Current().Node;
        var refuge = anchor?.CurrentHull ?? room;
        if (!ThreatAvoidance.IsSafeFor(npc, refuge)) { return; }
        avoidance.Move(npc, refuge, AvoidanceMode.IdleDetour, hold ? now + 2 : double.PositiveInfinity,
            hold ? null : anchor, point => point.CurrentHull != null && !blocked(point), hold, onStarted: () =>
            {
                ai.SteeringManager.Reset();
                ai.PathSteering.ResetPath();
                idle?.Reset();
            }, avoidedNode: unsafeNode);
    }

    private static WayPoint? UnsafePathNode(HumanAIController ai, Func<WayPoint, bool> blocked) =>
        ai.PathSteering.CurrentPath is { Unreachable: false, Finished: false } path
            ? path.Nodes.Skip(Math.Max(0, path.CurrentIndex)).FirstOrDefault(blocked)
            : null;

    private static bool IsDangerFor(Character npc, Knowledge known) => !known.ClearedLocation &&
        known.LastSeen.Level != RadiationLevel.Quiet && known.Threat.Key.Entity != npc;

    private static bool CanObserve(Character observer, Entity entity) =>
        (entity is not Item { ParentInventory: not null } item ||
            item.ParentInventory.Owner is Character carrier && carrier.HeldItems.Contains(item)) &&
        observer.CanSeeTarget(entity);

    private static bool CanListen(Character npc) => npc.IsBot && !npc.Removed && !npc.IsDead && npc.AIController is HumanAIController;

    private static bool CanListen(Character npc, Submarine scope) => CanListen(npc) &&
        (scope.Info.IsOutpost || npc.IsOnFriendlyTeam(scope.TeamID));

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
        internal readonly bool WasLiving = current.Key.Entity is Character { IsDead: false };
        internal double? DiedAt;
        internal bool BodyLocated;
        internal bool CorpseConfirmed;
        internal double LastConfirmedAt = now;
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
        internal bool AwaitingSighting;
        internal bool Cleared;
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

        internal Item? LeakingReactor(Submarine scope) =>
            !ClearedLocation && LastSeen.Level > RadiationLevel.Quiet &&
            Threat.Key is { Kind: RadiationThreatKind.GeigerDetected, Entity: Item { Removed: false } item } &&
            item.GetComponent<Reactor>() != null && item.CurrentHull == Place.Room && Scope(Place.Room) == scope
                ? item : null;
    }

    private sealed class Listener(Submarine scope)
    {
        internal Submarine Scope = scope;
        internal readonly Dictionary<ThreatKey, Knowledge> Known = new();
        internal double RetryAt;
    }
}
