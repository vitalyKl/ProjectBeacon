namespace ProjectBeacon.Cli.Tests;

using System.Net;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class ClientModelRuntimeContextWindowTests
{
    [Fact]
    public void ParseContextWindowReadsAPositiveNValue()
    {
        Assert.Equal(4096, ClientModelRuntime.ParseContextWindow("""{"n_ctx":4096,"model_path":"/models/x.gguf"}"""));
        Assert.Null(ClientModelRuntime.ParseContextWindow("""{"n_ctx":0}"""));
        Assert.Null(ClientModelRuntime.ParseContextWindow("""{"n_ctx":-1}"""));
        Assert.Null(ClientModelRuntime.ParseContextWindow("""{"model_path":"/models/x.gguf"}"""));
        Assert.Null(ClientModelRuntime.ParseContextWindow("""{"n_ctx":"4096"}"""));
        Assert.Null(ClientModelRuntime.ParseContextWindow("not json"));
        Assert.Null(ClientModelRuntime.ParseContextWindow("[]"));
    }

    [Fact]
    public async Task ProbeContextWindow_CachesPerModelAndInvalidatesOnSwap()
    {
        var hits = 0;
        using var handler = new StubHandler(() =>
        {
            hits++;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"n_ctx":4096}""")
            };
        });
        await using var modelRuntime = new ClientModelRuntime(handler) { SkipRealProcess = true };
        modelRuntime.PreferSwapModel("qwen");
        await modelRuntime.TickAsync([new RuntimeModelSpec("qwen", "llama-server -m q.gguf", 0, 0, [])], 8080, CancellationToken.None);
        var baseUrl = "http://127.0.0.1:8080/v1";

        Assert.Equal(4096, await modelRuntime.ProbeContextWindowAsync("qwen", baseUrl, CancellationToken.None));
        Assert.Equal(4096, await modelRuntime.ProbeContextWindowAsync("qwen", baseUrl, CancellationToken.None));
        Assert.Equal(1, hits);

        modelRuntime.PreferSwapModel("embed");
        await modelRuntime.TickAsync([new RuntimeModelSpec("embed", "llama-server -m e.gguf", 0, 0, [])], 8080, CancellationToken.None);
        Assert.Equal("embed", modelRuntime.Status.LoadedModel);

        Assert.Equal(4096, await modelRuntime.ProbeContextWindowAsync("qwen", baseUrl, CancellationToken.None));
        Assert.Equal(2, hits);
    }

    private sealed class StubHandler(Func<HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responseFactory());
    }
}