using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed class RadiationCasualties
{
    private const double UnconfirmedExposureSeconds = 60;
    private const float MinimumDose = 10f;
    private static readonly Identifier RadiationId = "radiationsickness".ToIdentifier();
    private static readonly Identifier ContaminationId = "contaminated".ToIdentifier();
    private readonly Dictionary<Character, Contact> contacts = new();
    private readonly Dictionary<Character, Exposure> exposures = new();

    internal bool HasSamples => contacts.Count != 0 || exposures.Count != 0;

    internal void RecordContact(Character victim, float proximity, Culpability? cause)
    {
        if (!contacts.TryGetValue(victim, out var previous) || proximity < previous.Proximity)
        {
            contacts[victim] = new Contact(proximity, cause);
        }
    }

    internal void Update(double now, Func<Character, Item, bool> hasOtherSource, Action<Culpability> onDeath)
    {
        foreach (var (victim, contact) in contacts)
        {
            if (!exposures.TryGetValue(victim, out var exposure))
            {
                exposures[victim] = exposure = new Exposure(RadiationDose.Read(victim));
            }
            var cause = contact.Cause;
            if (cause != null && hasOtherSource(victim, cause.Rod)) { cause = null; }
            // Only assign a dose when both ends of the sampling interval agree on its source.
            var previous = exposure.PreviousContact;
            Observe(victim, exposure, cause == previous ? cause : null);
            exposure.PreviousContact = cause;
            exposure.LastContactAt = now;
        }

        foreach (var (victim, exposure) in exposures.ToArray())
        {
            if (victim.Removed)
            {
                exposures.Remove(victim);
            }
            else if (victim.IsDead)
            {
                // Health can change after the previous sample but before the next AI update.
                var previous = exposure.PreviousContact;
                if (now - exposure.LastContactAt > 1 || previous != null &&
                    (!OutpostResponse.IsExposedRod(previous.Rod) || !OutpostResponse.NearRod(victim, previous.Rod) ||
                     hasOtherSource(victim, previous.Rod)))
                {
                    previous = null;
                }
                Observe(victim, exposure, previous);
                if (exposure.AcknowledgedDose.MeetsThreshold && exposure.Cause is { } cause &&
                    IsRadiationDeath(victim, cause.Carrier))
                {
                    onDeath(cause);
                }
                exposures.Remove(victim);
            }
            else if (!contacts.ContainsKey(victim))
            {
                Observe(victim, exposure, cause: null);
                if (exposure.Cause == null || !exposure.AcknowledgedDose.MeetsThreshold &&
                    now - exposure.LastContactAt > UnconfirmedExposureSeconds)
                {
                    exposures.Remove(victim);
                }
                exposure.PreviousContact = null;
            }
        }
        contacts.Clear();
    }

    internal void Clear()
    {
        exposures.Clear();
        contacts.Clear();
    }

    private static void Observe(Character victim, Exposure exposure, Culpability? cause)
    {
        RadiationDose dose = RadiationDose.Read(victim);
        exposure.AcknowledgedDose = exposure.AcknowledgedDose.RecordChange(exposure.Dose, dose, countIncrease: false);
        if (exposure.AcknowledgedDose == default) { exposure.Cause = null; }

        if (cause != null && (dose.Radiation > exposure.Dose.Radiation || dose.Contamination > exposure.Dose.Contamination) &&
            (exposure.Cause == cause || !exposure.AcknowledgedDose.MeetsThreshold))
        {
            if (exposure.Cause != cause) { exposure.AcknowledgedDose = default; }
            exposure.Cause = cause;
            exposure.AcknowledgedDose = exposure.AcknowledgedDose.RecordChange(exposure.Dose, dose, countIncrease: true);
        }
        exposure.Dose = dose;
    }

    private static bool IsRadiationDeath(Character victim, Character carrier) =>
        victim.CauseOfDeath is { Type: CauseOfDeathType.Affliction, Affliction: { } affliction } death &&
        (affliction.Identifier == RadiationId || affliction.Identifier == ContaminationId) &&
        (death.Killer == null || death.Killer == carrier);

    internal sealed record Culpability(Character Carrier, Item Rod, OutpostResponse.Incident Incident);
    private sealed record Contact(float Proximity, Culpability? Cause);

    private readonly record struct RadiationDose(float Radiation, float Contamination)
    {
        internal bool MeetsThreshold => Radiation >= MinimumDose || Contamination >= MinimumDose;

        internal static RadiationDose Read(Character victim) => new(
            victim.CharacterHealth.GetAfflictionStrengthByIdentifier(RadiationId),
            victim.CharacterHealth.GetAfflictionStrengthByIdentifier(ContaminationId));

        internal RadiationDose RecordChange(RadiationDose previous, RadiationDose current, bool countIncrease) =>
            countIncrease
                ? new(Radiation + Math.Max(0, current.Radiation - previous.Radiation),
                    Contamination + Math.Max(0, current.Contamination - previous.Contamination))
                : new(Math.Max(0, Radiation + Math.Min(0, current.Radiation - previous.Radiation)),
                    Math.Max(0, Contamination + Math.Min(0, current.Contamination - previous.Contamination)));
    }

    private sealed class Exposure(RadiationDose dose)
    {
        internal RadiationDose Dose = dose;
        internal Culpability? PreviousContact;
        internal double LastContactAt;
        internal Culpability? Cause;
        internal RadiationDose AcknowledgedDose;
    }
}
