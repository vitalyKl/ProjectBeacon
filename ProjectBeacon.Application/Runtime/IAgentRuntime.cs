namespace ProjectBeacon.Application.Runtime;

/// <summary>One streamed part of an agent session. Complete means the message is final and the body is full.
/// Tool fields describe a tool call part; they are null for text parts and legacy rows.</summary>
public sealed record AgentMessagePart(
    string Role, string Kind, string Body, string? ExternalId, bool Complete = true,
    string? Tool = null, string? ToolStatus = null, string? ToolInput = null, string? ToolResult = null, int? DurationMs = null);

/// <summary>Completion state of the session's last assistant message; MessageId identifies that message.</summary>
public sealed record AgentTurnStatus(bool Ended, string? Finish, string? Error, string? MessageId = null);

/// <summary>Token, message, and cost totals read back from an agent session.</summary>
public sealed record AgentSessionUsage(
    int PromptTokens,
    int CompletionTokens,
    int AssistantMessages,
    double TotalCost,
    double GenerationSeconds = 0,
    int PeakPromptTokens = 0,
    int MaxCompletionTokens = 0);

/// <summary>Transient authorization for local MCP calls during one active workstation command.</summary>
/// <remarks>The token is memory-only and must never be copied to a transcript, log, or command payload.</remarks>
public sealed record AgentHarnessAuthorization(
    string ApiBaseUrl,
    string ApiToken,
    Guid ProjectId,
    Guid? TaskId,
    Guid CommandId,
    int Generation,
    string WorkingDirectory,
    DateTime ExpiresAt,
    Guid? SubtaskId = null,
    string? PipelineRole = null,
    IReadOnlyList<string>? AllowedMcpTools = null,
    IReadOnlyList<McpServerConfiguration>? McpServers = null,
    string? ProjectRoot = null,
    bool IsolatedWorkspace = false,
    bool CommandsEnabled = true,
    AgentGitWorkspaceAuthorization? GitWorkspace = null,
    Action<string>? RepositoryBaseSynced = null,
    bool AllowAgentGitPublish = false,
    bool AllowProjectMcpServers = false,
    IReadOnlyList<string>? McpServersWithheldSecrets = null,
    bool IsInteractiveChat = false);

/// <summary>Daemon-derived identity for the task branch workspace. Never supplied by an agent.</summary>
public sealed record AgentGitWorkspaceAuthorization(
    string RepositoryRoot,
    string WorktreeRoot,
    string BranchName,
    string? BaseBranch,
    string BaseSha);

/// <summary>Optional temperature, reasoning effort, and tool permissions sent with a prompt.</summary>
public sealed record AgentPromptControls(double? Temperature, string? ReasoningEffort, string? ToolPermissions)
{
    public int? ContextLimit { get; init; }
    public int? MaxTokens { get; init; }
    public AgentHarnessAuthorization? HarnessAuthorization { get; init; }
    /// <summary>
    /// Optional opaque EvalRun identifier used only to correlate privacy-safe benchmark metrics.
    /// It is not an authorization credential and must never influence tool permissions.
    /// </summary>
    public Guid? MetricsCorrelationId { get; init; }
    /// <summary>Returns the current chat-turn time budget in seconds; null when no chat deadline is active.</summary>
    public Func<int>? ChatTurnRemainingSecondsProvider { get; init; }
    /// <summary>
    /// Directly pauses/resumes the active chat-turn budget while a native interactive form
    /// waits for a human. Polling remains the fallback for runtimes that do not report this.
    /// </summary>
    public Action<bool>? ChatTurnUserWaitStateChanged { get; init; }
    /// <summary>Additional system-level execution context, such as the isolated worktree environment contract.</summary>
    public string? SystemPromptAddition { get; init; }
}

/// <summary>Readiness reported by a workstation-local agent runtime.</summary>
public sealed record AgentRuntimeReadiness(bool Ready, string? Error, string? WorkingDirectory, string? Warning = null);

/// <summary>A pending user question exposed by a runtime that supports interactive forms.</summary>
public sealed record AgentRuntimeForm(string Id, string Title, string Metadata, string FieldsJson);

/// <summary>Optional runtime operations beyond the minimum chat/session contract.</summary>
public interface IAgentRuntimeCapabilities
{
    bool SupportsForms { get; }
    bool SupportsAgentSwitch { get; }
    bool SupportsReasoningEffort { get; }
    bool SupportsLiveDeltas { get; }

    /// <summary>True when independent session turns may execute concurrently on this runtime.</summary>
    bool SupportsConcurrentSessions => false;

    Task<AgentRuntimeReadiness> EnsureReadyAsync(string? workingDirectory, CancellationToken ct);
    Task StreamTextAsync(string sessionId, Func<string, string, int, string, CancellationToken, Task> onDelta, CancellationToken ct);
    Task<IReadOnlyList<AgentRuntimeForm>> ListPendingFormsAsync(string sessionId, CancellationToken ct);
    Task<bool> ReplyFormAsync(string sessionId, string formId, string answerJson, CancellationToken ct);
    Task SwitchAgentAsync(string sessionId, string agent, CancellationToken ct);
    Task<int?> ReadContextLimitAsync(string? modelId, CancellationToken ct);
}

/// <summary>One bounded runtime telemetry entry (context compaction, overflow recovery) from an agent session.</summary>
public sealed record AgentHarnessTelemetryEvent(string Kind, string Message, DateTimeOffset RecordedAt);

/// <summary>
/// Optional runtime telemetry source for the daemon activity feed. Implementations serve the
/// process's in-memory events only and must never load a transcript from disk for a session
/// that is not already in memory.
/// </summary>
public interface IAgentHarnessTelemetry
{
    Task<IReadOnlyList<AgentHarnessTelemetryEvent>> ReadHarnessEventsAsync(string sessionId, CancellationToken ct);
}

/// <summary>Creates an agent session, sends a prompt, streams parts, reports turn state, aborts, and reads usage.</summary>
public interface IAgentRuntime : IAsyncDisposable
{
    Task<string> CreateSessionAsync(string title, CancellationToken ct);

    Task SendPromptAsync(string sessionId, string text, string? model, CancellationToken ct, AgentPromptControls? controls = null);

    IAsyncEnumerable<AgentMessagePart> StreamPartsAsync(string sessionId, CancellationToken ct);

    Task<AgentTurnStatus?> GetTurnStatusAsync(string sessionId, CancellationToken ct);

    Task AbortAsync(string sessionId, CancellationToken ct);

    Task<AgentSessionUsage> ReadUsageAsync(string sessionId, CancellationToken ct);
}
