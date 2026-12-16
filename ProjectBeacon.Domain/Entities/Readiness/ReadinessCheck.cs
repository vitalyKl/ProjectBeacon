using ProjectBeacon.Domain.Common;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Domain.Entities.Readiness;

/// <summary>
/// The latest sanitized result of an opt-in readiness diagnostic run for one target
/// (contract §6, §10.6). Account-owned: <see cref="UserId"/> is the credential owner and the
/// only recipient of the row; the row stays private even when the target is the project-shared
/// MCP configuration, and it carries no tenant column so the account-owned tables stay out of
/// the tenant RLS scope (the AgentProviderConnections precedent). Only sanitized metadata lives
/// here: the status enum, a reason code, the check version, a SHA-256 configuration fingerprint
/// used to detect staleness, and the recorded opt-in consent. No secrets, provider bodies,
/// prompts or raw exceptions.
/// </summary>
public class ReadinessCheck : Entity
{
    public ReadinessCheck() { }

    public Guid UserId { get; private set; }
    public ReadinessTargetKind TargetKind { get; private set; }
    public Guid TargetId { get; private set; }
    public ReadinessStatus Status { get; private set; }
    public ReadinessReason Reason { get; private set; }
    public int CheckVersion { get; private set; }
    public string ConfigFingerprint { get; private set; } = string.Empty;
    public string ConsentVersion { get; private set; } = string.Empty;
    public DateTime ConsentRecordedAt { get; private set; }
    public DateTime TestedAt { get; private set; }
    public DateTime CreatedAt { get; private set; }

    /// <summary>
    /// Creates the first run row. <paramref name="configFingerprint"/> is a SHA-256 hex digest
    /// over sanitized configuration inputs; <paramref name="consentVersion"/> names the opt-in
    /// text the user confirmed, recorded with the run (§10.6).
    /// </summary>
    public static ReadinessCheck Create(
        Guid userId,
        ReadinessTargetKind targetKind,
        Guid targetId,
        ReadinessStatus status,
        ReadinessReason reason,
        int checkVersion,
        string configFingerprint,
        string consentVersion,
        DateTime nowUtc)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException("UserId is required.", nameof(userId));
        if (targetId == Guid.Empty)
            throw new ArgumentException("TargetId is required.", nameof(targetId));
        if (!Enum.IsDefined(targetKind))
            throw new ArgumentOutOfRangeException(nameof(targetKind));
        if (!Enum.IsDefined(status))
            throw new ArgumentOutOfRangeException(nameof(status));
        if (!Enum.IsDefined(reason))
            throw new ArgumentOutOfRangeException(nameof(reason));
        if (checkVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(checkVersion));
        if (configFingerprint.Length != 64 || !configFingerprint.All(Uri.IsHexDigit))
            throw new ArgumentException("ConfigFingerprint must be a SHA-256 hexadecimal digest.", nameof(configFingerprint));
        ArgumentException.ThrowIfNullOrWhiteSpace(consentVersion);
        if (nowUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Now must be UTC.", nameof(nowUtc));

        var row = Entity.New<ReadinessCheck>();
        row.UserId = userId;
        row.TargetKind = targetKind;
        row.TargetId = targetId;
        row.Status = status;
        row.Reason = reason;
        row.CheckVersion = checkVersion;
        row.ConfigFingerprint = configFingerprint.ToLowerInvariant();
        row.ConsentVersion = consentVersion;
        row.ConsentRecordedAt = nowUtc;
        row.TestedAt = nowUtc;
        row.CreatedAt = nowUtc;
        return row;
    }

    /// <summary>Records a new run over the previous result; the consent is re-recorded per run.</summary>
    public void RecordRun(
        ReadinessStatus status,
        ReadinessReason reason,
        int checkVersion,
        string configFingerprint,
        string consentVersion,
        DateTime nowUtc)
    {
        if (!Enum.IsDefined(status))
            throw new ArgumentOutOfRangeException(nameof(status));
        if (!Enum.IsDefined(reason))
            throw new ArgumentOutOfRangeException(nameof(reason));
        if (checkVersion < 1)
            throw new ArgumentOutOfRangeException(nameof(checkVersion));
        if (configFingerprint.Length != 64 || !configFingerprint.All(Uri.IsHexDigit))
            throw new ArgumentException("ConfigFingerprint must be a SHA-256 hexadecimal digest.", nameof(configFingerprint));
        ArgumentException.ThrowIfNullOrWhiteSpace(consentVersion);
        if (nowUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Now must be UTC.", nameof(nowUtc));

        Status = status;
        Reason = reason;
        CheckVersion = checkVersion;
        ConfigFingerprint = configFingerprint.ToLowerInvariant();
        ConsentVersion = consentVersion;
        ConsentRecordedAt = nowUtc;
        TestedAt = nowUtc;
    }
}