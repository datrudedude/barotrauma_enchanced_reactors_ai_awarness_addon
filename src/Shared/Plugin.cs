using Barotrauma;
using Barotrauma.Plugins;

namespace EnhancedReactorAI;

public sealed class Plugin : IBarotraumaPlugin
{
    private readonly OutpostResponse response = new();
    private readonly SubmarineRodResponse submarineResponse = new();
    private readonly IndirectRadiationResponse radiationResponse = new();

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
    }
}
