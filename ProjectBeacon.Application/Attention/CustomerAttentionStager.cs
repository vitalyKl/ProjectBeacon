namespace ProjectBeacon.Application.Attention;

using Application.Persistence;
using Domain.Entities.Attention;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Stages customer attention pointers in the same unit of work as the source transition
/// (notifications contract 2026-12-16, §4 invariant 2). The caller owns SaveChanges: the
/// pointer and the source mutation commit or roll back together. Delivery is idempotent by
/// the unique (source kind, source id, event kind, source revision, recipient) key, so a
/// retried transition collapses instead of duplicating rows.
/// </summary>
public static class CustomerAttentionStager
{
    public static async Task StageAsync(
        IBeaconDb db,
        Guid orgId,
        Guid projectId,
        AttentionSourceKind sourceKind,
        Guid sourceId,
        AttentionEventKind eventKind,
        int sourceRevision,
        IReadOnlyCollection<Guid> recipientUserIds,
        DateTime nowUtc,
        CancellationToken ct)
    {
        if (recipientUserIds.Count == 0 || sourceId == Guid.Empty || orgId == Guid.Empty
            || projectId == Guid.Empty || sourceRevision < 1)
            return;

        var existing = await db.CustomerAttentionItems
            .AsNoTracking()
            .Where(item => item.SourceKind == sourceKind
                && item.SourceId == sourceId
                && item.EventKind == eventKind
                && item.SourceRevision == sourceRevision
                && recipientUserIds.Contains(item.RecipientUserId))
            .Select(item => item.RecipientUserId)
            .ToListAsync(ct);

        foreach (var recipient in recipientUserIds.Except(existing))
        {
            db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
                orgId, projectId, sourceKind, sourceId, eventKind, sourceRevision,
                recipient, nowUtc));
        }
    }
}