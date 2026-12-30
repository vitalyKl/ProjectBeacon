namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Diagnostics;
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
    ClientModelRuntime modelRuntime,
    IDaemonModelSync modelSync,
    Func<WorkstationSettings> loadSettings,
    Func<HttpClient, string, string?, IChatProvider> providerFactory,
    RuntimeMetricsCollector? workstationMetrics = null)
{
    private readonly HttpClient _controlPlane = controlPlane;
    private readonly ClientModelRuntime _modelRuntime = modelRuntime;
    private readonly IDaemonModelSync _modelSync = modelSync;
    private readonly Func<WorkstationSettings> _loadSettings = loadSettings;
    private readonly Func<HttpClient, string, string?, IChatProvider> _providerFactory = providerFactory;
    private readonly RuntimeMetricsCollector? _workstationMetrics = workstationMetrics;

    public async Task<NativeAgentProviderSession> OpenSessionAsync(
        string model,
        CancellationToken ct,
        NativeAgentProviderMetricsCollector? metrics = null)
    {
        var resolved = await ResolveAsync(model, ct);
        return new NativeAgentProviderSession(resolved, _modelRuntime, _modelSync, _providerFactory, metrics, _workstationMetrics);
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
            var localModel = _modelRuntime.ResolveLocalModelForSession(modelId);
            var port = _modelRuntime.Port > 0 ? _modelRuntime.Port : _loadSettings().ModelRuntimePort;
            return new NativeResolvedProvider(
                "beacon-local",
                $"http://127.0.0.1:{port}/v1",
                null,
                localModel.ModelName,
                true,
                RuntimeKey: localModel.RuntimeKey);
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
    private readonly ClientModelRuntime _modelRuntime;
    private readonly IDaemonModelSync _modelSync;
    private readonly Func<HttpClient, string, string?, IChatProvider> _providerFactory;
    private readonly NativeAgentProviderMetricsCollector _metrics;
    private readonly RuntimeMetricsCollector? _workstationMetrics;
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    internal NativeAgentProviderSession(
        NativeResolvedProvider resolved,
        ClientModelRuntime modelRuntime,
        IDaemonModelSync modelSync,
        Func<HttpClient, string, string?, IChatProvider> providerFactory,
        NativeAgentProviderMetricsCollector? metrics = null,
        RuntimeMetricsCollector? workstationMetrics = null)
    {
        _resolved = resolved;
        _modelRuntime = modelRuntime;
        _modelSync = modelSync;
        _providerFactory = providerFactory;
        _metrics = metrics ?? new NativeAgentProviderMetricsCollector();
        _workstationMetrics = workstationMetrics;
    }

    public string Model => _resolved.Model;

    private string LocalRuntimeKey => _resolved.RuntimeKey ?? _resolved.Model;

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
            var baseUrl = _modelRuntime.GetLocalModelBaseUrl(LocalRuntimeKey);
            return await _modelRuntime.ProbeContextWindowAsync(LocalRuntimeKey, baseUrl, ct);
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
            ? _modelRuntime.GetLocalModelBaseUrl(LocalRuntimeKey)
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
        // The workstation metrics observe one request without changing scheduling: the first
        // output of the session's first request is the first-token latency (TZ §19).
        var firstOutputBefore = _metrics.FirstOutputTimestamp;
        var requestStartedBefore = _metrics.FirstProviderRequestStartedAt;
        _workstationMetrics?.BeginRequest();
        try
        {
            if (!_resolved.IsLocal)
            {
                await _metrics.RunRequestAsync(request);
            }
            else
            {
                // Every local request refreshes the idle clock: resident models never pass the
                // swap-slot ensure below, and their TTL eviction must not fire mid-usage.
                _modelRuntime.TouchModel(LocalRuntimeKey);
                await _modelSync.RunModelRequestAsync(
                    () => _modelRuntime.GetModelResidency(LocalRuntimeKey),
                    async () =>
                    {
                        // Read residency after acquiring the lifecycle lease. Models that need the shared
                        // slot may only be selected once they own it. The ensure waits for the model to
                        // become ready: a single tick can only defer a start (stale VRAM reading right
                        // after the previous model released its memory), and the request must not fail
                        // on that transient deferral.
                        if (_modelRuntime.GetModelResidency(LocalRuntimeKey)
                                is ModelResidencyPolicy.Exclusive or ModelResidencyPolicy.OnDemand)
                            await _modelRuntime.EnsureModelReadyAsync(LocalRuntimeKey, requestCt);
                        await _metrics.RunRequestAsync(request);
                    },
                    requestCt);
            }

            _workstationMetrics?.RecordProviderRequest();
            if (_workstationMetrics is not null && firstOutputBefore == 0 && requestStartedBefore == 0)
            {
                var firstOutput = _metrics.FirstOutputTimestamp;
                var requestStarted = _metrics.FirstProviderRequestStartedAt;
                if (firstOutput > 0 && requestStarted > 0)
                    _workstationMetrics.RecordFirstToken(
                        Stopwatch.GetElapsedTime(requestStarted, firstOutput).TotalMilliseconds);
            }
        }
        catch (Exception ex) when (ex is ChatProviderException or HttpRequestException)
        {
            _workstationMetrics?.RecordProviderFailure(CategoryOf(ex));
            throw;
        }
        finally
        {
            _workstationMetrics?.EndRequest();
        }
    }

    /// <summary>Normalized provider-failure category for the workstation metrics (TZ §19).</summary>
    private static string CategoryOf(Exception ex) => ex switch
    {
        ChatProviderException chat when chat.ProviderErrorType is { Length: > 0 } errorType => errorType,
        ChatProviderException chat when chat.ReportedContextWindow is not null
            || chat.ReportedPromptTokens is not null => "context_length",
        ChatProviderException chat => (int)(chat.StatusCode ?? 0) switch
        {
            429 => "rate_limit",
            >= 500 => "server",
            _ => "client",
        },
        HttpRequestException => "transport",
        _ => "other",
    };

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
