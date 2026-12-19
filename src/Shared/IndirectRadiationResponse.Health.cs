using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Microsoft.Xna.Framework;

namespace EnhancedReactorAI;

internal sealed partial class IndirectRadiationResponse
{
    private readonly Dictionary<(Character Observer, Character Patient), RadiationAwareness> awareness = new();
    private float? sicknessMaximum;

    private static bool IsPlayerPatient(Character patient) =>
        patient.IsPlayer && patient.IsHuman && !patient.Removed && !patient.IsDead;

    private void ObserveHealth(double now)
    {
        foreach (var key in awareness.Keys.ToArray())
        {
            var (observer, patient) = key;
            if (CanListen(observer) && (observer == patient || IsPlayerPatient(patient))) { continue; }
            // Death keeps the patient's threat and job for UpdateCorpse.
            if (patient.Removed && awareness[key].RecognizedCause.HasValue)
            {
                events.Publish(new ThreatSourceEliminated(new ThreatKey(RadiationThreatKind.GeigerDetected, patient)));
            }
            awareness.Remove(key);
        }
        sicknessMaximum ??= AfflictionPrefab.Prefabs.Find(p => p.Identifier == RadiationAwareness.Sickness)?.MaxStrength ?? 0;
        RadiationSources.Source[]? snapshot = null;
        var players = Character.CharacterList.Where(IsPlayerPatient).ToArray();
        foreach (var npc in Character.CharacterList)
        {
            if (!CanListen(npc)) { continue; }
            var scope = Scope(npc.CurrentHull);
            if (scope != null && !CanListen(npc, scope)) { scope = null; }
            Sample(npc, npc, scope);
            if (scope == null || npc.IsIncapacitated) { continue; }
            foreach (var player in players)
            {
                if (player == npc || Scope(player.CurrentHull) != scope ||
                    Vector2.DistanceSquared(npc.WorldPosition, player.WorldPosition) > ObservationRange * ObservationRange ||
                    !CanObserve(npc, player)) { continue; }
                Sample(npc, player, scope);
            }
        }

        // A later witness in the same sample may have just explained an earlier patient's dose.
        foreach (var ((npc, _), state) in awareness)
        {
            state.FinishContacts(now);
            if (state.Contamination <= 0 || npc.IsIncapacitated || Scope(npc.CurrentHull) is not { } scope ||
                !CanListen(npc, scope) || state.LastPlace is not { } place || Scope(place.Room) != scope) { continue; }
            var listener = listeners.GetValueOrDefault(npc);
            RecognizeContamination(npc, scope, listener?.Scope == scope ? listener : null, state, place, now);
        }

        void Sample(Character observer, Character patient, Submarine? scope)
        {
            var key = (observer, patient);
            if (!awareness.TryGetValue(key, out var state))
            {
                awareness.Add(key, state = new(observer, patient));
            }
            var change = state.Sample(CurrentPlace(patient), now, sicknessMaximum.Value);
            if (change.PreviousContamination > 0 && state.Contamination <= 0)
            {
                if (state.RecognizedCause.HasValue || observer != patient &&
                    awareness.Values.Any(other => other.Patient == patient && other.RecognizedCause.HasValue))
                {
                    ConfirmDecontamination(patient);
                }
                else if (observer != patient) { ClearExposure(patient); }
            }
            if (scope == null) { return; }
            if (observer != patient && state.LastPlace is { } place)
            {
                var patientKey = new ThreatKey(RadiationThreatKind.GeigerDetected, patient);
                if (listeners.TryGetValue(observer, out var listener) &&
                    listener.Known.GetValueOrDefault(patientKey) is { ClearedLocation: false, Threat.AwaitingSighting: true })
                {
                    if (state.Contamination <= 0) { ConfirmDecontamination(patient); }
                    else if (state.Contamination >= RadiationSources.AlertDose)
                    {
                        RecordObservation(new RadiationThreat(patientKey, place, RadiationSources.ContaminatedCharacterRange,
                            RadiationSources.Emission(state.Contamination)), scope, new[] { observer }, now, ObservationMethod.Visual);
                    }
                }
            }
            if (!change.Symptoms && state.RecognizedCause.HasValue) { return; }
            if (snapshot == null)
            {
                SourceScans++;
                snapshot = RadiationSources.Capture(sources.Rods, includeWeak: true).ToArray();
            }
            MatchExposure(observer, state, scope, change, snapshot, now);
        }
    }

