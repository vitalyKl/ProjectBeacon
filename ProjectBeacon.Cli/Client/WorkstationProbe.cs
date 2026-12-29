namespace ProjectBeacon.Cli.Client;

using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using ProjectBeacon.Domain.Common;
/// <summary>
/// Builds heartbeat probeJson: tool paths, clientVersion from the assembly informational version, plus optional model runtime status, host load, active agent-runtime status, and runtime metrics.
/// </summary>
public static class WorkstationProbe
{
    public static string ProbeJson(
        object? modelRuntimeStatus = null,
        object? hostLoad = null,
        object? agentRuntimeStatus = null,
        object? runtimeMetrics = null)
    {
        var gitPath = Which("git");
        var probe = new Dictionary<string, object?>
        {
            ["git"] = gitPath,
            ["llamaServer"] = Which("llama-server") ?? Which("llama-server.exe"),
            ["node"] = Which("node"),
            ["docker"] = Which("docker"),
            ["dotnet"] = Which("dotnet"),
            ["os"] = Environment.OSVersion.ToString(),
            ["machine"] = Environment.MachineName,
            ["capabilities"] = AdvertisedCapabilities(gitPath),
            ["clientVersion"] = typeof(WorkstationProbe).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
                ?? typeof(WorkstationProbe).Assembly.GetName().Version?.ToString()
                ?? "0"
        };
        if (modelRuntimeStatus is not null)
            probe["llamaSwapStatus"] = modelRuntimeStatus;
        if (hostLoad is not null)
            probe["hostLoad"] = hostLoad;
        if (agentRuntimeStatus is not null)
            probe["agentRuntime"] = agentRuntimeStatus;
        if (runtimeMetrics is not null)
            probe["runtimeMetrics"] = runtimeMetrics;
        return JsonSerializer.Serialize(probe);
    }

    internal static string[] AdvertisedCapabilities(string? gitPath)
    {
        // Stop acknowledgement is a daemon protocol capability, independent of Git availability.
        // Old clients do not advertise it and therefore never receive the new control enum.
        var capabilities = new List<string>
        {
            WorkstationCapabilities.PipelineStopAckV1
        };
        if (gitPath is null)
            return capabilities.ToArray();

        capabilities.Add(WorkstationCapabilities.GitSyncV1);
        capabilities.Add(WorkstationCapabilities.AutoSyncV1);
        var (settings, error) = WorkstationSettings.TryRead();
        if (error is null && WorkstationWorkspaceMode.UsesTaskBranches(settings.WorkspaceMode))
        {
            try
            {
                var info = new ProcessStartInfo
                {
                    FileName = gitPath,
                    WorkingDirectory = Environment.CurrentDirectory,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                info.ArgumentList.Add("--version");
                var (exitCode, stdout, _, timedOut) = ProcessRunner.RunAsync(
                    info, TimeSpan.FromSeconds(5), CancellationToken.None).GetAwaiter().GetResult();
                if (exitCode == 0 && !timedOut && AgentTaskWorktree.SupportsBranchWorkflow(stdout))
                {
                    capabilities.Add(WorkstationCapabilities.GitLandV1);
                    capabilities.Add(WorkstationCapabilities.GitLandIntegrationV1);
                    if (Which("gh") is not null)
                    {
                        capabilities.Add(WorkstationCapabilities.RemoteLandingReconcileV1);
                        capabilities.Add(WorkstationCapabilities.ReleasePrepareV1);
                        capabilities.Add(WorkstationCapabilities.ReleasePublishV1);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                // Missing or unresponsive Git means the daemon must not receive GitLand commands.
            }
        }
        return capabilities.ToArray();
    }

    public static string? Which(string name, string? path = null)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = OperatingSystem.IsWindows() ? "where" : "which",
                Arguments = name,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            if (path is not null)
                psi.Environment["PATH"] = path;
            var (code, stdout, _, timedOut) = ProcessRunner.RunAsync(psi, TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            if (timedOut || code != 0)
                return null;
            var lines = stdout
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .ToList();
            if (lines.Count == 0)
                return null;
            if (!OperatingSystem.IsWindows())
                return lines[0];
            // `where` lists an extensionless POSIX shim before its .cmd twin in the same
            // directory (npm packages); Process.Start can only launch .exe/.cmd/.bat.
            return lines
                .Select((line, index) => (line, index, rank: LaunchRank(line)))
                .OrderBy(x => x.rank)
                .ThenBy(x => x.index)
                .First()
                .line;
        }
        catch
        {
            return null;
        }
    }

    private static int LaunchRank(string file)
    {
        var ext = Path.GetExtension(file).ToLowerInvariant();
        if (ext is ".exe")
            return 0;
        if (ext is ".cmd" or ".bat")
            return 1;
        return 2;
    }
}
