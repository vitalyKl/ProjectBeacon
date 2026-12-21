namespace ProjectBeacon.Application.Proposals;

using System.Text.Json;
using Application.Audit;
using Application.Authorization;
using Application.Persistence;
using Domain.Entities.Content;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

internal static class ProposalCommandPolicy
{
    internal static void StageAudit(IAuditWriter auditWriter, IBeaconDb db, ActorContext actor, Proposal proposal, Guid orgId, string action, ProposalStatus status)
    {
        var audit = AuditEventFactory.ForActor(actor, action, "Proposal", proposal.Id.ToString("D"),
            orgId, proposal.ProjectId,
            detailsJson: JsonSerializer.Serialize(new { newState = status.ToString() }));
        auditWriter.Stage(db, audit);
    }

    internal static async Task<Guid?> GetOrgIdAsync(IBeaconDb db, Guid projectId, CancellationToken ct) =>
        await db.Projects.Where(project => project.Id == projectId)
            .Select(project => (Guid?)project.OrgId).FirstOrDefaultAsync(ct);
}
