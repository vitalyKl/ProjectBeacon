namespace ProjectBeacon.Cli.Tests;

using System.Net;
using ProjectBeacon.Cli.Client;

/// <summary>
/// Device-side model discovery (TZ §5.1B): one bounded request with the device-owned credential,
/// sanitized model-id reporting, protocol-aware endpoint and auth, no body or secret retention.
/// </summary>
public sealed class WorkstationModelDiscoveryTests
{
    private const string ConnectionId = "11111111-1111-1111-1111-111111111111";
    private const string Payload = "{\"connectionId\":\"11111111-1111-1111-1111-111111111111\"}";

    [Fact]
    public async Task Discover_SendsBearerAndParsesModelIds()
    {
        var handler = new StubHandler();
        handler.Responder = request => request.RequestUri!.Host == "provider.invalid"
            ? Json("""{"data":[{"id":"gpt-4o"},{"id":"gpt-4o-mini"}]}""")
            : Json(ConnectionRow());

        var result = await WorkstationModelDiscovery.DiscoverAsync(Client(handler), Payload, TestContext.Current.CancellationToken);

        Assert.Contains("\"gpt-4o\"", result, StringComparison.Ordinal);
        Assert.Contains("\"gpt-4o-mini\"", result, StringComparison.Ordinal);
        var providerRequest = handler.Requests.Single(r => r.RequestUri!.Host == "provider.invalid");
        Assert.Equal("https://provider.invalid/v1/models", providerRequest.RequestUri!.ToString());
        Assert.Equal("Bearer", providerRequest.Headers.Authorization!.Scheme);
        Assert.Equal("sk-test", providerRequest.Headers.Authorization!.Parameter);
    }

    [Fact]
    public async Task Discover_AnthropicProtocol_UsesXApiKeyAndV1Path()
    {
        var handler = new StubHandler();
        handler.Responder = request => request.RequestUri!.Host == "provider.invalid"
            ? Json("""{"data":[{"id":"claude-sonnet-4-5"}]}""")
            : Json(ConnectionRow(protocol: "\"AnthropicMessages\"", providerId: "anthropic", baseUrl: "\"https://provider.invalid\""));

        var result = await WorkstationModelDiscovery.DiscoverAsync(Client(handler), Payload, TestContext.Current.CancellationToken);

        Assert.Contains("claude-sonnet-4-5", result, StringComparison.Ordinal);
        var providerRequest = handler.Requests.Single(r => r.RequestUri!.Host == "provider.invalid");
        Assert.Equal("https://provider.invalid/v1/models", providerRequest.RequestUri!.ToString());
        Assert.Null(providerRequest.Headers.Authorization);
        Assert.True(providerRequest.Headers.TryGetValues("x-api-key", out var keys));
        Assert.Equal("sk-test", Assert.Single(keys));
    }

    [Fact]
    public async Task Discover_LegacyRowWithoutProtocol_FallsBackToProviderName()
    {
        var handler = new StubHandler();
        handler.Responder = request => request.RequestUri!.Host == "provider.invalid"
            ? Json("""{"data":[{"id":"claude-test"}]}""")
            : Json(ConnectionRow(providerId: "anthropic", baseUrl: "\"https://provider.invalid\""));

        var result = await WorkstationModelDiscovery.DiscoverAsync(Client(handler), Payload, TestContext.Current.CancellationToken);

        Assert.Contains("claude-test", result, StringComparison.Ordinal);
        var providerRequest = handler.Requests.Single(r => r.RequestUri!.Host == "provider.invalid");
        Assert.Equal("https://provider.invalid/v1/models", providerRequest.RequestUri!.ToString());
        Assert.Null(providerRequest.Headers.Authorization);
        Assert.True(providerRequest.Headers.TryGetValues("x-api-key", out _));
    }

