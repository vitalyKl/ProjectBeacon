namespace ProjectBeacon.Infrastructure.ModelRuntime;

using Application.Runtime;
/// <summary>
/// Turns model backends into a local-runtime launch command. Default port is 8080.
/// </summary>
public sealed class ModelCatalog : IModelCatalog
{
    public ModelCatalog(int port = 8080) => Port = port;

    public int Port { get; }

    public string BuildLaunchSpec(string name, string launchCommand, int contextSize, int ttl, IReadOnlyList<string> extraFlags, string engine = "llama.cpp")
        => engine == "llama.cpp"
            ? LaunchCommandBuilder.BuildCommand(new ModelSpec(name, launchCommand, contextSize, ttl, extraFlags))
            : (launchCommand ?? string.Empty).Trim();
}
