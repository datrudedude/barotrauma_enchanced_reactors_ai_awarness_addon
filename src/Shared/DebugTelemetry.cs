using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed record DebugJob(Character Npc, ResponseTaskKind Kind, Entity? Target, string Step,
    Entity[] Resources);

internal sealed partial class DebugTelemetry
{
    internal static DebugTelemetry? Current { get; set; }
    internal sealed record Entry(double Time, int? Npc, int? Source, string Text, int Count = 1);
    internal sealed class Decision(ResponseTaskKind kind, string reason)
    {
        internal readonly ResponseTaskKind Kind = kind;
        internal string Reason = reason;
        internal double Updated = Now;
        internal readonly HashSet<Character> Workers = new();
        internal readonly Dictionary<Character, Candidate> Candidates = new();
        internal Candidate For(Character npc)
        {
            if (!Candidates.TryGetValue(npc, out var candidate)) { Candidates[npc] = candidate = new(); }
            return candidate;
        }
    }

    internal sealed class Candidate
    {
        internal double? Rank;
        internal string Outcome = "ranked, not tried";
        internal string Assessment = "";
        internal Entity? Blocked;
    }

    internal readonly List<Entry> History = new();
    internal readonly Dictionary<Entity, Decision> Decisions = new();
    internal readonly Dictionary<(Character, ThreatKey), (string Method, double At)> Learned = new();
    internal readonly Dictionary<ThreatKey, (RadiationThreat Threat, double At)> Cleared = new();
    private static double Now => Timing.TotalTimeUnpaused;

    internal void Log(Character? npc, Entity? source, string message, bool repeat = false)
    {
        Record("note", npc, source, new { message }, repeat);
#if CLIENT && DEBUG
        var entry = new Entry(Now, npc?.ID, source?.ID, message);
        if (repeat)
        {
            int index = History.FindIndex(e => e.Npc == entry.Npc && e.Source == entry.Source &&
                e.Text == message && Now - e.Time < 5);
            if (index >= 0)
            {
                entry = entry with { Count = History[index].Count + 1 };
                History.RemoveAt(index);
            }
        }
        History.Insert(0, entry);
        if (History.Count > 200) { History.RemoveAt(200); }
#endif
    }

    internal void Begin(Entity source, ResponseTaskKind kind, string reason)
    {
        BeginTask(source, kind, reason);
        if (Diagnostics.Detailed && (!Decisions.TryGetValue(source, out var old) || old.Workers.Count == 0))
        {
            Decisions[source] = new(kind, reason);
        }
    }

    internal void Wait(Entity source, ResponseTaskKind kind, string reason)
    {
        BeginTask(source, kind, reason);
        if (!Decisions.TryGetValue(source, out var job) || job.Workers.Count != 0)
        {
            Decisions[source] = job = new(kind, reason);
        }
        job.Reason = reason;
        job.Updated = Now;
        Log(null, source, $"{kind}: {reason}", repeat: true);
    }

    internal void Rank(Character npc, Entity source, double rank)
    {
        if (Diagnostics.Detailed) { Record("candidate.rank", npc, source, new { rank, tieBreaker = npc.ID }); }
        if (Decisions.TryGetValue(source, out var job)) { job.For(npc).Rank = rank; }
    }

    internal void Reject(Character npc, Entity source, string why)
    {
        if (!Diagnostics.Detailed) { return; }
        if (Decisions.TryGetValue(source, out var job) && job.Workers.Count == 0)
        {
            job.For(npc).Outcome = $"rejected: {why}";
            job.Reason = why;
        }
        refusals[why] = refusals.GetValueOrDefault(why) + 1;
        Record("candidate.rejected", npc, source, new { why }, true);
        Log(npc, source, $"Rejected: {why}", repeat: true);
    }

    internal void Evaluated(Character npc, Entity target, float priority, double subjective, float avoidance, string outcome)
    {
        if (Decisions.TryGetValue(target, out var decision))
        {
            var candidate = decision.For(npc);
            candidate.Assessment = $"Risk {subjective:F2}   avoid {avoidance:F1} / work {priority:F1}";
            candidate.Blocked = outcome == "ProtectionUnavailable" ? target : null;
            candidate.Outcome = outcome;
        }
        Record("target.evaluation", npc, target, new { priority, subjective, avoidance, outcome }, true, "Calculated");
    }

