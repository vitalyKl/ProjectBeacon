namespace ProjectBeacon.Application.Proposals;

using Domain.Enums;

/// <summary>
/// Shared review policy for revision-bound project proposals.
/// Governance targets require Project/Administer to accept or reject.
/// </summary>
public static class ProposalReviewPolicy
{
    public static bool RequiresProjectAdministration(
        ContentTargetKind targetKind,
        ProposalOperation operation) =>
        targetKind is ContentTargetKind.Decision
            or ContentTargetKind.Constraint
            or ContentTargetKind.Milestone
        || (targetKind == ContentTargetKind.ContextSection
            && operation == ProposalOperation.Delete);
}
