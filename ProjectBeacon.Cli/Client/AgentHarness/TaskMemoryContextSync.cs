namespace ProjectBeacon.Cli.Client.AgentHarness;

using System.Text.Json.Nodes;
using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client.TaskMemory;

/// <summary>
/// Best-effort Task Memory bootstrap for task-bound sessions. At the start of a turn it ensures a
/// durable contract exists from the session's original user request, so the request lives in Task
/// Memory from execution start and stays reachable via the Task Contract even after the transcript
/// is compacted. Initialization is guarded: when the contract already carries an original request
/// the turn is a no-op, so repeated turns never inflate the aggregate revision or rewrite the
/// store. Failures are logged and swallowed — Task Memory is an enhancement, and a turn must always
/// be able to proceed without it.
/// </summary>
internal static class TaskMemoryContextSync
{
    public static async Task EnsureContractAsync(
        TaskMemoryService? service,
        AgentHarnessAuthorization? authorization,
        NativeAgentSessionState session,
        Action<string>? log,
        CancellationToken ct)
    {
        if (service is null || authorization is null)
            return;
        if (!authorization.TaskId.HasValue)
            return;
        var taskId = authorization.TaskId.Value;

        var originalRequest = ReadFirstUserPrompt(session);
        if (string.IsNullOrWhiteSpace(originalRequest))
            return;

        try
        {
            var existing = await service.ReadContractAsync(authorization.ProjectId, taskId, ct);
            if (!string.IsNullOrEmpty(existing?.OriginalRequest))
                return;
            await service.EnsureContractAsync(authorization.ProjectId, taskId, originalRequest, ct);
        }
        catch (Exception ex)
        {
            log?.Invoke($"[task-memory] contract auto-init skipped for task {taskId:N}: {ex.Message}");
        }
    }

    private static string? ReadFirstUserPrompt(NativeAgentSessionState session)
    {
        lock (session.Sync)
        {
            var message = session.Messages.FirstOrDefault(item =>
                string.Equals(item["role"]?.GetValue<string>(), "user", StringComparison.OrdinalIgnoreCase));
            return message?["content"]?.GetValue<string>();
        }
    }
}