namespace ProjectBeacon.Cli.Client;

using System.Text.Json;
using ProjectBeacon.Application.Agents;

/// <summary>
/// Runs model discovery on the credential-owning device (TZ §5.1B): one bounded GET to the
/// connection's models endpoint with the stored credential, reported back as sanitized model
/// identifiers only. The response body, headers and secret are never retained or returned;
/// failures carry at most the HTTP status code.
/// </summary>
internal static class WorkstationModelDiscovery
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);
    private const int MaxModels = 500;
    private const int MaxModelIdLength = 200;

    public static async Task<string> DiscoverAsync(HttpClient controlPlane, string payloadJson, CancellationToken ct)
    {
        if (!TryReadConnectionId(payloadJson, out var connectionId))
            throw new InvalidOperationException("Model discovery payload is invalid.");

        string baseUrl;
        string? apiKey;
        string protocol;
        using (var loadTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            loadTimeout.CancelAfter(RequestTimeout);
            try
            {
                var loaded = await LoadConnectionAsync(controlPlane, connectionId, loadTimeout.Token);
                if (loaded is null)
                    throw new InvalidOperationException("Connection not found for this account.");
                (baseUrl, apiKey, protocol) = loaded.Value;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new InvalidOperationException(
                    "Could not load provider connections within the bounded window.");
            }
            catch (HttpRequestException)
            {
                throw new InvalidOperationException("Could not load provider connections.");
            }
        }

        if (string.IsNullOrWhiteSpace(baseUrl))
            throw new InvalidOperationException(
                "Connection has no base URL. Set one in Settings → Provider connections.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, BuildModelsUri(protocol, baseUrl));
            if (!string.IsNullOrWhiteSpace(apiKey))
            {
                if (IsAnthropic(protocol))
                {
                    // Anthropic authenticates with x-api-key (plus the version header), never Bearer.
                    request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                    request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                }
                else
                {
                    request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
                }
            }
            using var response = await controlPlane.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException(
                    $"Model discovery failed (HTTP {(int)response.StatusCode}).");
            var body = await response.Content.ReadAsStringAsync(timeout.Token);
            return Result(ParseModelIds(body));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("Model discovery timed out.");
        }
        catch (HttpRequestException)
        {
            throw new InvalidOperationException("Model discovery could not reach the endpoint.");
        }
        catch (JsonException)
        {
            throw new InvalidOperationException("Model discovery received an unexpected response.");
        }
    }

    private static async Task<(string BaseUrl, string? ApiKey, string Protocol)?> LoadConnectionAsync(
        HttpClient controlPlane, Guid connectionId, CancellationToken ct)
    {
        using var response = await controlPlane.GetAsync("/v1/devices/me/provider-connections", ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Could not load provider connections (HTTP {(int)response.StatusCode}).");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("value", out var wrapped))
            root = wrapped;
        if (root.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var row in root.EnumerateArray())
        {
            if (!TryReadGuid(row, "connectionId", out var rowId) || rowId != connectionId)
                continue;
            var providerId = ReadString(row, "providerId");
            var protocol = ReadString(row, "protocol");
            if (string.IsNullOrWhiteSpace(protocol))
                protocol = providerId.Equals("anthropic", StringComparison.OrdinalIgnoreCase)
                    ? "AnthropicMessages"
                    : "OpenAiCompatible";
            var apiKey = ReadString(row, "apiKey");
            // A legacy row may store an empty URL while the provider has a built-in default.
            var baseUrl = ReadString(row, "baseUrl");
            if (string.IsNullOrWhiteSpace(baseUrl))
                baseUrl = ProviderConnectionDefaults.DefaultBaseUrl(providerId) ?? string.Empty;
            return (baseUrl,
                string.IsNullOrWhiteSpace(apiKey) ? null : apiKey,
                protocol);
        }

        return null;
    }

    // The models endpoint differs per protocol: Anthropic serves /v1/models and needs the /v1
    // segment even when the stored base URL stops at the host root; OpenAI-compatible endpoints
    // conventionally carry /v1 in the base URL already.
    private static Uri BuildModelsUri(string protocol, string baseUrl)
    {
        var trimmed = baseUrl.Trim().TrimEnd('/');
        if (IsAnthropic(protocol) && !trimmed.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            trimmed += "/v1";
        return new Uri($"{trimmed}/models", UriKind.Absolute);
    }

    private static bool IsAnthropic(string protocol) =>
        protocol.Equals("AnthropicMessages", StringComparison.OrdinalIgnoreCase)
        || protocol.Equals("anthropic", StringComparison.OrdinalIgnoreCase);

    // Both supported protocols answer {"data":[{"id":...}]}; only identifier strings survive.
    private static IReadOnlyList<string> ParseModelIds(string body)
    {
        using var document = JsonDocument.Parse(body);
        var models = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("data", out var data)
            && data.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in data.EnumerateArray())
            {
                var id = item.ValueKind == JsonValueKind.Object ? ReadString(item, "id") : item.GetString()?.Trim() ?? string.Empty;
                if (id.Length == 0 || id.Length > MaxModelIdLength || !seen.Add(id))
                    continue;
                models.Add(id);
                if (models.Count >= MaxModels)
                    break;
            }
        }
        return models;
    }

    private static bool TryReadConnectionId(string payloadJson, out Guid connectionId)
    {
        connectionId = Guid.Empty;
        if (string.IsNullOrWhiteSpace(payloadJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && TryReadGuid(document.RootElement, "connectionId", out connectionId);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryReadGuid(JsonElement element, string name, out Guid value)
    {
        value = Guid.Empty;
        if (element.ValueKind != JsonValueKind.Object
            || !element.TryGetProperty(name, out var property))
            return false;
        if (property.ValueKind == JsonValueKind.String)
            return Guid.TryParse(property.GetString(), out value);
        return false;
    }

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static string Result(IReadOnlyList<string> models) =>
        JsonSerializer.Serialize(new { models });
}