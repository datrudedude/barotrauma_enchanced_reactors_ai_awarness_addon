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
        return new ReportCheck(type, level);
    }

    private sealed class ReportCheck(Type type, string level) : IDisposable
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
            var fireAttempts = new Dictionary<int, HashSet<int>>();
            int id = 0;
            var codes = new HashSet<string>();
            while (lines.ReadLine() is { } line)
            {
                using var doc = JsonDocument.Parse(line);
                var e = doc.RootElement;
                string code = e.GetProperty("code").GetString()!;
                codes.Add(code);
                bool diagnostic = level.Equals("Diagnostic", StringComparison.OrdinalIgnoreCase);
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
            if (Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER") == "task planning")
            {
                Check(fireAttempts.Count == 2 && fireAttempts.Values.Any(group => group.Count == 2),
                    "Independent fires shared a task ID or teammates received separate task IDs.");
                Check(codes.Contains("queue.change") && codes.Contains("queue.personal"), "Queue events missing.");
                Check(codes.Contains("objective.selection"), "Missing objective selection.");
                if (!level.Equals("Basic", StringComparison.OrdinalIgnoreCase))
                {
                    Check(codes.Contains("objective.travel"), "Missing travel handoff evidence.");
                    Check(codes.Contains("queue.candidate") && codes.Contains("equipment.retained") &&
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
