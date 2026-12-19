using System.Diagnostics;
using System.Globalization;
using System.Text.Json;

// Keep the coordinator free of game state. Damage, AI memory, loot, fire and
// corpses must not carry over from one trial to the next, even on repeats.
internal static class CrewDrills
{
    private static readonly string[] Cases = { "docked", "control", "combat", "chaos" };
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    internal static void Save(DrillRun run) => File.WriteAllText(run.FileName, JsonSerializer.Serialize(run, Json));

    internal static DrillRun Child(string[] args)
    {
        if (!Cases.Contains(args[1])) { throw new ArgumentException("Unknown crew drill."); }
        return new DrillRun
        {
            Scenario = args[1], Seed = int.Parse(args[2], CultureInfo.InvariantCulture),
            Directory = Path.Combine("CrewDrills", Guid.ParseExact(args[3], "N").ToString("N"))
        };
    }

    internal static int Batch(string filter, string game)
    {
        string[] selected = filter.ToLowerInvariant() switch
        {
            "" => Cases,
            "pair" => new[] { "control", "combat" },
            var name when Cases.Contains(name) => new[] { name },
            _ => throw new ArgumentException("Use e2e:, e2e:pair or e2e: followed by " + string.Join(", ", Cases))
        };
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ENHANCED_REACTOR_RADIATION_BENCHMARK")))
        {
            throw new ArgumentException("Clear ENHANCED_REACTOR_RADIATION_BENCHMARK before running crew drills.");
        }
        int repeats = Setting("ENHANCED_REACTOR_SCENARIO_REPEAT", 1);
        int firstSeed = Setting("ENHANCED_REACTOR_DRILL_SEED", 1001);
        if (repeats < 1 || (long)firstSeed + repeats - 1 > int.MaxValue) { throw new ArgumentException("Invalid repeat count or seed range."); }

        var batch = Guid.NewGuid().ToString("N");
        var directory = Directory.CreateDirectory(Path.Combine("CrewDrills", batch)).FullName;
        Console.WriteLine($"Crew drills: {directory}");
        var results = new List<DrillRun>();
        for (int trial = 0; trial < repeats; trial++)
        {
            foreach (string scenario in selected)
            {
                int seed = firstSeed + trial;
                var start = new ProcessStartInfo(Environment.ProcessPath!)
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
                };
                start.ArgumentList.Add(typeof(CrewDrills).Assembly.Location);
                start.ArgumentList.Add(game);
                start.ArgumentList.Add(scenario);
                start.ArgumentList.Add(seed.ToString(CultureInfo.InvariantCulture));
                start.ArgumentList.Add(batch);
                if (!start.Environment.TryGetValue("ERAI_DIAGNOSTICS", out string? level) || string.IsNullOrWhiteSpace(level))
                {
                    start.Environment["ERAI_DIAGNOSTICS"] = "Basic";
                }
                Console.WriteLine($"Starting {scenario} seed={seed}");
                using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start drill server.");
                // Drain both pipes during simulation, including native server startup errors.
                var output = child.StandardOutput.ReadToEndAsync();
                var errors = child.StandardError.ReadToEndAsync();
                var run = new DrillRun { Scenario = scenario, Seed = seed, Directory = directory };
                if (!child.WaitForExit(600_000))
                {
                    child.Kill(entireProcessTree: true);
                    child.WaitForExit();
                    run.Failures.Add("Server exceeded the 10 minute wall-clock limit.");
                }
                else if (child.ExitCode != 0 || !File.Exists(run.FileName))
                {
                    run.Failures.Add($"Server or report verification failed (exit {child.ExitCode}).");
                }
                else
                {
                    run = JsonSerializer.Deserialize<DrillRun>(File.ReadAllText(run.FileName), Json)!;
                }
                Console.Write(output.GetAwaiter().GetResult());
                if (child.ExitCode != 0) { Console.Error.Write(errors.GetAwaiter().GetResult()); }
                results.Add(run);
                Console.WriteLine($"{run.Status} {scenario} seed={seed} {string.Join("; ", run.Failures.Concat(run.Unresolved))}");
                Console.WriteLine("  " + string.Join(", ", run.Events.Select(e => $"{e.Action}={e.At:F2}s")));
                Console.WriteLine($"  Crew available: {run.Available}/6; hits by crew/hostiles: {run.CrewHits}/{run.HostileHits}; " +
                    $"informed combat: {run.CombatWithKnownRodSeconds:F2}s; cleanup starts: {run.CleanupAttempts}");
            }
        }
        var data = JsonSerializer.Serialize(results, Json);
        File.WriteAllText(Path.Combine(directory, "results.json"), data);
        using var template = new StreamReader(typeof(CrewDrills).Assembly.GetManifestResourceStream("CrewDrills.html")!);
        var index = Path.Combine(directory, "index.html");
        File.WriteAllText(index, template.ReadToEnd().Replace("/*DRILL_DATA*/", data));
        Console.WriteLine($"Drill timeline: {index}");
        Console.WriteLine($"Crew drills: {results.Count} total, {results.Count(r => r.Failures.Count > 0)} failed, " +
            $"{results.Count(r => r.Unresolved.Count > 0)} with outstanding outcomes. Results: {directory}");
        return results.Any(r => r.Failures.Count > 0) ? 1 : 0;
    }

    private static int Setting(string key, int fallback) =>
        Environment.GetEnvironmentVariable(key) is { Length: > 0 } text ? int.Parse(text, CultureInfo.InvariantCulture) : fallback;
}

