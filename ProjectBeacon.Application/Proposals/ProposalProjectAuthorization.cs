namespace ProjectBeacon.Application.Proposals;

using Application.Authorization;
using Application.Persistence;
using Domain.Entities.Content;

internal static class ProposalProjectAuthorization
{
    /// <summary>
    /// Milestone lifecycle changes and deletion of authoritative ContextSections require a
    /// project or organization Owner/Admin decision. Ordinary ContextSection edits remain
    /// member-reviewable; Decision and Constraint governance always remains manager-only.
    /// </summary>
    public static bool RequiresProjectAdministration(Proposal proposal) =>
        ProposalReviewPolicy.RequiresProjectAdministration(
            proposal.TargetKind, proposal.Operation);

    /// <summary>
    /// Human writes require the canonical active-project read permission. Actor submissions
    /// require the exact project-bound ContextRead capability and pass through the same
    /// organization/project lifecycle gate before any content is written.
    /// </summary>
    public static async Task<bool> CanSubmitAsync(
        IBeaconDb db,
        ActorContext actor,
        Guid projectId,
        string requiredMcpTool,
        CancellationToken ct)
    {
        if (actor.IsHuman)
            return await CanWriteAsync(db, actor, projectId, ct);

        var permission = await KnowledgeWriteAuthorization.CanWriteAsync(
            db,
            new AuthorizationService(),
            actor,
            ResourceType.Context,
            AuthAction.Create,
            projectId,
            requiredMcpTool,
            ct);
        return permission.Success;
    }

    /// <summary>
    /// Ordinary proposal access follows the canonical project read boundary. Project Members
    /// and inherited organization Owner/Admin can access the project; organization Members
    /// without direct project membership cannot. The authorization service also rejects
    /// suspended/closed organizations and soft-deleted projects.
    /// </summary>
    public static async Task<bool> CanWriteAsync(
        IBeaconDb db,
        ActorContext actor,
        Guid projectId,
        CancellationToken ct)
    {
        var permission = await new AuthorizationService().CanAsync(
            db, actor, ResourceType.Project, AuthAction.Read,
            projectId: projectId, ct: ct);
        return permission.Success;
    }
}
