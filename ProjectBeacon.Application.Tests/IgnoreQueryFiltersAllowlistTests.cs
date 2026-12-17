namespace ProjectBeacon.Application.Tests;

using System.Text.RegularExpressions;

/// <summary>
/// Guardrail for tenant-isolation discipline: every production IgnoreQueryFilters() call must
/// be an explicit reviewed allowlist entry with a rationale and a pinned count. Reflection and
/// .razor sources are not machine-scanned and stay manual-review vectors recorded in the
/// allowlist header. A drift assertion keeps the scanned project list in step with the
/// solution, so a shipped project cannot silently fall outside the guard's scope.
/// </summary>
public sealed class IgnoreQueryFiltersAllowlistTests
{
    private static readonly HashSet<string> ProductionProjects = new(StringComparer.Ordinal)
    {
        "ProjectBeacon.API",
        "ProjectBeacon.Application",
        "ProjectBeacon.Cli",
        "ProjectBeacon.Domain",
        "ProjectBeacon.DockerLogProxy",
        "ProjectBeacon.Infrastructure",
        "ProjectBeacon.OpsAgent",
        "ProjectBeacon.Web",
        "ProjectBeacon.Worker"
    };

    private static readonly Regex BypassCall = new(@"\bIgnoreQueryFilters\s*\(", RegexOptions.Compiled);

    [Fact]
    public void ProductionTenantFilterBypasses_MatchReviewedPathAndCountAllowlist()
    {
        var root = FindRepositoryRoot();
        var manifestPath = Path.Combine(root, "docs", "ignore-query-filters.allowlist");
        Assert.True(File.Exists(manifestPath), $"Missing reviewed allowlist: {manifestPath}");

        var expected = File.ReadAllLines(manifestPath)
            .Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#'))
            .Select(ParseEntry)
            .ToDictionary(entry => entry.Path, StringComparer.Ordinal);

        var projectDirs = ReadSolutionProductionDirs(root);
        var actual = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(file => new
            {
                FullPath = file,
                RelativePath = Path.GetRelativePath(root, file).Replace('\\', '/')
            })
            .Where(file =>
            {
                var segments = file.RelativePath.Split('/');
                return projectDirs.Any(dir => file.RelativePath.StartsWith(dir, StringComparison.Ordinal))
                    && !segments.Any(segment => segment is "bin" or "obj");
            })
            .Select(file => new
            {
                file.RelativePath,
                Count = BypassCall.Matches(File.ReadAllText(file.FullPath)).Count
            })
            .Where(file => file.Count > 0)
            .ToDictionary(file => file.RelativePath, file => file.Count, StringComparer.Ordinal);

        var unapproved = actual.Keys.Except(expected.Keys, StringComparer.Ordinal).OrderBy(path => path).ToArray();
        var stale = expected.Keys.Except(actual.Keys, StringComparer.Ordinal).OrderBy(path => path).ToArray();
        Assert.True(unapproved.Length == 0,
            "New IgnoreQueryFilters() call sites require an explicit reviewed entry:\n" + string.Join("\n", unapproved));
        Assert.True(stale.Length == 0,
            "Allowlist entries no longer used should be removed:\n" + string.Join("\n", stale));

        foreach (var entry in expected.Values)
        {
            Assert.False(string.IsNullOrWhiteSpace(entry.Reason), $"{entry.Path} needs a rationale.");
            var actualCount = actual[entry.Path];
            Assert.True(entry.Count == actualCount,
                $"Unexpected IgnoreQueryFilters() count in {entry.Path}: expected {entry.Count}, actual {actualCount}.");
        }
    }