internal sealed class DrillRun
{
    internal string Directory { get; init; } = "";
    internal string FileName => Path.Combine(Directory, $"{Scenario}-{Seed}.json");
    public string Scenario { get; init; } = "";
    public int Seed { get; init; }
    public string Fixture => "dugong-v1";
    public string GameVersion => typeof(DrillRun).Assembly.GetName().Version!.ToString();
    public string Diagnostics { get; init; } = Environment.GetEnvironmentVariable("ERAI_DIAGNOSTICS") ?? "Basic";
    public string EnhancedReactors { get; set; } = "";
    public string ServerBuild { get; set; } = "";
    public string? Log { get; set; }
    public int Duration { get; set; }
    public List<DrillActor> Actors { get; init; } = new();
    public Dictionary<string, double> Seconds { get; init; } = new();
    public List<DrillEvent> Events { get; init; } = new();
    public List<string> Failures { get; init; } = new();
    public List<string> Unresolved { get; init; } = new();
    public string Status => Failures.Count > 0 ? "FAIL" : Unresolved.Count > 0 ? "PARTIAL" : "PASS";
    public float PeakFloodingBelow { get; set; }
    public int Intruders { get; set; }
    public int HostileHits { get; set; }
    public int CrewHits { get; set; }
    public double CombatWithKnownRodSeconds { get; set; }
    public int OpenRods { get; set; }
    public int ConsciousIntruders { get; set; }
    public double? FireClearSince { get; set; }
    public double? IntrudersDownSince { get; set; }
    public float EndOpening { get; set; }
    public float EndFireWidth { get; set; }
    public int Dead => Actors.Count(a => !a.Station && a.EndState == "dead");
    public int Switches => Actors.Where(a => !a.Station).Sum(a => a.Switches);
    public int QuickReturns => Actors.Where(a => !a.Station).Sum(a => a.QuickReturns);
    public float PeakSickness => Actors.Where(a => !a.Station).Select(a => a.PeakSickness).DefaultIfEmpty().Max();
    public int Available => Actors.Count(a => !a.Station && a.EndState == "active");
    public List<DrillSample> Samples { get; init; } = new();
    public int CleanupAttempts { get; set; }
}

internal sealed record DrillSample(double At, int ActiveCrew, int ExposedRods, int ConsciousIntruders,
    float FireWidth, float GapOpen, float WaterAbove, float WaterBelow, float Oxygen, float PeakCrewSickness);
internal sealed record DrillEvent(double At, string Action, int? Actor, int? Target);
internal sealed record DrillDuty(double At, string Task, int? Room, float Priority);

internal sealed class DrillActor
{
    public string Role { get; init; } = "";
    public int Id { get; init; }
    public bool Station { get; init; }
    public string EndState { get; set; } = "";
    public string? CauseOfDeath { get; set; }
    public float PeakSickness { get; set; }
    public float PeakContamination { get; set; }
    public float MinVitality { get; set; } = 100;
    public float FinalVitality { get; set; }
    public List<DrillDuty> Duties { get; init; } = new();
    public int Switches => Math.Max(0, Duties.Count - 1);
    public int QuickReturns => Duties.Skip(2).Where((step, i) =>
        step.Task == Duties[i].Task && step.At - Duties[i + 1].At <= 2).Count();
}
