namespace ProjectBeacon.Application.Tests.Attention;

using Application.Attention;
using Application.Authorization;
using Application.Common;
using Application.Context;
using Application.Decisions;
using Application.Persistence;
using Application.Proposals;
using Domain.Entities.Attention;
using Domain.Entities.Content;
using Domain.Entities.Context;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Audit;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Wave-1 gates for the customer attention feed (notifications contract 2026-12-16, §8):
/// audience derivation from the source's own authorization, idempotent staging inside the
/// source's unit of work, per-recipient read/dismiss isolation, stale-pointer hiding and
/// bounded cursor reads. Cross-Org isolation is enforced by the Postgres RLS policy on
/// CustomerAttentionItems (migration AddCustomerAttentionItems); these tests cover the
/// application-level gates on Sqlite.
/// </summary>
public sealed class CustomerAttentionWave1Tests : IDisposable
{
    private const string ClampBaseHash =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string StalePageBaseHash =
        "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";

    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly Guid _orgId;
    private readonly Guid _projectId;
    private readonly Guid _ownerId;
    private readonly Guid _memberId;
    private readonly Guid _orgAdminId;
    private readonly Guid _orgPlainMemberId;
    private readonly Guid _outsiderId;

    public CustomerAttentionWave1Tests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();

        var org = Org.Create("Attention Org");
        _db.Orgs.Add(org);
        _db.SaveChanges();
        _orgId = org.Id;

        var project = Project.Create("Attention Project", "Original description", org.Id);
        _db.Projects.Add(project);
        _db.SaveChanges();
        _projectId = project.Id;

