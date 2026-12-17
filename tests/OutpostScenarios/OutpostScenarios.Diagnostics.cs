using System.Reflection;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Barotrauma;

internal sealed partial class OutpostScenarios
{
    internal IDisposable? StartReport()
    {
        if (Environment.GetEnvironmentVariable("ERAI_DIAGNOSTICS") is not { } level) { return null; }
        var type = ModUpdate.Method.DeclaringType!.Assembly.GetType("EnhancedReactorAI.Diagnostics", true)!;
        var mode = type.GetProperty("Level", BindingFlags.Static | BindingFlags.NonPublic)!;
        string marker = Path.GetFullPath("scenario-disabled");
        type.GetField("marker", BindingFlags.Static | BindingFlags.NonPublic)!.SetValue(null, marker);
        string Command(params string[] args) => (string)type.GetMethod("Execute", BindingFlags.Static | BindingFlags.NonPublic)!
            .Invoke(null, new object[] { args, true })!;
        Command("off");
        Check(File.Exists(marker) && mode.GetValue(null)!.ToString() == "Off", "Missing disabled marker.");
        Command("on");
        Check(!File.Exists(marker) && Equals(mode.GetValue(null),
            type.GetField("Default", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)), "Incorrect build default.");
        Check(!Command("path").Contains(Environment.CurrentDirectory), "Remote path leak.");
        if (level.Equals("off", StringComparison.OrdinalIgnoreCase)) { mode.SetValue(null, Enum.Parse(mode.PropertyType, level, true)); }
        else { Command("level", level); }
        Check(mode.GetValue(null)!.ToString()!.Equals(level, StringComparison.OrdinalIgnoreCase), "Incorrect level.");
        return new ReportCheck(type, level, LegacyRods);
    }

