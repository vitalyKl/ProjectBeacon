namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Diagnostics;
using ProjectBeacon.Cli.Client;

internal static class RemoteGitRunner
{
    private static readonly string[] GitHubCliEnvironmentNames =
    [
        "PATH", "SystemRoot", "WINDIR", "COMSPEC",
        "HOME", "USERPROFILE", "HOMEDRIVE", "HOMEPATH",
        "APPDATA", "LOCALAPPDATA", "XDG_CONFIG_HOME", "GH_CONFIG_DIR",
        "GH_TOKEN", "GITHUB_TOKEN", "DBUS_SESSION_BUS_ADDRESS", "XDG_RUNTIME_DIR",
        "LANG", "LC_ALL"
    ];

    internal static async Task<(int ExitCode, string StdOut, string StdErr, bool TimedOut)> RunGitHubCliAsync(
        string ghPath,
        string workingDirectory,
        CancellationToken ct,
        params string[] arguments)
    {
        var info = new ProcessStartInfo
        {
            FileName = ghPath,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var safePath = NativeCommandRunner.BuildSafePath(
            Environment.GetEnvironmentVariable("PATH"), workingDirectory);
        var inherited = BuildGitHubCliEnvironment(Environment.GetEnvironmentVariable);
        info.Environment.Clear();
        foreach (var pair in inherited)
        {
            if (!string.Equals(pair.Key, "PATH", StringComparison.OrdinalIgnoreCase))
                info.Environment[pair.Key] = pair.Value;
        }
        info.Environment["PATH"] = safePath;
        if (OperatingSystem.IsWindows())
        {
            var trustedCmd = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
            info.Environment["COMSPEC"] = trustedCmd;
        }
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);
        return await ProcessRunner.RunAsync(info, TimeSpan.FromSeconds(90), ct);
    }

    internal static IReadOnlyDictionary<string, string> BuildGitHubCliEnvironment(
        Func<string, string?> lookup)
    {
        ArgumentNullException.ThrowIfNull(lookup);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var environment = new Dictionary<string, string>(comparer);
        foreach (var pair in ClientConfiguration.CaptureAllowedEnvironment(GitHubCliEnvironmentNames, lookup))
            environment[pair.Key] = pair.Value;
        environment["GH_PROMPT_DISABLED"] = "1";
        environment["GH_PAGER"] = "cat";
        environment["PAGER"] = "cat";
        environment["GIT_TERMINAL_PROMPT"] = "0";
        environment["GH_NO_UPDATE_NOTIFIER"] = "1";
        return environment;
    }

    private static IReadOnlyDictionary<string, string>? BuildHostGitHubCredentialEnvironment()
    {
        var isWindows = OperatingSystem.IsWindows();
        var homeDirectory = isWindows
            ? Environment.GetEnvironmentVariable("USERPROFILE")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Environment.GetEnvironmentVariable("HOME")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return BuildGitHubCredentialEnvironment(
            Environment.GetEnvironmentVariable("GH_CONFIG_DIR"),
            Environment.GetEnvironmentVariable("XDG_CONFIG_HOME"),
            Environment.GetEnvironmentVariable("APPDATA"),
            homeDirectory,
            Environment.GetEnvironmentVariable("GH_TOKEN"),
            Environment.GetEnvironmentVariable("GITHUB_TOKEN"),
            Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS"),
            Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR"),
            isWindows);
    }

    private static IReadOnlyDictionary<string, string>? BuildHostSshAgentEnvironment()
    {
        var isWindows = OperatingSystem.IsWindows();
        var socket = ResolveSshAgentSocket(
            Environment.GetEnvironmentVariable("SSH_AUTH_SOCK"),
            isWindows);
        var environment = BuildSshAgentEnvironment(
                socket,
                Environment.GetEnvironmentVariable("SSH_AGENT_PID"))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var homeDirectory = isWindows
            ? Environment.GetEnvironmentVariable("USERPROFILE")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : Environment.GetEnvironmentVariable("HOME")
                ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var knownHostsPath = ResolveHostKnownHostsPath(homeDirectory);
        environment["GIT_SSH_COMMAND"] = BuildSshCommand(knownHostsPath, isWindows);
        return environment.Count > 0 ? environment : null;
    }

