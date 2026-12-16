namespace ProjectBeacon.Domain.Enums;

/// <summary>
/// The durable source family a customer attention pointer references. Family 1 of the
/// notifications contract (2026-12-16 approval) covers Proposal Inbox review transitions,
/// NeedsReview context drafts and Proposed Decision/Constraint items; every other source
/// family stays event-less until its own recipient resolver contract exists.
/// </summary>
public enum AttentionSourceKind
{
    Proposal = 0,
    ContextSection = 1,
    Decision = 2,
    Constraint = 3,

    /// <summary>Family 2: a pipeline session waiting for a human form answer.</summary>
    PipelineSession = 4
}

/// <summary>
/// The source transition a customer attention pointer stages. The idempotency key of a
/// pointer is (source kind, source id, event kind, source revision, recipient user id),
/// so a repeated delivery of the same transition collapses to one row and a new source
/// revision is a new event row.
/// </summary>
public enum AttentionEventKind
{
    /// <summary>A proposal became pending and awaits review in the Proposal Inbox.</summary>
    ProposalAwaitingReview = 0,

    /// <summary>A pending or applying proposal was marked conflicted and needs a re-submission.</summary>
    ProposalConflicted = 1,

    /// <summary>A context section draft entered or remained in NeedsReview state.</summary>
    ContextDraftNeedsReview = 2,

    /// <summary>A Decision entity was created in the Proposed state and awaits governance review.</summary>
    ProposedDecision = 3,

    /// <summary>A Constraint entity was created in the Proposed state and awaits governance review.</summary>
    ProposedConstraint = 4,

    /// <summary>A pipeline session entered WaitingForUser with an unanswered form; the
    /// recipients are the form-pinned device owners who may answer it (contract §10.1 family 2).</summary>
    PipelineFormAwaitingAnswer = 5
}