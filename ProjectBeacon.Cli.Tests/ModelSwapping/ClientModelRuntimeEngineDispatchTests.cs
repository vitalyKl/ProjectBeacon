namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class ClientModelRuntimeEngineDispatchTests
{
    [Theory]
    [InlineData(RuntimeEngine.LlamaCpp, typeof(LlamaServerBackend))]
    [InlineData(RuntimeEngine.Basalt, typeof(BasaltBackend))]
    [InlineData(RuntimeEngine.Strata, typeof(StrataBackend))]
    public void CreateBackend_DispatchesByEngine(RuntimeEngine engine, Type expected)
    {
        var swap = new ClientModelRuntime();
        var spec = new RuntimeModelSpec("m", "cmd", 4096, 0, [], Engine: engine);

        var backend = swap.CreateBackend("m", 9000, spec);

        Assert.IsType(expected, backend);
        Assert.Equal("m", backend.Name);
        Assert.Equal(9000, backend.Endpoint);
    }
}