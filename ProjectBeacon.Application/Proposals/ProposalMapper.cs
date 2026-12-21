namespace ProjectBeacon.Application.Proposals;

using Domain.Entities.Content;

internal static class ProposalMapper
{
    public static ProposalDto Map(Proposal proposal) => new(
        proposal.Id, proposal.ProjectId, proposal.TaskId, proposal.SubtaskId, proposal.SessionId,
        proposal.TargetKind, proposal.TargetId, proposal.Operation, proposal.BaseRevision, proposal.BaseHash,
        proposal.PayloadJson, proposal.RationaleMarkdown, proposal.Status,
        proposal.AuthorKind.ToString(), proposal.AuthorUserId, proposal.AuthorTokenId,
        proposal.AuthorProfileKey, proposal.AuthorRole, proposal.CreatedAt, proposal.ExpiresAt,
        proposal.DecidedAt, proposal.DecidedByUserId, proposal.DecisionNote, proposal.AcceptedPayloadJson,
        proposal.AppliedRevision, proposal.ConflictRevision, proposal.ConflictReason,
        proposal.SupersededById, proposal.StateRevision, proposal.ApplyCommandId, proposal.AuthorModel);
}
