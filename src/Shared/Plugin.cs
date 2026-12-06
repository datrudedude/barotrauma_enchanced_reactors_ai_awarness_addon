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
                if (GameMain.Client == null) { Update(deltaTime); }
            });
#else
        PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginOnPostUpdateDelegate>(Update);
#endif
        PluginServiceProvider.GetService<ISimpleHookService>()
            .RegisterHook<PluginRoundEndedDelegate>(_ => Reset());
    }

    public void OnContentLoaded()
    {
#if SERVER
        const string target = "Dedicated server";
#else
        const string target = "Client";
#endif
        PluginServiceProvider.GetService<IDebugConsole>()
            .NewMessage($"[Enhanced Reactor AI] {target}: content loaded.");
    }

    public void Dispose() => Reset();

    private void Update(float deltaTime)
    {
        response.Update(deltaTime);
        submarineResponse.Update(deltaTime);
        radiationResponse.Update(deltaTime);
    }

    private void Reset()
    {
        response.Reset();
        submarineResponse.Reset();
        radiationResponse.Reset();
        avoidance.Reset();
        firefighting.Reset();
        threats.Reset();
    }
}
