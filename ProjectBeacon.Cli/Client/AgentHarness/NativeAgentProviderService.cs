namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Text;
using System.Text.Json;
using ProjectBeacon.Application.Agents;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client;
using ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Resolves configured model providers and creates a short-lived provider session for one turn.
/// It centralizes local-model scheduling and provider-specific construction.
/// </summary>
internal sealed class NativeAgentProviderService(
    HttpClient controlPlane,
    ClientLlamaSwap llama,
    IDaemonLlamaSync llamaSync,
    Func<WorkstationSettings> loadSettings,
    Func<HttpClient, string, string?, IChatProvider> providerFactory)
{
    private readonly HttpClient _controlPlane = controlPlane;
    private readonly ClientLlamaSwap _llama = llama;
    private readonly IDaemonLlamaSync _llamaSync = llamaSync;
    private readonly Func<WorkstationSettings> _loadSettings = loadSettings;
    private readonly Func<HttpClient, string, string?, IChatProvider> _providerFactory = providerFactory;

    public async Task<NativeAgentProviderSession> OpenSessionAsync(
        string model,
        CancellationToken ct,
        NativeAgentProviderMetricsCollector? metrics = null)
    {
        var resolved = await ResolveAsync(model, ct);
        return new NativeAgentProviderSession(resolved, _llama, _llamaSync, _providerFactory, metrics);
    }

    private async Task<NativeResolvedProvider> ResolveAsync(string model, CancellationToken ct)
    {
        var separator = model.IndexOf('/');
        if (separator <= 0 || separator == model.Length - 1)
            throw new InvalidOperationException("Model id must use provider/model format.");

        var providerId = model[..separator].Trim();
        var modelId = model[(separator + 1)..].Trim();
        if (providerId.Equals("beacon-local", StringComparison.OrdinalIgnoreCase))
        {
            var port = _llama.Port > 0 ? _llama.Port : _loadSettings().LlamaSwapPort;
            return new NativeResolvedProvider(
                "beacon-local",
                $"http://127.0.0.1:{port}/v1",
                null,
                modelId,
                true);
        }

        using var response = await _controlPlane.GetAsync("/v1/devices/me/provider-connections", ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Could not load provider connections (HTTP {(int)response.StatusCode}).");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("value", out var wrapped))
        {
            root = wrapped;
        }

        if (root.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Provider connection response is not a list.");

        foreach (var row in root.EnumerateArray())
        {
            var id = ReadString(row, "providerId");
            if (!string.Equals(id, providerId, StringComparison.OrdinalIgnoreCase))
                continue;

            var baseUrl = ReadString(row, "baseUrl");
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = ProviderConnectionDefaults.DefaultBaseUrl(providerId);
            if (string.IsNullOrWhiteSpace(baseUrl))
                throw new InvalidOperationException($"Provider '{providerId}' has no base URL. Set one in Agents → Models or in Settings → Provider connections.");

            var apiKey = ReadString(row, "apiKey");
            // Several connections may share one provider key; the device list is ordered by
            // provider then name, so the first match is deterministic until execution carries
            // the model-definition id itself (TZ §15.4).
            var protocol = ReadString(row, "protocol") ?? string.Empty;
            return new NativeResolvedProvider(providerId, baseUrl.TrimEnd('/'), apiKey, modelId, false, protocol);
        }

        throw new InvalidOperationException($"No connection is configured for provider '{providerId}'. Add the API key and base URL in Agents → Models or in Settings → Provider connections.");
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}

/// <summary>A single provider's resource scope and execution policy for one turn.</summary>
internal sealed class NativeAgentProviderSession : IAsyncDisposable
{
    private readonly NativeResolvedProvider _resolved;
    private readonly ClientLlamaSwap _llama;
    private readonly IDaemonLlamaSync _llamaSync;
    private readonly Func<HttpClient, string, string?, IChatProvider> _providerFactory;
    private readonly NativeAgentProviderMetricsCollector _metrics;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    internal NativeAgentProviderSession(
        NativeResolvedProvider resolved,
        ClientLlamaSwap llama,
        IDaemonLlamaSync llamaSync,
        Func<HttpClient, string, string?, IChatProvider> providerFactory,
        NativeAgentProviderMetricsCollector? metrics = null)
    {
        _resolved = resolved;
        _llama = llama;
        _llamaSync = llamaSync;
        _providerFactory = providerFactory;
        _metrics = metrics ?? new NativeAgentProviderMetricsCollector();
    }

    public string Model => _resolved.Model;

    /// <summary>
    /// The context window the running local model actually allocated, probed from its server.
    /// Remote providers and unreachable or cold servers report null so callers fall back to the
    /// configured limit. Never throws: a probe failure must not break the turn.
    /// </summary>
    public async Task<int?> ProbeContextWindowAsync(CancellationToken ct)
    {
        if (!_resolved.IsLocal)
            return null;

        try
        {
            var baseUrl = _llama.GetLocalModelBaseUrl(_resolved.Model);
            return await _llama.ProbeContextWindowAsync(_resolved.Model, baseUrl, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested
            && ex is InvalidOperationException or HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    internal void MarkFirstOutput() => _metrics.MarkFirstOutput();

    public IChatProvider CreateProvider()
    {
        var baseUrl = _resolved.IsLocal
            ? _llama.GetLocalModelBaseUrl(_resolved.Model)
            : _resolved.BaseUrl;
        // The connection's stored protocol decides; the provider-name check is only the legacy
        // fallback for rows resolved before connection identity carried the protocol.
        var useAnthropic = !string.IsNullOrWhiteSpace(_resolved.Protocol)
            ? _resolved.Protocol.Equals("AnthropicMessages", StringComparison.OrdinalIgnoreCase)
                || _resolved.Protocol.Equals("anthropic", StringComparison.OrdinalIgnoreCase)
            : string.Equals(_resolved.ProviderId, "anthropic", StringComparison.OrdinalIgnoreCase);
        return useAnthropic
            ? new AnthropicProvider(_http, baseUrl, _resolved.ApiKey)
            : _providerFactory(_http, baseUrl, _resolved.ApiKey);
    }

    public async Task RunModelRequestAsync(Func<Task> request, CancellationToken requestCt)
    {
        if (!_resolved.IsLocal)
        {
            await _metrics.RunRequestAsync(request);
            return;
        }

        await _llamaSync.RunModelRequestAsync(
            () => _llama.GetModelResidency(_resolved.Model),
            async () =>
            {
                // Read residency after acquiring the lifecycle lease. Models that need the shared
                // slot may only be selected once they own it.
                if (_llama.UseOwnSwapper
                    && _llama.GetModelResidency(_resolved.Model)
                        is ModelResidencyPolicy.Exclusive or ModelResidencyPolicy.OnDemand)
                    await _llama.EnsureSwapModelAsync(_resolved.Model, requestCt);
                await _metrics.RunRequestAsync(request);
            },
            requestCt);
    }

    public async Task<string> SummarizeAsync(ChatProviderRequest summaryRequest, CancellationToken requestCt)
    {
        var summary = new StringBuilder();
        string? finishReason = null;
        var streamCompleted = false;
        await RunModelRequestAsync(async () =>
        {
            var summaryProvider = CreateProvider();
            await foreach (var item in summaryProvider.StreamAsync(summaryRequest, requestCt))
            {
                if (item.Kind == ChatProviderEventKind.TextDelta && !string.IsNullOrEmpty(item.Text))
                {
                    _metrics.MarkFirstOutput();
                    summary.Append(item.Text);
                }
                else if (item.Kind == ChatProviderEventKind.Usage)
                {
                    // Summary usage stays out of the durable chat transcript counters, but
                    // participates in benchmark totals because the request is model work.
                    _metrics.RecordSummaryUsage(item.PromptTokens, item.CompletionTokens);
                }
                else if (item.Kind == ChatProviderEventKind.Finished)
                {
                    if (string.Equals(item.FinishReason, "done", StringComparison.OrdinalIgnoreCase))
                        streamCompleted = true;
                    else if (!string.IsNullOrWhiteSpace(item.FinishReason))
                        finishReason = item.FinishReason;
                }
            }
        }, requestCt);

        if (!streamCompleted)
            throw new InvalidDataException("Context summary stream ended before the provider completed it.");
        if (!string.Equals(finishReason, "stop", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"Context summary did not finish normally (finish reason: {finishReason ?? "missing"}).");

        return summary.ToString();
    }

    public ValueTask DisposeAsync()
    {
        _http.Dispose();
        return ValueTask.CompletedTask;
    }
}
