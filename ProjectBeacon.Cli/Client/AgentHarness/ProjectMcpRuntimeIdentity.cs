namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ProjectBeacon.Application.Runtime;

internal sealed record ProjectMcpRuntimeIdentity(
    string DescriptorFingerprint,
    string ApprovalFingerprint,
    string? ExecutablePath,
    string? CodeFilePath,
    string? CodeSha256,
    string? LauncherHostPath = null)
{
    private static readonly Regex NpmPinnedPackage = new(
        @"(?:^|[\s])(?:@[^/\s]+/)?[^@\s]+@v?\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?(?:$|[\s])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex UvPinnedPackage = new(
        @"(?:^|[\s])(?:--from\s+)?(?:[A-Za-z0-9_.-]+)(?:==|@)v?\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?(?:$|[\s])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PipxPinnedPackage = new(
        @"(?:^|[\s])(?:--spec\s+)?(?:[A-Za-z0-9_.-]+)==v?\d+\.\d+\.\d+(?:[-+][0-9A-Za-z.-]+)?(?:$|[\s])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex VersionedInterpreterName = new(
        @"^(?:node|nodejs|python|pypy|ruby|perl|php|java|bun|deno|rscript|bash|dash|zsh|fish|ksh|csh|tcsh|powershell|pwsh)\\d+(?:\\.\\d+)*(?:t)?(?:\\.exe)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> InterpreterNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "node", "node.exe", "nodejs", "python", "python.exe", "python3", "python3.exe",
        "pythonw.exe", "pypy", "ruby", "ruby.exe", "perl", "perl.exe", "php", "php.exe",
        "dotnet", "java", "java.exe", "bun", "bun.exe", "deno", "deno.exe",
        "sh", "bash", "bash.exe", "dash", "zsh", "fish", "ksh", "csh", "tcsh",
        "powershell", "powershell.exe", "pwsh", "pwsh.exe", "cmd", "cmd.exe",
        "wscript.exe", "cscript.exe", "osascript", "rscript", "rscript.exe", "r", "r.exe"
    };

    public static ProjectMcpRuntimeIdentity Create(
        Guid projectId,
        McpServerConfiguration server,
        string workingDirectory)
    {
        var descriptor = ProjectMcpApprovalFingerprint.ComputeDescriptorFingerprint(projectId, server);
        var environmentError = ProjectMcpApprovalFingerprint.ValidateProjectEnvironment(server.Environment);
        if (environmentError is not null)
            throw new InvalidOperationException(environmentError);
        var argumentError = ProjectMcpApprovalFingerprint.ValidateArguments(server.Arguments);
        if (argumentError is not null)
            throw new InvalidOperationException(argumentError);

        if (string.Equals(server.Transport, "streamable-http", StringComparison.OrdinalIgnoreCase))
        {
            if (!Uri.TryCreate(server.Endpoint, UriKind.Absolute, out var endpoint)
                || endpoint.Scheme is not ("https" or "http")
                || (endpoint.Scheme == "http" && !endpoint.IsLoopback)
                || !string.IsNullOrEmpty(endpoint.UserInfo)
                || !string.IsNullOrEmpty(endpoint.Query)
                || !string.IsNullOrEmpty(endpoint.Fragment))
                throw new InvalidOperationException(
                    "Remote MCP endpoints must use HTTPS (or loopback HTTP) without user-info, query strings, or fragments. Put credentials in approved HTTP headers.");

            return Build(descriptor, null, null, null);
        }

        if (string.IsNullOrWhiteSpace(server.Command))
            throw new InvalidOperationException("The MCP executable command is missing.");

        var requestedExecutableName = Path.GetFileName(server.Command.Trim().Trim('"'));
        var requestedCommandName = Path.GetFileNameWithoutExtension(requestedExecutableName);
        var executable = ResolveExecutable(server.Command, workingDirectory);
        var executableName = Path.GetFileName(executable);
        var isInterpreter = IsInterpreterName(requestedExecutableName) || IsInterpreterName(executableName);
        if (IsUnpinnedLauncher(requestedExecutableName, server.Arguments ?? []))
            throw new InvalidOperationException(
                $"Launcher '{executableName}' requires a pinned package version (for example package@1.2.3) before this MCP server can receive a persistent local approval.");

        if (string.Equals(requestedCommandName, "corepack", StringComparison.OrdinalIgnoreCase)
            && !HasPinnedCorepackPackageManager(workingDirectory))
            throw new InvalidOperationException(
                "Corepack MCP launches require an exact packageManager version in the project's package.json (for example pnpm@9.0.0) before persistent approval.");

        var working = ResolvePhysicalDirectoryPath(workingDirectory);
        if (string.Equals(requestedCommandName, "deno", StringComparison.OrdinalIgnoreCase)
            && (server.Arguments ?? []).Any(argument =>
                Uri.TryCreate(argument, UriKind.Absolute, out var remote)
                && remote.Scheme is "http" or "https"))
            throw new InvalidOperationException(
                "Deno MCP servers must use a local, reviewed entrypoint. Remote script URLs cannot receive persistent approval.");
        if (!Directory.Exists(working))
            throw new InvalidOperationException("The MCP working directory does not exist.");
        var codeFiles = Array.Empty<string>();
        if (isInterpreter)
        {
            codeFiles = FindCodeFiles(requestedExecutableName, server.Arguments ?? [], working)
                .Concat(FindCodeFiles(executableName, server.Arguments ?? [], working))
                .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                .Select(ResolvePhysicalFilePath)
                .OrderBy(file => file, StringComparer.Ordinal)
                .ToArray();
        }
        foreach (var codeFilePath in codeFiles)
        {
            if (!IsWithinDirectory(codeFilePath, working))
                throw new InvalidOperationException("MCP script and loader entrypoints must remain inside the authorized project root or task worktree.");
        }
        var codeFile = codeFiles.FirstOrDefault();
        var codeFileRelativePath = codeFile is null ? null : NormalizeRelativePath(working, codeFile);
        var codeHash = codeFiles.Length == 0
            ? null
            : HashFileSet(codeFiles, working);

        // A non-interpreter executable is itself the code being approved. For language
        // interpreters, pin every file argument that resolves to executable code.
        if (codeFiles.Length == 0 && !isInterpreter)
            codeHash = HashFile(executable);

        var dependencyFiles = FindProjectDependencyFiles(working, codeFiles);
        for (var index = 0; index < dependencyFiles.Length; index++)
        {
            dependencyFiles[index] = ResolvePhysicalFilePath(dependencyFiles[index]);
            if (!IsWithinDirectory(dependencyFiles[index], working))
                throw new InvalidOperationException("MCP dependency manifests and lock files must remain inside the authorized project root or task worktree.");
        }
        if (isInterpreter
            && (server.Arguments ?? []).Any(argument => argument == "-m")
            && dependencyFiles.Length == 0)
            throw new InvalidOperationException("Interpreter module launches require a project dependency manifest or lock file before persistent approval.");

        var executableExtension = Path.GetExtension(executable);
        var usesWindowsCommandProcessor = OperatingSystem.IsWindows()
            && (executableExtension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                || executableExtension.Equals(".bat", StringComparison.OrdinalIgnoreCase));
        var launcherHost = usesWindowsCommandProcessor
            ? ResolveExecutable(Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe", working)
            : null;
        var dependencyHashes = dependencyFiles
            .Select(path => NormalizeRelativePath(working, path) + "\0" + HashFile(path))
            .ToArray();
        var identityText = string.Join("\n",
            descriptor,
            Path.GetFullPath(executable),
            codeFileRelativePath ?? string.Empty,
            codeHash ?? string.Empty,
            string.Join("\n", dependencyHashes),
            launcherHost ?? string.Empty);
        var runtimeFingerprint = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(identityText))).ToLowerInvariant();

        return new ProjectMcpRuntimeIdentity(descriptor, runtimeFingerprint,
            Path.GetFullPath(executable), codeFileRelativePath, codeHash, launcherHost);
    }

    public static string ResolveExecutable(string command, string workingDirectory)
    {
        var trimmed = command.Trim().Trim('"');
        if (trimmed.Length == 0 || trimmed.Any(char.IsControl))
            throw new InvalidOperationException("The MCP executable path is invalid.");

        if (Path.IsPathRooted(trimmed)
            || trimmed.Contains(Path.DirectorySeparatorChar)
            || trimmed.Contains(Path.AltDirectorySeparatorChar))
        {
            var candidate = Path.GetFullPath(trimmed, workingDirectory);
            if (File.Exists(candidate))
                return ResolvePhysicalFilePath(candidate);
            if (OperatingSystem.IsWindows() && Path.GetExtension(candidate).Length == 0)
            {
                var withExtension = FindWithExtensions(candidate, Environment.GetEnvironmentVariable("PATHEXT"));
                if (withExtension is not null)
                    return ResolvePhysicalFilePath(withExtension);
            }
            throw new FileNotFoundException($"MCP executable '{Path.GetFileName(trimmed)}' was not found.");
        }

        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var directories = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var directory in directories)
        {
            var candidate = Path.GetFullPath(Path.Combine(directory, trimmed));
            if (File.Exists(candidate))
                return ResolvePhysicalFilePath(candidate);
            if (OperatingSystem.IsWindows())
            {
                var withExtension = FindWithExtensions(candidate, Environment.GetEnvironmentVariable("PATHEXT"));
                if (withExtension is not null)
                    return ResolvePhysicalFilePath(withExtension);
            }
        }

        throw new FileNotFoundException($"MCP executable '{Path.GetFileName(trimmed)}' was not found on the workstation PATH.");
    }

    internal static bool IsInterpreterName(string executableName)
    {
        var fileName = Path.GetFileName(executableName);
        return InterpreterNames.Contains(fileName) || VersionedInterpreterName.IsMatch(fileName);
    }

    internal static bool IsUnpinnedLauncher(string executableName, IReadOnlyList<string> arguments)
    {
        var name = Path.GetFileNameWithoutExtension(executableName);
        if (string.Equals(name, "npx", StringComparison.OrdinalIgnoreCase)
            || string.Equals(name, "bunx", StringComparison.OrdinalIgnoreCase))
            return !NpmPinnedPackage.IsMatch(string.Join(" ", arguments));

        if (string.Equals(name, "bun", StringComparison.OrdinalIgnoreCase)
            && arguments.Count > 0
            && string.Equals(arguments[0], "x", StringComparison.OrdinalIgnoreCase))
            return !NpmPinnedPackage.IsMatch(string.Join(" ", arguments.Skip(1)));

        if (string.Equals(name, "npm", StringComparison.OrdinalIgnoreCase)
            && arguments.Count > 0
            && string.Equals(arguments[0], "exec", StringComparison.OrdinalIgnoreCase))
            return !NpmPinnedPackage.IsMatch(string.Join(" ", arguments));

        if (string.Equals(name, "pnpm", StringComparison.OrdinalIgnoreCase)
            && arguments.Count > 0
            && string.Equals(arguments[0], "dlx", StringComparison.OrdinalIgnoreCase))
            return !NpmPinnedPackage.IsMatch(string.Join(" ", arguments));

        if (string.Equals(name, "yarn", StringComparison.OrdinalIgnoreCase)
            && arguments.Count > 0
            && string.Equals(arguments[0], "dlx", StringComparison.OrdinalIgnoreCase))
            return !NpmPinnedPackage.IsMatch(string.Join(" ", arguments));

        if (string.Equals(name, "uvx", StringComparison.OrdinalIgnoreCase))
            return !UvPinnedPackage.IsMatch(string.Join(" ", arguments));

        if (string.Equals(name, "pipx", StringComparison.OrdinalIgnoreCase)
            && arguments.Count > 0
            && string.Equals(arguments[0], "run", StringComparison.OrdinalIgnoreCase))
            return !PipxPinnedPackage.IsMatch(string.Join(" ", arguments));

        if (string.Equals(name, "uv", StringComparison.OrdinalIgnoreCase)
            && arguments.Count >= 2
            && string.Equals(arguments[0], "tool", StringComparison.OrdinalIgnoreCase)
            && string.Equals(arguments[1], "run", StringComparison.OrdinalIgnoreCase))
            return !UvPinnedPackage.IsMatch(string.Join(" ", arguments));

        if (string.Equals(name, "corepack", StringComparison.OrdinalIgnoreCase)
            && arguments.Count > 0)
        {
            var commandIndex = Array.FindIndex(arguments.ToArray(),
                argument => argument is "pnpm" or "yarn" or "npm" or "bun");
            if (commandIndex >= 0)
                return IsUnpinnedLauncher(arguments[commandIndex], arguments.Skip(commandIndex + 1).ToArray());
        }

        return false;
    }

    internal static IReadOnlyList<string> FindCodeFiles(
        string executableName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        if (!IsInterpreterName(executableName))
            return [];

        var files = new HashSet<string>(
            OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var argument in arguments)
        {
            if (string.IsNullOrWhiteSpace(argument))
                continue;

            // Support loader flags in both "--loader path.js" and "--loader=path.js" forms.
            var value = argument;
            if (value.StartsWith("--", StringComparison.Ordinal))
            {
                var separator = value.IndexOf('=');
                if (separator > 2)
                    value = value[(separator + 1)..];
            }
            if (value.StartsWith("-", StringComparison.Ordinal))
                continue;

            // Java and other runtimes may pass several executable files in a classpath.
            foreach (var item in value.Split(
                Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var candidate = ResolvePhysicalFilePath(Path.GetFullPath(item, workingDirectory));
                if (File.Exists(candidate))
                    files.Add(candidate);
            }
        }

        return files.OrderBy(file => file, StringComparer.Ordinal).ToArray();
    }

    private static bool HasPinnedCorepackPackageManager(string workingDirectory)
    {
        var path = Path.Combine(workingDirectory, "package.json");
        if (!File.Exists(path))
            return false;
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            if (!document.RootElement.TryGetProperty("packageManager", out var packageManager)
                || packageManager.ValueKind != System.Text.Json.JsonValueKind.String
                || packageManager.GetString() is not { } value)
                return false;
            return Regex.IsMatch(value,
                @"^(?:npm|pnpm|yarn|bun)@v?\d+\.\d+\.\d+(?:\+\S+)?$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static string[] FindProjectDependencyFiles(
        string workingDirectory,
        IReadOnlyList<string> codeFiles)
    {
        var names = new[]
        {
            // JavaScript / TypeScript manifests and lock files.
            "package.json", "package-lock.json", "npm-shrinkwrap.json", "pnpm-lock.yaml",
            "pnpm-workspace.yaml", "yarn.lock", "bun.lock", "bun.lockb",
            "deno.json", "deno.jsonc", "deno.lock",
            // Python manifests and lock files.
            "pyproject.toml", "requirements.txt", "requirements.lock", "Pipfile", "Pipfile.lock",
            "uv.lock", "poetry.lock", "setup.cfg",
            // .NET manifests and lock files.
            "packages.lock.json", "Directory.Build.props", "Directory.Packages.props",
            // Go, Rust, Ruby, and JVM manifests and lock files.
            "go.mod", "go.sum", "Cargo.toml", "Cargo.lock", "Gemfile", "Gemfile.lock",
            "pom.xml", "build.gradle", "build.gradle.kts", "gradle.lockfile", "gradle.properties"
        };

        var directoryComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;
        var directories = new HashSet<string>(directoryComparer) { workingDirectory };
        foreach (var codeFile in codeFiles)
        {
            var directory = Path.GetDirectoryName(codeFile);
            while (!string.IsNullOrWhiteSpace(directory))
            {
                var physicalDirectory = ResolvePhysicalDirectoryPath(directory);
                if (!IsWithinDirectory(physicalDirectory, workingDirectory))
                    break;

                directories.Add(physicalDirectory);
                if (string.Equals(
                    Path.TrimEndingDirectorySeparator(physicalDirectory),
                    Path.TrimEndingDirectorySeparator(workingDirectory),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                    break;

                directory = Directory.GetParent(directory)?.FullName;
            }
        }

        return directories
            .SelectMany(directory => names.Select(name => Path.Combine(directory, name)))
            .Where(File.Exists)
            .Select(Path.GetFullPath)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
    }

    private static string? FindWithExtensions(string pathWithoutExtension, string? pathExt)
    {
        var extensions = string.IsNullOrWhiteSpace(pathExt)
            ? new[] { ".EXE", ".CMD", ".BAT", ".COM" }
            : pathExt.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var extension in extensions)
        {
            var candidate = pathWithoutExtension + extension;
            if (File.Exists(candidate))
                return ResolvePhysicalFilePath(candidate);
        }
        return null;
    }

    internal static string ResolvePhysicalDirectoryPath(string path)
    {
        var full = Path.GetFullPath(path);
        return ResolvePhysicalPathComponents(full);
    }

    private static string ResolvePhysicalFilePath(string path)
    {
        var full = Path.GetFullPath(path);
        return ResolvePhysicalPathComponents(full);
    }

    // Resolve every existing path component, not only the final file/directory. A path such
    // as <worktree>/linked-parent/server.js must resolve outside the worktree when the parent
    // directory is a symlink; otherwise lexical prefix checks can be bypassed.
    private static string ResolvePhysicalPathComponents(string fullPath)
    {
        var root = Path.GetPathRoot(fullPath);
        if (string.IsNullOrEmpty(root))
            return fullPath;

        var current = root;
        var remainder = fullPath[root.Length..];
        var components = remainder.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (var component in components)
        {
            var candidate = Path.Combine(current, component);
            if (Directory.Exists(candidate))
            {
                var target = new DirectoryInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
                current = target is null
                    ? Path.GetFullPath(candidate)
                    : ResolvePhysicalPathComponents(Path.GetFullPath(target.FullName));
            }
            else if (File.Exists(candidate))
            {
                var target = new FileInfo(candidate).ResolveLinkTarget(returnFinalTarget: true);
                current = target is null
                    ? Path.GetFullPath(candidate)
                    : ResolvePhysicalPathComponents(Path.GetFullPath(target.FullName));
            }
            else
            {
                current = candidate;
            }
        }

        return Path.GetFullPath(current);
    }

    private static bool IsWithinDirectory(string candidate, string root)
    {
        var fullCandidate = Path.TrimEndingDirectorySeparator(
            File.Exists(candidate) ? ResolvePhysicalFilePath(candidate) : ResolvePhysicalDirectoryPath(candidate));
        var fullRoot = Path.TrimEndingDirectorySeparator(ResolvePhysicalDirectoryPath(root));
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        return string.Equals(fullCandidate, fullRoot, comparison)
            || fullCandidate.StartsWith(fullRoot + Path.DirectorySeparatorChar, comparison);
    }

    private static string HashFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    private static string HashFileSet(IEnumerable<string> paths, string workingDirectory)
    {
        var entries = paths
            .Select(path => NormalizeRelativePath(workingDirectory, path) + "\0" + HashFile(path))
            .OrderBy(entry => entry, StringComparer.Ordinal);
        var material = string.Join("\n", entries);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(material))).ToLowerInvariant();
    }

    private static string NormalizeRelativePath(string workingDirectory, string filePath) =>
        Path.GetRelativePath(workingDirectory, filePath)
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');

    private static ProjectMcpRuntimeIdentity Build(
        string descriptorFingerprint, string? executablePath, string? codeFilePath, string? codeSha256)
    {
        var identity = string.Join("\n", descriptorFingerprint,
            executablePath ?? string.Empty, codeFilePath ?? string.Empty, codeSha256 ?? string.Empty);
        return new ProjectMcpRuntimeIdentity(descriptorFingerprint,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant(),
            executablePath, codeFilePath, codeSha256);
    }
}
