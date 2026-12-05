namespace ProjectBeacon.Domain.Entities.Context;

using ProjectBeacon.Domain.Enums;

/// <summary>
/// Defines the mutually exclusive locator fields for each context scope and canonicalizes
/// repository-relative paths before they are persisted or matched by the compiler.
/// </summary>
public static class ContextScopeRules
{
    public static bool TryNormalize(
        ContextScopeType scopeType,
        Guid? repoId,
        Guid? taskId,
        string? path,
        out string normalizedPath,
        out string? error)
    {
        normalizedPath = string.Empty;
        error = null;

        if (!Enum.IsDefined(scopeType))
        {
            error = "Context scope type is not supported.";
            return false;
        }

        if (repoId == Guid.Empty || taskId == Guid.Empty)
        {
            error = "Context scope identifiers must not be empty GUIDs.";
            return false;
        }

        if (!TryNormalizeRelativePath(path, out normalizedPath, out error))
            return false;

        var valid = scopeType switch
        {
            ContextScopeType.Project => repoId is null && taskId is null && normalizedPath.Length == 0,
            ContextScopeType.Repo => repoId is not null && taskId is null && normalizedPath.Length == 0,
            ContextScopeType.Path => repoId is not null && taskId is null && normalizedPath.Length > 0,
            ContextScopeType.Task => repoId is null && taskId is not null && normalizedPath.Length == 0,
            _ => false
        };

        if (!valid)
        {
            error = scopeType switch
            {
                ContextScopeType.Project => "Project scope must not specify RepoId, TaskId, or Path.",
                ContextScopeType.Repo => "Repo scope requires RepoId and must not specify TaskId or Path.",
                ContextScopeType.Path => "Path scope requires RepoId and a repository-relative Path; TaskId must be empty.",
                ContextScopeType.Task => "Task scope requires TaskId and must not specify RepoId or Path.",
                _ => "Context scope locator fields are invalid."
            };
            normalizedPath = string.Empty;
            return false;
        }

        return true;
    }

    public static bool TryNormalizeCompileTarget(
        Guid? repoId,
        Guid? taskId,
        string? path,
        out string normalizedPath,
        out string? error)
    {
        normalizedPath = string.Empty;
        error = null;

        if (repoId == Guid.Empty || taskId == Guid.Empty)
        {
            error = "Compile target identifiers must not be empty GUIDs.";
            return false;
        }

        if (!TryNormalizeRelativePath(path, out normalizedPath, out error))
            return false;

        if (normalizedPath.Length > 0 && repoId is null)
        {
            error = "A repository-relative Path requires RepoId.";
            normalizedPath = string.Empty;
            return false;
        }

        return true;
    }

    public static bool IsPathAtOrBelow(string targetPath, string scopePath) =>
        string.Equals(targetPath, scopePath, StringComparison.Ordinal)
        || targetPath.StartsWith(scopePath + "/", StringComparison.Ordinal);

    public static int PathDepth(string path) =>
        path.Count(character => character == '/') + 1;

    private static bool TryNormalizeRelativePath(string? path, out string normalizedPath, out string? error)
    {
        normalizedPath = string.Empty;
        error = null;

        var value = (path ?? string.Empty).Trim().Replace('\\', '/');
        if (value.Length == 0)
            return true;

        if (value.StartsWith("/", StringComparison.Ordinal)
            || (value.Length >= 2 && char.IsAsciiLetter(value[0]) && value[1] == ':'))
        {
            error = "Context Path must be relative to its repository.";
            return false;
        }

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or ".." || segment.Any(char.IsControl)))
        {
            error = "Context Path contains an invalid path segment.";
            return false;
        }

        normalizedPath = string.Join('/', segments);
        return true;
    }
}
