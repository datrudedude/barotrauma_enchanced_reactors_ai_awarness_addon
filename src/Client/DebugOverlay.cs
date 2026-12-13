#if DEBUG
using System;
using System.Collections.Generic;
using System.Linq;
using Barotrauma;
using Barotrauma.Plugins;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;

namespace EnhancedReactorAI;

internal sealed partial class DebugOverlay : IDisposable
{
    private const string Command = "erai_debug";
    private const string Help = "erai_debug [on|off|full|npc|paths|threats|tasks|history|save|focus <id>|focus clear|help]";
    private static readonly string[] Layers = { "npc", "paths", "threats", "tasks", "history" };
    private readonly HashSet<string> layers = new();
    private bool full;
    private readonly IDebugConsole console;
    private readonly ThreatEvents events;
    private readonly ResponseTasks tasks;
    private readonly CleanupAssignments cleanup;
    private readonly IndirectRadiationResponse radiation;
    private DebugTelemetry? trace;
    private DebugHistory? archive;
    private DebugSnapshot? snapshot;
    private double nextCapture;
    private object? pinned, hover;
    private int scroll;
    private bool wasDown;
    private int? wheel;

    internal DebugOverlay(IDebugConsole console, ThreatEvents events, ResponseTasks tasks, IndirectRadiationResponse radiation, CleanupAssignments cleanup)
    {
        this.console = console;
        this.events = events;
        this.tasks = tasks;
        this.cleanup = cleanup;
        this.radiation = radiation;
        console.RegisterCommand(Command, Help, CommandFlags.DoNotRelayToServer, Execute,
            () => new[] { Layers.Concat(new[] { "on", "off", "full", "save", "focus", "help" }).ToArray(), new[] { "clear" } });
    }

    private void Execute(string[] args)
    {
        if (GameMain.NetworkMember != null) { console.NewMessage("ERAI diagnostics are single-player only."); return; }
        string action = args.Length == 0 ? trace == null ? "on" : "off" : args[0].ToLowerInvariant();
        if (args.Length > (action == "focus" ? 2 : 1)) { console.NewMessage(Help); return; }
        if (action == "off") { Disable(); console.NewMessage("ERAI overlay off"); return; }
        if (action == "save")
        {
            if (archive == null) { console.NewMessage("No ERAI history. Start recording with erai_debug on."); }
            else { archive.Save(); }
            return;
        }
        if (action == "focus" && args.Length == 2 && args[1] == "clear") { Pin(null); return; }
        if (action == "focus" && args.Length == 2 && ushort.TryParse(args[1], out var id))
        {
            Enable();
            Update();
            object? target = snapshot?.Bots.FirstOrDefault(b => b.Npc.ID == id)?.Npc;
            if (target == null && snapshot?.Markers.FirstOrDefault(m => m.Key.Entity?.ID == id) is { } marker)
            {
                target = marker.Key;
            }
            if (target == null) { console.NewMessage($"No NPC or source #{id} in this round."); return; }
            Pin(target);
            return;
        }
        if (action == "on") { Enable(); console.NewMessage("ERAI overlay on | Alt + click to pin"); return; }
        if (action == "full")
        {
            Enable();
            full = !full;
            scroll = 0;
            console.NewMessage(full ? "ERAI detailed view" : "ERAI compact view");
            return;
        }
        if (!Layers.Contains(action)) { console.NewMessage(Help); return; }
        Enable();
        ToggleLayer(action);
        console.NewMessage($"ERAI {action}: {(layers.Contains(action) ? "on" : "off")}");
    }

    private void ToggleLayer(string layer)
    {
        if (!layers.Remove(layer)) { layers.Add(layer); }
        scroll = 0;
    }

    private void Enable()
    {
        if (trace != null) { return; }
        layers.UnionWith(Layers);
        layers.Remove("history");
        full = false;
        archive?.Dispose();
        archive = new DebugHistory(message => console.NewMessage(message));
        StartRecording();
    }

    private void StartRecording()
    {
        DebugTelemetry.Current = trace = new() { Archive = archive };
        events.Raised += trace.Observe;
        wheel = null;
        nextCapture = 0;
    }

    internal void Disable()
    {
        if (trace == null) { return; }
        events.Raised -= trace.Observe;
        DebugTelemetry.Current = trace = null;
        snapshot = null;
        hover = null;
        Pin(null);
    }

    internal void Reset()
    {
        if (trace == null) { return; }
        trace.Log(null, null, "--- Test scene reset ---");
        Disable();
        StartRecording();
    }

    public void Dispose()
    {
        Disable();
        archive?.Dispose();
        archive = null;
        console.DeregisterCommand(Command);
    }

    private void Pin(object? target)
    {
        pinned = target;
        scroll = 0;
    }

    internal void Update()
    {
        if (trace == null || GameMain.GameSession is not { RoundEnding: false } || Level.Loaded == null ||
            Timing.TotalTimeUnpaused < nextCapture) { return; }
        try
        {
            snapshot = new(tasks, radiation, trace, cleanup);
            nextCapture = Timing.TotalTimeUnpaused + 0.25;
            if (pinned is Character npc && !snapshot.Bots.Any(bot => bot.Npc == npc) ||
                pinned is ThreatKey key && !snapshot.Markers.Any(m => m.Key == key) ||
                pinned is Entity { Removed: true }) { Pin(null); }
        }
        catch (Exception error) { Fail(error); }
    }

    private void Fail(Exception error)
    {
        Disable();
        console.NewMessage($"ERAI overlay disabled: {error}");
    }

    internal void Draw(SpriteBatch batch)
    {
        if (trace == null || snapshot == null || GameMain.NetworkMember != null ||
            Screen.Selected != GameMain.GameScreen || Level.Loaded == null) { return; }
        try
        {
            var mouse = Mouse.GetState();
            var point = PlayerInput.MousePosition.ToPoint();
            bool down = mouse.LeftButton == ButtonState.Pressed;
            bool click = down && !wasDown && (PlayerInput.KeyDown(Keys.LeftAlt) || PlayerInput.KeyDown(Keys.RightAlt));
            wasDown = down;
            int delta = Math.Sign((wheel ?? mouse.ScrollWheelValue) - mouse.ScrollWheelValue);
            wheel = mouse.ScrollWheelValue;
            Render(batch, snapshot, trace, point, click, delta);
        }
        catch (Exception error) { Fail(error); }
    }
}
#endif
