#if DEBUG
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Barotrauma;
using Barotrauma.Plugins;

namespace EnhancedReactorAI;

internal sealed class ManualScenarios : IDisposable
{
    private const string Command = "erai_test";
    private const string OutpostSeed = "reactor-ai-test";
    private readonly IDebugConsole console;
    private readonly Action resetThreats;
    private GameSession? playground;
    private ManualScenario? scene;
    private string? loading;
    private DateTime loadDeadline;
    private bool reloadRequired;
    private readonly HashSet<string> loggedFailures = new();

    internal ManualScenarios(IDebugConsole console, Action resetThreats)
    {
        this.console = console;
        this.resetThreats = resetThreats;
        console.RegisterCommand(Command, "Run local Enhanced Reactors test scenes. Use erai_test list.",
            CommandFlags.DoNotRelayToServer, Execute, () => new[] { new[]
            {
                "list", "load", "start", "reset", "clear", "add-source", "sources", "stop-source"
            } });
    }

    internal void Update()
    {
        if (loading == null) { return; }
        if (Screen.Selected != GameMain.GameScreen || GameMain.GameSession is not { RoundEnding: false } session ||
            Level.Loaded == null || Character.Controlled == null)
        {
            if (DateTime.UtcNow <= loadDeadline) { return; }
            console.ThrowError($"Timed out loading the {loading} test round.");
            loading = null;
            return;
        }

        string target = loading;
        loading = null;
        var sub = target == "outpost" && Level.IsLoadedOutpost ? Level.Loaded.StartOutpost :
            target == "submarine" ? Submarine.MainSub : null;
        if (sub == null || !HasTwoDecks(sub))
        {
            console.ThrowError($"The {target} did not load with three connected rooms on at least two decks.");
            return;
        }
        playground = session;
        console.NewMessage($"The {target} test round is ready. Use {Command} start in any room of the test location.");
    }

    internal void RoundEnded()
    {
        loading = null;
        playground = null;
        scene = null;
        reloadRequired = false;
        loggedFailures.Clear();
    }

    internal void ReportUpdateFailure(Exception error)
    {
        if (loggedFailures.Add(error.GetType().FullName + error.StackTrace))
        {
            console.ThrowError("Enhanced Reactor AI update failed.", error);
        }
    }

    public void Dispose()
    {
        scene?.RemoveObjects();
        RoundEnded();
        console.DeregisterCommand(Command);
    }

    private void Execute(string[] args)
    {
        try
        {
            if (GameMain.NetworkMember != null) { throw new InvalidOperationException("Test scenes are single-player only."); }
            switch (args)
            {
                case [] or ["list"]:
                    console.NewMessage($"{Command} load <submarine|outpost>");
                    console.NewMessage($"{Command} start rod-floor [gear|none] | start rod-carry | start geiger <item|character|area>");
                    console.NewMessage($"{Command} add-source <item|character|area> | sources | stop-source <id|all>");
                    console.NewMessage($"{Command} reset | clear");
                    break;
                case ["load", "submarine" or "outpost"]:
                    Load(args[1]);
                    break;
                case ["start", ..]:
                    Start(ManualScenario.Parse(args[1..]));
                    break;
                case ["reset"]:
                    ResetScene();
                    break;
                case ["clear"]:
                    RequirePlayground();
                    Clear();
                    break;
                case ["add-source", var kind]:
                    var active = RequireGeiger();
                    if (Character.Controlled is not { } player || player != active.Player)
                    {
                        throw new InvalidOperationException("Control the scenario player before adding a source.");
                    }
                    var source = active.AddSource(ManualScenario.ParseSource(kind), CurrentRoom(player));
                    console.NewMessage(source);
                    break;
                case ["sources"]:
                    foreach (string entry in RequireGeiger().DescribeSources()) { console.NewMessage(entry); }
                    break;
                case ["stop-source", var id]:
                    console.NewMessage(RequireGeiger().StopSources(id));
                    break;
                default:
                    throw new ArgumentException($"Unknown command. Use {Command} list.");
            }
        }
        catch (Exception error)
        {
            console.ThrowError(error.Message,
                error is ArgumentException or InvalidOperationException && error.InnerException == null ? null : error);
        }
    }