    [Fact]
    public async Task Discover_WithoutApiKey_ProbesAnonymously()
    {
        var handler = new StubHandler();
        handler.Responder = request => request.RequestUri!.Host == "provider.invalid"
            ? Json("""{"data":[{"id":"llama-local"}]}""")
            : Json(ConnectionRow(apiKey: null, providerId: "my-server"));

        var result = await WorkstationModelDiscovery.DiscoverAsync(Client(handler), Payload, TestContext.Current.CancellationToken);

        Assert.Contains("llama-local", result, StringComparison.Ordinal);
        var providerRequest = handler.Requests.Single(r => r.RequestUri!.Host == "provider.invalid");
        Assert.Null(providerRequest.Headers.Authorization);
    }

    [Fact]
    public async Task Discover_EmptyBaseUrl_FallsBackToProviderDefault()
    {
        var handler = new StubHandler();
        handler.Responder = request => request.RequestUri!.Host == "api.openai.com"
            ? Json("""{"data":[{"id":"gpt-4o"}]}""")
            : Json(ConnectionRow(baseUrl: "\"\""));

        var result = await WorkstationModelDiscovery.DiscoverAsync(Client(handler), Payload, TestContext.Current.CancellationToken);

        Assert.Contains("gpt-4o", result, StringComparison.Ordinal);
        var providerRequest = handler.Requests.Single(r => r.RequestUri!.Host == "api.openai.com");
        Assert.Equal("https://api.openai.com/v1/models", providerRequest.RequestUri!.ToString());
    }

    [Fact]
    public async Task Discover_MissingConnection_Fails()
    {
        var handler = new StubHandler();
        handler.Responder = _ => Json(
            "[{\"connectionId\":\"22222222-2222-2222-2222-222222222222\",\"providerId\":\"openai\",\"modelId\":\"gpt-test\",\"baseUrl\":\"https://provider.invalid/v1\",\"apiKey\":\"sk-test\"}]");

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => WorkstationModelDiscovery.DiscoverAsync(Client(handler), Payload, TestContext.Current.CancellationToken));
        // Only the control-plane connection list was called; no provider request leaked.
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.Host == "provider.invalid");
    }

    [Fact]
    public async Task Discover_NonSuccessStatus_ReportsOnlyTheStatusCode()
    {
        var handler = new StubHandler();
        handler.Responder = request => request.RequestUri!.Host == "provider.invalid"
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : Json(ConnectionRow());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WorkstationModelDiscovery.DiscoverAsync(Client(handler), Payload, TestContext.Current.CancellationToken));

        Assert.Contains("HTTP 401", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Discover_InvalidPayload_IsRejected()
    {
        var handler = new StubHandler();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => WorkstationModelDiscovery.DiscoverAsync(Client(handler), "{}", TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Discover_TransportFailure_SanitizesTheMessage()
    {
        var handler = new StubHandler();
        handler.Responder = request => request.RequestUri!.Host == "provider.invalid"
            ? throw new HttpRequestException("boom")
            : Json(ConnectionRow());

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => WorkstationModelDiscovery.DiscoverAsync(Client(handler), Payload, TestContext.Current.CancellationToken));

        Assert.DoesNotContain("boom", error.Message, StringComparison.Ordinal);
    }

    // The device endpoint answers with an array of connection rows.
    private static string ConnectionRow(
        string providerId = "openai",
        string baseUrl = "\"https://provider.invalid/v1\"",
        string? apiKey = "\"sk-test\"",
        string? protocol = null) =>
        "[" +
        $"{{\"connectionId\":\"{ConnectionId}\",\"providerId\":\"{providerId}\",\"modelId\":\"gpt-test\"," +
        $"\"baseUrl\":{baseUrl},\"apiKey\":{(apiKey is null ? "null" : apiKey)}" +
        $"{(protocol is null ? string.Empty : $",\"protocol\":{protocol}")}}}" +
        "]";

    private static HttpClient Client(StubHandler handler) =>
        new(handler) { BaseAddress = new Uri("http://control-plane.invalid") };

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubHandler : HttpMessageHandler
    {
        public List<HttpRequestMessage> Requests { get; } = [];

        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } =
            _ => new HttpResponseMessage(HttpStatusCode.OK);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            return Task.FromResult(Responder(request));
        }
    }
}