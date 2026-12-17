namespace ProjectBeacon.Domain.Enums;

/// <summary>
/// What a readiness diagnostic run targets. Readiness is a separate opt-in, non-blocking
/// diagnostic (notifications/readiness contract 2026-12-16 §6, §10.6, §9 step 5); it never
/// gates task creation, editing or chat.
/// </summary>
public enum ReadinessTargetKind
{
    /// <summary>A user-owned model provider connection.</summary>
    AgentProviderConnection = 0,

    /// <summary>The project's shared MCP server configuration.</summary>
    ProjectMcp = 1,
}

/// <summary>
/// The suggested readiness states from contract §6. <see cref="Ready"/> claims live reachability
/// only when it comes from the outbound probe executed on the credential-owning device (§10.6.1);
/// the server never claims reachability on its own.
/// </summary>
public enum ReadinessStatus
{
    NotConfigured = 0,
    NotTested = 1,
    Checking = 2,
    Ready = 3,
    Degraded = 4,
    Failed = 5,
    BlockedByPolicy = 6,
    Unavailable = 7,
    Stale = 8,
}

/// <summary>
/// Sanitized reason codes. Only these codes and the status enum are persisted; provider
/// response bodies, prompts, secrets and raw exception messages are never stored (§10.6).
/// </summary>
public enum ReadinessReason
{
    None = 0,
    ConfigIncomplete = 1,
    CredentialMissing = 2,
    MasterSwitchOff = 3,
    NoEnabledServer = 4,
    NoApprovedServer = 5,
    ConsentRequired = 6,
    RateLimited = 7,
    TargetNotFound = 8,

    /// <summary>No attached workstation has reported the master-switch fact yet; the policy
    /// state is unknown, which is not the same as the switch being off.</summary>
    WorkstationNotReported = 9,

    /// <summary>The credential owner's device probed the provider and the provider rejected
    /// the stored credential (HTTP 401/403). Sanitized: no response body is stored.</summary>
    CredentialRejected = 10,

    /// <summary>The credential owner's device could not reach the provider endpoint (network
    /// error, timeout or HTTP 5xx). Sanitized: no response body is stored.</summary>
    ProviderUnreachable = 11,
}