namespace ProjectBeacon.Cli.Client;

using System.Text.Json;

/// <summary>
/// Executes the credential-owner readiness probe (notifications/readiness contract §10.6.1):
/// one bounded, non-destructive request to the provider endpoint with the stored credential,
/// reported back as a sanitized outcome class. No response body, header or secret is retained
/// or returned; the command result carries only the outcome and at most the HTTP status code.
/// </summary>
internal static class WorkstationReadinessProbe
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(10);

    public static async Task<string> ProbeAsync(HttpClient controlPlane, string payloadJson, CancellationToken ct)
    {
        if (!TryReadTarget(payloadJson, out var providerId, out var modelId, out var baseUrl))
            throw new InvalidOperationException("Provider readiness probe payload is invalid.");

        string? credential;
        using (var loadTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            loadTimeout.CancelAfter(RequestTimeout);
            try
            {
                credential = await LoadCredentialAsync(
                    controlPlane, providerId, modelId, baseUrl, loadTimeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // The control plane stalled: report a bounded command failure instead of letting
                // a timeout cancellation escape into the daemon command loop.
                throw new InvalidOperationException(
                    "Could not load provider connections within the bounded window.");
            }
            catch (HttpRequestException)
            {
                throw new InvalidOperationException("Could not load provider connections.");
            }
        }

        if (credential is null)
            return Result("credentialMissing", null);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl.TrimEnd('/')}/models");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", credential);
            using var response = await controlPlane.SendAsync(request, timeout.Token);
            var code = (int)response.StatusCode;
            var outcome = code switch
            {
                >= 200 and <= 299 => "ok",
                401 or 403 => "authRejected",
                429 => "rateLimited",
                _ => "unreachable",
            };
            return Result(outcome, code);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Network failure or timeout: sanitized as unreachable without carrying the
            // exception message or any response content.
            return Result("unreachable", null);
        }
        catch (HttpRequestException)
        {
            return Result("unreachable", null);
        }
    }

    private static async Task<string?> LoadCredentialAsync(
        HttpClient controlPlane,
        string providerId,
        string modelId,
        string baseUrl,
        CancellationToken ct)
    {
        using var response = await controlPlane.GetAsync("/v1/devices/me/provider-connections", ct);
        if (!response.IsSuccessStatusCode)
            return null;

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var root = document.RootElement;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("value", out var wrapped))
            root = wrapped;
        if (root.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var row in root.EnumerateArray())
        {
            if (!string.Equals(ReadString(row, "providerId"), providerId, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(ReadString(row, "modelId"), modelId, StringComparison.OrdinalIgnoreCase))
                continue;

            var rowBaseUrl = ReadString(row, "baseUrl");
            if (!string.IsNullOrWhiteSpace(baseUrl)
                && !string.Equals(rowBaseUrl, baseUrl, StringComparison.OrdinalIgnoreCase))
                continue;

            var apiKey = ReadString(row, "apiKey");
            return string.IsNullOrWhiteSpace(apiKey) ? null : apiKey;
        }

        return null;
    }

    private static bool TryReadTarget(string payloadJson, out string providerId, out string modelId, out string baseUrl)
    {
        providerId = string.Empty;
        modelId = string.Empty;
        baseUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(payloadJson))
            return false;

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                return false;

            providerId = ReadString(document.RootElement, "providerId");
            modelId = ReadString(document.RootElement, "modelId");
            baseUrl = ReadString(document.RootElement, "baseUrl");
            return !string.IsNullOrWhiteSpace(providerId)
                && !string.IsNullOrWhiteSpace(modelId)
                && !string.IsNullOrWhiteSpace(baseUrl);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ReadString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim() ?? string.Empty
            : string.Empty;

    private static string Result(string outcome, int? httpStatus) =>
        httpStatus is null
            ? JsonSerializer.Serialize(new { outcome })
            : JsonSerializer.Serialize(new { outcome, httpStatus });
}