using System;
using System.IO;
using System.Threading.Tasks;
using Barotrauma;
using Barotrauma.Plugins;
#if SERVER
using Barotrauma.Networking;
#endif

namespace EnhancedReactorAI;

internal enum LogLevel { Off, Basic, Detailed, Diagnostic }

internal static class Diagnostics
{
#if DEBUG
    internal const LogLevel Default = LogLevel.Diagnostic;
#else
    internal const LogLevel Default = LogLevel.Basic;
#endif
#if SERVER
    internal const string Role = "Server";
    private static bool Local => true;
#else
    internal const string Role = "SinglePlayer";
    private static bool Local => GameMain.Client == null;
#endif
    private const string Help = "erai_debug on|off|level basic|detailed|diagnostic|save|snapshot|stats|path|help"
#if CLIENT && DEBUG
        + " | F3 single-player overlay: erai_debug [full|npc|paths|nodes|threats|tasks|history|focus <id>|focus clear]"
#endif
        ;
    private static IDebugConsole? console;
    private static ResponseTasks? tasks;
    private static string root = "", fallback = "", marker = "";
    private static DebugTelemetry? round;
    private static ReportWriter? last;
    private static ReportWriter? Writer => round?.Writer ?? last;
    private static int errors;
    private static double firstError;
    private static bool warned;
    internal static LogLevel Level { get; private set; }
    internal static bool Enabled => DebugTelemetry.Current != null;
    internal static bool Detailed => Enabled && Level >= LogLevel.Detailed;
#if CLIENT && DEBUG
    internal static DebugOverlay? Overlay;
#endif

    internal static void Fault(Exception error)
    {
        try
        {
            if (Timing.TotalTimeUnpaused - firstError > 10) { errors = 0; firstError = Timing.TotalTimeUnpaused; }
            if (++errors >= 3)
            {
                DebugTelemetry.Current = null;
                Level = LogLevel.Off;
#if CLIENT && DEBUG
                Overlay?.Disable();
#endif
            }
            else
            {
                DebugTelemetry.Current?.Record("diagnostics.exception", null, null, new { type = error.GetType().Name });
            }
            if (warned) { return; }
            warned = true;
            console?.NewMessage($"ERAI diagnostics error ({error.GetType().Name}). Use erai_debug stats.");
        }
        catch (Exception) { }
    }

    internal static void Guard(Action action)
    {
        try { action(); }
        catch (Exception error) { Fault(error); }
    }

    internal static void Register(ResponseTasks source)
    {
        if (console != null) { return; }
        errors = 0;
        warned = false;
        tasks = source;
        var service = PluginServiceProvider.GetService<IDebugConsole>();
        string data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EnhancedReactorAI", Role);
        marker = Path.Combine(data, "disabled");
        fallback = Path.Combine(data, "Logs");
#if SERVER
        root = Path.GetFullPath(Path.Combine("EnhancedReactorAI", "Logs"));
#else
        root = Path.Combine(PluginServiceProvider.GetService<IContentPackageRetrievalService>().ContentPackage.Dir, "Logs");
#endif
        Level = File.Exists(marker) ? LogLevel.Off : Default;
        root = Path.GetFullPath(root);
        string primary = root, secondary = fallback;
        _ = Task.Run(() => { ReportWriter.Cleanup(primary); ReportWriter.Cleanup(secondary); });
        service.RegisterCommand("erai_debug", Help, CommandFlags.None, Command,
#if SERVER
            (client, _, args) => Guard(() =>
            {
                if (GameMain.Server.OwnerConnection != client.Connection && !client.HasPermission(ClientPermissions.ManagePermissions)) { return; }
                GameMain.Server.SendConsoleMessage(Execute(args, true), client, null);
            }),
#endif
            () => new[] { new[] { "on", "off", "level", "save", "snapshot", "stats", "path", "help" },
                new[] { "basic", "detailed", "diagnostic" } });
        console = service;
    }

    internal static void Command(string[] args) => Guard(() =>
        console?.NewMessage(Local ? Execute(args, false) : "ERAI reports are controlled by the server."));

    private static string Execute(string[] args, bool remote)
    {
        var prior = Level;
        string mode = args.Length == 0 ? "" : args[0].ToLowerInvariant();
        switch (mode)
        {
            case "off":
                if (Enabled) { Guard(() => round?.Record("recording.stopped", null, null, new { })); }
                Level = LogLevel.Off;
                DebugTelemetry.Current = null;
#if CLIENT && DEBUG
                Overlay?.Disable();
#endif
                try { Directory.CreateDirectory(Path.GetDirectoryName(marker)!); File.WriteAllText(marker, "off"); }
                catch (Exception) { return "ERAI off for this process only. Unable to persist setting."; }
                return "ERAI off";
            case "on":
                if (File.Exists(marker)) { File.Delete(marker); }
                Level = Default;
                errors = 0;
                warned = false;
                break;
            case "level":
                if (args.Length != 2) { return Help; }
                if (Level == LogLevel.Off) { return "Use erai_debug on first."; }
                Level = args.Length == 2 ? args[1].ToLowerInvariant() switch
                {
                    "basic" => LogLevel.Basic, "detailed" => LogLevel.Detailed,
                    "diagnostic" => LogLevel.Diagnostic, _ => Level
                } : Level;
                break;
            case "path": return remote ? "Reports stay on the server." : Writer?.Location ?? root;
            case "snapshot":
                if (!Enabled) { return "No active recording."; }
                round!.Snapshot("manual");
                goto case "save";
            case "save":
                if (round == null) { return "No recorded round."; }
                round.Save();
                return "ERAI " + round.Writer.Status + (remote ? "" : " " + round.Writer.Location);
#if CLIENT && DEBUG
            case "" or "focus" or "npc" or "paths" or "nodes" or "tasks" or "threats" or "history" or "full":
                if (!Enabled) { return "No active recording."; }
                Overlay?.Execute(args);
                break;
#endif
#if !(CLIENT && DEBUG)
            case "":
#endif
            case "stats": break;
            default: return Help;
        }
        if (prior != Level) { DebugTelemetry.Current?.ChangeLevel(prior); }
        return $"ERAI {Level}, errors={errors}, {Writer?.Status ?? "no active round"}";
    }

    internal static void Tick()
    {
        if (Level == LogLevel.Off || tasks == null) { return; }
        try
        {
            if (DebugTelemetry.Current == null)
            {
                round ??= new DebugTelemetry(root, fallback, tasks);
                DebugTelemetry.Current = round;
                round.Resume();
            }
            round!.Tick();
            if (!warned && round.Writer.Failed)
            {
                warned = true;
                console?.NewMessage("ERAI report write failed. Check erai_debug stats and path.");
            }
        }
        catch (Exception error) { Fault(error); }
    }

    internal static void Save() => Guard(() => DebugTelemetry.Current?.Save());

    internal static void End()
    {
        var previous = DebugTelemetry.Current;
        var writer = round?.Writer;
        if (writer != null) { last = writer; }
        DebugTelemetry.Current = round = null;
        Guard(() => previous?.Save());
        Guard(() => writer?.Finish());
    }

    internal static void Dispose()
    {
        End();
        Guard(() => console?.DeregisterCommand("erai_debug"));
        last = null;
        console = null;
        tasks = null;
        Level = LogLevel.Off;
    }
}