    internal static string? ResolveSshAgentSocket(string? sshAgentSocket, bool isWindows)
        => !string.IsNullOrWhiteSpace(sshAgentSocket)
            ? sshAgentSocket
            : isWindows ? @"\\.\pipe\openssh-ssh-agent" : null;

    internal static string? ResolveHostKnownHostsPath(string? homeDirectory)
        => string.IsNullOrWhiteSpace(homeDirectory)
            ? null
            : Path.Combine(homeDirectory, ".ssh", "known_hosts");

    internal static string BuildSshCommand(string? knownHostsPath, bool isWindows)
    {
        const string baseCommand = "ssh -o BatchMode=yes -o StrictHostKeyChecking=yes -o UpdateHostKeys=no";
        if (string.IsNullOrWhiteSpace(knownHostsPath))
            return baseCommand;

        var normalizedPath = isWindows ? knownHostsPath.Replace('\\', '/') : knownHostsPath;
        var quotedPath = "'" + normalizedPath.Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";
        return baseCommand + " -o UserKnownHostsFile=" + quotedPath;
    }

    internal static bool HasHostSshAgent()
        => ResolveSshAgentSocket(
            Environment.GetEnvironmentVariable("SSH_AUTH_SOCK"),
            OperatingSystem.IsWindows()) is not null;

    private static IReadOnlyDictionary<string, string>? BuildGitRemoteCredentialEnvironment(string remoteUrl)
    {
        if (IsGitHubHttpsRemote(remoteUrl))
            return BuildHostGitHubCredentialEnvironment();
        if (IsSshRemote(remoteUrl))
            return BuildHostSshAgentEnvironment();
        return null;
    }

    internal static Task<(int ExitCode, string StdOut, string StdErr, bool TimedOut)> RunRemoteGitAsync(
        string directory,
        IReadOnlyCollection<string> disabledFilters,
        CancellationToken ct,
        string remoteUrl,
        params string[] arguments)
    {
        var environment = BuildGitRemoteCredentialEnvironment(remoteUrl);
        var commandArguments = new List<string>(arguments.Length + 2);
        if (IsGitHubHttpsRemote(remoteUrl) && environment is not null)
            commandArguments.AddRange(["-c", "credential.helper=!gh auth git-credential"]);
        commandArguments.AddRange(arguments);

        return environment is null
            ? AgentTaskGitOperations.Git(directory, disabledFilters, ct, [.. commandArguments])
            : AgentSessionWorktree.RunGitWithEnvironmentAsync(
                directory, ct, disabledFilters, environment, [.. commandArguments]);
    }

