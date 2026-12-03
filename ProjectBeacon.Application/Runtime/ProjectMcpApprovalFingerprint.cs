namespace ProjectBeacon.Application.Runtime;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
/// Stable, machine-independent identity of a project MCP configuration.
/// Local executable paths and file hashes are deliberately added by the workstation client.
/// Secret values are deliberately excluded so credential rotation does not require re-consent.
/// </summary>
public static class ProjectMcpApprovalFingerprint
{
    private static readonly HashSet<string> ProtectedEnvironmentNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "PATH", "PATHEXT", "COMSPEC", "SYSTEMROOT", "WINDIR", "OS",
        "NODE_OPTIONS", "NODE_PATH",
        "LD_PRELOAD", "LD_LIBRARY_PATH", "LD_AUDIT", "LD_DEBUG", "LD_ORIGIN_PATH",
        "PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP", "PYTHONINSPECT",
        "BASH_ENV", "ENV", "RUBYOPT", "RUBYLIB", "PERL5OPT", "PERL5LIB",
        "CLASSPATH", "JAVA_HOME", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS",
        "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_HOST_PATH", "DOTNET_MULTILEVEL_LOOKUP",
        "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE",
        "CORECLR_ENABLE_PROFILING", "CORECLR_PROFILER", "MONO_ENV_OPTIONS",
        "GLIBC_TUNABLES", "GCONV_PATH", "IFS"
    };

    public static string ComputeDescriptorFingerprint(Guid projectId, McpServerConfiguration server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (projectId == Guid.Empty)
            throw new ArgumentException("A project id is required.", nameof(projectId));

        var environment = (server.Environment ?? new Dictionary<string, string>())
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new EnvironmentEntry(
                pair.Key.ToUpperInvariant(),
                IsSecretEnvironmentName(pair.Key) ? null : pair.Value))
            .ToArray();
        var headers = (server.Headers ?? new Dictionary<string, string>())
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new EnvironmentEntry(
                pair.Key.ToUpperInvariant(),
                IsSecretEnvironmentName(pair.Key) ? null : pair.Value))
            .ToArray();

        var descriptor = new
        {
            Version = 1,
            ProjectId = projectId,
            ServerName = server.Name.Trim().ToLowerInvariant(),
            Transport = server.Transport.Trim().ToLowerInvariant(),
            Command = server.Command?.Trim(),
            Arguments = NormalizeArgumentsForFingerprint(server.Arguments ?? []),
            Endpoint = NormalizeEndpoint(server.Endpoint),
            Environment = environment,
            Headers = headers,
            Enabled = server.Enabled
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(descriptor);
        return Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();
    }

    public static string? ValidateArguments(IReadOnlyList<string>? arguments)
    {
        if (arguments is null)
            return null;

        for (var index = 0; index < arguments.Count; index++)
        {
            if (!TryReadCredentialOption(arguments[index], out var optionName, out var inlineValue))
                continue;

            var hasValue = inlineValue || index + 1 < arguments.Count;
            if (hasValue)
                return $"MCP argument '--{optionName}' appears to carry credential data. Store credentials in encrypted environment variables or HTTP headers instead; command-line arguments can be exposed in process listings and approval fingerprints.";
        }

        return null;
    }

    private static IReadOnlyList<string> NormalizeArgumentsForFingerprint(IReadOnlyList<string> arguments)
    {
        var normalized = new List<string>(arguments.Count);
        for (var index = 0; index < arguments.Count; index++)
        {
            if (!TryReadCredentialOption(arguments[index], out _, out _))
            {
                normalized.Add(arguments[index]);
                continue;
            }

            var separator = arguments[index].IndexOf('=');
            if (separator >= 0)
            {
                normalized.Add(arguments[index][..(separator + 1)] + "<redacted>");
                continue;
            }

            normalized.Add(arguments[index]);
            if (index + 1 < arguments.Count)
            {
                normalized.Add("<redacted>");
                index++;
            }
        }

        return normalized;
    }

    private static bool TryReadCredentialOption(
        string? argument,
        out string optionName,
        out bool hasInlineValue)
    {
        optionName = string.Empty;
        hasInlineValue = false;
        if (string.IsNullOrWhiteSpace(argument) || !argument.StartsWith("--", StringComparison.Ordinal))
            return false;

        var text = argument[2..];
        var separator = text.IndexOf('=');
        if (separator >= 0)
        {
            hasInlineValue = separator < text.Length - 1;
            text = text[..separator];
        }

        var normalized = text.Replace('-', '_').ToUpperInvariant();
        var sensitive = normalized.Contains("TOKEN", StringComparison.Ordinal)
            || normalized.Contains("SECRET", StringComparison.Ordinal)
            || normalized.Contains("PASSWORD", StringComparison.Ordinal)
            || normalized.Contains("PASSWD", StringComparison.Ordinal)
            || normalized.Contains("API_KEY", StringComparison.Ordinal)
            || normalized.Contains("APIKEY", StringComparison.Ordinal)
            || normalized.Contains("PRIVATE_KEY", StringComparison.Ordinal)
            || normalized.Contains("CREDENTIAL", StringComparison.Ordinal)
            || normalized.Contains("BEARER", StringComparison.Ordinal)
            || normalized.Contains("COOKIE", StringComparison.Ordinal)
            || normalized.Contains("SESSION", StringComparison.Ordinal)
            || normalized.Contains("AUTHORIZATION", StringComparison.Ordinal)
            || normalized.Contains("CONNECTION_STRING", StringComparison.Ordinal)
            || normalized.Contains("DATABASE_URL", StringComparison.Ordinal)
            || normalized.Contains("DB_URL", StringComparison.Ordinal)
            || normalized.Contains("DB_URI", StringComparison.Ordinal)
            || normalized.Contains("DSN", StringComparison.Ordinal);
        if (!sensitive)
            return false;

        optionName = text;
        return true;
    }

    public static string? ValidateProjectEnvironment(IReadOnlyDictionary<string, string>? environment)
    {
        if (environment is null)
            return null;

        foreach (var name in environment.Keys)
        {
            if (IsProtectedEnvironmentName(name))
                return $"Project MCP environment variable '{name}' is reserved and cannot override the workstation's executable lookup or code-loading environment.";
        }

        return null;
    }

    public static bool IsProtectedEnvironmentName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;
        var normalized = name.Trim();
        return ProtectedEnvironmentNames.Contains(normalized)
            || normalized.StartsWith("DYLD_", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase)
            || normalized.StartsWith("LD_", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSecretEnvironmentName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var normalized = name.Replace("-", "_", StringComparison.Ordinal).ToUpperInvariant();
        return normalized.Contains("TOKEN", StringComparison.Ordinal)
            || normalized.Contains("SECRET", StringComparison.Ordinal)
            || normalized.Contains("COOKIE", StringComparison.Ordinal)
            || normalized.Contains("SESSION", StringComparison.Ordinal)
            || normalized.Contains("BEARER", StringComparison.Ordinal)
            || normalized.Contains("JWT", StringComparison.Ordinal)
            || normalized.Contains("PASSWORD", StringComparison.Ordinal)
            || normalized.Contains("PASSWD", StringComparison.Ordinal)
            || normalized.Contains("CREDENTIAL", StringComparison.Ordinal)
            || normalized.Contains("CONNECTION", StringComparison.Ordinal)
            || normalized.Contains("DATABASE", StringComparison.Ordinal)
            || normalized.Contains("DB_URL", StringComparison.Ordinal)
            || normalized.Contains("DB_URI", StringComparison.Ordinal)
            || normalized.Contains("DSN", StringComparison.Ordinal)
            || normalized.Contains("AUTH", StringComparison.Ordinal)
            || normalized.Contains("PRIVATE", StringComparison.Ordinal)
            || normalized.EndsWith("_KEY", StringComparison.Ordinal)
            || normalized.EndsWith("APIKEY", StringComparison.Ordinal);
    }

    private static string? NormalizeEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
            return null;
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri))
            return endpoint.Trim();
        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        };
        return builder.Uri.AbsoluteUri;
    }

    public static bool IsReportedApproved(
        string? workstationJson, Guid projectId, string serverName, string descriptorFingerprint)
    {
        if (string.IsNullOrWhiteSpace(workstationJson))
            return false;
        try
        {
            using var document = JsonDocument.Parse(workstationJson);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !TryGetProperty(document.RootElement, "projectMcpApprovals", out var approvals)
                || approvals.ValueKind != JsonValueKind.Array)
                return false;

            return approvals.EnumerateArray().Any(item =>
                TryGetProperty(item, "projectId", out var project)
                && project.ValueKind == JsonValueKind.String
                && Guid.TryParse(project.GetString(), out var parsedProject)
                && parsedProject == projectId
                && TryGetProperty(item, "serverName", out var name)
                && name.ValueKind == JsonValueKind.String
                && string.Equals(name.GetString(), serverName, StringComparison.OrdinalIgnoreCase)
                && TryGetProperty(item, "descriptorFingerprint", out var descriptor)
                && descriptor.ValueKind == JsonValueKind.String
                && FixedTimeHexEquals(descriptor.GetString(), descriptorFingerprint)
                && TryGetProperty(item, "approvalFingerprint", out var approval)
                && approval.ValueKind == JsonValueKind.String
                && approval.GetString() is { Length: 64 } approvalHash
                && approvalHash.All(Uri.IsHexDigit));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in element.EnumerateObject())
            {
                if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = property.Value;
                    return true;
                }
            }
        }
        value = default;
        return false;
    }

    private static bool FixedTimeHexEquals(string? left, string right)
    {
        try
        {
            return left is { Length: 64 }
                && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(left), Convert.FromHexString(right));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private sealed record EnvironmentEntry(string Name, string? Value);
}

/// <summary>Non-secret workstation attestation that a project/server descriptor was locally approved.</summary>
public sealed record ProjectMcpApprovalReport(
    Guid ProjectId, string ServerName, string DescriptorFingerprint, string ApprovalFingerprint);
