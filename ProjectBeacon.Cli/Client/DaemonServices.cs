namespace ProjectBeacon.Cli.Client;

using Application.Runtime;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>Process objects owned by the workstation daemon and its runtime factory.</summary>
internal sealed class DaemonDependencies
{
    public DaemonDependencies(
        HttpClient http,
        ClientModelRuntime modelRuntime,
        Func<WorkstationSettings> loadSettings,
        Func<IDaemonModelSync, IAgentRuntime> runtimeFactory,
        RuntimeMetricsCollector? metrics = null)
    {
        Http = http;
        ModelRuntime = modelRuntime;
        LoadSettings = loadSettings;
        RuntimeFactory = runtimeFactory;
        Metrics = metrics ?? new RuntimeMetricsCollector();
    }

    public HttpClient Http { get; }
    public ClientModelRuntime ModelRuntime { get; }
    public Func<WorkstationSettings> LoadSettings { get; }
    public Func<IDaemonModelSync, IAgentRuntime> RuntimeFactory { get; }
    public RuntimeMetricsCollector Metrics { get; }
}

internal static class DaemonServices
{
    public static ServiceProvider Build(DaemonDependencies deps, DaemonTiming timing, IDaemonRuntimeState state)
    {
        var services = new ServiceCollection();
        services.AddSingleton(deps);
        services.AddSingleton(timing);
        services.AddSingleton(state);
        services.AddSingleton<IDaemonModelSync, DaemonModelSync>();
        services.AddSingleton<IAgentRuntime>(sp =>
            deps.RuntimeFactory(sp.GetRequiredService<IDaemonModelSync>()));
        services.AddSingleton<IDaemonAgentRuntimeGate, DaemonAgentRuntimeGate>();
        services.AddSingleton<GitSyncService>();
        services.AddSingleton<IDaemonChatSession, DaemonChatSession>();
        services.AddSingleton<IDaemonCommandExecutor, DaemonCommandExecutor>();
        services.AddSingleton<IDaemonLoop, DaemonHeartbeatLoop>();
        services.AddSingleton<IDaemonLoop, DaemonAutoSyncLoop>();
        services.AddSingleton<IDaemonLoop, DaemonCommandLoop>();
        return services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateOnBuild = true,
            ValidateScopes = true
        });
    }
}