    internal static IReadOnlyDictionary<string, string> BuildSshAgentEnvironment(
        string? sshAgentSocket,
        string? sshAgentPid)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(sshAgentSocket))
            environment["SSH_AUTH_SOCK"] = sshAgentSocket;
        if (!string.IsNullOrWhiteSpace(sshAgentPid))
            environment["SSH_AGENT_PID"] = sshAgentPid;
        return environment;
    }

    internal static bool IsGitHubHttpsRemote(string remoteUrl)
        => TryParseGitHubRemote(remoteUrl, out _)
            && Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri)
            && uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase);

    internal static bool IsSshRemote(string remoteUrl)
    {
        if (Uri.TryCreate(remoteUrl, UriKind.Absolute, out var uri)
            && uri.Scheme.Equals("ssh", StringComparison.OrdinalIgnoreCase))
            return true;

        var value = remoteUrl.Trim();
        var colon = value.IndexOf(':');
        var separator = value.IndexOfAny(['/', '\\']);
        return colon > 0
            && (separator < 0 || colon < separator)
            && value[..colon].Contains('@');
    }

    internal static IReadOnlyDictionary<string, string>? BuildGitHubCredentialEnvironment(
        string? configuredDirectory,
        string? xdgConfigHome,
        string? appDataDirectory,
        string? homeDirectory,
        string? ghToken,
        string? githubToken,
        string? dbusSessionBusAddress,
        string? xdgRuntimeDirectory,
        bool isWindows)
    {
        var configDirectory = ResolveGitHubConfigDirectory(
            configuredDirectory, xdgConfigHome, appDataDirectory, homeDirectory, isWindows);
        if (string.IsNullOrWhiteSpace(configDirectory)
            && string.IsNullOrWhiteSpace(ghToken)
            && string.IsNullOrWhiteSpace(githubToken))
            return null;

        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["GH_PROMPT_DISABLED"] = "1"
        };
        if (!string.IsNullOrWhiteSpace(configDirectory))
            environment["GH_CONFIG_DIR"] = configDirectory;
        if (!string.IsNullOrWhiteSpace(homeDirectory))
        {
            environment["HOME"] = homeDirectory;
            if (isWindows)
                environment["USERPROFILE"] = homeDirectory;
        }
        if (!string.IsNullOrWhiteSpace(xdgConfigHome))
            environment["XDG_CONFIG_HOME"] = xdgConfigHome;
        if (isWindows && !string.IsNullOrWhiteSpace(appDataDirectory))
            environment["APPDATA"] = appDataDirectory;
        if (!string.IsNullOrWhiteSpace(ghToken))
            environment["GH_TOKEN"] = ghToken;
        if (!string.IsNullOrWhiteSpace(githubToken))
            environment["GITHUB_TOKEN"] = githubToken;
        if (!string.IsNullOrWhiteSpace(dbusSessionBusAddress))
            environment["DBUS_SESSION_BUS_ADDRESS"] = dbusSessionBusAddress;
        if (!string.IsNullOrWhiteSpace(xdgRuntimeDirectory))
            environment["XDG_RUNTIME_DIR"] = xdgRuntimeDirectory;
        return environment;
    }

    internal static string? ResolveGitHubConfigDirectory(
        string? configuredDirectory,
        string? xdgConfigHome,
        string? appDataDirectory,
        string? homeDirectory,
        bool isWindows)
    {
        if (!string.IsNullOrWhiteSpace(configuredDirectory))
            return configuredDirectory;
        if (!string.IsNullOrWhiteSpace(xdgConfigHome))
            return Path.Combine(xdgConfigHome, "gh");
        if (isWindows && !string.IsNullOrWhiteSpace(appDataDirectory))
            return Path.Combine(appDataDirectory, "GitHub CLI");
        return !string.IsNullOrWhiteSpace(homeDirectory)
            ? Path.Combine(homeDirectory, ".config", "gh")
            : null;
    }

    internal static bool HasGitHubOrigin(IEnumerable<string> originUrls) =>
        originUrls.Any(url => TryParseGitHubRemote(url.Trim(), out _));

    internal static bool TryParseGitHubRemote(string remoteUrl, out string repository)
    {
        repository = string.Empty;
        if (string.IsNullOrWhiteSpace(remoteUrl) || remoteUrl.Contains('\0'))
            return false;
        var value = remoteUrl.Trim();
        string path;
        if (value.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
        {
            path = value["git@github.com:".Length..];
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out var uri))
        {
            if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
                || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                return false;
            if (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort)
                    return false;
            }
            else if (uri.Scheme.Equals("ssh", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.Equals(uri.UserInfo, "git", StringComparison.Ordinal)
                    || (uri.Port != 22 && !uri.IsDefaultPort))
                    return false;
            }
            else
            {
                return false;
            }
            path = uri.AbsolutePath.Trim('/');
        }
        else
        {
            return false;
        }

        path = path.TrimEnd('/');
        if (path.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            path = path[..^4];
        var parts = path.Split('/');
        if (parts.Length != 2 || !IsSafeGitHubPathSegment(parts[0]) || !IsSafeGitHubPathSegment(parts[1]))
            return false;
        repository = parts[0] + "/" + parts[1];
        return true;
    }

    private static bool IsSafeGitHubPathSegment(string value) =>
        value.Length is > 0 and <= 100
        && value is not ("." or "..")
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-');
}
