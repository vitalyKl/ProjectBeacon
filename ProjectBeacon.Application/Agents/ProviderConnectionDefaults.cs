namespace ProjectBeacon.Application.Agents;

using Domain.Enums;

/// <summary>
/// Built-in base URLs for well-known providers. A provider connection may omit its base URL
/// when the provider is known; resolution falls back to these defaults so preset connections
/// (xai, openai, anthropic) work without requiring a custom URL. Unknown providers have no
/// default and must supply an explicit base URL. Shared by the Application handlers, the Web
/// UI and the workstation runtime so validation and defaults never drift apart.
/// </summary>
public static class ProviderConnectionDefaults
{
    public const int MaxProviderIdLength = 80;
    public const int MaxModelIdLength = 200;
    public const int MaxBaseUrlLength = 500;
    public const int MaxNameLength = 200;

    public static string? DefaultBaseUrl(string? providerId) => providerId?.Trim().ToLowerInvariant() switch
    {
        "xai" => "https://api.x.ai/v1",
        "openai" => "https://api.openai.com/v1",
        "anthropic" => "https://api.anthropic.com/v1",
        _ => null
    };

    /// <summary>
    /// The wire protocol a new connection speaks when the caller does not choose one: the
    /// Anthropic Messages API for the anthropic preset, OpenAI-compatible for everything else.
    /// The stored connection value, not the provider name, decides protocol at runtime.
    /// </summary>
    public static ModelProtocol DefaultProtocol(string? providerId) =>
        string.Equals(providerId?.Trim(), "anthropic", StringComparison.OrdinalIgnoreCase)
            ? ModelProtocol.AnthropicMessages
            : ModelProtocol.OpenAiCompatible;

    /// <summary>
    /// True when the provider's public API mandates a credential. Custom/local endpoints have
    /// no built-in default and may allow anonymous access, so readiness must not demand a key
    /// for them (TZ multi-provider §3.2.4).
    /// </summary>
    public static bool RequiresCredential(string? providerId) => DefaultBaseUrl(providerId) is not null;

    /// <summary>Returns the explicit base URL when supplied, otherwise the provider default.</summary>
    public static string? ResolveBaseUrl(string? providerId, string? baseUrl)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl))
            return baseUrl.Trim();
        return DefaultBaseUrl(providerId);
    }

    /// <summary>True when the value is an absolute HTTP(S) URL within the length bound.</summary>
    public static bool IsValidBaseUrl(string? baseUrl)
    {
        var value = baseUrl?.Trim() ?? string.Empty;
        return value.Length is > 0 and <= MaxBaseUrlLength
            && Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https";
    }

    /// <summary>A provider token: bounded, no slash, no whitespace, no control characters.</summary>
    public static bool IsValidProviderToken(string? providerId)
    {
        var value = providerId?.Trim() ?? string.Empty;
        return value.Length is > 0 and <= MaxProviderIdLength
            && !value.Contains('/')
            && !value.Any(char.IsWhiteSpace)
            && !value.Any(char.IsControl);
    }

    /// <summary>
    /// A model identifier: bounded, no control characters, no leading/trailing separators and no
    /// empty segments. Dots, dashes, underscores, colons and inner single slashes (path-like ids)
    /// stay valid so real provider model ids are never over-restricted (TZ §5.3).
    /// </summary>
    public static bool IsValidModelId(string? modelId)
    {
        var value = modelId?.Trim() ?? string.Empty;
        return value.Length is > 0 and <= MaxModelIdLength
            && !value.Any(char.IsControl)
            && !value.StartsWith('/')
            && !value.EndsWith('/')
            && !value.Contains("//", StringComparison.Ordinal);
    }

    /// <summary>
    /// Splits a "provider/model" identifier on the first slash and validates both parts. Returns
    /// false when the value does not contain a valid provider and model part.
    /// </summary>
    public static bool TrySplitProviderModel(string? providerModelId, out string providerId, out string modelId)
    {
        providerId = string.Empty;
        modelId = string.Empty;
        var value = providerModelId?.Trim() ?? string.Empty;
        var slash = value.IndexOf('/');
        if (slash <= 0 || slash == value.Length - 1)
            return false;
        providerId = value[..slash].Trim().ToLowerInvariant();
        modelId = value[(slash + 1)..].Trim();
        return IsValidProviderToken(providerId) && IsValidModelId(modelId);
    }
}