    internal void Assigned(Character npc, ResponseTaskKind kind, Entity target, string step)
    {
        if (Decisions.TryGetValue(target, out var job) && job.Kind == kind)
        {
            job.Workers.Add(npc);
            job.For(npc).Outcome = "selected for local target";
        }
        StartAttempt(npc, target, kind, step);
        var selected = job?.Kind == kind ? job.Candidates.GetValueOrDefault(npc) : null;
        string comparison = selected?.Rank is { } rank ? $" rank {rank:F3} {selected.Assessment}" : "";
        Log(npc, target, $"{kind} assigned: {step}{comparison}");
    }

    internal void Ended(Character npc, ResponseTaskKind kind, Entity? target, string reason)
    {
        FinishAttempt(npc, target, kind, reason);
        if (target != null && Decisions.TryGetValue(target, out var job) && job.Kind == kind && job.Workers.Remove(npc) && job.Workers.Count == 0)
        {
            Decisions.Remove(target);
        }
        Log(npc, target, $"{kind}: {reason}");
    }

    internal void Resource(object owner, Entity item, bool reserve)
    {
        var npc = owner is EngineerCleanup cleanup ? cleanup.Responder : (owner as AIObjective)?.character;
        if (!Diagnostics.Detailed) { return; }
        ResourceChange(npc, item, reserve);
        Log(npc, item, $"{(reserve ? "Reserve" : "Release")} #{item.ID}");
    }

    internal static string Name(Entity? entity) => entity switch
    {
        Character npc => $"{npc.Name} #{npc.ID}",
        Item item => $"{item.Prefab.Identifier} #{item.ID}",
        Hull room => $"{room.DisplayName.Value} #{room.ID}",
        null => "unknown source",
        _ => $"#{entity.ID}"
    };

    internal void Learn(Character npc, ThreatKey key, ObservationMethod origin, ThreatReported? report = null)
    {
        if (Learned.TryGetValue((npc, key), out var last) && last.At == Now &&
            last.Method is "Geiger" or "sighting" or "symptoms" or "known exposure" or
                "player symptoms" or "player exposure") { return; }
        string method = origin switch
        {
            ObservationMethod.Visual => "sighting",
            ObservationMethod.Symptoms => "symptoms",
            ObservationMethod.KnownExposure => "known exposure",
            ObservationMethod.PlayerSymptoms => "player symptoms",
            ObservationMethod.PlayerExposure => "player exposure",
            ObservationMethod.Report when report != null =>
                $"{(report.Radio ? "radio report" : "report")} from #{report.Speaker.ID}",
            _ => origin.ToString()
        };
        if (Diagnostics.Detailed) { Record("knowledge.learn", npc, key.Entity, new { method, threatId = ThreatId(key) }, true); }
        Learned[(npc, key)] = (method, Now);
    }

    internal void Observe(ThreatEvent occurrence)
    {
        ObserveThreat(occurrence);
        switch (occurrence)
        {
            case ThreatReported report:
                Log(report.Speaker, report.Observation.Threat.Key.Entity, report.Radio ? "Radio report" : "Local report", true);
                break;
            case ThreatKnowledgeChanged change:
                Log(change.Npc, change.Observation.Threat.Key.Entity, change.Observation.GetType().Name, true);
                if (change.Observation is ThreatResolved) { Learned.Remove((change.Npc, change.Observation.Threat.Key)); }
                break;
            case ThreatResolved resolved:
                if (!resolved.LocationOnly) { Cleared[resolved.Threat.Key] = (resolved.Threat, Now); }
                Log(null, resolved.Threat.Key.Entity, resolved.LocationOnly ? "Location cleared" : "Resolved");
                break;
            case ThreatObservation observation:
                Cleared.Remove(observation.Threat.Key);
                string text = observation is ThreatDetected && observation.Threat.Key.Kind == RadiationThreatKind.ExposedRod
                    ? "Rod exposed" : observation.GetType().Name;
                Log(null, observation.Threat.Key.Entity, text, true);
                break;
            case RodCleanupFinished done:
                Log(done.Responder, done.Rod, "Cleanup complete");
                break;
        }
    }

    internal void Prune()
    {
        foreach (var (entity, job) in Decisions.ToArray())
        {
            if (entity.Removed || job.Workers.Count == 0 && Now - job.Updated > 1.5) { Decisions.Remove(entity); }
        }
        foreach (var (key, value) in Cleared.ToArray()) { if (Now - value.At > 3) { Cleared.Remove(key); } }
        foreach (var key in Learned.Keys.Where(k => k.Item1.Removed || k.Item2.Entity?.Removed == true).ToArray())
        {
            Learned.Remove(key);
        }
    }
}
