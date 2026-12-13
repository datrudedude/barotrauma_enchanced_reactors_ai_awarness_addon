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
#if CLIENT && DEBUG
    private DebugOverlay? overlay;
    private readonly ThreatEvents debugEvents;
#endif
#endif

    public Plugin()
    {
        var events = new ThreatEvents();
#if CLIENT && DEBUG
        debugEvents = events;
#endif
        events.Raised += ThreatReputation.React;
        events.Raised += RodAnnouncements.Speak;
        tasks = new ResponseTasks(events);
        avoidance = new ThreatAvoidance(tasks);
        threats = new RadiationThreats(events);
        radiationResponse = new IndirectRadiationResponse(events, threats, avoidance);
        protection = new ProtectionGear(tasks, radiationResponse.InspectInventory, NeedsProtection, HasNearbyRadiation);
        firefighting = new FirefighterPreference(protection, threats, tasks);
        var planner = new RadiationRoutePlanner(radiationResponse);
        cleanup = new CleanupAssignments(protection, events, tasks, radiationResponse.InspectInventory, planner);
        decontamination = new Decontamination(radiationResponse, protection, cleanup, tasks, planner);
        radiationResponse.IsAwaitingSelfTreatment = decontamination.IsAwaitingSelfTreatment;
        tasks.HasKnownThreat = npc => radiationResponse.PlanningKnowledge(npc, npc.CurrentHull?.Submarine).Length != 0 ||
            npc.CurrentHull is { } room && radiationResponse.IsPendingDanger(npc, room);
        npcCounters = new NpcGeigerCounters(radiationResponse, cleanup, tasks);
        tasks.UsesCounter = npcCounters.UsesCounter;
        avoidance.IsKnownDanger = radiationResponse.IsKnownDanger;
        avoidance.IsPendingDanger = radiationResponse.IsPendingDanger;
        response = new OutpostResponse(events, threats, avoidance, firefighting, cleanup, protection, radiationResponse, tasks);
        submarineResponse = new SubmarineRodResponse(threats, avoidance, firefighting, cleanup, radiationResponse);
    }

    public void Init()
    {
#if CLIENT && DEBUG
        PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginGameModeDrawDelegate>((_, batch) => overlay?.Draw(batch));
#endif
#if CLIENT
        PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginOnPostUpdateDelegate>(deltaTime =>
            {
                if (GameMain.Client != null)
                {
#if DEBUG
                    overlay?.Disable();
#endif
                    return;
                }
#if DEBUG
                try { Update(deltaTime); overlay?.Update(); }
                catch (System.Exception error) when (manualScenarios != null) { manualScenarios.ReportUpdateFailure(error); }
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
                manualScenarios?.RoundEnded();
#endif
                Reset();
            });
    }

    public void OnContentLoaded()
    {
#if SERVER
        const string target = "Dedicated server";
#else
        const string target = "Client";
#endif
        var console = PluginServiceProvider.GetService<IDebugConsole>();
        console.NewMessage($"[Enhanced Reactor AI] {target}: content loaded.");
#if CLIENT && DEBUG
        overlay ??= new DebugOverlay(console, debugEvents, tasks, radiationResponse, cleanup);
        manualScenarios ??= new ManualScenarios(console, () => Reset(keepOutpostStock: true));
#endif
    }

    public void Dispose()
    {
        Reset();
#if CLIENT && DEBUG
        overlay?.Dispose();
        overlay = null;
        manualScenarios?.Dispose();
        manualScenarios = null;
#endif
    }

    private void Update(float deltaTime)
    {
#if CLIENT && DEBUG
        manualScenarios?.Update();
#endif
        if (GameMain.GameSession is { RoundEnding: false } && Level.Loaded != null)
        {
            tasks.Update();
            cleanup.Update();
            avoidance.Update();
            radiationResponse.Update(deltaTime, cleanup, tasks.Update);
            response.Update(deltaTime);
            submarineResponse.Update(deltaTime);
            decontamination.Update();
            npcCounters.Update();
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
        if (!keepOutpostStock) { overlay?.Disable(); }
#endif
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
        if (keepOutpostStock) { overlay?.Reset(); }
#endif
    }
}
