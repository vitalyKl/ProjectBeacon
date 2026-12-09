namespace ProjectBeacon.Cli.Client;

using System.Diagnostics;
using System.Text.Json;
using ProjectBeacon.Application.Common;
/// <summary>
/// InitProject prepares a project-local Git setup and ignore rules. Agent transcripts and provider configuration stay outside the repository.
/// </summary>
public static class WorkstationSetup
{
    public static Result<string> InitProject(string root, string payloadJson)
    {
        if (string.IsNullOrWhiteSpace(root))
            return Result.Failure<string>("missing root");

        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
        var payloadRoot = doc.RootElement;
        var path = payloadRoot.TryGetProperty("path", out var p) ? p.GetString() : null;
        var resolved = WorkspacePath.ResolveInRoot(root, path, relativeOnly: true);
        if (!resolved.Success)
            return Result.Failure<string>(resolved.Error ?? "path is not inside root.");

        var full = resolved.Value!;
        Directory.CreateDirectory(full);

        if (payloadRoot.TryGetProperty("createGit", out var gitEl) && gitEl.ValueKind == JsonValueKind.True
            && !Directory.Exists(Path.Combine(full, ".git")))
        {
            Run("git", "init", full);
        }

        var gitignore = Path.Combine(full, ".gitignore");
        MergeGitignore(gitignore);

        return Result.Ok(JsonSerializer.Serialize(new { path = full, gitignore }));
    }

