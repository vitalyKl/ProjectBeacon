namespace ProjectBeacon.Infrastructure.LlamaSwap;

using Application.Runtime;
/// <summary>
/// Turns model backends into a local-runtime launch command. Default port is 8080.
/// </summary>
public sealed class LlamaSwapCatalog : ILlamaSwapCatalog
{
    public LlamaSwapCatalog(int port = 8080) => Port = port;

    public int Port { get; }

    public string BuildLaunchSpec(string name, string launchCommand, int contextSize, int ttl, IReadOnlyList<string> extraFlags, string engine = "llama.cpp")
        => engine == "llama.cpp"
            ? LlamaSwapConfigGenerator.BuildCommand(new LlamaSwapModelSpec(name, launchCommand, contextSize, ttl, extraFlags))
            : (launchCommand ?? string.Empty).Trim();
}
