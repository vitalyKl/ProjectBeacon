namespace ProjectBeacon.Application.Attention;

using Application.Authorization;
using Application.Persistence;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Derives the customer attention audience for a source family (notifications contract
/// 2026-12-16, §10.1 and §8). Recipients are never a membership-only broadcast: each
/// audience is re-derived through the exact authorization rule of the source at staging
/// time, so a suspended organization, a removed membership or a disabled account changes
/// the derived audience instead of being ignored.
/// </summary>
public static class CustomerAttentionRecipients
{
    /// <summary>
    /// Audience for sources whose review stays with the Proposal Inbox review gate
    /// (ordinary proposals and NeedsReview context drafts): every user that passes the
    /// canonical project read boundary the Inbox itself uses, re-checked per user.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> ResolveReviewGateHoldersAsync(
        IBeaconDb db,
        Guid projectId,
        CancellationToken ct)
    {
        var candidates = await CandidateUserIdsAsync(db, projectId, ct);
        var authorization = new AuthorizationService();
        var holders = new List<Guid>(candidates.Count);
        foreach (var userId in candidates)
        {
            var actor = HumanActor(userId);
            var permission = await authorization.CanAsync(
                db, actor, ResourceType.Project, AuthAction.Read, projectId: projectId, ct: ct);
            if (permission.Success)
                holders.Add(userId);
        }
        return holders;
    }

    /// <summary>
    /// Audience for governance sources (ProposalReviewPolicy targets and Proposed
    /// Decision/Constraint items): exactly the users holding the canonical
    /// Project/Administer permission the source's own approval handler requires.
    /// </summary>
    public static async Task<IReadOnlyList<Guid>> ResolveManagerHoldersAsync(
        IBeaconDb db,
        Guid projectId,
        CancellationToken ct)
    {
        var candidates = await CandidateUserIdsAsync(db, projectId, ct);
        var authorization = new AuthorizationService();
        var holders = new List<Guid>(candidates.Count);
        foreach (var userId in candidates)
        {
            var actor = HumanActor(userId);
            var permission = await authorization.CanAsync(
                db, actor, ResourceType.Project, AuthAction.Administer, projectId: projectId, ct: ct);
            if (permission.Success)
                holders.Add(userId);
        }
        return holders;
    }

    /// <summary>
    /// Derives the audience for one staged source transition: manager-only when the
    /// source's approval requires Project/Administer under its own handler, otherwise
    /// the Inbox review gate holders.
    /// </summary>
    public static Task<IReadOnlyList<Guid>> ResolveAsync(
        IBeaconDb db,
        Guid projectId,
        bool requiresProjectAdministration,
        CancellationToken ct)
        => requiresProjectAdministration
            ? ResolveManagerHoldersAsync(db, projectId, ct)
            : ResolveReviewGateHoldersAsync(db, projectId, ct);

    /// <summary>
    /// Candidate pool: direct project members plus organization Owner/Admin members who
    /// may inherit project administration. Disabled and erased accounts drop out here;
    /// every candidate is still re-checked through the canonical permission below.
    /// </summary>
    private static async Task<List<Guid>> CandidateUserIdsAsync(
        IBeaconDb db,
        Guid projectId,
        CancellationToken ct)
    {
        if (projectId == Guid.Empty)
            return [];

        var project = await db.Projects
            .AsNoTracking()
            .FirstOrDefaultAsync(item => item.Id == projectId, ct);
        if (project is null)
            return [];

        var projectMemberIds = await db.ProjectMembers
            .AsNoTracking()
            .Where(member => member.ProjectId == projectId)
            .Select(member => member.UserId)
            .ToListAsync(ct);

        var orgManagerIds = await db.OrgMembers
            .AsNoTracking()
            .Where(member => member.OrgId == project.OrgId
                && (member.Role == MemberRole.Owner || member.Role == MemberRole.Admin))
            .Select(member => member.UserId)
            .ToListAsync(ct);

        var candidates = projectMemberIds.Concat(orgManagerIds).Distinct().ToList();
        if (candidates.Count == 0)
            return [];

        var activeIds = await db.Users
            .AsNoTracking()
            .Where(user => candidates.Contains(user.Id) && user.DisabledAt == null)
            .Select(user => user.Id)
            .ToListAsync(ct);
        return activeIds;
    }

    private static ActorContext HumanActor(Guid userId) =>
        new(ActorType.Human, userId, IsAdmin: false, TokenId: null, DeviceId: null,
            ProjectId: null, OrgId: null, Capabilities: ApiTokenCapability.None);
}