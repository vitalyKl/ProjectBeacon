namespace ProjectBeacon.Cli.Tests;

using System.Net;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;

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
        await using var llama = new ClientLlamaSwap(handler) { SkipRealProcess = true };
        llama.PreferSwapModel("qwen");
        await llama.TickAsync([new RuntimeModelSpec("qwen", "llama-server -m q.gguf", 0, 0, [])], 8080, CancellationToken.None);
        var baseUrl = "http://127.0.0.1:8080/v1";

        Assert.Equal(4096, await llama.ProbeContextWindowAsync("qwen", baseUrl, CancellationToken.None));
        Assert.Equal(4096, await llama.ProbeContextWindowAsync("qwen", baseUrl, CancellationToken.None));
        Assert.Equal(1, hits);

        llama.PreferSwapModel("embed");
        await llama.TickAsync([new RuntimeModelSpec("embed", "llama-server -m e.gguf", 0, 0, [])], 8080, CancellationToken.None);
        Assert.Equal("embed", llama.Status.LoadedModel);

        Assert.Equal(4096, await llama.ProbeContextWindowAsync("qwen", baseUrl, CancellationToken.None));
        Assert.Equal(2, hits);
    }

    private sealed class StubHandler(Func<HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responseFactory());
    }
}