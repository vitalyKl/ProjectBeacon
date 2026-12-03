namespace ProjectBeacon.Application.Runtime;

/// <summary>
/// Resolves an Actor's external MCP server grant without confusing names that share an underscore
/// prefix (for example, servers "a" and "a_b"). Exact tool aliases belong to the longest configured
/// server-name prefix; wildcard grants match only their exact server name.
/// </summary>
public static class McpServerGrantPolicy
{
    public static bool IsGrantedToServer(
        string serverName,
        IEnumerable<string> configuredServerNames,
        IReadOnlyList<string>? allowedMcpTools)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serverName);
        if (allowedMcpTools is null || allowedMcpTools.Count == 0)
            return false;

        var names = configuredServerNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var prefix = Prefix(serverName);

        if (allowedMcpTools.Any(allowed =>
            string.Equals(allowed, prefix + "*", StringComparison.OrdinalIgnoreCase)))
            return true;

        foreach (var allowed in allowedMcpTools)
        {
            if (string.IsNullOrWhiteSpace(allowed)
                || allowed.Contains('*')
                || !allowed.StartsWith("mcp_", StringComparison.OrdinalIgnoreCase))
                continue;

            var owner = names
                .Where(name => allowed.StartsWith(Prefix(name), StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(name => name.Length)
                .FirstOrDefault();
            if (owner is not null
                && string.Equals(owner, serverName, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static string Prefix(string serverName) => $"mcp_{serverName.ToLowerInvariant()}_";
}
