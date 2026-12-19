using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Barotrauma;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        if (args.Length is not (1 or 4) || !File.Exists(".reactor-ai-test"))
        {
            Console.Error.WriteLine("Run this executable through Test-Mod.ps1 or test-mod.sh in its isolated test directory.");
            return 1;
        }
        string game = Path.GetFullPath(args[0]);
        string? gameVersion = FileVersionInfo.GetVersionInfo(Path.Combine(game, "DedicatedServer.dll")).FileVersion;
        string expectedVersion = typeof(Program).Assembly.GetName().Version!.ToString();
        if (gameVersion != expectedVersion)
        {
            Console.Error.WriteLine($"Barotrauma version {gameVersion} does not match the scenario runner ({expectedVersion}).");
            return 1;
        }
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            string path = Path.Combine(game, name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        try
        {
            if (args.Length == 4)
            {
                var run = CrewDrills.Child(args);
                return Run(run);
            }
            string? filter = Environment.GetEnvironmentVariable("ENHANCED_REACTOR_SCENARIO_FILTER");
            if (filter?.StartsWith("e2e:", StringComparison.OrdinalIgnoreCase) == true)
            {
                return await CrewDrills.Batch(filter[4..], game);
            }
            return Run(null);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine(exception);
            return 1;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Run(DrillRun? drill)
    {
        var host = new GameMain(new[] { "-ownerkey", "invalid", "-port", "0", "-queryport", "0", "-public", "false" });
        host.Init();
        string productionManifest = Path.GetFullPath("LocalMods/EnhancedReactorAIMod/filelist.xml");
        var production = ContentPackageManager.RegularPackages.Single(p =>
            string.Equals(Path.GetFullPath(p.Path), productionManifest, StringComparison.OrdinalIgnoreCase));
        var enhancedReactors = ContentPackageManager.EnabledPackages.Regular.Single(p => p.Name == "Enhanced Reactors");
        ContentPackageManager.ApproveContentPackages(new[] { production });
        ContentPackageManager.EnabledPackages.SetRegular(new[] { enhancedReactors, production });
        Console.WriteLine("Enabled packages: " + string.Join(", ", ContentPackageManager.EnabledPackages.All.Select(p => p.Name)));
        Console.WriteLine($"Enhanced Reactors version: {enhancedReactors.ModVersion}");
        if (!ContentPackageManager.EnabledPackages.Regular.Contains(production))
        {
            Console.WriteLine("Package load errors: " + string.Join(" | ", production.FatalLoadErrors));
            var debugConsole = typeof(GameMain).Assembly.GetType("Barotrauma.DebugConsole")!;
            var messages = debugConsole.GetFields(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
                .FirstOrDefault(field => field.Name == "queuedMessages")?.GetValue(null) as System.Collections.IEnumerable;
            if (messages != null)
            {
                foreach (object message in messages)
                {
                    string? line = message.GetType().GetField("Text")?.GetValue(message)?.ToString() ?? message.ToString();
                    if (line?.Contains("Enhanced Reactor AI") == true || line?.Contains("PluginInfo") == true)
                    {
                        Console.WriteLine(line);
                    }
                }
            }
            return 1;
        }
        host.StartServer();
        try
        {
            return RunScenarios(enhancedReactors.ModVersion.ToString(), drill);
        }
        finally
        {
            // Let the native Steam server stop its worker threads before the test process exits.
            host.CloseServer();
        }
    }

    private static int RunScenarios(string erVersion, DrillRun? drill)
    {
        if (drill != null)
        {
            Rand.SetLocalRandom(drill.Seed);
            Rand.SetSyncedSeed(drill.Seed);
        }
        var submarine = SubmarineInfo.SavedSubmarines.First(sub => sub.Name == "Dugong");
        GameMain.GameSession = new GameSession(submarine, CampaignDataPath.CreateRegular("Saves/test.save"),
            GameModePreset.MultiPlayerCampaign, CampaignSettings.Empty, seed: "reactor-ai-test");
        var campaign = GameMain.GameSession.Campaign ?? throw new InvalidOperationException("Expected a campaign.");
        GameMain.GameSession.StartRound(campaign.Map.CurrentLocation.LevelData);
        var outpost = Level.Loaded?.StartOutpost;
        if (!Level.IsLoadedOutpost || outpost == null)
        {
            throw new InvalidOperationException("The fixed campaign seed did not generate a starting outpost.");
        }
        Console.WriteLine("Testing " + outpost.Info.Name);
        var reputation = campaign.Map.CurrentLocation.Reputation ??
            throw new InvalidOperationException("The starting outpost has no reputation.");
        var scenarios = new OutpostScenarios(outpost, reputation, erVersion);
        if (drill != null)
        {
            drill.EnhancedReactors = erVersion;
            using (scenarios.StartReport(path => drill.Log = Path.GetFileName(path)))
            {
                scenarios.RunDrill(drill);
            }
            CrewDrills.Save(drill);
            return 0;
        }
        using var report = scenarios.StartReport();
        var benchmark = Environment.GetEnvironmentVariable("ENHANCED_REACTOR_RADIATION_BENCHMARK");
        if (benchmark == "nodes")
        {
            scenarios.RunNodeBenchmark();
            return 0;
        }
        if (benchmark == "1")
        {
            scenarios.RunRadiationBenchmark();
            return 0;
        }
        return scenarios.Run();
    }
}
