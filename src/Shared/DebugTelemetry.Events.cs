using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Barotrauma;

namespace EnhancedReactorAI;

internal sealed partial class DebugTelemetry
{
    private static readonly string SessionId = Guid.NewGuid().ToString("N");
    private readonly string roundId = Guid.NewGuid().ToString("N");
    private readonly double start = Now;
    private readonly DateTime utc = DateTime.UtcNow;
    private readonly ResponseTasks tasks;
    internal readonly ReportWriter Writer;
    private readonly Dictionary<string, int> counts = new();
    private readonly Dictionary<ThreatKey, int> threats = new();
    private readonly Dictionary<(ResponseTaskKind, Entity), int> jobs = new();
    private readonly Dictionary<Entity, int> pending = new();
    private readonly Dictionary<Character, (int Task, int Attempt, double Start)> active = new();
    private readonly Dictionary<Entity, int> reserved = new();
    private readonly Dictionary<(Character, Entity), (string Signature, int Id)> plans = new();
    private readonly Dictionary<int, double> waiting = new();
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Character, object> players = new();
    private readonly Dictionary<int, Queue<double>> retries = new();
    private int sequence, ids;
    private readonly Dictionary<int, (int Attempts, double Duration)> totals = new();
    private readonly Dictionary<string, int> reasons = new();
    private readonly Dictionary<string, int> refusals = new();
    private readonly Dictionary<ResponseTaskKind, int> created = new();
    private readonly HashSet<ThreatKey> unresolved = new();
    private readonly Dictionary<Entity, double> completed = new();
    private readonly Dictionary<int, ushort> lastWorker = new();
    private int reassignments, replans, ended;
    private double totalSeconds, maxSeconds;
    private readonly string? seed = Level.Loaded?.Seed;
    private readonly string? mode = GameMain.GameSession?.GameMode?.GetType().Name;
    private readonly object? submarine = Describe(Submarine.MainSub);
    private readonly object? outpost = Describe(Level.Loaded?.StartOutpost);
    private static object? Describe(Submarine? sub) => sub == null ? null :
        new { sub.ID, sub.Info?.Name, type = sub.Info?.Type.ToString() };
    private static readonly JsonSerializerOptions Options = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.Create(System.Text.Unicode.UnicodeRanges.All),
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };
    private static string Json(object value) => JsonSerializer.Serialize(value, Options);

    internal DebugTelemetry(string root, string fallback, ResponseTasks tasks)
    {
        this.tasks = tasks;
        Writer = new(root, fallback, roundId);
    }

    internal void ChangeLevel(LogLevel previousLevel)
    {
        Record("recording.level", null, null, new { from = previousLevel.ToString(), to = Diagnostics.Level.ToString() });
        if (Diagnostics.Level != LogLevel.Diagnostic)
        {
            samples.Clear();
            sampleBytes = 0;
            tails.Clear();
            follow.Clear();
        }
    }

    internal void Equipment(Character worker, Item item, Character? holder, bool requestDrop, bool allowed)
    {
        Record("equipment.considered", worker, item, new
        {
            allowed, requestDrop, holder = holder == null ? null : Identity(holder),
            item = InventoryItem(item, worker), item.NonInteractable, worn = holder?.HasEquippedItem(item),
            reserved = reserved.ContainsKey(item), containerLocked = item.Container?.GetComponent<Barotrauma.Items.Components.ItemContainer>()?.Locked,
            mode = holder == null ? "world" : holder == worker ? "own" : requestDrop ? "handoff" : "incapacitated"
        }, true);
    }

    internal static void ReactorLeak(Item reactor, float availableFuel, RadiationLevel level)
    {
        try
        {
            Current?.Record("reactor.leak", null, reactor, new
            {
                reactor.ConditionPercentage, availableFuel, level = level.ToString()
            }, repeat: true, confidence: "Calculated");
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal static void ReactorRejected(Character worker, Item rod, Item reactor)
    {
        try
        {
            Current?.Record("cleanup.reactorRejected", worker, rod, new
            {
                reactor = reactor.ID, reactor.ConditionPercentage, reason = "projected leak"
            }, repeat: true, confidence: "Calculated");
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal static void Transfer(Character worker, Item rod, Item? device, string action, bool success)
    {
        if (Current is not { } log) { return; }
        try
        {
            log.Record("cleanup.transfer", worker, rod, new { interactionId = log.Interaction(), action,
                device = device?.ID, success, observed = InventoryItem(rod, worker) });
            if (!success) { log.Failure("cleanup.transferFailed", worker, rod); }
        }
        catch (Exception error) { Diagnostics.Fault(error); }
    }

    internal int Interaction() => ++ids;

    internal void Failure(string code, Character npc, Entity? target)
    {
        Record(code, npc, target, new { });
        if (Diagnostics.Level == LogLevel.Diagnostic) { Snapshot(code, active.GetValueOrDefault(npc).Task); }
    }

    internal void SceneReset()
    {
        samples.Clear();
        sampleBytes = 0;
        follow.Clear();
        tails.Clear();
        History.Clear();
        Learned.Clear();
        Cleared.Clear();
        Decisions.Clear();
        waiting.Clear();
        jobs.Clear();
        active.Clear();
        pending.Clear();
        threats.Clear();
        unresolved.Clear();
        completed.Clear();
        reserved.Clear();
        plans.Clear();
        Record("scene.reset", null, null, new { });
    }

    internal void Resume()
    {
        samples.Clear();
        sampleBytes = 0;
        follow.Clear();
        tails.Clear();
        active.Clear();
        reserved.Clear();
        pending.Clear();
        waiting.Clear();
        plans.Clear();
        Decisions.Clear();
        Learned.Clear();
        Record("recording.started", null, null, new { level = Diagnostics.Level.ToString() });
        foreach (var job in tasks.DebugJobs)
        {
            if (job.Target != null) { StartAttempt(job.Npc, job.Target, job.Kind, job.Step); }
            foreach (var resource in job.Resources) { ResourceChange(job.Npc, resource, true); }
        }
    }

    private object Identity(Character npc)
    {
        if (npc.IsPlayer || !npc.IsBot) { players.GetOrCreateValue(npc); }
        return new { npc.ID, name = players.TryGetValue(npc, out _) ? $"Player #{npc.ID}" : npc.Name,
            role = npc.Info?.Job?.Prefab.Identifier.Value, team = npc.TeamID.ToString(), npc.IsDead, npc.IsUnconscious };
    }

    private string? previous;
    private int repeats;
    private double lastRepeat;
    private void FlushRepeats()
    {
        if (repeats == 0) { return; }
        int count = repeats;
        repeats = 0;
        Record("repeat", null, null, new { previousEvent = sequence, count, lastRepeat });
    }

    internal void Record(string code, Character? npc, Entity? target, object data, bool repeat = false,
        string confidence = "Observed", int? taskId = null, int? threatId = null, int? planId = null,
        ResponseTaskKind? response = null)
    {
        string? key = repeat ? $"{code}/{npc?.ID}/{target?.ID}/{Json(data)}" : null;
        if (key != null && key == previous) { repeats++; lastRepeat = Now - start; return; }
        FlushRepeats();
        previous = key;
        counts[code] = counts.GetValueOrDefault(code) + 1;
        var attempt = npc == null ? default : active.GetValueOrDefault(npc);
        // A waiting bid may concern neither the active job nor the most recent
        // response to this target (e.g. a refuge and a fire in the same hull).
        if (response is { } kind)
        {
            if (target != null && jobs.TryGetValue((kind, target), out int job)) { taskId = job; }
        }
        else
        {
            if (taskId == null && target != null && pending.TryGetValue(target, out int task)) { taskId = task; }
            if (taskId == null && attempt.Task != 0) { taskId = attempt.Task; }
        }
        Writer.Append(Json(new { schemaVersion = 1, sessionId = SessionId, roundId, eventId = ++sequence,
            time = Now - start, code, confidence, npcId = npc?.ID, targetId = target?.ID, taskId,
            attemptId = attempt.Attempt == 0 || attempt.Task != taskId ? (int?)null : attempt.Attempt,
            threatId, planId, data }));
    }

    internal void CorpseTransition(ThreatKey key, Character body, string state) =>
        Record("threat.corpse", null, body, new { state, room = body.CurrentHull?.ID }, threatId: ThreatId(key));

    internal void RecordGeiger(Item counter, Character carrier, RadiationLevel level, string reason, double? age,
        int checks = 0, ThreatKey[]? matches = null, Entity? nearest = null, float distanceSquared = 0, float range = 0)
    {
        matches ??= Array.Empty<ThreatKey>();
        var ids = matches.Select(ThreatId).ToArray();
        Record("geiger.match", carrier, matches.FirstOrDefault().Entity, new
        {
            counter = counter.ID, level = level.ToString(), reason, checks, matchCount = matches.Length,
            sources = matches.Select(key => key.Entity?.ID).ToArray(), threatIds = ids,
            nearest = nearest?.ID, distance = nearest == null ? (float?)null : MathF.Sqrt(distanceSquared),
            range = nearest == null ? (float?)null : range,
            pulse = Diagnostics.Level == LogLevel.Diagnostic ? new
            {
                estimatedStart = Now - start - age, duration = 0.6, carrier.WorldPosition.X, carrier.WorldPosition.Y,
                positions = matches.Select(key => new { id = key.Entity?.ID, x = key.Entity?.WorldPosition.X,
                    y = key.Entity?.WorldPosition.Y }).ToArray()
            } : null
        }, confidence: reason == "RememberedEmitter" ? "Inferred" : "Calculated",
            threatId: ids.Length == 1 ? ids[0] : null);
    }

    internal void Symptom(Character npc, Character patient, RadiationThreat observation, RadiationAwareness.Change change)
    {
        int id = ThreatId(observation.Key);
        Record("exposure.symptoms", npc, observation.Key.Entity,
            new { patientId = patient.ID, level = observation.Level.ToString(), room = observation.Place?.Room.ID },
            confidence: "Inferred", threatId: id);
        if (Diagnostics.Detailed)
        {
            Record("exposure.window", npc, observation.Key.Entity, new
            {
                patientId = patient.ID, change.Strength, change.Baseline, change.Seconds, growth = change.Strength - change.Baseline,
                change.PreviousContamination
            }, confidence: "Calculated", threatId: id);
        }
        if (Diagnostics.Level == LogLevel.Diagnostic)
        {
            follow[npc] = Now + 3;
            Snapshot("radiation symptoms");
        }
    }

    internal void Exposure(Character npc, ThreatKey patient, ThreatKey cause, RadiationLevel level, string outcome,
        ThreatPlace? place = null, bool delayed = false)
    {
        Record("exposure.contamination", npc, patient.Entity, new
        {
            outcome, level = level.ToString(), cause = cause.Entity?.ID, room = place?.Room.ID, delayed,
            causeThreatId = threats.TryGetValue(cause, out int id) ? id : (int?)null
        }, confidence: "Inferred", threatId: ThreatId(patient));
    }

    private int ThreatId(ThreatKey key)
    {
        if (!threats.TryGetValue(key, out int id)) { threats[key] = id = ++ids; }
        return id;
    }

    private void ObserveThreat(ThreatEvent occurrence)
    {
        var observation = occurrence switch
        {
            ThreatObservation direct => direct,
            ThreatReported report => report.Observation,
            ThreatKnowledgeChanged change => change.Observation,
            _ => null
        };
        if (observation == null)
        {
            if (occurrence is ThreatSourceEliminated gone)
            {
                Record("threat.eliminated", null, gone.Key.Entity, new { }, threatId: ThreatId(gone.Key));
                threats.Remove(gone.Key);
                unresolved.Remove(gone.Key);
            }
            return;
        }
        var threat = observation.Threat;
        var key = threat.Key;
        if (occurrence is ThreatResolved { LocationOnly: false }) { unresolved.Remove(key); }
        if (occurrence is ThreatSourceIdentified identified) { unresolved.Remove(identified.Previous); }
        if (occurrence is ThreatDetected or ThreatMoved or ThreatSourceIdentified) { unresolved.Add(key); }
        var actor = (occurrence as ThreatKnowledgeChanged)?.Npc ?? (occurrence as ThreatReported)?.Speaker;
        Record("threat." + occurrence.GetType().Name, actor, key.Entity, new
        {
            observation = observation.GetType().Name, kind = key.Kind.ToString(), level = threat.Level.ToString(),
            room = threat.Place?.Room.ID, x = threat.Place?.WorldPosition.X, y = threat.Place?.WorldPosition.Y,
            threat.Range, radio = (occurrence as ThreatReported)?.Radio,
            previousThreatId = observation is ThreatSourceIdentified known ? ThreatId(known.Previous) : (int?)null,
            locationOnly = (observation as ThreatResolved)?.LocationOnly
        }, threatId: ThreatId(key));
    }

    private int BeginTask(Entity target, ResponseTaskKind kind, string reason)
    {
        if (!jobs.TryGetValue((kind, target), out int id))
        {
            created[kind] = created.GetValueOrDefault(kind) + 1;
            jobs[(kind, target)] = id = ++ids;
            waiting[id] = Now;
            Record("task.created", null, target, new { kind = kind.ToString(), reason,
                patient = target is Character c ? Identity(c) : null }, taskId: id,
                threatId: threats.Where(t => t.Key.Entity == target).Select(t => (int?)t.Value).FirstOrDefault());
        }
        pending[target] = id;
        return id;
    }

    internal void CloseTask(TaskKey key)
    {
        if (!jobs.TryGetValue((key.Kind, key.Target), out int id) || active.Values.Any(a => a.Task == id)) { return; }
        jobs.Remove((key.Kind, key.Target));
        waiting.Remove(id);
        retries.Remove(id);
        lastWorker.Remove(id);
        if (pending.GetValueOrDefault(key.Target) == id) { pending.Remove(key.Target); }
        Decisions.Remove(key.Target);
        Record("task.closed", null, key.Target, new { kind = key.Kind.ToString() }, taskId: id);
    }

    private void StartAttempt(Character npc, Entity target, ResponseTaskKind kind, string step)
    {
        int id = BeginTask(target, kind, "direct assignment");
        waiting.Remove(id);
        active[npc] = (id, ++ids, Now);
        bool additional = active.Any(pair => pair.Key != npc && pair.Value.Task == id);
        if (lastWorker.TryGetValue(id, out ushort prior) && prior != npc.ID && !additional) { reassignments++; }
        lastWorker[id] = npc.ID;
        var total = totals.GetValueOrDefault(id);
        totals[id] = (total.Attempts + 1, total.Duration);
        Record("attempt.started", npc, target, new { kind = kind.ToString(), step, worker = Identity(npc),
            additional, priorWorker = additional || prior == 0 ? (ushort?)null : prior,
            reservations = Diagnostics.Detailed ? tasks.DebugJobs.Where(j => j.Npc == npc).SelectMany(j => j.Resources)
                .Where(reserved.ContainsKey).Select(r => reserved[r]).ToArray() : null });
        if (Diagnostics.Detailed && Decisions.TryGetValue(target, out var job))
        {
            foreach (var (candidate, decision) in job.Candidates)
            {
                Record("candidate.result", candidate, target, new { decision.Rank, decision.Outcome,
                    selected = job.Workers.Contains(candidate), blocked = decision.Blocked?.ID });
            }
        }
        CheckRetry(id);
    }

    private void CheckRetry(int id)
    {
        if (Diagnostics.Level != LogLevel.Diagnostic) { return; }
        if (!retries.TryGetValue(id, out var times)) { retries[id] = times = new(); }
        while (times.TryPeek(out double t) && Now - t > 10) { times.Dequeue(); }
        times.Enqueue(Now);
        if (times.Count >= 3) { Snapshot("repeated attempts or replans", id); }
    }

    private void FinishAttempt(Character npc, Entity? target, ResponseTaskKind kind, string reason)
    {
        if (!active.TryGetValue(npc, out var a)) { return; }
        if (kind == ResponseTaskKind.Firefighting && target is Hull { FireSources.Count: 0 }) { reason = "fire cleared"; }
        var total = totals.GetValueOrDefault(a.Task);
        totals[a.Task] = (total.Attempts, total.Duration + Now - a.Start);
        ended++;
        totalSeconds += Now - a.Start;
        maxSeconds = Math.Max(maxSeconds, Now - a.Start);
        reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
        bool complete = reason is "completed" or "arrived" or "arrest complete" or "counter collected" or "fire cleared";
        Record(complete ? "attempt.completed" : "attempt.ended", npc, target,
            new { kind = kind.ToString(), reason, duration = Now - a.Start }, taskId: a.Task);
        bool last = !active.Any(pair => pair.Key != npc && pair.Value.Task == a.Task);
        if (last && target != null && pending.GetValueOrDefault(target) == a.Task) { pending.Remove(target); }
        if (complete && last && target != null)
        {
            jobs.Remove((kind, target));
            retries.Remove(a.Task);
            lastWorker.Remove(a.Task);
            if (Diagnostics.Level == LogLevel.Diagnostic && kind is ResponseTaskKind.RodCleanup or ResponseTaskKind.Treatment)
            {
                completed[target] = Now;
            }
        }
        else if (!complete && Diagnostics.Level == LogLevel.Diagnostic &&
            reason is not ("danger or refuge changed" or "handoff" or "confirming transfer") &&
            !reason.StartsWith("superseded", StringComparison.Ordinal))
        {
            follow[npc] = Now + 3;
            if (target is Character patient) { follow[patient] = Now + 3; }
            Snapshot(reason, a.Task);
        }
        active.Remove(npc);
    }

    private void ResourceChange(Character? npc, Entity item, bool reserve)
    {
        if (reserve && !reserved.ContainsKey(item)) { reserved[item] = ++ids; }
        if (Diagnostics.Detailed)
        {
            Record(reserve ? "resource.reserved" : "resource.released", npc, item,
                new { reservationId = reserved.GetValueOrDefault(item), resource = item is Item i ? InventoryItem(i, npc) : null });
        }
        if (!reserve) { reserved.Remove(item); }
    }

    private void RouteDecision(Character npc, Entity source, RadiationPlan? selected, RadiationPlan? rejected,
        double limit, Entity? blocked, string reason)
    {
        if (!Diagnostics.Detailed) { return; }
        var plan = selected ?? rejected;
        var old = plans.GetValueOrDefault((npc, source));
        var legs = plan?.Routes.Select(r => new { target = (r.Travel.Target as Entity)?.ID,
            step = r.Travel.Step.ToString(), resource = r.Travel.Resource.ID, suit = r.Travel.SuitAfter?.ID, r.Travel.CarrySourceAfter, r.Travel.CloseEnough,
            r.OverridePath, nodes = r.Path?.Nodes.Select(n => n.ID).ToArray() }).ToArray();
        string fingerprint = Json(new { accepted = selected != null, legs });
        bool changed = old.Signature != fingerprint;
        int id = changed ? ++ids : old.Id;
        plans[(npc, source)] = (fingerprint, id);
        Record("plan.review", npc, source, new { changed, previousPlanId = old.Id, accepted = selected != null,
            reason = selected != null ? "minimum feasible cost" : rejected != null ? "exposure limit" : reason,
            blocked = blocked?.ID, plan?.Cost, plan?.Exposure, plan?.Seconds, limit, legs,
            costs = plan?.Routes.Select(r => new { r.Cost, r.Exposure, r.Seconds, r.Travel.Pickup,
                x = r.Arrival.X, y = r.Arrival.Y }) }, true, "Calculated", planId: id);
        if (changed && old.Id != 0)
        {
            replans++;
            if (pending.TryGetValue(source, out int job)) { CheckRetry(job); }
        }
    }

    internal void Save()
    {
        FlushRepeats();
        var assembly = typeof(Plugin).Assembly;
        var metadata = new { schemaVersion = 1, sessionId = SessionId, roundId, utc, start, duration = Now - start,
            buildId = assembly.ManifestModule.ModuleVersionId, configuration = Diagnostics.Default == LogLevel.Basic ? "Release" : "Debug",
            mode, seed, submarine, outpost, players = Character.CharacterList.Count(c => c.IsPlayer),
            npcs = Character.CharacterList.Count(c => c.IsBot),
            role = Diagnostics.Role, platform = Environment.OSVersion.Platform.ToString(),
            level = Diagnostics.Level.ToString(), buildDefault = Diagnostics.Default.ToString(),
            version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
            game = assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "GameVersion")?.Value,
            characters = Character.CharacterList.Count(), mods = ContentPackageManager.EnabledPackages.All.Select(p =>
                new { p.Name, version = p.ModVersion.ToString() }).ToArray() };
        Writer.Save(Json(metadata), $"ERAI round {roundId}\nEvents {sequence}, seconds {Now - start:F1}, snapshots {snapshots}\n" +
            $"Active tasks {string.Join(", ", active.Values.Select(a => a.Task))}\nWaiting {string.Join(", ", waiting.Keys)}\n" +
            $"Active threats {unresolved.Count}, reassignments {reassignments}, replans {replans}\n" +
            $"Mean attempt {totalSeconds / Math.Max(1, ended):F2}s, longest {maxSeconds:F2}s\n" +
            "Tasks by kind\n" + string.Join("\n", created.Select(c => $"{c.Key} {c.Value}")) +
            "\nCandidate refusals\n" + string.Join("\n", refusals.OrderByDescending(r => r.Value).Take(10).Select(r => $"{r.Key} {r.Value}")) +
            "\nMost attempts and total active seconds\n" +
            string.Join("\n", totals.OrderByDescending(t => t.Value.Attempts).Take(10)
                .Select(t => $"Task #{t.Key} {t.Value.Attempts} attempts {t.Value.Duration:F2}s")) +
            "\nEnd reasons\n" + string.Join("\n", reasons.Select(r => $"{r.Key} {r.Value}")) + "\nEvents\n" +
            string.Join("\n", counts.OrderByDescending(p => p.Value).Select(p => $"{p.Key} {p.Value}")));
    }
}
