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
        "HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "TMPDIR",
        "XDG_CONFIG_HOME", "XDG_DATA_HOME", "XDG_CACHE_HOME",
        "DOTNET_CLI_HOME", "SSH_AUTH_SOCK", "GIT_ASKPASS", "SSH_ASKPASS",
        "NODE_OPTIONS", "NODE_PATH", "NODE_EXTRA_CA_CERTS", "NODE_TLS_REJECT_UNAUTHORIZED",
        "LD_PRELOAD", "LD_LIBRARY_PATH", "LD_AUDIT", "LD_DEBUG", "LD_ORIGIN_PATH",
        "PYTHONPATH", "PYTHONHOME", "PYTHONSTARTUP", "PYTHONINSPECT", "PYTHONUSERBASE", "PYTHONHTTPSVERIFY",
        "BASH_ENV", "ENV", "RUBYOPT", "RUBYLIB", "PERL5OPT", "PERL5LIB",
        "CLASSPATH", "JAVA_HOME", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS",
        "DOTNET_ROOT", "DOTNET_ROOT_X64", "DOTNET_HOST_PATH", "DOTNET_MULTILEVEL_LOOKUP",
        "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE",
        "CORECLR_ENABLE_PROFILING", "CORECLR_PROFILER", "MONO_ENV_OPTIONS",
        "PSMODULEPATH", "PSEXECUTIONPOLICYPREFERENCE",
        "GLIBC_TUNABLES", "GCONV_PATH", "IFS", "GIT_SSL_NO_VERIFY"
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
            if (TryReadCredentialOption(arguments[index], out var optionName, out var inlineValue))
            {
                if (inlineValue || index + 1 < arguments.Count)
                    return $"MCP argument '--{optionName}' appears to carry credential data. Store credentials in encrypted environment variables or HTTP headers instead; command-line arguments can be exposed in process listings and approval fingerprints.";
                continue;
            }

            if (TryReadCredentialHeader(arguments, index, out var headerName))
                return $"MCP argument '{headerName}' appears to carry credential data in an HTTP header. Store credentials in encrypted environment variables or configured HTTP headers instead of command-line arguments.";

            if (TryReadCredentialUserOption(arguments[index], out _, out var userInlineValue)
                && (userInlineValue || index + 1 < arguments.Count))
                return "MCP user/password command-line options are not allowed. Store credentials in encrypted environment variables or HTTP headers instead.";
        }

        return null;
    }

    /// <summary>
    /// Returns a safe representation of legacy command arguments for project-settings DTOs.
    /// New configurations reject credentials in argv, but older stored values may predate that
    /// validation and must never be exposed by the read-only settings endpoint.
    /// </summary>
    public static IReadOnlyList<string> RedactArgumentsForDisplay(IReadOnlyList<string>? arguments) =>
        NormalizeArgumentsForFingerprint(arguments ?? []);

    /// <summary>
    /// Removes endpoint user-info, query strings, and fragments before a legacy configuration
    /// is sent to a device. These URL components are rejected by the runtime and may contain
    /// credentials. For malformed legacy endpoints, omit the raw value entirely.
    /// </summary>
    public static McpServerConfiguration WithoutEndpointCredentials(
        McpServerConfiguration server,
        out bool endpointValueWithheld)
    {
        ArgumentNullException.ThrowIfNull(server);
        endpointValueWithheld = false;
        if (string.IsNullOrWhiteSpace(server.Endpoint))
            return server;

        if (!Uri.TryCreate(server.Endpoint, UriKind.Absolute, out var uri))
        {
            endpointValueWithheld = true;
            return server with { Endpoint = null };
        }

        if (string.IsNullOrEmpty(uri.UserInfo)
            && string.IsNullOrEmpty(uri.Query)
            && string.IsNullOrEmpty(uri.Fragment))
            return server;

        var builder = new UriBuilder(uri)
        {
            UserName = string.Empty,
            Password = string.Empty,
            Query = string.Empty,
            Fragment = string.Empty
        };
        endpointValueWithheld = true;
        return server with { Endpoint = builder.Uri.AbsoluteUri };
    }

    /// <summary>
    /// Creates a configuration safe to send to a device before it has reported a local approval.
    /// Secret-looking environment/header values and credential-shaped legacy argv values are
    /// withheld, while the descriptor fingerprint remains unchanged.
    /// </summary>
    public static McpServerConfiguration WithoutSecretValues(
        McpServerConfiguration server,
        out bool secretValuesWithheld)
    {
        ArgumentNullException.ThrowIfNull(server);
        server = WithoutEndpointCredentials(server, out secretValuesWithheld);

        IReadOnlyDictionary<string, string>? environment = null;
        if (server.Environment is { Count: > 0 })
        {
            var values = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var pair in server.Environment)
            {
                var value = pair.Value ?? string.Empty;
                if (IsSecretEnvironmentName(pair.Key) && value.Length > 0)
                {
                    value = string.Empty;
                    secretValuesWithheld = true;
                }
                values[pair.Key] = value;
            }
            environment = values;
        }

        IReadOnlyDictionary<string, string>? headers = null;
        if (server.Headers is { Count: > 0 })
        {
            var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in server.Headers)
            {
                var value = pair.Value ?? string.Empty;
                if (IsSecretEnvironmentName(pair.Key) && value.Length > 0)
                {
                    value = string.Empty;
                    secretValuesWithheld = true;
                }
                values[pair.Key] = value;
            }
            headers = values;
        }

        var arguments = server.Arguments is null
            ? null
            : RedactArgumentsForDisplay(server.Arguments);
        if (server.Arguments is not null
            && !server.Arguments.SequenceEqual(arguments!, StringComparer.Ordinal))
            secretValuesWithheld = true;

        return server with
        {
            Environment = environment,
            Headers = headers,
            Arguments = arguments
        };
    }

    private static IReadOnlyList<string> NormalizeArgumentsForFingerprint(IReadOnlyList<string> arguments)
    {
        var normalized = new List<string>(arguments.Count);
        for (var index = 0; index < arguments.Count; index++)
        {
            if (TryReadCredentialOption(arguments[index], out _, out _))
            {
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
                continue;
            }

            if (TryReadCredentialHeader(arguments, index, out _))
            {
                var headerOption = arguments[index];
                var separator = headerOption.IndexOf('=');
                if (separator >= 0)
                {
                    normalized.Add(headerOption[..(separator + 1)] + "<redacted>");
                    continue;
                }

                normalized.Add(headerOption);
                if (index + 1 < arguments.Count)
                {
                    normalized.Add("<redacted>");
                    index++;
                }
                continue;
            }

            if (TryReadCredentialUserOption(arguments[index], out _, out _))
            {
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
                continue;
            }

            normalized.Add(arguments[index]);
        }

        return normalized;
    }

    private static bool TryReadCredentialHeader(
        IReadOnlyList<string> arguments, int index, out string headerName)
    {
        headerName = string.Empty;
        if (index < 0 || index >= arguments.Count)
            return false;

        var argument = arguments[index];
        if (string.IsNullOrWhiteSpace(argument))
            return false;

        string? value = null;
        if (string.Equals(argument, "-H", StringComparison.OrdinalIgnoreCase)
            || string.Equals(argument, "--header", StringComparison.OrdinalIgnoreCase)
            || string.Equals(argument, "--headers", StringComparison.OrdinalIgnoreCase))
        {
            if (index + 1 < arguments.Count)
                value = arguments[index + 1];
        }
        else if (argument.StartsWith("--header=", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("--headers=", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("-H=", StringComparison.OrdinalIgnoreCase))
        {
            var separator = argument.IndexOf('=');
            value = separator >= 0 ? argument[(separator + 1)..] : null;
        }

        if (string.IsNullOrWhiteSpace(value))
            return false;

        var trimmed = value.TrimStart();
        if (trimmed.StartsWith("{", StringComparison.Ordinal))
        {
            try
            {
                using var document = JsonDocument.Parse(trimmed);
                if (document.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var property in document.RootElement.EnumerateObject())
                    {
                        if (IsSecretEnvironmentName(property.Name))
                        {
                            headerName = property.Name;
                            return true;
                        }
                    }
                }
            }
            catch (JsonException)
            {
                // A non-JSON header string is checked below; malformed JSON is not treated as consent.
            }
        }

        var colon = value.IndexOf(':');
        if (colon <= 0)
            return false;

        var candidate = value[..colon].Trim();
        if (!IsSecretEnvironmentName(candidate)
            && !candidate.Contains("AUTH", StringComparison.OrdinalIgnoreCase)
            && !candidate.Contains("COOKIE", StringComparison.OrdinalIgnoreCase)
            && !candidate.Contains("TOKEN", StringComparison.OrdinalIgnoreCase)
            && !candidate.Contains("SECRET", StringComparison.OrdinalIgnoreCase)
            && !candidate.Contains("KEY", StringComparison.OrdinalIgnoreCase))
            return false;

        headerName = candidate;
        return true;
    }

    private static bool TryReadCredentialUserOption(
        string? argument, out string optionName, out bool hasInlineValue)
    {
        optionName = string.Empty;
        hasInlineValue = false;
        if (string.IsNullOrWhiteSpace(argument))
            return false;

        var separator = argument.IndexOf('=');
        var candidate = separator >= 0 ? argument[..separator] : argument;
        if (!string.Equals(candidate, "-u", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(candidate, "--user", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(candidate, "--username", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(candidate, "--basic-auth", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(candidate, "--auth", StringComparison.OrdinalIgnoreCase))
            return false;

        optionName = candidate;
        hasInlineValue = separator >= 0 && separator < argument.Length - 1;
        return true;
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
            || normalized.EndsWith("_KEY", StringComparison.Ordinal)
            || normalized.Contains("AUTH", StringComparison.Ordinal)
            || normalized.Contains("CREDENTIAL", StringComparison.Ordinal)
            || normalized.Contains("BEARER", StringComparison.Ordinal)
            || normalized.Contains("COOKIE", StringComparison.Ordinal)
            || normalized.Contains("SESSION", StringComparison.Ordinal)
            || normalized.Contains("SIGNATURE", StringComparison.Ordinal)
            || normalized.Contains("PASSPHRASE", StringComparison.Ordinal)
            || normalized.Contains("CERTIFICATE", StringComparison.Ordinal)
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
            || normalized.StartsWith("COR_", StringComparison.OrdinalIgnoreCase)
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
            || normalized.Contains("SIGNATURE", StringComparison.Ordinal)
            || normalized.Contains("PASSPHRASE", StringComparison.Ordinal)
            || normalized.Contains("CERTIFICATE", StringComparison.Ordinal)
            || normalized == "PAT"
            || normalized.EndsWith("_PAT", StringComparison.Ordinal)
            || normalized.Contains("_PAT_", StringComparison.Ordinal)
            || normalized.Contains("ACCESS_KEY", StringComparison.Ordinal)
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