    private void Load(string target)
    {
        if (Screen.Selected != GameMain.MainMenuScreen || loading != null)
        {
            throw new InvalidOperationException("Return to the main menu before loading a test round.");
        }
        if (!ItemPrefab.Prefabs.TryGet("geigercounter".ToIdentifier(), out _))
        {
            throw new InvalidOperationException("Enable Enhanced Reactors before loading a test round.");
        }
        var dugong = SubmarineInfo.SavedSubmarines.FirstOrDefault(sub => sub.Name == "Dugong".ToIdentifier()) ??
            throw new InvalidOperationException("The Dugong submarine is unavailable.");

        RoundEnded();
        loading = target;
        loadDeadline = DateTime.UtcNow.AddMinutes(2);
        try
        {
            if (target == "submarine")
            {
                GameMain.MainMenuScreen.QuickStart(fixedSeed: true, "Dugong".ToIdentifier(), difficulty: 0);
                return;
            }
            string save = Path.Combine(Path.GetTempPath(), $"erai-test-{Guid.NewGuid():N}.save");
            var session = new GameSession(dugong, CampaignDataPath.CreateRegular(save),
                GameModePreset.SinglePlayerCampaign, CampaignSettings.Empty, seed: OutpostSeed);
            GameMain.GameSession = session;
            var campaign = session.Campaign ?? throw new InvalidOperationException("Could not create the test campaign.");
            var crew = session.CrewManager ?? throw new InvalidOperationException("The test campaign has no crew manager.");
            crew.ClearCharacterInfos();
            crew.AddCharacterInfo(new CharacterInfo("human".ToIdentifier(), name: "ERA Test Captain",
                jobOrJobPrefab: JobPrefab.Get("captain".ToIdentifier())));
            campaign.LoadNewLevel();
        }
        catch
        {
            loading = null;
            throw;
        }
    }

    private static bool HasTwoDecks(Submarine sub) =>
        Hull.HullList.Where(room => room.Submarine == sub && room.WaterPercentage < 50).Any(room =>
        {
            var connected = room.GetConnectedHulls(includingThis: true, ignoreClosedGaps: true)
                .Where(other => other.Submarine == sub && other.WaterPercentage < 50).ToArray();
            return connected.Length >= 3 && connected.Any(other =>
                other.WorldRect.Y <= room.WorldRect.Y - room.WorldRect.Height + 16);
        });

    private void Start(ManualScenario.Settings settings)
    {
        RequirePlayground();
        var player = scene?.Player ?? Character.Controlled ?? throw new InvalidOperationException("No controlled character.");
        if (scene != null) { Clear(); }
        if (player.IsDead || player.Removed || player.IsIncapacitated)
        {
            throw new InvalidOperationException("A living, conscious player is required.");
        }
        Begin(settings, player, CurrentRoom(player));
    }

    private void ResetScene()
    {
        RequirePlayground();
        if (scene is not { } old) { throw new InvalidOperationException("There is no active scene to reset."); }
        Clear();
        if (!ManualScenario.IsUsableRoom(old.Room))
        {
            reloadRequired = true;
            throw new InvalidOperationException("The original room is unusable. Reload the test round.");
        }
        old.Player.TeleportTo(ManualScenario.Position(old.Room));
        console.NewMessage($"Returned to {old.Room.DisplayName.Value}. Use {Command} start to run another scene.");
    }

    private void Begin(ManualScenario.Settings options, Character player, Hull room)
    {
        var next = new ManualScenario(options, player, room);
        try
        {
            next.Build();
            scene = next;
            string instructions = options.Name switch
            {
                "rod-floor" => $"Rod #{next.FloorRod!.ID} started loose on the floor at {next.FloorRod.WorldPosition}. " +
                    "Watch the engineer and civilian respond when the simulation advances.",
                "rod-carry" => "Walk past NPCs and through nearby compartments with the exposed rod.",
                _ => $"{next.DescribeSources().Single()}. Use the counter near this source, then move away or stop it."
            };
            console.NewMessage($"Scene {options.Name} is ready in {room.DisplayName.Value}. {instructions}");
        }
        catch
        {
            next.RemoveObjects();
            throw;
        }
    }

    private void Clear()
    {
        if (scene is not { } active) { return; }
        scene = null;
        string step = "cancel AI tasks";
        try
        {
            resetThreats();
            step = "remove scenario objects";
            active.RemoveObjects();
            step = "restore participants";
            if (!active.RestoreParticipants())
            {
                reloadRequired = true;
                throw new InvalidOperationException("A participant was removed or could not be restored. Reload the test round.");
            }
        }
        catch (Exception error)
        {
            reloadRequired = true;
            throw new InvalidOperationException($"Scene reset could not {step}. Reload the test round.", error);
        }
        console.NewMessage("Scene cleared. Participant health, reputation, and threat responses have been reset.");
    }

    private void RequirePlayground()
    {
        if (playground == null || GameMain.GameSession != playground || Screen.Selected != GameMain.GameScreen ||
            playground.RoundEnding || reloadRequired)
        {
            throw new InvalidOperationException($"Load a test round from the main menu using {Command} load.");
        }
    }

    private ManualScenario RequireGeiger()
    {
        RequirePlayground();
        return scene is { Options.Name: "geiger" } active ? active :
            throw new InvalidOperationException("Start a Geiger scene first.");
    }

    private static Hull CurrentRoom(Character player)
    {
        var target = Level.IsLoadedOutpost ? Level.Loaded?.StartOutpost : Submarine.MainSub;
        if (target == null || player.CurrentHull is not { } room || room.Submarine != target || !ManualScenario.IsUsableRoom(room))
        {
            throw new InvalidOperationException("Move to a dry, safe compartment inside the test location.");
        }
        return room;
    }
}
#endif
