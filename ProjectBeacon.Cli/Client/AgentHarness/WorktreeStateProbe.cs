namespace ProjectBeacon.Cli.Client.AgentHarness;

using ProjectBeacon.Cli.Client.TaskMemory;

/// <summary>
/// Captures the observed git state of one task worktree for Task Memory checkpoints and the
/// recovery drift check (TZ 13.5.7). The probe is best-effort: any failure (missing git,
/// non-repository worktree, timeout) is reported as null so checkpoints and recovery keep
/// working without a baseline instead of failing the tool call.
/// </summary>
internal static class WorktreeStateProbe
{
    /// <summary>Bound on status lines recorded into one snapshot so a huge worktree cannot bloat the checkpoint.</summary>
    internal const int MaxChangedFiles = 200;

    internal static async Task<WorktreeStateSnapshot?> CaptureAsync(string worktreeRoot, CancellationToken ct)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(worktreeRoot) || !Directory.Exists(worktreeRoot))
                return null;

            var head = await AgentTaskGitOperations.Git(worktreeRoot, [], ct, "rev-parse", "--verify", "HEAD");
            var headSha = AgentTaskGitOperations.Succeeded(head) ? head.StdOut.Trim() : string.Empty;

            var status = await AgentTaskGitOperations.Git(
                worktreeRoot, [], ct, "status", "--porcelain", "--untracked-files=all");
            if (!AgentTaskGitOperations.Succeeded(status))
                return new WorktreeStateSnapshot(
                    string.IsNullOrEmpty(headSha) ? null : headSha, []);

            var changedFiles = new List<string>();
            foreach (var rawLine in status.StdOut.Split('\n'))
            {
                if (changedFiles.Count >= MaxChangedFiles)
                    break;

                // Porcelain v1 layout: two status characters, a space, then the workspace-relative
                // path; rename entries carry "old -> new" and are recorded as the whole line tail.
                var line = rawLine.TrimEnd('\r');
                if (line.Length <= 3)
                    continue;

                changedFiles.Add(line[3..].Trim());
            }

            return new WorktreeStateSnapshot(
                string.IsNullOrEmpty(headSha) ? null : headSha,
                changedFiles);
        }
        catch
        {
            // The probe is an optional observation; a failing git never breaks task memory.
            return null;
        }
    }
}