        _ownerId = SeedUser("attention-owner");
        _memberId = SeedUser("attention-member");
        _orgAdminId = SeedUser("attention-org-admin");
        _orgPlainMemberId = SeedUser("attention-org-plain");
        _outsiderId = SeedUser("attention-outsider");

        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, _ownerId, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, _memberId, MemberRole.Member));
        _db.OrgMembers.Add(OrgMember.Create(_orgId, _orgAdminId, MemberRole.Admin));
        _db.OrgMembers.Add(OrgMember.Create(_orgId, _orgPlainMemberId, MemberRole.Member));
        _db.SaveChanges();

        var writer = new ContentWriter();
        writer.AddVersion(_db, project, "Human", _ownerId.ToString("D"));
        _db.SaveChanges();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task CreateProposal_StagesOnePointerPerReviewGateHolder_AndIsIdempotent()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var created = await CreateProposalAsync(factory, _ownerId, "attention-proposal-gate-v1");
        Assert.True(created.Success, created.Error);

        // Re-running the same create is idempotent at the source level, so the staging
        // call must not duplicate the audience either (§4 invariant 2 and §8 idempotency).
        var duplicate = await CreateProposalAsync(factory, _ownerId, "attention-proposal-gate-v1");
        Assert.True(duplicate.Success, duplicate.Error);
        Assert.Equal(created.Value!.Id, duplicate.Value!.Id);

        var pointers = await _db.CustomerAttentionItems
            .Where(item => item.SourceId == created.Value.Id)
            .ToListAsync(TestContext.Current.CancellationToken);

        // The Inbox review gate is the canonical project read boundary, which the org
        // Admin inherits: owner, member and org Admin hold the pointer; a plain org
        // member and a user with no membership at all never appear.
        Assert.Equal(3, pointers.Count);
        Assert.Contains(pointers, item => item.RecipientUserId == _ownerId);
        Assert.Contains(pointers, item => item.RecipientUserId == _memberId);
        Assert.Contains(pointers, item => item.RecipientUserId == _orgAdminId);
        Assert.DoesNotContain(pointers, item => item.RecipientUserId == _outsiderId);
        Assert.DoesNotContain(pointers, item => item.RecipientUserId == _orgPlainMemberId);
        Assert.All(pointers, item => Assert.Equal(AttentionEventKind.ProposalAwaitingReview, item.EventKind));
    }

    [Fact]
    public async Task Stager_DuplicateDeliveryIsIdempotentPerRecipientAndRevision()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var created = await CreateProposalAsync(factory, _ownerId, "attention-proposal-idem-v1");
        Assert.True(created.Success, created.Error);

        var proposal = await _db.Proposals.SingleAsync(
            item => item.Id == created.Value!.Id, TestContext.Current.CancellationToken);
        await using (var db = factory.CreateDbContext())
        {
            await CustomerAttentionStager.StageProposalTransitionAsync(
                db, proposal, _orgId, DateTime.UtcNow, TestContext.Current.CancellationToken);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var pointers = await _db.CustomerAttentionItems
            .Where(item => item.SourceId == created.Value.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, pointers.Count);
    }

    [Fact]
    public async Task CreateDecision_StagesManagerHoldersOnly()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var created = await new CreateDecisionHandler(factory).HandleAsync(new CreateDecisionRequest(
            _projectId, "Attention decision", "Why", "The decision body", null, Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var pointers = await _db.CustomerAttentionItems
            .Where(item => item.SourceId == created.Value!.Id)
            .ToListAsync(TestContext.Current.CancellationToken);

        // Governance sources are manager-only: project Owner and the org Admin inherit
        // administration; ordinary project members and unrelated users never appear.
        Assert.Equal(2, pointers.Count);
        Assert.Contains(pointers, item => item.RecipientUserId == _ownerId);
        Assert.Contains(pointers, item => item.RecipientUserId == _orgAdminId);
        Assert.All(pointers, item => Assert.Equal(AttentionEventKind.ProposedDecision, item.EventKind));
    }

    [Fact]
    public async Task CreateConstraint_StagesManagerHoldersOnly()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var created = await new CreateConstraintHandler(factory).HandleAsync(new CreateConstraintRequest(
            _projectId, "Attention constraint", ConstraintKind.Security, Actor(_ownerId)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var pointers = await _db.CustomerAttentionItems
            .Where(item => item.SourceId == created.Value!.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, pointers.Count);
        Assert.All(pointers, item => Assert.Equal(AttentionEventKind.ProposedConstraint, item.EventKind));
    }

    [Fact]
    public async Task List_HidesPointerOnceProposalIsResolved()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var created = await CreateProposalAsync(factory, _ownerId, "attention-proposal-resolve-v1");
        Assert.True(created.Success, created.Error);

        var accepted = await new AcceptProposalHandler(
                factory, new AuthorizationService(), new EfAuditWriter(), new ContentWriter())
            .HandleAsync(new AcceptProposalCommand(_projectId, created.Value!.Id, Actor(_ownerId)),
                TestContext.Current.CancellationToken);
        Assert.True(accepted.Success, accepted.Error);

        var list = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 50),
            TestContext.Current.CancellationToken);
        Assert.Empty(list.Items);

        // Hiding is per recipient: the member's read hides only the member's pointer;
        // the other recipients' pointers stay active until they list too (§4 invariant 3).
        _db.ChangeTracker.Clear();
        var hidden = await _db.CustomerAttentionItems
            .Where(item => item.SourceId == created.Value.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(hidden.Single(item => item.RecipientUserId == _memberId).HiddenAt);
        Assert.All(hidden.Where(item => item.RecipientUserId != _memberId),
            item => Assert.Null(item.HiddenAt));
    }

    [Fact]
    public async Task List_CursorPaginationIsBoundedAndCoversEveryItemOnce()
    {
        var factory = HandlerSqlite.Factory(_connection);
        for (var index = 1; index <= 3; index++)
        {
            var created = await CreateProposalAsync(factory, _ownerId, $"attention-proposal-page-v{index}");
            Assert.True(created.Success, created.Error);
        }

        var handler = new ListCustomerAttentionItemsHandler(factory);
        var first = await handler.HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 2),
            TestContext.Current.CancellationToken);
        Assert.Equal(2, first.Items.Count);
        Assert.NotNull(first.NextCursor);

        var second = await handler.HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, first.NextCursor, 2),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, second.Items.Count);
        Assert.Null(second.NextCursor);

        var ids = first.Items.Select(item => item.Id).Concat(second.Items.Select(item => item.Id)).ToList();
        Assert.Equal(3, ids.Distinct().Count());
    }

    [Fact]
    public async Task List_PageSizeIsClampedToTheBoundedMaximum()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var now = DateTime.UtcNow;
        for (var index = 0; index < CustomerAttentionQuery.MaxPageSize + 5; index++)
        {
            var proposal = Proposal.Create(
                _projectId, null, null, null,
                ContentTargetKind.ProjectDescription, _projectId,
                ProposalOperation.Update, 1, ClampBaseHash, "{}", "Rationale",
                ProposalAuthorKind.Human, _ownerId, null, null, null,
                $"attention-page-clamp-v{index}", now.AddMinutes(index));
            _db.Proposals.Add(proposal);
            _db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
                _orgId, _projectId, AttentionSourceKind.Proposal, proposal.Id,
                AttentionEventKind.ProposalAwaitingReview, 1, _memberId,
                now.AddMinutes(index)));
        }
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListCustomerAttentionItemsHandler(factory);
        var first = await handler.HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 500),
            TestContext.Current.CancellationToken);
        Assert.Equal(CustomerAttentionQuery.MaxPageSize, first.Items.Count);
        Assert.NotNull(first.NextCursor);

        var second = await handler.HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, first.NextCursor, 500),
            TestContext.Current.CancellationToken);
        Assert.Equal(5, second.Items.Count);
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task ReadAndDismiss_AreRecipientScopedAndNeverTouchTheSource()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var created = await CreateProposalAsync(factory, _ownerId, "attention-proposal-read-v1");
        Assert.True(created.Success, created.Error);

        var ownerItem = await _db.CustomerAttentionItems.SingleAsync(
            item => item.SourceId == created.Value!.Id && item.RecipientUserId == _ownerId,
            TestContext.Current.CancellationToken);
        var memberItem = await _db.CustomerAttentionItems.SingleAsync(
            item => item.SourceId == created.Value!.Id && item.RecipientUserId == _memberId,
            TestContext.Current.CancellationToken);

        var memberRead = await new MarkCustomerAttentionItemReadHandler(factory).HandleAsync(
            new MarkCustomerAttentionItemReadCommand(memberItem.Id, Actor(_memberId)),
            TestContext.Current.CancellationToken);
        Assert.True(memberRead.Success, memberRead.Error);

        // The foreign recipient cannot read or dismiss someone else's pointer.
        var foreignDismiss = await new DismissCustomerAttentionItemHandler(factory).HandleAsync(
            new DismissCustomerAttentionItemCommand(ownerItem.Id, Actor(_memberId)),
            TestContext.Current.CancellationToken);
        Assert.False(foreignDismiss.Success);

        var memberCount = await new GetCustomerAttentionUnreadCountHandler(factory).HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_memberId), _projectId),
            TestContext.Current.CancellationToken);
        var ownerCount = await new GetCustomerAttentionUnreadCountHandler(factory).HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_ownerId), _projectId),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, memberCount);
        Assert.Equal(1, ownerCount);

        var proposal = await _db.Proposals.SingleAsync(
            item => item.Id == created.Value!.Id, TestContext.Current.CancellationToken);
        Assert.Equal(ProposalStatus.Pending, proposal.Status);
    }

    [Fact]
    public async Task UnreadCount_CollapsesToTheLatestRevisionPerSource()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var created = await CreateProposalAsync(factory, _ownerId, "attention-proposal-collapse-v1");
        Assert.True(created.Success, created.Error);

        // A newer source revision stages a second pointer for the same source slot; the
        // feed and the unread count must collapse it to one entry (§10.2).
        _db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
            _orgId, _projectId, AttentionSourceKind.Proposal, created.Value!.Id,
            AttentionEventKind.ProposalAwaitingReview, 2, _memberId, DateTime.UtcNow));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var list = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 50),
            TestContext.Current.CancellationToken);
        Assert.Single(list.Items);
        Assert.Equal(2, list.Items[0].SourceRevision);

        var count = await new GetCustomerAttentionUnreadCountHandler(factory).HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_memberId), _projectId),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task ContextDraft_StagesReviewGateHoldersAndHidesOnceReviewed()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var handler = new UpsertContextNodeHandler(factory);
        var upserted = await handler.HandleDraftAsync(new UpsertContextNodeCommand(new UpsertContextNodeRequest(
                _projectId, "Attention draft", "Draft body", null, ContextScopeType.Project,
                null, null, null, null, ContextSource.Native, null), Actor(_ownerId)),
            _ownerId.ToString("D"), TestContext.Current.CancellationToken);
        Assert.True(upserted.Success, upserted.Error);

        var pointers = await _db.CustomerAttentionItems
            .Where(item => item.SourceId == upserted.Value!.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, pointers.Count);
        Assert.All(pointers, item => Assert.Equal(AttentionEventKind.ContextDraftNeedsReview, item.EventKind));

        var section = await _db.ContextSections.SingleAsync(
            item => item.Id == upserted.Value!.Id, TestContext.Current.CancellationToken);
        section.MarkReviewed(_ownerId.ToString("D"));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var list = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 50),
            TestContext.Current.CancellationToken);
        Assert.Empty(list.Items);

        _db.ChangeTracker.Clear();
        var pointersAfterList = await _db.CustomerAttentionItems
            .Where(item => item.SourceId == upserted.Value!.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.NotNull(pointersAfterList.Single(item => item.RecipientUserId == _memberId).HiddenAt);
        Assert.All(pointersAfterList.Where(item => item.RecipientUserId != _memberId),
            item => Assert.Null(item.HiddenAt));
    }

    [Fact]
    public async Task List_FullyStaleFullPageStillYieldsACursor()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var now = DateTime.UtcNow;
        for (var index = 0; index < CustomerAttentionQuery.MaxPageSize; index++)
        {
            var resolved = Proposal.Create(
                _projectId, null, null, null,
                ContentTargetKind.ProjectDescription, _projectId,
                ProposalOperation.Update, 1, StalePageBaseHash, "{}", "Rationale",
                ProposalAuthorKind.Human, _ownerId, null, null, null,
                $"attention-stale-page-v{index}", now.AddMinutes(index));
            resolved.Accept(_ownerId, 2, "{}", now.AddMinutes(index));
            _db.Proposals.Add(resolved);
            _db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
                _orgId, _projectId, AttentionSourceKind.Proposal, resolved.Id,
                AttentionEventKind.ProposalAwaitingReview, 1, _memberId,
                now.AddMinutes(index)));
        }
        for (var index = 0; index < 10; index++)
        {
            var pending = Proposal.Create(
                _projectId, null, null, null,
                ContentTargetKind.ProjectDescription, _projectId,
                ProposalOperation.Update, 1, StalePageBaseHash, "{}", "Rationale",
                ProposalAuthorKind.Human, _ownerId, null, null, null,
                $"attention-live-page-v{index}", now.AddDays(-1).AddMinutes(index));
            _db.Proposals.Add(pending);
            _db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
                _orgId, _projectId, AttentionSourceKind.Proposal, pending.Id,
                AttentionEventKind.ProposalAwaitingReview, 1, _memberId,
                now.AddDays(-1).AddMinutes(index)));
        }
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new ListCustomerAttentionItemsHandler(factory);
        var first = await handler.HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 50),
            TestContext.Current.CancellationToken);

        // The newest page is entirely resolved sources: every pointer hides, but the feed
        // is not exhausted — the cursor must still continue into the older live pointers.
        Assert.Empty(first.Items);
        Assert.NotNull(first.NextCursor);

        var second = await handler.HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, first.NextCursor, 50),
            TestContext.Current.CancellationToken);
        Assert.Equal(10, second.Items.Count);
        Assert.Null(second.NextCursor);
    }

    [Fact]
    public async Task ImportFiles_StagesNeedsReviewDraftsInSameUnitOfWork()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var imported = await new ImportFilesHandler(factory).HandleAsync(new ImportFilesCommand(
            _projectId,
            [new ImportFileRequest("NOTES.md", "# Notes\n\nBody", "docs/NOTES.md")],
            Actor(_ownerId)), TestContext.Current.CancellationToken);
        Assert.True(imported.Success, imported.Error);
        Assert.Equal(1, imported.Value);

        var section = await _db.ContextSections.SingleAsync(
            item => item.ProjectId == _projectId && item.Title == "NOTES",
            TestContext.Current.CancellationToken);
        Assert.Equal(ContextReviewState.NeedsReview, section.ReviewState);

        var pointers = await _db.CustomerAttentionItems
            .Where(item => item.SourceId == section.Id)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, pointers.Count);
        Assert.All(pointers, item => Assert.Equal(AttentionEventKind.ContextDraftNeedsReview, item.EventKind));
    }

    [Fact]
    public async Task List_HidesExpiredPendingProposal()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var expired = Proposal.Create(
            _projectId, null, null, null,
            ContentTargetKind.ProjectDescription, _projectId,
            ProposalOperation.Update, 1, ClampBaseHash, "{}", "Rationale",
            ProposalAuthorKind.Human, _ownerId, null, null, null,
            "attention-expired-v1", DateTime.UtcNow.AddDays(-40));
        _db.Proposals.Add(expired);
        _db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
            _orgId, _projectId, AttentionSourceKind.Proposal, expired.Id,
            AttentionEventKind.ProposalAwaitingReview, 1, _memberId, DateTime.UtcNow.AddDays(-40)));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        // An expired proposal is dead to the Inbox and to Accept; the feed and the unread
        // count must not disclose it while the expiry sweep has not hidden the pointer.
        // The count is read first: listing first would lazy-hide the pointer and make the
        // count assertion vacuous (cold review, third pass).
        var count = await new GetCustomerAttentionUnreadCountHandler(factory).HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_memberId), _projectId),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, count);

        var list = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 50),
            TestContext.Current.CancellationToken);
        Assert.Empty(list.Items);
    }

    [Fact]
    public async Task Count_MirrorsGovernanceAdministerRequirement_AfterRoleDemotion()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var decision = Decision.Create("Attention decision", "Context", "Body", _projectId);
        _db.Decisions.Add(decision);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await CustomerAttentionStager.StageGovernedEntityProposedAsync(
            _db, _projectId, AttentionSourceKind.Decision, decision.Id,
            decision.Revision, DateTime.UtcNow, TestContext.Current.CancellationToken);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var count = new GetCustomerAttentionUnreadCountHandler(factory);
        Assert.Equal(1, await count.HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_ownerId), _projectId),
            TestContext.Current.CancellationToken));

        // Demote the project Owner to a plain Member: read access remains, administration
        // does not, so the governance pointer must stop counting and drop out of the feed.
        var membership = await _db.ProjectMembers.SingleAsync(
            member => member.ProjectId == _projectId && member.UserId == _ownerId,
            TestContext.Current.CancellationToken);
        membership.ChangeRole(MemberRole.Member);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, await count.HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_ownerId), _projectId),
            TestContext.Current.CancellationToken));
        var list = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_ownerId), _projectId, null, 50),
            TestContext.Current.CancellationToken);
        Assert.Empty(list.Items);
    }

    [Fact]
    public async Task Count_AndList_SkipProjectsWithRevokedMembership()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var proposal = Proposal.Create(
            _projectId, null, null, null,
            ContentTargetKind.ProjectDescription, _projectId,
            ProposalOperation.Update, 1, ClampBaseHash, "{}", "Rationale",
            ProposalAuthorKind.Human, _ownerId, null, null, null,
            "attention-revoked-v1", DateTime.UtcNow);
        _db.Proposals.Add(proposal);
        _db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
            _orgId, _projectId, AttentionSourceKind.Proposal, proposal.Id,
            AttentionEventKind.ProposalAwaitingReview, 1, _memberId, DateTime.UtcNow));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var membership = await _db.ProjectMembers.SingleAsync(
            member => member.ProjectId == _projectId && member.UserId == _memberId,
            TestContext.Current.CancellationToken);
        _db.ProjectMembers.Remove(membership);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var count = await new GetCustomerAttentionUnreadCountHandler(factory).HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_memberId), _projectId),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, count);
        var list = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 50),
            TestContext.Current.CancellationToken);
        Assert.Empty(list.Items);
    }

    [Fact]
    public async Task ImportFiles_FailedSaveCommitsNeitherContentNorPointer()
    {
        await using (var create = _connection.CreateCommand())
        {
            create.CommandText =
                "CREATE TRIGGER force_import_fail BEFORE INSERT ON \"ContextSections\" " +
                "WHEN NEW.\"SourcePath\" = 'docs/NOTES.md' " +
                "BEGIN SELECT RAISE(ABORT, 'forced import failure'); END;";
            await create.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        try
        {
            var factory = HandlerSqlite.Factory(_connection);
            // The handler rethrows unexpected save failures by design; the atomicity claim
            // under test is that the failed unit of work leaves neither content nor pointer.
            await Assert.ThrowsAnyAsync<DbUpdateException>(() => new ImportFilesHandler(factory).HandleAsync(
                new ImportFilesCommand(
                    _projectId,
                    [new ImportFileRequest("NOTES.md", "# Notes\n\nBody", "docs/NOTES.md")],
                    Actor(_ownerId)), TestContext.Current.CancellationToken));

            // Content and pointer are staged in one unit of work: a failed save must leave
            // neither behind, so the feed can never gain a pointer for content that was
            // never committed.
            Assert.Empty(await _db.ContextSections
                .Where(section => section.SourcePath == "docs/NOTES.md")
                .ToListAsync(TestContext.Current.CancellationToken));
            Assert.Empty(await _db.CustomerAttentionItems
                .ToListAsync(TestContext.Current.CancellationToken));
        }
        finally
        {
            await using var drop = _connection.CreateCommand();
            drop.CommandText = "DROP TRIGGER IF EXISTS force_import_fail;";
            await drop.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData(ContentTargetKind.Decision, ProposalOperation.Update)]
    [InlineData(ContentTargetKind.Constraint, ProposalOperation.Update)]
    [InlineData(ContentTargetKind.Milestone, ProposalOperation.Update)]
    [InlineData(ContentTargetKind.ContextSection, ProposalOperation.Delete)]
    public async Task Count_GovernanceProposalRequiresAdministration(
        ContentTargetKind targetKind, ProposalOperation operation)
    {
        var factory = HandlerSqlite.Factory(_connection);
        var proposal = Proposal.Create(
            _projectId, null, null, null,
            targetKind, _projectId,
            operation, 1, ClampBaseHash, "{}", "Rationale",
            ProposalAuthorKind.Human, _ownerId, null, null, null,
            $"attention-governance-count-{targetKind}-{operation}", DateTime.UtcNow);
        _db.Proposals.Add(proposal);
        _db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
            _orgId, _projectId, AttentionSourceKind.Proposal, proposal.Id,
            AttentionEventKind.ProposalAwaitingReview, 1, _memberId, DateTime.UtcNow));
        _db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
            _orgId, _projectId, AttentionSourceKind.Proposal, proposal.Id,
            AttentionEventKind.ProposalAwaitingReview, 1, _ownerId, DateTime.UtcNow));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The governance branch of the unread count must mirror the feed: a plain Member
        // keeps no badge entry for a governance proposal, the administering owner does.
        var count = new GetCustomerAttentionUnreadCountHandler(factory);
        Assert.Equal(0, await count.HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_memberId), _projectId),
            TestContext.Current.CancellationToken));
        Assert.Equal(1, await count.HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_ownerId), _projectId),
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Count_OrdinaryProposalCountsForReaders()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var proposal = Proposal.Create(
            _projectId, null, null, null,
            ContentTargetKind.ProjectDescription, _projectId,
            ProposalOperation.Update, 1, ClampBaseHash, "{}", "Rationale",
            ProposalAuthorKind.Human, _ownerId, null, null, null,
            "attention-ordinary-count-v1", DateTime.UtcNow);
        _db.Proposals.Add(proposal);
        _db.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
            _orgId, _projectId, AttentionSourceKind.Proposal, proposal.Id,
            AttentionEventKind.ProposalAwaitingReview, 1, _memberId, DateTime.UtcNow));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var count = await new GetCustomerAttentionUnreadCountHandler(factory).HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_memberId), _projectId),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, count);
    }

    private async Task<Result<ProposalDto>> CreateProposalAsync(
        IBeaconDbFactory factory, Guid actorId, string idempotencyKey)
    {
        var request = new CreateProposalRequest(
            ContentTargetKind.ProjectDescription,
            _projectId,
            ProposalOperation.Update,
            1,
            """{"description":"Updated project description"}""",
            "Makes the project purpose clearer.",
            idempotencyKey);
        return await new CreateProposalHandler(factory, new EfAuditWriter()).HandleAsync(
            new CreateProposalCommand(_projectId, request, Actor(actorId)),
            TestContext.Current.CancellationToken);
    }

    private Guid SeedUser(string name)
    {
        var user = User.Create(name, $"{name}@beacon.local", "hash");
        _db.Users.Add(user);
        _db.SaveChanges();
        return user.Id;
    }

    private ActorContext Actor(Guid userId) =>
        new(ActorType.Human, userId, false, null, null, _projectId, null, ApiTokenCapability.None);
}