    private sealed class ReportCheck(Type type, string level, bool legacyRods) : IDisposable
    {
        public void Dispose()
        {
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
            var round = type.GetField("round", flags)!.GetValue(null);
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER")?
                .StartsWith("pickup study", StringComparison.OrdinalIgnoreCase) == true)
            {
                var plugin = typeof(GameMain).Assembly.GetType("Barotrauma.PluginData", true)!;
                var hooks = (IEnumerable<Delegate>)plugin.GetMethod("GetHooks", flags)!
                    .MakeGenericMethod(typeof(PluginCampaignSaveDelegate)).Invoke(null, null)!;
                var save = hooks.OfType<PluginCampaignSaveDelegate>().Single(h => h.Method.DeclaringType?.Assembly == type.Assembly);
                var xml = new XElement("campaign", new XAttribute("probe", 1));
                var original = new XElement(xml);
                save(GameMain.GameSession.Campaign!, xml);
                Check(XNode.DeepEquals(original, xml), "Pickup report changed campaign XML.");
            }
            if (level.Equals("off", StringComparison.OrdinalIgnoreCase))
            {
                Check(round == null, "Off created a report.");
                return;
            }
            Check(round != null, "Diagnostics failed to start.");
            var writer = round!.GetType().GetField("Writer", instance)!.GetValue(round)!;
            type.GetMethod("Execute", flags)!.Invoke(null, new object[] { new[] { "snapshot" }, true });
            type.GetMethod("End", flags)!.Invoke(null, null);
            Check((bool)writer.GetType().GetMethod("Drain", instance)!.Invoke(writer, null)!, "Report timed out.");
            string path = (string)writer.GetType().GetProperty("Location", instance)!.GetValue(writer)!;
            Console.WriteLine("Report " + path + " " + writer.GetType().GetProperty("Status", instance)!.GetValue(writer));
            using var zip = ZipFile.OpenRead(path);
            using var meta = JsonDocument.Parse(zip.GetEntry("session.json")!.Open());
            using var lines = new StreamReader(zip.GetEntry("events.jsonl")!.Open());
            using var readable = new StreamReader(zip.GetEntry("events.txt")!.Open());
            Check(type.GetField("round", flags)!.GetValue(null) == null, "Round leaked.");
            Check(zip.Entries.Any(e => e.FullName.StartsWith("snapshots/") && e.FullName.EndsWith(".json")), "Missing snapshot.");
            foreach (var snapshot in zip.Entries.Where(e => e.FullName.StartsWith("snapshots/") && e.FullName.EndsWith(".json")))
            {
                using var source = snapshot.Open();
                using var state = JsonDocument.Parse(source);
                double at = state.RootElement.GetProperty("frame").GetProperty("time").GetDouble();
                if (zip.GetEntry(snapshot.FullName[..^5] + "_timeline.jsonl") is not { } timeline) { continue; }
                using var frames = new StreamReader(timeline.Open());
                double previous = at - 10.001;
                int count = 0;
                while (frames.ReadLine() is { } frame)
                {
                    using var row = JsonDocument.Parse(frame);
                    double time = row.RootElement.GetProperty("time").GetDouble();
                    Check(time >= previous && time <= at + 3.001 && ++count <= 132, "Invalid timeline bounds.");
                    previous = time;
                }
            }
            var attempts = new Dictionary<int, int>();
            var workers = new Dictionary<int, int>();
            var taskTargets = new Dictionary<int, (string Kind, int Target)>();
            var fireAttempts = new Dictionary<int, HashSet<int>>();
            int id = 0;
            var codes = new HashSet<string>();
            var symptomSources = new HashSet<int>();
            var patients = new HashSet<int>();
            var treatments = new HashSet<int>();
            bool linkedTreatment = false;
            bool loadedReactor = false, rejectedReactor = false;
            bool observedSymptoms = false, delayedPatient = false;
            bool excludedStart = false, rejectedRefuge = false, heldTongs = false, highBackground = false;
            var landings = new HashSet<string>();
            while (lines.ReadLine() is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                string code = e.GetProperty("code").GetString()!;
                codes.Add(code);
                if (code == "task.created")
                {
                    taskTargets[e.GetProperty("taskId").GetInt32()] = (
                        e.GetProperty("data").GetProperty("kind").GetString()!, e.GetProperty("targetId").GetInt32());
                }
                if (code is "assignment.change" or "assignment.candidate")
                {
                    var decision = e.GetProperty("data");
                    if (e.GetProperty("taskId") is { ValueKind: JsonValueKind.Number } link &&
                        taskTargets.TryGetValue(link.GetInt32(), out var expected))
                    {
                        Check(expected == (decision.GetProperty("kind").GetString(), e.GetProperty("targetId").GetInt32()),
                            "An assignment was linked to another active task.");
                    }
                    if (code == "assignment.candidate")
                    {
                        Check(e.GetProperty("confidence").GetString() == "Calculated", "A bid was recorded as an observation.");
                    }
                    else if (decision.GetProperty("reason").GetString() == "assigned")
                    {
                        Check(decision.GetProperty("assignment").GetInt64() > 0 &&
                            double.IsFinite(decision.GetProperty("cost").GetDouble()) &&
                            double.IsFinite(decision.GetProperty("exposure").GetDouble()),
                            "Missing assignment identity or forecast.");
                    }
                }
                if (code is "reactor.leak" or "cleanup.reactorRejected")
                {
                    var data = e.GetProperty("data");
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        e.GetProperty("confidence").GetString() == "Calculated" &&
                        data.GetProperty("conditionPercentage").GetDouble() < 75, "Invalid reactor decision.");
                    if (code == "reactor.leak")
                    {
                        loadedReactor |= data.GetProperty("availableFuel").GetDouble() >= 200 &&
                            data.GetProperty("level").GetString() == "Extreme";
                    }
                    else
                    {
                        rejectedReactor |= data.GetProperty("reactor").TryGetInt32(out _) &&
                            data.GetProperty("reason").GetString() == "projected leak";
                    }
                }
                if (code == "refuge.selected")
                {
                    var selected = e.GetProperty("data");
                    double dose = selected.GetProperty("exposure").GetDouble();
                    Check(dose <= selected.GetProperty("limit").GetDouble(), "Over-budget retreat.");
                    if (selected.GetProperty("hold").GetBoolean())
                    {
                        Check(dose == 0 && selected.GetProperty("cost").GetDouble() == 0, "Nonzero stationary route.");
                    }
                }
                if (code == "risk.segment" && e.GetProperty("data") is var segment &&
                    segment.GetProperty("excluded").GetBoolean() && segment.GetProperty("excludedDose").GetDouble() > 0)
                {
                    Check(segment.GetProperty("contribution").GetDouble() == 0, "Starting dose counted.");
                    excludedStart = true;
                }
                if (code == "refuge.candidate")
                {
                    rejectedRefuge |= e.GetProperty("data").GetProperty("reason").GetString() == "over limit";
                }
                if (code == "treatment.environment")
                {
                    var gate = e.GetProperty("data");
                    heldTongs |= gate.GetProperty("tongs").GetBoolean() &&
                        gate.GetProperty("reason").GetString() == "patient carrying exposed rod";
                    highBackground |= gate.GetProperty("environment").GetString() == "High" &&
                        gate.GetProperty("reason").GetString() == "patient compartment above Medium";
                }
                if (code == "avoidance.landing")
                {
                    var landing = e.GetProperty("data");
                    string reason = landing.GetProperty("reason").GetString()!;
                    landings.Add(reason);
                    if (reason == "grounded")
                    {
                        Check(!landing.GetProperty("isClimbing").GetBoolean() && landing.GetProperty("onGround").GetBoolean(),
                            "Reported arrival on a ladder or above the floor.");
                    }
                }
                bool diagnostic = level.Equals("Diagnostic", StringComparison.OrdinalIgnoreCase);
                if (code is "exposure.symptoms" or "exposure.contamination")
                {
                    Check(e.GetProperty("threatId").GetInt32() > 0 &&
                        e.GetProperty("confidence").GetString() == "Inferred", "Missing exposure identity or provenance.");
                    int threat = e.GetProperty("threatId").GetInt32();
                    if (code == "exposure.symptoms")
                    {
                        symptomSources.Add(threat);
                        observedSymptoms |= e.GetProperty("data").GetProperty("patientId").GetInt32() !=
                            e.GetProperty("npcId").GetInt32();
                    }
                    else if (e.GetProperty("data").GetProperty("causeThreatId").ValueKind == JsonValueKind.Number &&
                        symptomSources.Contains(e.GetProperty("data").GetProperty("causeThreatId").GetInt32()))
                    {
                        patients.Add(threat);
                    }
                    if (code == "exposure.contamination" && e.GetProperty("data").GetProperty("delayed").GetBoolean())
                    {
                        delayedPatient |= e.GetProperty("npcId").GetInt32() != e.GetProperty("targetId").GetInt32() &&
                            e.GetProperty("data").GetProperty("room").ValueKind == JsonValueKind.Number;
                    }
                }
                if (code == "task.created" && e.GetProperty("data").GetProperty("kind").GetString() == "Treatment" &&
                    e.GetProperty("threatId").ValueKind == JsonValueKind.Number && patients.Contains(e.GetProperty("threatId").GetInt32()))
                {
                    treatments.Add(e.GetProperty("taskId").GetInt32());
                }
                if (code == "attempt.started" && treatments.Contains(e.GetProperty("taskId").GetInt32()))
                {
                    linkedTreatment = true;
                }
                if (code == "exposure.contact")
                {
                    var contact = e.GetProperty("data");
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        (contact.GetProperty("outcome").GetString() != "qualified" ||
                        contact.GetProperty("seconds").GetDouble() >= 3 &&
                        contact.GetProperty("level").GetString() is "Medium" or "High" or "Extreme"),
                        "Invalid exposure qualification.");
                }
                if (code == "exposure.window")
                {
                    var window = e.GetProperty("data");
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        window.GetProperty("growth").GetDouble() > 10 && window.GetProperty("seconds").GetDouble() <= 20,
                        "The report does not explain a qualifying dose.");
                }
                if (code is "pickup.travel" or "pickup.route" or "pickup.reach" or "route.excluded")
                {
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase), "Detailed pickup leaked into Basic.");
                }
                if (code == "movement.transition")
                {
                    var transition = e.GetProperty("data");
                    Check(transition.GetProperty("elapsed").GetDouble() >= 0 &&
                        transition.GetProperty("outcome").GetString() != null, "Missing transition result.");
                    var timing = transition.GetProperty("timing");
                    if (level.Equals("Basic", StringComparison.OrdinalIgnoreCase))
                    {
                        Check(timing.ValueKind == JsonValueKind.Null, "Detailed timing leaked into Basic.");
                    }
                    else
                    {
                        double predicted = timing.GetProperty("predicted").GetDouble();
                        Check(predicted >= 0 && timing.GetProperty("limit").GetDouble() == Math.Max(5, 1.5 * predicted),
                            "Telemetry allowance differs from the trip estimate.");
                    }
                }
                if (code == "cleanup.budget")
                {
                    var budget = e.GetProperty("data");
                    double expected = Math.Max(budget.GetProperty("minimum").GetDouble(),
                        budget.GetProperty("movement").GetDouble() + budget.GetProperty("actions").GetDouble());
                    Check(Math.Abs(expected - budget.GetProperty("total").GetDouble()) < 0.0001, "Wrong total budget.");
                }
                if (code == "pickup.result")
                {
                    var result = e.GetProperty("data");
                    Check(result.GetProperty("interactionId").TryGetInt32(out _) &&
                        result.GetProperty("returned").ValueKind is JsonValueKind.True or JsonValueKind.False &&
                        (result.GetProperty("after").ValueKind == JsonValueKind.Null) ==
                            level.Equals("Basic", StringComparison.OrdinalIgnoreCase), "Unexpected pickup result.");
                }
                if (code == "spray.position")
                {
                    var position = e.GetProperty("data");
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        position.GetProperty("reason").GetString() != null &&
                        (diagnostic || position.GetProperty("door").ValueKind == JsonValueKind.Null),
                        "Unexpected spray position detail.");
                }
                if (code == "threat.corpse") { Check(e.GetProperty("threatId").TryGetInt32(out _), "Lost corpse threat ID."); }
                if (code == "treatment.posture") { Check(e.GetProperty("attemptId").TryGetInt32(out _), "Lost treatment attempt ID."); }
                if (code == "geiger.state") { Check(diagnostic, "Counter transitions require Diagnostic."); }
                if (code == "geiger.match")
                {
                    var data = e.GetProperty("data");
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        data.GetProperty("reason").GetString() != null &&
                        data.GetProperty("matchCount").GetInt32() == data.GetProperty("threatIds").GetArrayLength() &&
                        (data.GetProperty("pulse").ValueKind == JsonValueKind.Object) == diagnostic,
                        "Invalid Geiger decision or detail level.");
                }
                if (e.GetProperty("attemptId") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out int attempt))
                {
                    int task = e.GetProperty("taskId").GetInt32();
                    if (code == "attempt.started")
                    {
                        Check(attempts.TryAdd(attempt, task), "Duplicate attempt.");
                        if (e.GetProperty("data").GetProperty("priorWorker") is { ValueKind: JsonValueKind.Number } prior)
                        {
                            Check(workers.GetValueOrDefault(task) == prior.GetInt32(), "Task handoff lost the previous worker.");
                        }
                        workers[task] = e.GetProperty("npcId").GetInt32();
                        if (e.GetProperty("data").GetProperty("kind").GetString() == "Firefighting")
                        {
                            if (!fireAttempts.TryGetValue(task, out var responders)) { fireAttempts[task] = responders = new(); }
                            responders.Add(workers[task]);
                        }
                    }
                    Check(attempts.GetValueOrDefault(attempt) == task, "Attempt switched tasks.");
                }
                if (code == "candidate.rejected") { Check(!string.IsNullOrEmpty(e.GetProperty("data").GetProperty("why").GetString()), "Missing reason."); }
                if (code == "repeat") { Check(e.GetProperty("data").GetProperty("previousEvent").GetInt32() == id, "Broken repeat."); }
                Check(e.GetProperty("eventId").GetInt32() == ++id && readable.ReadLine()!.Contains($"#{id} {code} ") &&
                    e.GetProperty("roundId").GetString() == meta.RootElement.GetProperty("roundId").GetString(), "Broken event sequence.");
            }
            if (!level.Equals("Basic", StringComparison.OrdinalIgnoreCase))
            {
                string? filter = Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER");
                if (filter == "ER compatibility" && !legacyRods)
                {
                    Check(loadedReactor && rejectedReactor, "Missing reactor leak or cleanup rejection evidence.");
                }
                if (filter == "refuge planning") { Check(excludedStart && rejectedRefuge, "Missing retreat budget evidence."); }
                if (filter == "decontamination") { Check(heldTongs && highBackground, "Missing treatment blockers."); }
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "ladder refuge")
            {
                Check(landings.IsSupersetOf(new[] { "local", "adjacent", "descend", "grounded" }),
                    "Missing landing choices or confirmed arrival in the report.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "player exposure")
            {
                Check(observedSymptoms && delayedPatient && linkedTreatment,
                    "Missing player symptoms, last-known patient location or treatment linkage.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "personal exposure")
            {
                Check(codes.Contains("exposure.symptoms") && codes.Contains("exposure.contamination") &&
                    codes.Contains("assignment.change") && linkedTreatment, "Missing link from symptoms to a treatment attempt.");
                if (!level.Equals("Basic", StringComparison.OrdinalIgnoreCase))
                {
                    Check(codes.Contains("exposure.window") && codes.Contains("exposure.match") &&
                        codes.Contains("exposure.contact"), "Missing dose evidence.");
                }
                Check(codes.Contains("speech.allowed") && codes.Contains("speech.dropped"), "Missing speech quota outcomes.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "task planning")
            {
                Check(fireAttempts.Count == 3 && fireAttempts.Values.Any(group => group.Count == 2),
                    "Independent fires shared a task ID or teammates received separate task IDs.");
                Check(codes.Contains("assignment.change") && codes.Contains("objective.personal"), "Assignment events missing.");
                Check(codes.Contains("objective.selection"), "Missing objective selection.");
                if (!level.Equals("Basic", StringComparison.OrdinalIgnoreCase))
                {
                    Check(codes.Contains("objective.priority"), "Missing priority evidence.");
                    Check(codes.Contains("assignment.candidate") && codes.Contains("equipment.retained") &&
                        codes.Contains("fire.knowledge"), "Missing detailed planning evidence.");
                }
            }
            Check(readable.EndOfStream && id > 0 && zip.GetEntry("summary.txt") != null, "Incomplete report.");
            Check((int)type.GetField("errors", flags)!.GetValue(null)! == 0, "Telemetry raised an exception.");
            var guard = type.GetMethod("Guard", flags)!;
            Action brokenObserver = () => throw new InvalidOperationException("Injected observer fault");
            for (int i = 0; i < 3; i++) { guard.Invoke(null, new object[] { brokenObserver }); }
            Check(type.GetProperty("Level", flags)!.GetValue(null)!.ToString() == "Off", "Failing observer was not suspended.");
            Console.WriteLine($"Verified {id} records, {codes.Count} event codes.");
        }
    }
}
