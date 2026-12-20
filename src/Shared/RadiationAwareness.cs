using System.Collections.Generic;
using Barotrauma;

namespace EnhancedReactorAI;

internal enum ObservationMethod { Visual, Geiger, Symptoms, KnownExposure, PlayerSymptoms, PlayerExposure, Report, PlayerReport }

// Personal exposure outlives the encounter. It does not grant knowledge of the cause.
internal sealed class RadiationAwareness(Character observer, Character patient)
{
    internal static readonly Identifier Sickness = "radiationsickness".ToIdentifier();
    private readonly Queue<(double Time, float Strength)> history = new();
    private readonly HashSet<ThreatKey> causes = new();
    private readonly Dictionary<ThreatKey, Contact> contacts = new();
    private sealed class Contact(double start)
    {
        internal readonly double Start = start;
        internal double Last;
        internal bool Dose;
    }
    private float lastSickness;
    internal Character Patient { get; } = patient;
    internal ThreatPlace? LastPlace { get; private set; }
    internal double LastSample { get; private set; }
    private bool continuous;
    internal float Contamination { get; private set; }
    internal ThreatKey? KnownCause { get; set; }
    internal ThreatKey? RecognizedCause { get; set; }
    internal IEnumerable<ThreatKey> Causes => causes;

    internal readonly record struct Change(float Strength, float Baseline, double Seconds,
        float PreviousContamination, bool Symptoms, bool Increased);

    internal Change Sample(ThreatPlace? place, double now, float maximum)
    {
        LastPlace = place;
        LastSample = now;
        float strength = Patient.CharacterHealth.GetAfflictionStrengthByIdentifier(Sickness);
        float previous = Contamination;
        Contamination = RadiationSources.Contamination(Patient);
        while (history.TryPeek(out var old) && now - old.Time > 20) { history.Dequeue(); }
        bool increased = continuous && history.Count > 0 && Contamination > previous;
        continuous = true;
        if (Contamination <= 0 && previous > 0) { ClearDose(); }
        // Compare against an actual sample, so treatment and repeated rises are never summed.
        float baseline = strength;
        double since = now;
        if (strength > lastSickness && strength > maximum * 0.30f && maximum > 0 && !observer.IsIncapacitated)
        {
            foreach (var sample in history)
            {
                if (sample.Strength < baseline) { (since, baseline) = sample; }
            }
        }
        lastSickness = strength;
        history.Enqueue((now, strength));
        return new(strength, baseline, now - since, previous, strength - baseline > maximum * 0.05f, increased);
    }

    internal void ObserveContact(RadiationSources.Source source, bool increased, double now)
    {
        // Living emitters cause sickness only. ER corpse items can also contaminate.
        var key = source.Key;
        if (source.Level < RadiationLevel.Medium || key.Entity is Character { IsDead: false } ||
            causes.Contains(key) || RecognizedCause.HasValue) { return; }
        if (!contacts.TryGetValue(key, out var contact))
        {
            contacts.Add(key, contact = new(now));
            TraceContact(key, "started", 0, source.Level);
        }
        contact.Last = now;
        contact.Dose |= increased;
        if (contact.Dose && now - contact.Start >= 3)
        {
            causes.Add(key);
            contacts.Remove(key);
            TraceContact(key, "qualified", now - contact.Start, source.Level);
        }
    }

    internal void FinishContacts(double now)
    {
        if (LastSample != now) { continuous = false; }
        foreach (var (key, contact) in contacts)
        {
            if (contact.Last == now) { continue; }
            contacts.Remove(key);
            TraceContact(key, "interrupted", contact.Last - contact.Start, null);
        }
    }

    private void TraceContact(ThreatKey key, string outcome, double seconds, RadiationLevel? level)
    {
        if (!Diagnostics.Detailed) { return; }
        try
        {
            DebugTelemetry.Current?.Record("exposure.contact", observer, key.Entity,
                new { patientId = Patient.ID, outcome, seconds, level = level?.ToString(), Contamination }, confidence: "Calculated");
        }
        catch (System.Exception error) { Diagnostics.Fault(error); }
    }

    private void ClearDose()
    {
        KnownCause = null;
        causes.Clear();
        foreach (var contact in contacts.Values) { contact.Dose = false; }
    }

    internal void ClearContamination()
    {
        ClearDose();
        continuous = false;
        Contamination = 0;
        RecognizedCause = null;
    }
}
