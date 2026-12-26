namespace ProjectBeacon.Cli.Tests;

using ProjectBeacon.Cli.Client;

public sealed class ClientLlamaSwapContextWindowTests
{
    [Fact]
    public void ParseContextWindowReadsAPositiveNValue()
    {
        Assert.Equal(4096, ClientLlamaSwap.ParseContextWindow("""{"n_ctx":4096,"model_path":"/models/x.gguf"}"""));
        Assert.Null(ClientLlamaSwap.ParseContextWindow("""{"n_ctx":0}"""));
        Assert.Null(ClientLlamaSwap.ParseContextWindow("""{"n_ctx":-1}"""));
        Assert.Null(ClientLlamaSwap.ParseContextWindow("""{"model_path":"/models/x.gguf"}"""));
        Assert.Null(ClientLlamaSwap.ParseContextWindow("""{"n_ctx":"4096"}"""));
        Assert.Null(ClientLlamaSwap.ParseContextWindow("not json"));
        Assert.Null(ClientLlamaSwap.ParseContextWindow("[]"));
    }
}