    private void MatchExposure(Character npc, RadiationAwareness state, Submarine scope,
        RadiationAwareness.Change change, RadiationSources.Source[] snapshot, double now)
    {
        int outside = 0, otherArea = 0, matched = 0;
        foreach (var source in snapshot)
        {
            if (source.Entity == state.Patient) { continue; }
            if (CurrentPlace(source.Entity) is not { } place || Scope(place.Room) != scope) { otherArea++; continue; }
            if (Vector2.DistanceSquared(state.Patient.WorldPosition, place.WorldPosition) > source.Range * source.Range)
            {
                outside++;
                continue;
            }
            matched++;
            state.ObserveContact(source, change.Increased, now);
            if (!change.Symptoms) { continue; }
            if (listeners.TryGetValue(npc, out var listener) && listener.Scope == scope &&
                listener.Known.TryGetValue(source.Key, out var known) && !known.ClearedLocation &&
                SameArea(known.Place, place) && known.LastSeen.Level >= source.Level) { continue; }
            var observation = source.IsRod ? sources.Rods[(Item)source.Entity].Description :
                new RadiationThreat(source.Key, place, source.Range, source.Level)
                    { Profile = RadiationSourceProfile.Sample(source.Entity, source.Range, source.Level) };
            RecordObservation(observation, scope, new[] { npc }, now,
                npc == state.Patient ? ObservationMethod.Symptoms : ObservationMethod.PlayerSymptoms);
            if (Diagnostics.Enabled)
            {
                try { DebugTelemetry.Current?.Symptom(npc, state.Patient, observation, change); }
                catch (Exception error) { Diagnostics.Fault(error); }
            }
        }
        if (Diagnostics.Detailed && (change.Symptoms || change.Increased))
        {
            try
            {
                DebugTelemetry.Current?.Record("exposure.match", npc, null, new
                {
                    patientId = state.Patient.ID, change.Symptoms, change.Increased, matched, outside, otherArea,
                    possibleCauses = state.Causes.Select(key => key.Entity?.ID).ToArray()
                }, true, "Inferred");
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
    }

    private void RecognizeContamination(Character npc, Submarine scope, Listener? listener,
        RadiationAwareness state, ThreatPlace place, double now)
    {
        // A resolved source can still explain a dose received before it was removed.
        if (!state.KnownCause.HasValue && listener != null)
        {
            foreach (var cause in state.Causes)
            {
                if (listener.Known.TryGetValue(cause, out var source) && !source.ClearedLocation)
                {
                    state.KnownCause = cause;
                    break;
                }
            }
        }
        if (state.Contamination < RadiationSources.AlertDose || !state.KnownCause.HasValue) { return; }
        var key = new ThreatKey(RadiationThreatKind.GeigerDetected, state.Patient);
        var level = RadiationSources.Emission(state.Contamination);
        bool first = !state.RecognizedCause.HasValue;
        var existing = listener?.Known.GetValueOrDefault(key);
        bool known = existing is { ClearedLocation: false };
        // A delayed inference must not overwrite a newer observation or resurrect a cleared location.
        bool delayed = state.LastSample != now;
        if (delayed && (existing != null || !first ||
            threats.TryGetValue(key, out var newer) && newer.LastConfirmedAt > state.LastSample)) { return; }
        if (known ? existing!.LastSeen.Level >= level : !first) { return; }
        state.RecognizedCause = state.KnownCause;
        RecordObservation(new RadiationThreat(key, place, RadiationSources.ContaminatedCharacterRange, level),
            scope, new[] { npc }, now, npc == state.Patient ? ObservationMethod.KnownExposure : ObservationMethod.PlayerExposure,
            delayed: delayed);
        if (Diagnostics.Enabled && state.RecognizedCause is { } recognized)
        {
            try { DebugTelemetry.Current?.Exposure(npc, key, recognized, level, first ? "recognized" : "changed", place, delayed); }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
    }

    private void ClearExposure(Character target)
    {
        foreach (var ((observer, patient), state) in awareness)
        {
            if (patient == target) { EndExposure(observer, state); }
        }
    }

    private static void EndExposure(Character npc, RadiationAwareness state)
    {
        if (Diagnostics.Enabled && state.RecognizedCause is { } cause)
        {
            try
            {
                DebugTelemetry.Current?.Exposure(npc, new ThreatKey(RadiationThreatKind.GeigerDetected, state.Patient),
                    cause, RadiationLevel.Quiet, "ended");
            }
            catch (Exception error) { Diagnostics.Fault(error); }
        }
        state.ClearContamination();
    }
}
