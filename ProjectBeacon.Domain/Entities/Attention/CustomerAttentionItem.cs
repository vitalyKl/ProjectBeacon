namespace ProjectBeacon.Domain.Entities.Attention;

using ProjectBeacon.Domain.Common;
using ProjectBeacon.Domain.Enums;

/// <summary>
/// A recipient-scoped pointer into a durable customer attention source (notifications contract
/// 2026-12-16, §4 and §10). The row stores only the pointer and per-recipient state: source
/// content is never copied here, the actionable state is always re-derived from the source
/// record on list/open, and read/dismiss never mutates the source.
/// </summary>
public sealed class CustomerAttentionItem : Entity, IProjectScoped
{
    public CustomerAttentionItem() { }

    public Guid OrgId { get; private set; }
    public Guid ProjectId { get; private set; }
    public AttentionSourceKind SourceKind { get; private set; }
    public Guid SourceId { get; private set; }
    public AttentionEventKind EventKind { get; private set; }

    /// <summary>The source's own revision/state revision at staging time; part of the idempotency key.</summary>
    public int SourceRevision { get; private set; }

    public Guid RecipientUserId { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime? ReadAt { get; private set; }
    public DateTime? DismissedAt { get; private set; }

    /// <summary>
    /// When the pointer left the active feed because its source resolved, expired, was
    /// soft-deleted or the recipient lost access. The 30-day purge clock starts here
    /// (§10.5); dismissal starts its own purge clock only while the source stays actionable.
    /// </summary>
    public DateTime? HiddenAt { get; private set; }

    public static CustomerAttentionItem Create(
        Guid orgId,
        Guid projectId,
        AttentionSourceKind sourceKind,
        Guid sourceId,
        AttentionEventKind eventKind,
        int sourceRevision,
        Guid recipientUserId,
        DateTime createdAtUtc)
    {
        if (orgId == Guid.Empty || projectId == Guid.Empty || sourceId == Guid.Empty
            || recipientUserId == Guid.Empty)
            throw new ArgumentException("OrgId, ProjectId, SourceId and RecipientUserId are required.");
        if (!Enum.IsDefined(sourceKind) || !Enum.IsDefined(eventKind))
            throw new ArgumentOutOfRangeException(nameof(eventKind));
        if (sourceRevision < 1)
            throw new ArgumentOutOfRangeException(nameof(sourceRevision), "SourceRevision must be positive.");
        if (createdAtUtc.Kind != DateTimeKind.Utc)
            throw new ArgumentException("CreatedAt must be UTC.", nameof(createdAtUtc));

        var item = Entity.New<CustomerAttentionItem>();
        item.OrgId = orgId;
        item.ProjectId = projectId;
        item.SourceKind = sourceKind;
        item.SourceId = sourceId;
        item.EventKind = eventKind;
        item.SourceRevision = sourceRevision;
        item.RecipientUserId = recipientUserId;
        item.CreatedAt = createdAtUtc;
        return item;
    }

    /// <summary>Marks the pointer seen for this recipient; never touches the source record.</summary>
    public void MarkRead(DateTime utcNow)
    {
        EnsureUtc(utcNow);
        ReadAt ??= utcNow;
    }

    /// <summary>Removes the pointer from the active feed for this recipient; never mutates the source.</summary>
    public void Dismiss(DateTime utcNow)
    {
        EnsureUtc(utcNow);
        DismissedAt ??= utcNow;
    }

    /// <summary>
    /// Moves the pointer out of the active feed once its source resolved, expired, was
    /// soft-deleted or the recipient lost access; the purge clock starts here.
    /// </summary>
    public void Hide(DateTime utcNow)
    {
        EnsureUtc(utcNow);
        HiddenAt ??= utcNow;
    }

    /// <summary>
    /// True while the pointer is still an entry of the recipient's active feed: neither
    /// hidden (source resolved, expired, soft-deleted or access removed) nor dismissed.
    /// Read state is orthogonal — a read pointer stays in the feed until it is hidden or
    /// dismissed (§4 invariant 3 and §10.2).
    /// </summary>
    public bool IsActive(DateTime utcNow)
        => HiddenAt is null && DismissedAt is null;

    private static void EnsureUtc(DateTime utcNow)
    {
        if (utcNow.Kind != DateTimeKind.Utc)
            throw new ArgumentException("Timestamps must be UTC.", nameof(utcNow));
    }
}