namespace ProjectBeacon.Cli.Tests;

using System.Net;
using ProjectBeacon.Cli.Client;

/// <summary>
/// Wave-7 gates for the credential-owner readiness probe (notifications/readiness contract
/// §10.6.1): one bounded request with the stored credential, sanitized outcome reporting,
/// no response body retention, and no provider call when the owner has no matching credential.
/// </summary>
public sealed class WorkstationReadinessProbeTests
{
    private const string Payload =
        "{\"connectionId\":\"11111111-1111-1111-1111-111111111111\",\"providerId\":\"openai\",\"modelId\":\"gpt-test\",\"baseUrl\":\"https://provider.invalid/v1\"}";

    private const string ConnectionsWithKey =
        "[{\"providerId\":\"openai\",\"modelId\":\"gpt-test\",\"baseUrl\":\"https://provider.invalid/v1\",\"apiKey\":\"sk-test\"}]";

    [Fact]
    public async Task Probe_Ok_SendsTheStoredCredentialAndReportsTheStatusCode()
    {
        var handler = new StubProbeHandler();
        handler.Responder = request => request.RequestUri!.Host == "provider.invalid"
            ? new HttpResponseMessage(HttpStatusCode.OK)
            : Json(ConnectionsWithKey);

        var result = await WorkstationReadinessProbe.ProbeAsync(Client(handler), Payload, TestContext.Current.CancellationToken);

        Assert.Contains("\"outcome\":\"ok\"", result, StringComparison.Ordinal);
        Assert.Contains("\"httpStatus\":200", result, StringComparison.Ordinal);
        var providerRequest = handler.Requests.Single(r => r.RequestUri!.Host == "provider.invalid");
        Assert.Equal("https://provider.invalid/v1/models", providerRequest.RequestUri!.ToString());
        Assert.Equal("Bearer", providerRequest.Headers.Authorization!.Scheme);
        Assert.Equal("sk-test", providerRequest.Headers.Authorization!.Parameter);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized, "authRejected")]
    [InlineData(HttpStatusCode.Forbidden, "authRejected")]
    [InlineData(HttpStatusCode.TooManyRequests, "rateLimited")]
    [InlineData(HttpStatusCode.InternalServerError, "unreachable")]
    public async Task Probe_ClassifiesSanitizedOutcomes(HttpStatusCode status, string expectedOutcome)
    {
        var handler = new StubProbeHandler();
        handler.Responder = request => request.RequestUri!.Host == "provider.invalid"
            ? new HttpResponseMessage(status)
            : Json(ConnectionsWithKey);

        var result = await WorkstationReadinessProbe.ProbeAsync(Client(handler), Payload, TestContext.Current.CancellationToken);

        Assert.Contains($"\"outcome\":\"{expectedOutcome}\"", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Probe_TransportFailure_ReportsUnreachableWithoutBodyRetention()
    {
        var handler = new StubProbeHandler();
        handler.Responder = request => request.RequestUri!.Host == "provider.invalid"
            ? throw new HttpRequestException("boom")
            : Json(ConnectionsWithKey);

        var result = await WorkstationReadinessProbe.ProbeAsync(Client(handler), Payload, TestContext.Current.CancellationToken);

        Assert.Contains("\"outcome\":\"unreachable\"", result, StringComparison.Ordinal);
        Assert.DoesNotContain("boom", result, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Probe_MissingCredential_SkipsTheProviderCall()
    {
        var handler = new StubProbeHandler();
        handler.Responder = _ => Json("[]");

        var result = await WorkstationReadinessProbe.ProbeAsync(Client(handler), Payload, TestContext.Current.CancellationToken);

        Assert.Contains("\"outcome\":\"credentialMissing\"", result, StringComparison.Ordinal);
        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task Probe_InvalidPayload_IsRejected()
    {
        var handler = new StubProbeHandler();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => WorkstationReadinessProbe.ProbeAsync(Client(handler), "{}", TestContext.Current.CancellationToken));
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Probe_CredentialLoadStall_IsBoundedCommandFailureNotLoopCancellation()
    {
        var handler = new StubProbeHandler();
        handler.Responder = request => request.RequestUri!.Host == "control-plane.invalid"
            ? throw new TaskCanceledException("stalled control plane")
            : Json(ConnectionsWithKey);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => WorkstationReadinessProbe.ProbeAsync(Client(handler), Payload, TestContext.Current.CancellationToken));
        Assert.DoesNotContain(handler.Requests, r => r.RequestUri!.Host == "provider.invalid");
    }

    [Fact]
    public async Task Probe_DaemonCancellation_PropagatesInsteadOfBoundedFailure()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var handler = new StubProbeHandler();
        handler.Responder = _ => new HttpResponseMessage(HttpStatusCode.OK);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => WorkstationReadinessProbe.ProbeAsync(Client(handler), Payload, cts.Token));
    }

    private static HttpClient Client(StubProbeHandler handler) =>
        new(handler) { BaseAddress = new Uri("http://control-plane.invalid") };

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class StubProbeHandler : HttpMessageHandler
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