    [Fact]
    public void ProductionProjectList_MatchesNonTestSolutionProjects()
    {
        // The scanned project list is hand-maintained; a shipped project missing from it is a
        // fail-open class, so the list must not drift from the solution.
        var root = FindRepositoryRoot();
        var solutionProjects = File.ReadAllLines(Path.Combine(root, "ProjectBeacon.sln"))
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("Project(", StringComparison.Ordinal))
            .Select(line => Regex.Match(line, "\"([^\"]+\\.csproj)\""))
            .Where(match => match.Success)
            // Solution files carry Windows separators; Unix does not treat '\' as one, so
            // normalize before extracting the file name to keep the check platform-stable.
            .Select(match => Path.GetFileNameWithoutExtension(match.Groups[1].Value.Replace('\\', '/')))
            .Where(name => !name.EndsWith(".Tests", StringComparison.Ordinal))
            .ToHashSet(StringComparer.Ordinal);

        var missing = solutionProjects.Except(ProductionProjects, StringComparer.Ordinal).OrderBy(name => name).ToArray();
        var extra = ProductionProjects.Except(solutionProjects, StringComparer.Ordinal).OrderBy(name => name).ToArray();
        Assert.True(missing.Length == 0,
            "Shipped solution projects missing from the guard's production list must be added or their exclusion recorded:\n" + string.Join("\n", missing));
        Assert.True(extra.Length == 0,
            "Production list entries no longer in the solution should be removed:\n" + string.Join("\n", extra));
    }

    [Fact]
    public void EverySolutionProductionDir_ContributesScannedSources()
    {
        // The scan predicate matches the solution's csproj directory text ordinally against
        // on-disk paths. If a solution entry's directory does not match the on-disk layout
        // (for example a case-mangled manual sln edit), the project silently drops out of the
        // scan and the name-only drift test cannot see it. Fail loudly instead: every
        // production project directory must contribute at least one scanned source file.
        var root = FindRepositoryRoot();
        var projectDirs = ReadSolutionProductionDirs(root);
        Assert.NotEmpty(projectDirs);
        var coveredDirs = Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(root, file).Replace('\\', '/'))
            .Where(relative => !relative.Split('/').Any(segment => segment is "bin" or "obj"))
            .SelectMany(relative => projectDirs.Where(dir => relative.StartsWith(dir, StringComparison.Ordinal)))
            .ToHashSet(StringComparer.Ordinal);
        var uncovered = projectDirs.Except(coveredDirs, StringComparer.Ordinal).OrderBy(dir => dir).ToArray();
        Assert.True(uncovered.Length == 0,
            "Solution production project directories contributed no scanned source file; their path in the solution may not match the on-disk layout:\n" + string.Join("\n", uncovered));
    }

    private static (string Path, int Count, string Reason) ParseEntry(string line)
    {
        var parts = line.Split('|', 3);
        Assert.Equal(3, parts.Length);
        Assert.False(string.IsNullOrWhiteSpace(parts[0]));
        Assert.True(int.TryParse(parts[1], out var count) && count > 0,
            $"Invalid IgnoreQueryFilters() count in allowlist entry: {line}");
        Assert.False(string.IsNullOrWhiteSpace(parts[2]));
        return (parts[0], count, parts[2]);
    }

    private static HashSet<string> ReadSolutionProductionDirs(string root)
    {
        // Scan coverage follows the solution's project directories rather than assuming the
        // first path segment equals the project name, so a nested layout cannot silently move
        // a project outside the guard; the drift test pins the name list separately.
        return File.ReadAllLines(Path.Combine(root, "ProjectBeacon.sln"))
            .Select(line => line.Trim())
            .Where(line => line.StartsWith("Project(", StringComparison.Ordinal))
            .Select(line => Regex.Match(line, "\"([^\"]+\\.csproj)\""))
            .Where(match => match.Success)
            .Select(match => match.Groups[1].Value.Replace('\\', '/'))
            .Select(csproj => new
            {
                Name = Path.GetFileNameWithoutExtension(csproj),
                Dir = Path.GetDirectoryName(csproj)
            })
            .Where(project => !project.Name.EndsWith(".Tests", StringComparison.Ordinal)
                              && !string.IsNullOrEmpty(project.Dir))
            .Select(project => project.Dir + "/")
            .ToHashSet(StringComparer.Ordinal);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ProjectBeacon.sln")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException(
            "Could not locate ProjectBeacon.sln while checking IgnoreQueryFilters() allowlist.");
    }
}
