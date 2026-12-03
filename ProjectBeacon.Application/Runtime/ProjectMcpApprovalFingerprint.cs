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
        "PATH", "PATHEXT", "COMSPEC", "NODE_OPTIONS", "LD_PRELOAD", "PYTHONPATH", "PYTHONSTARTUP",
        "BASH_ENV", "ENV", "RUBYOPT", "PERL5OPT", "JAVA_TOOL_OPTIONS", "JDK_JAVA_OPTIONS",
        "DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "DOTNET_SHARED_STORE", "CORECLR_ENABLE_PROFILING",
        "CORECLR_PROFILER", "MONO_ENV_OPTIONS"
    };

    public static string ComputeDescriptorFingerprint(Guid projectId, McpServerConfiguration server)
    {
        ArgumentNullException.ThrowIfNull(server);
        if (projectId == Guid.Empty)
            throw new ArgumentException("A project id is required.", nameof(projectId));

        var environment = (server.Environment ?? new Dictionary<string, string>())
            .OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new EnvironmentEntry(
                pair.Key.ToUpperInvariant(),
                IsSecretEnvironmentName(pair.Key) ? null : pair.Value))
            .ToArray();
        var headerNames = (server.Headers ?? new Dictionary<string, string>())
            .Keys.OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .Select(name => name.ToLowerInvariant())
            .ToArray();

        var descriptor = new
        {
            Version = 1,
            ProjectId = projectId,
            ServerName = server.Name.Trim().ToLowerInvariant(),
            Transport = server.Transport.Trim().ToLowerInvariant(),
            Command = server.Command?.Trim(),
            Arguments = server.Arguments ?? [],
            Endpoint = NormalizeEndpoint(server.Endpoint),
            Environment = environment,
            HeaderNames = headerNames,
            Enabled = server.Enabled
        };

        var json = JsonSerializer.SerializeToUtf8Bytes(descriptor);
        return Convert.ToHexString(SHA256.HashData(json)).ToLowerInvariant();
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
            || normalized.StartsWith("CORECLR_", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSecretEnvironmentName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return false;

        var normalized = name.Replace("-", "_", StringComparison.Ordinal).ToUpperInvariant();
        return normalized.Contains("TOKEN", StringComparison.Ordinal)
            || normalized.Contains("SECRET", StringComparison.Ordinal)
            || normalized.Contains("PASSWORD", StringComparison.Ordinal)
            || normalized.Contains("PASSWD", StringComparison.Ordinal)
            || normalized.Contains("CREDENTIAL", StringComparison.Ordinal)
            || normalized.Contains("AUTH", StringComparison.Ordinal)
            || normalized.Contains("PRIVATE_KEY", StringComparison.Ordinal)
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

    private sealed record EnvironmentEntry(string Name, string? Value);
}

/// <summary>Non-secret workstation attestation that a project/server descriptor was locally approved.</summary>
public sealed record ProjectMcpApprovalReport(Guid ProjectId, string ServerName, string DescriptorFingerprint);
