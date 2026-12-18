using System.Linq;
using Barotrauma;
using Barotrauma.Plugins;

namespace EnhancedReactorAI;

public sealed class Plugin : IBarotraumaPlugin
{
    private readonly RadiationThreats threats;
    private readonly OutpostResponse response;
    private readonly SubmarineRodResponse submarineResponse;
    private readonly IndirectRadiationResponse radiationResponse;
    private readonly ThreatAvoidance avoidance;
    private readonly ResponseTasks tasks;
    private readonly ProtectionGear protection;
    private readonly FirefighterPreference firefighting;
    private readonly CleanupAssignments cleanup;
    private readonly NpcGeigerCounters npcCounters;
    private readonly Decontamination decontamination;
#if CLIENT && DEBUG
    private ManualScenarios? manualScenarios;
    private DebugOverlay? overlay;
#endif

    public Plugin()
    {
        var events = new ThreatEvents();
        events.Raised += ThreatReputation.React;
        events.Raised += RodAnnouncements.Speak;
        tasks = new ResponseTasks(events);
        avoidance = new ThreatAvoidance(tasks);
        threats = new RadiationThreats(events);
        radiationResponse = new IndirectRadiationResponse(events, threats, avoidance);
        protection = new ProtectionGear(tasks, radiationResponse.InspectInventory, NeedsProtection, HasNearbyRadiation);
        var planner = new RadiationRoutePlanner(radiationResponse);
        avoidance.Planner = planner;
        tasks.Radiation = new RadiationPolicy(planner, tasks, protection, events);
        firefighting = new FirefighterPreference(tasks, planner);
        cleanup = new CleanupAssignments(protection, events, tasks, radiationResponse.InspectInventory, planner);
        decontamination = new Decontamination(radiationResponse, protection, cleanup, tasks, planner);
        tasks.PatientChanged = decontamination.RequestReview;
        radiationResponse.IsAwaitingSelfTreatment = decontamination.IsAwaitingSelfTreatment;
        tasks.HasKnownThreat = npc => radiationResponse.PlanningKnowledge(npc, npc.CurrentHull?.Submarine).Length != 0 ||
            npc.CurrentHull is { } room && radiationResponse.IsPendingDanger(npc, room);
        npcCounters = new NpcGeigerCounters(radiationResponse, cleanup, tasks);
        tasks.UsesCounter = npcCounters.UsesCounter;
        avoidance.NeedsTreatment = radiationResponse.NeedsSelfTreatment;
        avoidance.IsKnownDanger = radiationResponse.IsKnownDanger;
        avoidance.IsPendingDanger = radiationResponse.IsPendingDanger;
        response = new OutpostResponse(events, threats, avoidance, firefighting, cleanup, radiationResponse, tasks);
        submarineResponse = new SubmarineRodResponse(threats, avoidance, firefighting, cleanup, radiationResponse);
    }

    public void Init()
    {
        PluginServiceProvider.GetService<IHarmonyProvider>().PatchAll();
        Diagnostics.Guard(() => PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginCampaignSaveDelegate>((_, _) => Diagnostics.Save()));
#if CLIENT && DEBUG
        Diagnostics.Guard(() => PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginGameModeDrawDelegate>((_, batch) =>
            {
                try { overlay?.Draw(batch); }
                catch (System.Exception error) { Diagnostics.Fault(error); }
            }));
#endif
#if CLIENT
        PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginOnPostUpdateDelegate>(deltaTime =>
            {
                if (GameMain.Client != null)
                {
#if DEBUG
                    Diagnostics.Guard(() => overlay?.Disable());
#endif
                    return;
                }
                // Campaign loading mutates world collections on a worker while the summary
                // screen still receives post-update hooks. Level.Loaded can already be set.
                bool inGame = Screen.Selected == GameMain.GameScreen && !GameMain.Instance.LoadingScreenOpen;
#if DEBUG
                try { manualScenarios?.Update(inGame); }
                catch (System.Exception error) { Diagnostics.Fault(error); }
#endif
                if (!inGame) { return; }
#if DEBUG
                try { Update(deltaTime); }
                catch (System.Exception error) when (manualScenarios != null) { Diagnostics.Guard(() => manualScenarios.ReportUpdateFailure(error)); }
                Diagnostics.Guard(() => overlay?.Update());
#else
                Update(deltaTime);
#endif
            });
#else
        PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginOnPostUpdateDelegate>(Update);
#endif
        PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginRoundEndedDelegate>(_ =>
            {
#if CLIENT && DEBUG
                Diagnostics.Guard(() => manualScenarios?.RoundEnded());
#endif
                Reset();
            });
    }

