using Barotrauma;
using Barotrauma.Plugins;

namespace EnhancedReactorAI;

public sealed class Plugin : IBarotraumaPlugin
{
    private readonly RadiationThreats threats;
    private readonly OutpostResponse response;
    private readonly SubmarineRodResponse submarineResponse;
    private readonly IndirectRadiationResponse radiationResponse;
    private readonly ThreatAvoidance avoidance = new();
    private readonly FirefighterPreference firefighting = new();
    private readonly CleanupAssignments cleanup = new();
#if CLIENT && DEBUG
    private ManualScenarios? manualScenarios;
#endif

    public Plugin()
    {
        var events = new ThreatEvents();
        events.Raised += ThreatReputation.React;
        threats = new RadiationThreats(events);
        radiationResponse = new IndirectRadiationResponse(events, threats, avoidance);
        avoidance.IsKnownDanger = radiationResponse.IsKnownDanger;
        response = new OutpostResponse(events, threats, avoidance, firefighting, cleanup);
        submarineResponse = new SubmarineRodResponse(threats, avoidance, firefighting, cleanup);
    }

    public void Init()
    {
#if CLIENT
        PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginOnPostUpdateDelegate>(deltaTime =>
            {
                if (GameMain.Client != null) { return; }
#if DEBUG
                try { Update(deltaTime); }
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
        manualScenarios ??= new ManualScenarios(console, () => Reset(keepOutpostStock: true));
#endif
    }

    public void Dispose()
    {
        Reset();
#if CLIENT && DEBUG
        manualScenarios?.Dispose();
        manualScenarios = null;
#endif
    }

    private void Update(float deltaTime)
    {
#if CLIENT && DEBUG
        manualScenarios?.Update();
#endif
        avoidance.Update();
        response.Update(deltaTime);
        submarineResponse.Update(deltaTime);
        radiationResponse.Update(deltaTime);
    }

    private void Reset(bool keepOutpostStock = false)
    {
        response.Reset(keepOutpostStock);
        submarineResponse.Reset();
        radiationResponse.Reset();
        avoidance.Reset();
        firefighting.Reset();
        threats.Reset();
        cleanup.ResetFailures();
    }
}