    public static string SaveWorkstation(string payloadJson, string? settingsPath = null)
    {
        var (settings, _) = WorkstationSettings.TryRead(settingsPath);
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
        var root = doc.RootElement;
        if (root.TryGetProperty("modelsRoot", out var models) && models.ValueKind == JsonValueKind.String)
            settings.ModelsRoot = models.GetString();
        if (root.TryGetProperty("llamaCppBin", out var llama) && llama.ValueKind == JsonValueKind.String)
            settings.LlamaCppBin = llama.GetString();
        if (root.TryGetProperty("llamaSwapBin", out var swap) && swap.ValueKind == JsonValueKind.String)
            settings.LlamaSwapBin = swap.GetString();
        if (root.TryGetProperty("llamaSwapPort", out var port) && port.TryGetInt32(out var p) && p > 0)
            settings.LlamaSwapPort = p;
        if (root.TryGetProperty("agentRuntime", out var agentRuntime) && agentRuntime.ValueKind == JsonValueKind.String)
            settings.AgentRuntime = WorkstationSettings.NormalizeAgentRuntime(agentRuntime.GetString());
        if (root.TryGetProperty("workspaceMode", out var workspaceMode))
        {
            if (workspaceMode.ValueKind != JsonValueKind.String)
                throw new InvalidOperationException("workspaceMode must be Branch or Snapshot.");
            var requestedMode = workspaceMode.GetString()?.Trim();
            if (string.Equals(requestedMode, "Branch", StringComparison.OrdinalIgnoreCase))
                settings.WorkspaceMode = "Branch";
            else if (string.Equals(requestedMode, "Snapshot", StringComparison.OrdinalIgnoreCase))
                settings.WorkspaceMode = "Snapshot";
            else
                throw new InvalidOperationException("workspaceMode must be Branch or Snapshot.");
            settings.WorkspaceModeConfigured = true;
        }
        if (root.TryGetProperty("worktreeRoot", out var worktreeRoot))
        {
            if (worktreeRoot.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                throw new InvalidOperationException("worktreeRoot must be an absolute path or empty.");
            var requestedRoot = worktreeRoot.ValueKind == JsonValueKind.String
                ? worktreeRoot.GetString()?.Trim()
                : null;
            if (string.IsNullOrWhiteSpace(requestedRoot))
            {
                settings.WorktreeRoot = null;
            }
            else
            {
                if (!Path.IsPathFullyQualified(requestedRoot))
                    throw new InvalidOperationException("Task worktree root must be an absolute path.");
                settings.WorktreeRoot = Path.GetFullPath(requestedRoot);
            }
        }
        if (root.TryGetProperty("taskWorktreeRetentionDays", out var retentionDays))
        {
            if (!retentionDays.TryGetInt32(out var days))
                throw new InvalidOperationException("taskWorktreeRetentionDays must be an integer.");
            settings.TaskWorktreeRetentionDays = Math.Clamp(days, 0, 3650);
        }
        if (root.TryGetProperty("useOwnSwapper", out var own) &&
            (own.ValueKind == JsonValueKind.True || own.ValueKind == JsonValueKind.False))
            settings.UseOwnSwapper = own.GetBoolean();
        if (root.TryGetProperty("commandPolicy", out var commandPolicy) && commandPolicy.ValueKind == JsonValueKind.String)
            settings.CommandPolicy = AgentHarness.CommandExecutionPolicy.NormalizeMode(commandPolicy.GetString());
        if (root.TryGetProperty("allowProjectMcpServers", out var allowProjectMcp)
            && allowProjectMcp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            settings.AllowProjectMcpServers = allowProjectMcp.GetBoolean();
        if (root.TryGetProperty("concurrentPortBase", out var cport) && cport.TryGetInt32(out var cp) && cp > 0)
            settings.ConcurrentPortBase = cp;
        if (root.TryGetProperty("pipelineTurnTimeoutMinutes", out var pipelineMax) && pipelineMax.TryGetInt32(out var maxMinutes))
            settings.PipelineTurnTimeoutMinutes = Math.Clamp(maxMinutes, 15, 60);
        if (root.TryGetProperty("pipelineIdleTimeoutMinutes", out var pipelineIdle) && pipelineIdle.TryGetInt32(out var idleMinutes))
            settings.PipelineIdleTimeoutMinutes = Math.Clamp(idleMinutes, 1, 30);
        if (root.TryGetProperty("contextResponseReserveTokens", out var responseReserve) && responseReserve.TryGetInt32(out var reserveTokens))
            settings.ContextResponseReserveTokens = Math.Clamp(reserveTokens, 0, 1_000_000);
        if (root.TryGetProperty("agentDataDir", out var data) && data.ValueKind == JsonValueKind.String)
            settings.AgentDataDir = data.GetString();
        else if (root.TryGetProperty("opencodeDataDir", out var legacyData) && legacyData.ValueKind == JsonValueKind.String)
            settings.AgentDataDir = legacyData.GetString();
        if (root.TryGetProperty("projectsRoot", out var projects) && projects.ValueKind == JsonValueKind.String)
            settings.ProjectsRoot = projects.GetString();
        settings.Save(settingsPath);
        return JsonSerializer.Serialize(settings, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    public static string Install(string payloadJson)
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson);
        var id = doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(id))
            throw new InvalidOperationException("id is required.");

        var wingetId = id.Trim().ToLowerInvariant() switch
        {
            "git" => "Git.Git",
            "node" => "OpenJS.NodeJS.LTS",
            "docker" => "Docker.DockerDesktop",
            _ => null
        };
        if (wingetId is null)
            throw new InvalidOperationException($"Install of '{id}' is not in the allowlist. Install it on the machine, then re-run probe.");

        var winget = WorkstationProbe.Which("winget");
        if (winget is null)
            throw new InvalidOperationException("winget is not available.");

        var (code, output) = RunCaptured(winget, $"install -e --id {wingetId} --accept-package-agreements --accept-source-agreements");
        if (code != 0)
            throw new InvalidOperationException(output);
        return JsonSerializer.Serialize(new { id, wingetId, output });
    }

    public static void MergeGitignore(string path)
    {
        var required = new[]
        {
            ".env",
            "*.gguf"
        };
        var existing = File.Exists(path)
            ? File.ReadAllLines(path).Select(l => l.TrimEnd()).ToList()
            : [];
        var set = new HashSet<string>(existing, StringComparer.Ordinal);
        foreach (var line in required)
        {
            if (!set.Contains(line))
                existing.Add(line);
        }
        File.WriteAllLines(path, existing);
    }

    private static void Run(string file, string args, string cwd)
    {
        var psi = new ProcessStartInfo
        {
            FileName = file,
            Arguments = args,
            WorkingDirectory = cwd,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var (code, _, _, timedOut) = ProcessRunner.RunAsync(psi, TimeSpan.FromSeconds(120)).GetAwaiter().GetResult();
        if (timedOut)
            throw new InvalidOperationException($"{file} {args} timed out");
        if (code != 0)
            throw new InvalidOperationException($"{file} {args} exited {code}");
    }

    private static (int Code, string Output) RunCaptured(string file, string args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = file,
            Arguments = args,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        var (code, stdout, stderr, timedOut) = ProcessRunner.RunAsync(psi, TimeSpan.FromSeconds(120)).GetAwaiter().GetResult();
        if (timedOut)
            return (-1, "timed out");
        var output = (stdout + stderr).Trim();
        return (code, output);
    }
}