    public void OnContentLoaded()
    {
        Diagnostics.Guard(RegisterConsole);
    }

    private void RegisterConsole()
    {
#if SERVER
        const string target = "Dedicated server";
#else
        const string target = "Client";
#endif
        Diagnostics.Guard(() => Diagnostics.Register(tasks));
        var console = PluginServiceProvider.GetService<IDebugConsole>();
        console.NewMessage($"[Enhanced Reactor AI] {target}: content loaded.");
#if CLIENT && DEBUG
        overlay ??= new DebugOverlay(console, tasks, radiationResponse, cleanup);
        Diagnostics.Overlay = overlay;
        manualScenarios ??= new ManualScenarios(console, () => Reset(keepOutpostStock: true));
#endif
    }

    public void Dispose()
    {
        RadiationHooks.Detach(tasks.Radiation);
        Reset();
        Diagnostics.Dispose();
#if CLIENT && DEBUG
        Diagnostics.Guard(() => overlay?.Dispose());
        Diagnostics.Overlay = null;
        overlay = null;
        Diagnostics.Guard(() => manualScenarios?.Dispose());
        manualScenarios = null;
#endif
    }

    private void Update(float deltaTime)
    {
        if (GameMain.GameSession is { RoundEnding: false } && Level.Loaded != null)
        {
            RadiationHooks.Active = tasks.Radiation;
            Diagnostics.Tick();
            tasks.Radiation.Update();
            tasks.Update();
            cleanup.Update();
            avoidance.Update();
            radiationResponse.Update(deltaTime, cleanup, tasks.Update);
            response.Update(deltaTime);
            submarineResponse.Update(deltaTime);
            decontamination.Update();
            npcCounters.Update();
            tasks.Schedule();
            response.FinishAssignments();
            tasks.ReleaseUnusedEquipment();
        }
        else
        {
            response.Update(deltaTime);
            submarineResponse.Update(deltaTime);
        }
        protection.Update();
    }

    private bool NeedsProtection(Character npc) => cleanup.IsResponding(npc) || firefighting.HasFireWork(npc) ||
        ThreatAvoidance.HasEmergencyWork(npc) || avoidance.IsResponding(npc) || decontamination.IsResponding(npc);

    private bool HasNearbyRadiation(Character npc, Hull room) => radiationResponse.IsKnownDanger(npc, room) ||
        radiationResponse.IsPendingDanger(npc, room);

    private void Reset(bool keepOutpostStock = false)
    {
#if CLIENT && DEBUG
        if (!keepOutpostStock) { Diagnostics.Guard(() => overlay?.Disable()); }
#endif
        if (!keepOutpostStock) { Diagnostics.End(); }
        RadiationHooks.Detach(tasks.Radiation);
        tasks.Radiation.Reset();
        NpcSpeechLimiter.Reset();
        response.Reset(keepOutpostStock);
        submarineResponse.Reset();
        decontamination.Reset();
        npcCounters.Reset();
        radiationResponse.Reset();
        avoidance.Reset();
        firefighting.Reset();
        threats.Reset();
        cleanup.ResetFailures();
        tasks.Reset();
        if (!keepOutpostStock) { protection.Reset(); }
#if CLIENT && DEBUG
        if (keepOutpostStock) { Diagnostics.Guard(() => { DebugTelemetry.Current?.SceneReset(); overlay?.Reset(); }); }
#endif
    }
}
