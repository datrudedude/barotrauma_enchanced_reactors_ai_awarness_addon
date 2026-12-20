using System.Reflection;
using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using Barotrauma;

internal sealed partial class OutpostScenarios
{
    internal IDisposable? StartReport(Action<string>? verified = null)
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
        return new ReportCheck(type, level, LegacyRods, verified);
    }

    private sealed class ReportCheck(Type type, string level, bool legacyRods, Action<string>? verified) : IDisposable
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
            var occupiedBy = new HashSet<string>();
            var handoffs = new Dictionary<int, int>();
            bool combatHandoff = false;
            bool multiSourceReport = false, reportLearned = false;
            bool fireReported = false, clearReported = false;
            int id = 0;
            var codes = new HashSet<string>();
            bool ignoredWorker = false, restoredWorker = false;
            bool armoryAllowed = false, armoryRejected = false, moved = false;
            bool missingIndex = false;
            var symptomSources = new HashSet<int>();
            var patients = new HashSet<int>();
            var treatments = new HashSet<int>();
            bool linkedTreatment = false;
            var handOutcomes = new HashSet<string>();
            var airJobs = new HashSet<string>();
            var suitRejections = new HashSet<string>();
            var nativeGear = new HashSet<(string? Gear, string? Action)>();
            bool blockedPath = false, failedGear = false;
            bool closed = false, reopened = false;
            bool loadedReactor = false, rejectedReactor = false;
            bool queuedSupply = false, noStockSlot = false, stockFailure = false;
            bool protectedStock = false, freeStock = false;
            bool observedSymptoms = false, delayedPatient = false;
            var landings = new HashSet<string>();
            while (lines.ReadLine() is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                string code = e.GetProperty("code").GetString()!;
                codes.Add(code);
                if (code == "treatment.patientAvoidance")
                {
                    bool ignore = e.GetProperty("data").GetProperty("ignoreWorker").GetBoolean();
                    restoredWorker |= ignoredWorker && !ignore;
                    ignoredWorker |= ignore;
                }
                if (code == "outpost.stock")
                {
                    var stock = e.GetProperty("data");
                    int stockRound = stock.GetProperty("round").GetInt32();
                    Check(stockRound is >= 1 and <= 3 && stockRound > stock.GetProperty("existing").GetInt32(),
                        "Stock attempted an unnecessary supply.");
                    queuedSupply |= stock.GetProperty("result").GetString() == "queued";
                    noStockSlot |= stock.GetProperty("result").GetString() == "no slot";
                }
                if (code == "outpost.stockFailed")
                {
                    var failure = e.GetProperty("data");
                    stockFailure |= failure.GetProperty("stage").GetString() == "queue" &&
                        failure.GetProperty("type").GetString() == nameof(InvalidOperationException);
                }
                if (code == "outpost.ownership")
                {
                    var ownership = e.GetProperty("data");
                    bool theft = ownership.GetProperty("illegitimate").GetBoolean();
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        theft != ownership.GetProperty("allowStealing").GetBoolean(), "Invalid station ownership report.");
                    protectedStock |= theft;
                    freeStock |= !theft;
                }
                if (code == "travel.gear")
                {
                    var data = e.GetProperty("data");
                    nativeGear.Add((data.GetProperty("gear").GetString(), data.GetProperty("action").GetString()));
                }
                if (code == "travel.abandoned")
                {
                    var data = e.GetProperty("data");
                    failedGear |= data.GetProperty("child").GetString() == "find diving gear";
                    if (data.GetProperty("step").GetString() == "Stage crate" &&
                        data.GetProperty("unreachable").ValueKind == JsonValueKind.True &&
                        !data.GetProperty("unsafeTarget").GetBoolean() && !data.GetProperty("unreachableTarget").GetBoolean())
                    {
                        var route = data.GetProperty("route");
                        blockedPath |= level.Equals("Basic", StringComparison.OrdinalIgnoreCase)
                            ? route.ValueKind == JsonValueKind.Null
                            : route.EnumerateArray().Any(hull => hull.GetProperty("unsafeRoom").GetBoolean());
                    }
                }
                if (code == "pickup.hands")
                {
                    var data = e.GetProperty("data");
                    handOutcomes.Add(data.GetProperty("outcome").GetString()!);
                    Check(data.TryGetProperty("left", out _) && data.TryGetProperty("right", out _), "Missing hand state.");
                }
                Check(code is not ("fire.retry" or "fire.knowledge" or "leak.step" or "emergency.air"), "Retired event.");
                if (code == "reactor.repairSkill")
                {
                    var data = e.GetProperty("data");
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        data.GetProperty("native").GetSingle() == AIObjectiveRepairItems.RequiredSuccessFactor &&
                        data.GetProperty("threshold").GetSingle() == 0, "Incorrect autonomous repair skill threshold.");
                }
                if (code == "fire.priority")
                {
                    var data = e.GetProperty("data");
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        data.GetProperty("native").GetSingle() is > 0 and < 85 && data.GetProperty("priority").GetSingle() == 85,
                        "Invalid native fire priority override.");
                }
                if (code == "merchant.trade")
                {
                    var data = e.GetProperty("data");
                    bool blocked = data.GetProperty("blocked").GetBoolean();
                    Check(blocked == (data.GetProperty("danger").GetBoolean() || data.GetProperty("unsafePost").GetBoolean()),
                        "Merchant decision lacks a radiation reason.");
                    closed |= blocked;
                    reopened |= closed && !blocked;
                }
                if (code == "protection.candidate")
                {
                    var data = e.GetProperty("data");
                    string? rejection = data.GetProperty("rejection").GetString();
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        e.GetProperty("confidence").GetString() == "Calculated" &&
                        data.GetProperty("suitable").GetBoolean() == (rejection == null), "Invalid suit decision.");
                    bool evaluated = rejection is null or "insufficient radiation protection";
                    Check(data.GetProperty("predicted").ValueKind == (evaluated ? JsonValueKind.Number : JsonValueKind.Null),
                        "A skipped suit check must not report a risk estimate.");
                    if (rejection != null && data.GetProperty("air").GetBoolean()) { suitRejections.Add(rejection); }
                }
                if (code == "protection.request" && e.GetProperty("data").GetProperty("air").GetBoolean())
                {
                    var data = e.GetProperty("data");
                    Check(!data.GetProperty("optional").GetBoolean(), "Breathing protection was optional.");
                    airJobs.Add(data.GetProperty("kind").GetString()!);
                }
                if (code == "task.created")
                {
                    taskTargets[e.GetProperty("taskId").GetInt32()] = (
                        e.GetProperty("data").GetProperty("kind").GetString()!, e.GetProperty("targetId").GetInt32());
                }
                if (code is "assignment.change" or "assignment.candidate" or "assignment.occupied")
                {
                    var decision = e.GetProperty("data");
                    if (e.GetProperty("taskId") is { ValueKind: JsonValueKind.Number } link &&
                        taskTargets.TryGetValue(link.GetInt32(), out var expected))
                    {
                        Check(expected == (decision.GetProperty("kind").GetString(), e.GetProperty("targetId").GetInt32()),
                            "An assignment was linked to another active task.");
                    }
                    if (code == "assignment.occupied")
                    {
                        Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                            decision.GetProperty("currentPriority").GetDouble() > decision.GetProperty("priority").GetDouble(),
                            "A candidate was marked busy without a stronger selected objective.");
                        occupiedBy.Add(decision.GetProperty("current").GetString()!);
                    }
                    else if (code == "assignment.candidate")
                    {
                        Check(e.GetProperty("confidence").GetString() == "Calculated", "A bid was recorded as an observation.");
                    }
                    else if (decision.GetProperty("reason").GetString() == "higher priority work")
                    {
                        var handoff = decision.GetProperty("handoff");
                        int next = handoff.GetProperty("replacement").GetInt32();
                        Check(handoff.GetProperty("priority").GetDouble() > decision.GetProperty("priority").GetDouble() &&
                            next != e.GetProperty("npcId").GetInt32() && handoffs.TryAdd(e.GetProperty("taskId").GetInt32(), next),
                            "Missing or invalid higher-priority handoff.");
                        combatHandoff |= handoff.GetProperty("current").GetString() == "combat";
                    }
                    else if (decision.GetProperty("reason").GetString() == "assigned")
                    {
                        if (e.GetProperty("taskId") is { ValueKind: JsonValueKind.Number } job && handoffs.Remove(job.GetInt32(), out int replacement))
                        {
                            Check(e.GetProperty("npcId").GetInt32() == replacement, "Handoff went to a different worker.");
                        }
                        Check(decision.GetProperty("assignment").GetInt64() > 0 &&
                            (decision.GetProperty("kind").GetString() == "Treatment"
                                ? decision.GetProperty("priority").GetDouble() is >= 45 and <= 79
                                : decision.GetProperty("priority").GetDouble() == 80) &&
                            !decision.TryGetProperty("exposure", out _), "Invalid priority or stale forecast.");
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
                if (code == "cleanup.destination")
                {
                    var data = e.GetProperty("data");
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase), "Basic included candidate scans.");
                    if (data.GetProperty("storageType").GetString() == "coilgunammoshelf" &&
                        data.GetProperty("type").GetString() == "fuelrodcrate")
                    {
                        Check(data.GetProperty("storage").GetInt32() == data.GetProperty("access").GetInt32(),
                            "The crate access point was not its shelf.");
                        armoryAllowed |= data.GetProperty("rejection").ValueKind == JsonValueKind.Null;
                        armoryRejected |= data.GetProperty("rejection").GetString() == "unreachable";
                    }
                }
                if (code == "cleanup.relocation")
                {
                    var data = e.GetProperty("data");
                    Check(data.GetProperty("after").GetDouble() <= data.GetProperty("before").GetDouble() * 0.75,
                        "Relocation lacked a meaningful improvement.");
                }
                if (code == "cleanup.transfer" && e.GetProperty("data").GetProperty("action").GetString() == "relocate")
                {
                    moved |= e.GetProperty("data").GetProperty("success").GetBoolean();
                }
                if (code == "radiation.node")
                {
                    var sample = e.GetProperty("data");
                    Check(!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                        e.GetProperty("confidence").GetString() == "Calculated" &&
                        e.GetProperty("threatId").GetInt32() > 0 && sample.GetProperty("radius").GetDouble() > 0 &&
                        sample.GetProperty("contribution").GetDouble() >= 0, "Missing or invalid calculated node exposure.");
                }
                if (code == "refuge.selected")
                {
                    var selected = e.GetProperty("data");
                    Check(selected.GetProperty("level").GetDouble() >= 0 && !selected.TryGetProperty("limit", out _),
                        "Invalid local refuge assessment.");
                    var search = selected.GetProperty("search");
                    bool basic = level.Equals("Basic", StringComparison.OrdinalIgnoreCase);
                    Check((search.ValueKind == JsonValueKind.Null) == basic, "Wrong refuge search detail level.");
                    if (!basic)
                    {
                        int evaluated = search.GetProperty("evaluated").GetInt32();
                        Check(search.GetProperty("indexed").GetInt32() >= evaluated &&
                            evaluated >= search.GetProperty("insufficient").GetInt32(), "Invalid refuge search counts.");
                        var audit = search.GetProperty("startIndex");
                        if (audit.ValueKind == JsonValueKind.Object)
                        {
                            Check(level.Equals("Diagnostic", StringComparison.OrdinalIgnoreCase) &&
                                selected.GetProperty("hold").GetBoolean() &&
                                search.GetProperty("currentNode").ValueKind == JsonValueKind.Null, "Unexpected index audit.");
                            missingIndex |= audit.GetProperty("live").GetInt32() > 0 &&
                                audit.GetProperty("indexed").GetInt32() == 0 && evaluated == 0 &&
                                audit.GetProperty("liveCount").GetInt32() == audit.GetProperty("indexedCount").GetInt32();
                        }
                    }
                }
                if (code == "path.radiation")
                {
                    var corridor = e.GetProperty("data");
                    Check(corridor.GetProperty("kv").GetInt32() is 0 or 1 &&
                        corridor.GetProperty("avoid").GetDouble() is >= 0 and <= 81 &&
                        corridor.GetProperty("index").GetInt32() <= corridor.GetProperty("end").GetInt32(), "Invalid corridor assessment.");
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
                Check(code is not ("cleanup.budget" or "movement.transition" or "risk.segment" or "plan.review"),
                    "A removed route forecast was recorded.");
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
                if (code == "radiation.playerReport")
                {
                    var data = e.GetProperty("data");
                    multiSourceReport |= data.GetProperty("sources").GetInt32() >= 2 &&
                        data.GetProperty("recipients").GetInt32() >= 2;
                    Check(data.GetProperty("fireReportSent").GetBoolean(), "Native fire report was not forwarded.");
                    fireReported |= data.GetProperty("fires").GetInt32() > 0;
                    clearReported |= data.GetProperty("fires").GetInt32() == 0;
                }
                if (code == "knowledge.learn" && e.GetProperty("data").GetProperty("method").GetString() == "PlayerReport")
                {
                    reportLearned = true;
                }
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
                        Check(e.GetProperty("data").GetProperty("kind").GetString() != "Firefighting",
                            "A separate firefighter job was dispatched.");
                    }
                    Check(attempts.GetValueOrDefault(attempt) == task, "Attempt switched tasks.");
                }
                if (code == "candidate.rejected") { Check(!string.IsNullOrEmpty(e.GetProperty("data").GetProperty("why").GetString()), "Missing reason."); }
                if (code == "repeat") { Check(e.GetProperty("data").GetProperty("previousEvent").GetInt32() == id, "Broken repeat."); }
                Check(e.GetProperty("eventId").GetInt32() == ++id && readable.ReadLine()!.Contains($"#{id} {code} ") &&
                    e.GetProperty("roundId").GetString() == meta.RootElement.GetProperty("roundId").GetString(), "Broken event sequence.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "response conflict:")
            {
                Check(codes.Contains("reactor.repairBlocked") && restoredWorker,
                    "Missing rod block or patient avoidance transitions.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "outpost stock:")
            {
                Check(queuedSupply && noStockSlot && stockFailure, "Missing partial stock or isolated failure evidence.");
            }
            if (!level.Equals("Basic", StringComparison.OrdinalIgnoreCase) &&
                Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") is "outpost stock:" or "outpost stock: ownership")
            {
                Check(protectedStock && freeStock, "Ownership report did not distinguish station property from free loot.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") is "fuel work:" or "autonomous reactor repair")
            {
                Check(codes.Contains("reactor.repairReport"), "Missing accepted reactor repair report.");
                if (!level.Equals("Basic", StringComparison.OrdinalIgnoreCase))
                {
                    Check(codes.Contains("reactor.repairSkill") && codes.Contains("reactor.priority"),
                        "Missing reactor skill threshold or repair priority.");
                }
            }
            if (!level.Equals("Basic", StringComparison.OrdinalIgnoreCase))
            {
                string? filter = Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER");
                if (filter == "fuel work:")
                {
                    Check(codes.IsSupersetOf(new[] { "reactor.priority", "reactor.unload", "reactor.warning",
                        "reactor.forecast", "reactor.reserve" }), "Missing fuel handling or repair decisions.");
                }
                if (filter == "protection:")
                {
                    Check(suitRejections.IsSupersetOf(new[] { "pickup requires diving gear", "insufficient oxygen",
                        "insufficient pressure protection", "air trip cooldown" }) && codes.Contains("target.unblocked") &&
                        airJobs.SetEquals(new[] { "RodCleanup" }) &&
                        nativeGear.Contains(($"find diving gear ({Tags.LightDivingGear})", "started")),
                        "Missing combined protection, native air search or recovery evidence.");
                }
                if (filter == "radiation regression:")
                {
                    Check(armoryAllowed && armoryRejected && moved && codes.Contains("cleanup.relocation") &&
                        codes.Contains("target.blocked") && codes.Contains("target.unblocked"),
                        "Missing armory access, temporary transfer or exclusion evidence.");
                }
                if (filter == "node field:")
                {
                    Check(!level.Equals("Diagnostic", StringComparison.OrdinalIgnoreCase) || missingIndex,
                        "Missing same-count waypoint index fault in the report.");
                    Check(codes.Contains("radiation.node") && codes.Contains("refuge.selected") &&
                        codes.Contains("refuge.end"), "Missing node or withdrawal evidence.");
                }
                if (filter == "ER compatibility" && !legacyRods)
                {
                    Check(loadedReactor && rejectedReactor, "Missing reactor leak or cleanup rejection evidence.");
                }
                if (filter == "decontamination") { Check(codes.Contains("target.evaluation"), "Missing personal risk evidence."); }
            }
            Check(handoffs.Count == 0, "A handoff was not followed by a replacement assignment on the same task.");
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "travel:")
            {
                foreach (var gear in new[] { Tags.LightDivingGear, Tags.HeavyDivingGear })
                {
                    foreach (var action in new[] { "started", "completed", "abandoned" })
                    {
                        Check(nativeGear.Contains(($"find diving gear ({gear})", action)), $"No {action} event for {gear}.");
                    }
                }
                Check(blockedPath && failedGear, "Missing path or gear evidence for a failed delivery.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "occupancy:")
            {
                Check(combatHandoff, "The report did not explain the combat handoff.");
                Check(level.Equals("Basic", StringComparison.OrdinalIgnoreCase) ||
                    occupiedBy.IsSupersetOf(new[] { "combat", "go to" }), "Missing autonomous occupancy decisions.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "incident:")
            {
                Check(handOutcomes.IsSupersetOf(new[] { "stowed", "dropped", "no usable hand" }) &&
                    airJobs.Count == 0 && nativeGear.Contains(($"find diving gear ({Tags.LightDivingGear})", "completed")),
                    "Missing incident outcomes or an addon air trip replaced vanilla gear.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "scope:")
            {
                Check(closed && reopened && codes.Contains("equipment.return"), "Missing shop or equipment transitions.");
                Check(level.Equals("Basic", StringComparison.OrdinalIgnoreCase) || codes.Contains("fire.priority"),
                    "Missing priority for a native fire.");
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
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "radiation report:")
            {
                Check(fireReported && clearReported, "Missing player reports with and without fire.");
                Check(codes.Contains("fire.rodAlert"), "Missing native fire alert from rod knowledge.");
                Check(multiSourceReport && reportLearned == !level.Equals("Basic", StringComparison.OrdinalIgnoreCase),
                    "Missing crew report or wrong knowledge detail level.");
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "hybrid:")
            {
                Check(codes.Contains("protection.request") && codes.Contains("protection.result") &&
                    codes.Contains("target.blocked") && codes.Contains("target.unblocked") && codes.Contains("avoidance.preempted"),
                    "Missing radiation outcome or selection evidence.");
                if (!level.Equals("Basic", StringComparison.OrdinalIgnoreCase))
                {
                    Check(codes.Contains("path.radiation") && codes.Contains("target.evaluation"), "Missing calculated risk.");
                }
            }
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "task planning")
            {
                Check(codes.Contains("assignment.change") && codes.Contains("objective.personal"), "Assignment events missing.");
                Check(codes.Contains("objective.selection"), "Missing objective selection.");
                if (!level.Equals("Basic", StringComparison.OrdinalIgnoreCase))
                {
                    Check(codes.Contains("objective.priority"), "Missing priority evidence.");
                    Check(codes.Contains("assignment.candidate") && codes.Contains("target.evaluation") &&
                        codes.Contains("fire.priority"), "Missing detailed planning evidence.");
                }
            }
            Check(readable.EndOfStream && id > 0 && zip.GetEntry("summary.txt") != null, "Incomplete report.");
            Check((int)type.GetField("errors", flags)!.GetValue(null)! == 0, "Telemetry raised an exception.");
            var guard = type.GetMethod("Guard", flags)!;
            Action brokenObserver = () => throw new InvalidOperationException("Injected observer fault");
            for (int i = 0; i < 3; i++) { guard.Invoke(null, new object[] { brokenObserver }); }
            Check(type.GetProperty("Level", flags)!.GetValue(null)!.ToString() == "Off", "Failing observer was not suspended.");
            verified?.Invoke(path);
            Console.WriteLine($"Verified {id} records, {codes.Count} event codes.");
        }
    }
}
