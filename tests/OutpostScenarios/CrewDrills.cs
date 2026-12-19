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

    internal static async Task<int> Batch(string filter, string game)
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
        int count = checked(repeats * selected.Length);
        int defaultWorkers = Math.Clamp(Environment.ProcessorCount / 2, 1, 6);
        int workers = Math.Min(count, Setting("ENHANCED_REACTOR_DRILL_WORKERS", defaultWorkers));
        if (workers < 1) { throw new ArgumentException("ENHANCED_REACTOR_DRILL_WORKERS must be a positive integer."); }

        var batch = Guid.NewGuid().ToString("N");
        var directory = Directory.CreateDirectory(Path.Combine("CrewDrills", batch)).FullName;
        Console.WriteLine($"Crew drills: {directory}");
        Console.WriteLine($"Running {count} trials with up to {workers} concurrent servers.");
        var clock = Stopwatch.StartNew();
        var results = new DrillRun[count];
        var console = new object();
        int completed = 0;
        using var stop = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs args)
        {
            args.Cancel = true;
            stop.Cancel();
        }
        Console.CancelKeyPress += Cancel;
        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = stop.Token };
            await Parallel.ForEachAsync(Enumerable.Range(0, count), options, async (index, token) =>
            {
                // Keep seed/scenario order in the viewer even when a later trial finishes first.
                string scenario = selected[index % selected.Length];
                int seed = firstSeed + index / selected.Length;
                var run = new DrillRun { Scenario = scenario, Seed = seed, Directory = directory };
                var timer = Stopwatch.StartNew();
                lock (console) { Console.WriteLine($"Starting {scenario} seed={seed}"); }
                string output = "", errors = "";
                try
                {
                    using var workspace = workers > 1 ? new DrillWorkspace(directory, index) : null;
                    if (workspace != null) { await workspace.Prepare(batch); }
                    (run, output, errors) = await RunTrial(game, batch, workspace, run, token);
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    run.Failures.Add($"Trial error: {error.Message}");
                    errors += error.ToString();
                }
                results[index] = run;
                lock (console)
                {
                    Console.Write(output);
                    if (errors.Length > 0) { Console.Error.WriteLine(errors); }
                    Console.WriteLine($"{run.Status} {scenario} seed={seed} {string.Join("; ", run.Failures.Concat(run.Unresolved))}");
                    Console.WriteLine("  " + string.Join(", ", run.Events.Select(e => $"{e.Action}={e.At:F2}s")));
                    Console.WriteLine($"  Crew available: {run.Available}/6; hits by crew/hostiles: {run.CrewHits}/{run.HostileHits}; " +
                        $"informed combat: {run.CombatWithKnownRodSeconds:F2}s; cleanup starts: {run.CleanupAttempts}");
                    Console.WriteLine($"  Finished {++completed}/{count} in {timer.Elapsed.TotalSeconds:F1}s; batch {clock.Elapsed.TotalSeconds:F1}s");
                }
            });
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Cancelled after {completed}/{count} trials. Completed results: {directory}");
            return 130;
        }
        finally { Console.CancelKeyPress -= Cancel; }

        var data = JsonSerializer.Serialize(results, Json);
        File.WriteAllText(Path.Combine(directory, "results.json"), data);
        using var template = new StreamReader(typeof(CrewDrills).Assembly.GetManifestResourceStream("CrewDrills.html")!);
        var index = Path.Combine(directory, "index.html");
        File.WriteAllText(index, template.ReadToEnd().Replace("/*DRILL_DATA*/", data));
        Console.WriteLine($"Drill timeline: {index}");
        Console.WriteLine($"Crew drills: {count} total, {results.Count(r => r.Failures.Count > 0)} failed, " +
            $"{results.Count(r => r.Unresolved.Count > 0)} with outstanding outcomes. Results: {directory}");
        return results.Any(r => r.Failures.Count > 0) ? 1 : 0;
    }

    private static async Task<(DrillRun Run, string Output, string Errors)> RunTrial(
        string game, string batch, DrillWorkspace? workspace, DrillRun trial, CancellationToken token)
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            WorkingDirectory = workspace?.Root ?? Environment.CurrentDirectory,
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add(typeof(CrewDrills).Assembly.Location);
        start.ArgumentList.Add(game);
        start.ArgumentList.Add(trial.Scenario);
        start.ArgumentList.Add(trial.Seed.ToString(CultureInfo.InvariantCulture));
        start.ArgumentList.Add(batch);
        if (!start.Environment.TryGetValue("ERAI_DIAGNOSTICS", out string? level) || string.IsNullOrWhiteSpace(level))
        {
            start.Environment["ERAI_DIAGNOSTICS"] = "Basic";
        }
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start drill server.");
        // Drain both pipes concurrently, including native server startup errors.
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(10));
        try { await child.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            try { child.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) when (child.HasExited) { } // Exited just as the timer fired.
            await child.WaitForExitAsync();
            token.ThrowIfCancellationRequested();
            trial.Failures.Add("Server exceeded the 10 minute wall-clock limit.");
        }
        string stdout = await output, stderr = await errors;
        string file = Path.Combine(start.WorkingDirectory, "CrewDrills", batch, Path.GetFileName(trial.FileName));
        if (trial.Failures.Count > 0) { return (trial, stdout, stderr); }
        if (child.ExitCode != 0 || !File.Exists(file))
        {
            trial.Failures.Add($"Server or report verification failed (exit {child.ExitCode}).");
            return (trial, stdout, stderr);
        }
        var result = JsonSerializer.Deserialize<DrillRun>(File.ReadAllText(file), Json);
        if (result == null || result.Scenario != trial.Scenario || result.Seed != trial.Seed)
        {
            throw new InvalidDataException("Mismatched drill result.");
        }
        if (workspace != null)
        {
            if (result.Log != null) { stdout = workspace.CollectLog(result.Log, stdout); }
            File.Move(file, trial.FileName);
        }
        return (result, stdout, "");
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
