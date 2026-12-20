using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Bunit;
using Bunit.TestDoubles;
using MudBlazor;
using ProjectBeacon.Application.Persistence;
using MudBlazor.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Domain.Entities.Content;
using ProjectBeacon.Domain.Entities.Context;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class InboxRenderTests : BUnitRenderBase
{
    private (Guid UserId, Guid ProjectId) AuthenticateAsProjectOwner()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();

        var auth = Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>();
        auth.TriggerAuthenticationStateChanged(
            "tester",
            Array.Empty<string>(),
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString("D")),
                new Claim("isAdmin", "false"),
                new Claim("project_id", project.Id.ToString("D")),
                new Claim("org_id", org.Id.ToString("D"))
            },
            "TestAuth");

        return (user.Id, project.Id);
    }

    private (Guid UserId, Guid ProjectId) AuthenticateAsProjectMember()
    {
        var result = AuthenticateAsProjectOwner();
        var membership = DbContext.ProjectMembers.Single(item =>
            item.ProjectId == result.ProjectId && item.UserId == result.UserId);
        membership.ChangeRole(MemberRole.Member);
        DbContext.SaveChanges();
        return result;
    }

    private void SeedReviewPolicyProposals(Guid userId, Guid projectId)
    {
        Proposal Create(
            ContentTargetKind targetKind,
            Guid targetId,
            ProposalOperation operation,
            string key,
            int baseRevision = 1) =>
            Proposal.Create(
                projectId,
                null,
                null,
                null,
                targetKind,
                targetId,
                operation,
                baseRevision,
                new string('a', 64),
                "{}",
                $"Review policy fixture: {key}",
                ProposalAuthorKind.Human,
                userId,
                null,
                null,
                "Human",
                key,
                DateTime.UtcNow);

        DbContext.Proposals.AddRange(
            Create(ContentTargetKind.ProjectDescription, projectId, ProposalOperation.Update, "review-policy-project"),
            Create(ContentTargetKind.ContextSection, Guid.NewGuid(), ProposalOperation.Delete, "review-policy-context-delete"),
            Create(ContentTargetKind.Decision, Guid.NewGuid(), ProposalOperation.Update, "review-policy-decision"),
            Create(ContentTargetKind.Constraint, Guid.NewGuid(), ProposalOperation.Update, "review-policy-constraint"),
            Create(ContentTargetKind.Milestone, Guid.NewGuid(), ProposalOperation.Update, "review-policy-milestone"));
        DbContext.SaveChanges();
    }

    [Fact]
    public void Inbox_ProjectMemberCanReviewOrdinaryProposalsButGovernanceProposalsAreReadOnly()
    {
        var (userId, projectId) = AuthenticateAsProjectMember();
        SeedReviewPolicyProposals(userId, projectId);

        var cut = Bunit.Render<Features.Proposals.Inbox>();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(5, cut.FindAll("[data-testid='inbox-proposal-card']").Count);
            Assert.Single(cut.FindAll("[data-testid='inbox-proposal-review-actions']"));
            Assert.Equal(4, cut.FindAll("[data-testid='inbox-proposal-governance-hint']").Count);
        }, TimeSpan.FromSeconds(10));

        var selectionBoxes = cut.FindComponents<MudCheckBox<bool>>();
        Assert.Equal(5, selectionBoxes.Count);
        Assert.Equal(4, selectionBoxes.Count(item => item.Instance.Disabled));
        Assert.Single(selectionBoxes, item => !item.Instance.Disabled);
    }

    [Fact]
    public void Inbox_ProjectOwnerCanReviewGovernanceProposals()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        SeedReviewPolicyProposals(userId, projectId);

        var cut = Bunit.Render<Features.Proposals.Inbox>();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(5, cut.FindAll("[data-testid='inbox-proposal-card']").Count);
            Assert.Equal(5, cut.FindAll("[data-testid='inbox-proposal-review-actions']").Count);
            Assert.Empty(cut.FindAll("[data-testid='inbox-proposal-governance-hint']"));
        }, TimeSpan.FromSeconds(10));

        var selectionBoxes = cut.FindComponents<MudCheckBox<bool>>();
        Assert.Equal(5, selectionBoxes.Count);
        Assert.All(selectionBoxes, item => Assert.False(item.Instance.Disabled));
    }

    [Fact]
    public void Inbox_EmptyProject_RendersEmptyStateAndZeroCounts()
    {
        AuthenticateAsProjectOwner();

        var cut = Bunit.Render<Features.Proposals.Inbox>();

        Assert.Contains("No proposals match these filters.", cut.Markup);
        // MainLayout owns the visible page title; Inbox renders only its local actions.
        Assert.Contains("beacon-page-header is-actions", cut.Markup);
        Assert.Contains("Refresh", cut.Markup);
        Assert.DoesNotContain("beacon-error-state", cut.Markup);
    }

    [Fact]
    public void Inbox_LoadMoreShowsProposalsBeyondTheFirstPage()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        var now = DateTime.UtcNow;
        var proposals = Enumerable.Range(0, 51)
            .Select(index => Proposal.Create(
                projectId,
                null,
                null,
                null,
                ContentTargetKind.ProjectDescription,
                projectId,
                ProposalOperation.Update,
                1,
                new string('a', 64),
                """{"description":"Paginated proposal"}""",
                $"Inbox pagination item {index:D2}.",
                ProposalAuthorKind.Human,
                userId,
                null,
                null,
                "Human",
                $"inbox-render-pagination-{index}",
                now.AddMinutes(-index)))
            .ToList();
        DbContext.Proposals.AddRange(proposals);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(50, cut.FindAll("[data-testid='inbox-proposal-card']").Count);
            Assert.NotNull(cut.Find("[data-testid='inbox-load-more']"));
            Assert.Contains("Only loaded proposals are filtered. Load more to include older items.", cut.Markup);
        }, TimeSpan.FromSeconds(10));

        cut.Find("[data-testid='inbox-load-more']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(51, cut.FindAll("[data-testid='inbox-proposal-card']").Count);
            Assert.Empty(cut.FindAll("[data-testid='inbox-load-more']"));
            Assert.DoesNotContain("Only loaded proposals are filtered. Load more to include older items.", cut.Markup);
            Assert.Contains("Inbox pagination item 50.", cut.Markup);
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Inbox_LoadMoreKeepsAdvancingWhenNewProposalsArriveBetweenPages()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        var now = DateTime.UtcNow;
        var older = Enumerable.Range(0, 101)
            .Select(index => Proposal.Create(
                projectId,
                null,
                null,
                null,
                ContentTargetKind.ProjectDescription,
                projectId,
                ProposalOperation.Update,
                1,
                new string('a', 64),
                """{"description":"Older proposal"}""",
                $"Older audit item {index:D3}.",
                ProposalAuthorKind.Human,
                userId,
                null,
                null,
                "Human",
                $"inbox-render-older-{index}",
                now.AddMinutes(-index)))
            .ToList();
        DbContext.Proposals.AddRange(older);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();
        cut.WaitForAssertion(() =>
            Assert.Equal(50, cut.FindAll("[data-testid='inbox-proposal-card']").Count),
            TimeSpan.FromSeconds(10));

        var firstArrival = Enumerable.Range(0, 51)
            .Select(index => Proposal.Create(
                projectId,
                null,
                null,
                null,
                ContentTargetKind.ProjectDescription,
                projectId,
                ProposalOperation.Update,
                1,
                new string('b', 64),
                """{"description":"New proposal during paging"}""",
                $"First arrival {index:D2}.",
                ProposalAuthorKind.Human,
                userId,
                null,
                null,
                "Human",
                $"inbox-render-first-arrival-{index}",
                now.AddMinutes(1)))
            .ToList();
        DbContext.Proposals.AddRange(firstArrival);
        DbContext.SaveChanges();

        cut.Find("[data-testid='inbox-load-more']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(100, cut.FindAll("[data-testid='inbox-proposal-card']").Count);
            Assert.Contains("Older audit item 050.", cut.Markup);
            Assert.Contains("Older audit item 099.", cut.Markup);
            Assert.DoesNotContain("First arrival", cut.Markup);
        }, TimeSpan.FromSeconds(10));

        var secondArrival = Enumerable.Range(0, 51)
            .Select(index => Proposal.Create(
                projectId,
                null,
                null,
                null,
                ContentTargetKind.ProjectDescription,
                projectId,
                ProposalOperation.Update,
                1,
                new string('c', 64),
                """{"description":"Another new proposal during paging"}""",
                $"Second arrival {index:D2}.",
                ProposalAuthorKind.Human,
                userId,
                null,
                null,
                "Human",
                $"inbox-render-second-arrival-{index}",
                now.AddMinutes(2)))
            .ToList();
        DbContext.Proposals.AddRange(secondArrival);
        DbContext.SaveChanges();

        cut.Find("[data-testid='inbox-load-more']").Click();
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(101, cut.FindAll("[data-testid='inbox-proposal-card']").Count);
            Assert.Contains("Older audit item 100.", cut.Markup);
            Assert.DoesNotContain("Second arrival", cut.Markup);
            Assert.Empty(cut.FindAll("[data-testid='inbox-load-more']"));
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Inbox_OtherReviewItems_AreCountedVisibleAndKeepResourceSpecificActions()
    {
        var (_, projectId) = AuthenticateAsProjectOwner();
        var decision = Decision.Create(
            "Legacy proposed decision",
            "Why this is needed",
            "Use the revised architecture.",
            projectId);
        var constraint = Constraint.Create(
            "Never commit credentials.",
            ConstraintKind.Must,
            projectId);
        var context = ContextSection.Create(
            "agent-guidance",
            "Agent guidance draft",
            "Review this imported instruction.",
            projectId,
            ContextScopeType.Project,
            updatedByType: "agent",
            updatedById: "legacy-agent");

        DbContext.Decisions.Add(decision);
        DbContext.Constraints.Add(constraint);
        DbContext.ContextSections.Add(context);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();

        // Inbox loads the project and its source-specific review queues asynchronously.
        // Wait for the complete first-load result instead of asserting against the initial render.
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Other review items (3)", cut.Markup);
            Assert.Contains("Agent guidance draft", cut.Markup);
        }, TimeSpan.FromSeconds(10));
        Assert.Contains("Context drafts awaiting review: 1", cut.Markup);
        Assert.Contains("Proposed decisions: 1", cut.Markup);
        Assert.Contains("Proposed constraints: 1", cut.Markup);
        var reviewPanel = cut.Find("[data-testid='inbox-other-review-items']");
        Assert.Contains("Other review items (3)", reviewPanel.TextContent);
        Assert.Contains("Context drafts awaiting review (1)", cut.Markup);
        Assert.Contains("Proposed decisions (1)", cut.Markup);
        Assert.Contains("Proposed constraints (1)", cut.Markup);
        Assert.Contains("Agent guidance draft", cut.Markup);
        Assert.Contains("Legacy proposed decision", cut.Markup);
        Assert.Contains("Never commit credentials.", cut.Markup);

        var contextTime = cut.Find("[data-testid='inbox-context-updated-at']")
            .QuerySelector("time[data-local-time]");
        var decisionTime = cut.Find("[data-testid='inbox-decision-created-at']")
            .QuerySelector("time[data-local-time]");
        var constraintTime = cut.Find("[data-testid='inbox-constraint-created-at']")
            .QuerySelector("time[data-local-time]");
        Assert.NotNull(contextTime?.GetAttribute("datetime"));
        Assert.NotNull(decisionTime?.GetAttribute("datetime"));
        Assert.NotNull(constraintTime?.GetAttribute("datetime"));
        Assert.DoesNotContain("0001-01-01", decisionTime!.GetAttribute("datetime"), StringComparison.Ordinal);
        Assert.DoesNotContain("0001-01-01", constraintTime!.GetAttribute("datetime"), StringComparison.Ordinal);

        var buttons = cut.FindAll("button")
            .Select(button => button.TextContent.Trim())
            .ToArray();
        Assert.Contains(buttons, text => text == "Approve");
        Assert.Contains(buttons, text => text == "Reject");
        Assert.Contains(buttons, text => text == "Accept");
        Assert.Contains(buttons, text => text == "Deprecate");
        Assert.Contains(buttons, text => text == "Activate");
    }

    [Fact]
    public void Inbox_ProjectMember_CanReviewContextDraftButCannotPerformGovernanceActions()
    {
        var (_, projectId) = AuthenticateAsProjectOwner();
        var membership = DbContext.ProjectMembers.Single();
        membership.ChangeRole(MemberRole.Member);

        var decision = Decision.Create(
            "Proposed governance decision",
            "Context for governance decision",
            "Adopt the revised architecture.",
            projectId);
        var constraint = Constraint.Create(
            "Never commit credentials.",
            ConstraintKind.Must,
            projectId);
        var context = ContextSection.Create(
            "member-review-guidance",
            "Member reviewable guidance",
            "A human project member may review this draft.",
            projectId,
            ContextScopeType.Project,
            updatedByType: "agent",
            updatedById: "review-agent");

        DbContext.Decisions.Add(decision);
        DbContext.Constraints.Add(constraint);
        DbContext.ContextSections.Add(context);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();

        var buttons = cut.FindAll("button")
            .Select(button => button.TextContent.Trim())
            .ToArray();
        Assert.Contains(buttons, text => text == "Approve");
        Assert.Contains(buttons, text => text == "Reject");
        Assert.DoesNotContain(buttons, text => text == "Accept");
        Assert.DoesNotContain(buttons, text => text == "Deprecate");
        Assert.DoesNotContain(buttons, text => text == "Activate");
        Assert.Equal(2,
            cut.Markup.Split("Only a project or organization Owner/Admin", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public void Inbox_ProjectMember_CannotSelectOrReviewGovernanceProposals()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        DbContext.ProjectMembers.Single().ChangeRole(MemberRole.Member);

        var decision = Decision.Create(
            "Existing governance decision",
            "Current project context",
            "Use the accepted project architecture.",
            projectId);
        DbContext.Decisions.Add(decision);

        var ordinaryProposal = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.ProjectDescription, projectId,
            ProposalOperation.Update, 1, new string('a', 64),
            """{"description":"A proposed project description"}""",
            "Reviewable project change.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-member-reviewable-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);

        var governanceProposal = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.Decision, decision.Id,
            ProposalOperation.Update, decision.Revision, new string('b', 64),
            """{"title":"Updated governance decision","context":"Updated context","decisionBody":"Updated decision body","consequences":null}""",
            "Governance change requires an Owner or Admin.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-member-governance-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow.AddSeconds(1));

        DbContext.Proposals.AddRange(ordinaryProposal, governanceProposal);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();

        cut.WaitForAssertion(() =>
            Assert.Equal(2, cut.FindAll("[data-testid='inbox-proposal-card']").Count),
            TimeSpan.FromSeconds(10));

        var cards = cut.FindAll("[data-testid='inbox-proposal-card']");
        var ordinaryCard = cards.Single(card =>
            card.TextContent.Contains("Reviewable project change.", StringComparison.Ordinal));
        var governanceCard = cards.Single(card =>
            card.TextContent.Contains("Governance change requires an Owner or Admin.", StringComparison.Ordinal));

        var ordinaryCheckbox = ordinaryCard.QuerySelector("input[type='checkbox']");
        var governanceCheckbox = governanceCard.QuerySelector("input[type='checkbox']");
        Assert.NotNull(ordinaryCheckbox);
        Assert.NotNull(governanceCheckbox);
        Assert.False(ordinaryCheckbox!.HasAttribute("disabled"));
        Assert.True(governanceCheckbox!.HasAttribute("disabled"));

        ordinaryCard.QuerySelector(".mud-expand-panel-header")!.Click();
        governanceCard = cut.FindAll("[data-testid='inbox-proposal-card']")
            .Single(card => card.TextContent.Contains(
                "Governance change requires an Owner or Admin.", StringComparison.Ordinal));
        governanceCard.QuerySelector(".mud-expand-panel-header")!.Click();

        cut.WaitForAssertion(() =>
        {
            var renderedCards = cut.FindAll("[data-testid='inbox-proposal-card']");
            var renderedOrdinary = renderedCards.Single(card =>
                card.TextContent.Contains("Reviewable project change.", StringComparison.Ordinal));
            var renderedGovernance = renderedCards.Single(card =>
                card.TextContent.Contains("Governance change requires an Owner or Admin.", StringComparison.Ordinal));

            var ordinaryButtons = string.Join(" ", renderedOrdinary.QuerySelectorAll("button")
                .Select(button => button.TextContent));
            Assert.Contains("Accept", ordinaryButtons);
            Assert.Contains("Reject", ordinaryButtons);
            Assert.Empty(renderedGovernance.QuerySelectorAll(
                "[data-testid='inbox-proposal-review-actions']"));
            Assert.NotNull(renderedGovernance.QuerySelector(
                "[data-testid='inbox-proposal-governance-hint']"));
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Inbox_ShowsAgentAuthorModel()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        DbContext.ContentVersions.Add(ContentVersion.Create(
            projectId,
            ContentTargetKind.ProjectDescription,
            projectId,
            1,
            """{"description":"The current project goal"}""",
            "Human",
            userId.ToString("D")));

        var proposal = Proposal.Create(
            projectId,
            null,
            null,
            null,
            ContentTargetKind.ProjectDescription,
            projectId,
            ProposalOperation.Update,
            1,
            new string('a', 64),
            """{"description":"A proposed project goal"}""",
            "Suggests a more precise project goal.",
            ProposalAuthorKind.Agent,
            null,
            Guid.NewGuid(),
            "knowledge-curator",
            "Actor",
            "inbox-author-model",
            DateTime.UtcNow,
            "Qwen3.6-35B-A3B");
        DbContext.Proposals.Add(proposal);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();

        Assert.Contains("Qwen3.6-35B-A3B", cut.Markup);
    }

    [Fact]
    public void Inbox_PendingAndConflictedProposals_RendersAttentionCountsAndPendingCard()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        DbContext.ContentVersions.Add(ContentVersion.Create(
            projectId,
            ContentTargetKind.ProjectDescription,
            projectId,
            1,
            """{"description":"The old project goal"}""",
            "Human",
            userId.ToString("D")));
        DbContext.SaveChanges();

        var pending = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.ProjectDescription, projectId,
            ProposalOperation.Update, 1, new string('a', 64),
            """{"description":"A clearer project goal"}""",
            "Clarifies the primary project goal.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-render-pending", DateTime.UtcNow);
        var conflicted = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.ProjectDescription, projectId,
            ProposalOperation.Update, 1, new string('b', 64),
            """{"description":"An outdated goal"}""",
            "This proposal was based on an older version.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-render-conflicted", DateTime.UtcNow);
        conflicted.MarkConflicted(2, "BaseRevisionChanged", DateTime.UtcNow.AddSeconds(1));

        DbContext.Proposals.AddRange(pending, conflicted);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();

        Assert.Contains("Pending: 1", cut.Markup);
        Assert.Contains("Conflicted: 1", cut.Markup);
        Assert.Contains("ProjectDescription", cut.Markup);
        Assert.Contains("Clarifies the primary project goal.", cut.Markup);
        Assert.Contains("Payload to apply when accepted", cut.Markup);
        Assert.Contains("Human", cut.Markup);
        Assert.Contains("—", cut.Markup);

        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Proposal details", StringComparison.OrdinalIgnoreCase)).Click();
        cut.Find("[data-testid='compare-base-revision'] button").Click();

        Assert.Equal("The old project goal",
            cut.Find(".proposal-diff-line.is-removed code").TextContent.Trim());
        Assert.Equal("A clearer project goal",
            cut.Find(".proposal-diff-line.is-added code").TextContent.Trim());
        Assert.Contains("Line-by-line content diff", cut.Markup);
    }

    [Fact]
    public void Inbox_StructuredTargetDiff_ShowsEveryFieldIncludingClearedAndNumericValues()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        var task = DbContext.Tasks.Single(item => item.Title == "Task Three");
        const string taskBase = """{"description":"Current task description","reviewNotes":"Existing review notes"}""";
        const string taskProposal = """{"description":null,"reviewNotes":"Updated review guidance"}""";
        DbContext.ContentVersions.Add(ContentVersion.Create(
            projectId, ContentTargetKind.TaskDescription, task.Id, 1,
            taskBase, "Human", userId.ToString("D")));
        var taskProposalRecord = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.TaskDescription, task.Id,
            ProposalOperation.Update, 1, new string('c', 64),
            taskProposal, "Updates the task description and review guidance.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-structured-task-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);

        var milestone = ProjectBeacon.Domain.Entities.Roadmap.Milestone.Create(
            "Alpha release", "Earlier roadmap note", projectId, 2);
        DbContext.Milestones.Add(milestone);
        const string milestoneBase = """{"name":"Alpha release","description":"Earlier roadmap note","order":2}""";
        const string milestoneProposal = """{"name":"Alpha release","description":null,"order":7}""";
        DbContext.ContentVersions.Add(ContentVersion.Create(
            projectId, ContentTargetKind.Milestone, milestone.Id, 1,
            milestoneBase, "Human", userId.ToString("D")));
        var milestoneProposalRecord = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.Milestone, milestone.Id,
            ProposalOperation.Update, 1, new string('d', 64),
            milestoneProposal, "Moves the milestone to the next roadmap position.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-structured-milestone-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);

        DbContext.Proposals.AddRange(taskProposalRecord, milestoneProposalRecord);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();
        Assert.Equal(2, cut.FindAll("[data-testid='compare-base-revision'] button").Count);

        cut.FindAll("[data-testid='compare-base-revision'] button").First().Click();
        cut.FindAll("[data-testid='compare-base-revision'] button").Skip(1).First().Click();

        Assert.Contains("reviewNotes", cut.Markup);
        Assert.Contains("Existing review notes", cut.Markup);
        Assert.Contains("Updated review guidance", cut.Markup);
        Assert.Contains("(cleared)", cut.Markup);
        Assert.Contains("order", cut.Markup);
        Assert.Contains(">7<", cut.Markup);
        Assert.Contains("Earlier roadmap note", cut.Markup);
        Assert.Contains("Moves the milestone to the next roadmap position.", cut.Markup);
    }

    [Fact]
    public async Task Inbox_ContextSectionHeadingEdits_RenderResolvedMarkdownDiff()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        var section = ContextSection.Create(
            "architecture",
            "Architecture",
            "# Architecture\n\nOverview.\n\n## Security\n\nOld security details.\n\n## Operations\n\nOperational details.",
            projectId,
            ContextScopeType.Project,
            key: "architecture");
        section.MarkReviewed(userId.ToString("D"));
        DbContext.ContextSections.Add(section);
        var writer = new ContentWriter();
        writer.AddVersion(DbContext, section, "Human", userId.ToString("D"));
        await DbContext.SaveChangesAsync(CancellationToken.None);

        var baseVersion = await DbContext.ContentVersions.SingleAsync(
            item => item.TargetKind == ContentTargetKind.ContextSection
                && item.TargetId == section.Id,
            CancellationToken.None);
        var baseHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(baseVersion.ContentJson))).ToLowerInvariant();
        var proposal = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.ContextSection, section.Id,
            ProposalOperation.Update, section.Revision, baseHash,
            """
            {
              "edits": [
                {
                  "heading": "## Security",
                  "op": "replace",
                  "content": "New security details."
                }
              ]
            }
            """,
            "Refreshes only the security subsection.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-context-heading-edit-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);
        DbContext.Proposals.Add(proposal);
        await DbContext.SaveChangesAsync(CancellationToken.None);

        var cut = Bunit.Render<Features.Proposals.Inbox>();
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Proposal details", StringComparison.OrdinalIgnoreCase)).Click();
        cut.Find("[data-testid='compare-base-revision'] button").Click();

        var removedLines = string.Join(
            "\\n", cut.FindAll(".proposal-diff-line.is-removed").Select(line => line.TextContent));
        var addedLines = string.Join(
            "\\n", cut.FindAll(".proposal-diff-line.is-added").Select(line => line.TextContent));
        Assert.Contains("Old security details.", removedLines);
        Assert.Contains("New security details.", addedLines);
        Assert.Contains("## Security", cut.Markup);
        Assert.Contains("## Operations", cut.Markup);
        Assert.DoesNotContain("**bodyMarkdown**", cut.Markup);
    }

    [Fact]
    public async Task Inbox_ContextSectionFullUpdate_RendersTitleAndBodyChangesWithoutJsonFieldNames()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        var section = ContextSection.Create(
            "operations",
            "Current operations",
            "Existing runbook text.",
            projectId,
            ContextScopeType.Project,
            key: "operations");
        section.MarkReviewed(userId.ToString("D"));
        DbContext.ContextSections.Add(section);
        new ContentWriter().AddVersion(
            DbContext, section, "Human", userId.ToString("D"));
        await DbContext.SaveChangesAsync(CancellationToken.None);

        var baseVersion = await DbContext.ContentVersions.SingleAsync(
            item => item.TargetKind == ContentTargetKind.ContextSection
                && item.TargetId == section.Id,
            CancellationToken.None);
        var baseHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(baseVersion.ContentJson))).ToLowerInvariant();
        var proposal = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.ContextSection, section.Id,
            ProposalOperation.Update, section.Revision, baseHash,
            """{"title":"Updated operations","bodyMarkdown":"Updated runbook text."}""",
            "Updates the operations title and runbook.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-context-title-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);
        DbContext.Proposals.Add(proposal);
        await DbContext.SaveChangesAsync(CancellationToken.None);

        var cut = Bunit.Render<Features.Proposals.Inbox>();
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Proposal details", StringComparison.OrdinalIgnoreCase)).Click();
        cut.Find("[data-testid='compare-base-revision'] button").Click();

        var removed = string.Join(
            "\\n", cut.FindAll(".proposal-diff-line.is-removed").Select(line => line.TextContent));
        var added = string.Join(
            "\\n", cut.FindAll(".proposal-diff-line.is-added").Select(line => line.TextContent));
        Assert.Contains("Current operations", removed);
        Assert.Contains("Existing runbook text.", removed);
        Assert.Contains("Updated operations", added);
        Assert.Contains("Updated runbook text.", added);
        Assert.DoesNotContain("**bodyMarkdown**", cut.Markup);
        Assert.DoesNotContain("**title**", cut.Markup);
    }

    [Fact]
    public async Task Inbox_DeleteProposal_AcceptsWithoutSendingEditedPayload()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        var section = ContextSection.Create(
            "architecture",
            "Obsolete architecture",
            "This section is no longer applicable.",
            projectId,
            ContextScopeType.Project,
            key: "architecture");
        section.MarkReviewed(userId.ToString("D"));
        var baseRevision = section.Revision;
        DbContext.ContextSections.Add(section);
        new ContentWriter().AddVersion(
            DbContext, section, "Human", userId.ToString("D"));
        await DbContext.SaveChangesAsync(CancellationToken.None);
        var baseVersion = await DbContext.ContentVersions.SingleAsync(
            item => item.TargetKind == ContentTargetKind.ContextSection
                && item.TargetId == section.Id,
            CancellationToken.None);
        var baseHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(baseVersion.ContentJson))).ToLowerInvariant();

        var proposal = Proposal.Create(
            projectId,
            null,
            null,
            null,
            ContentTargetKind.ContextSection,
            section.Id,
            ProposalOperation.Delete,
            section.Revision,
            baseHash,
            "{}",
            "Removes an obsolete reviewed section.",
            ProposalAuthorKind.Human,
            userId,
            null,
            null,
            "Human",
            "inbox-delete-" + Guid.NewGuid().ToString("N"),
            DateTime.UtcNow);
        DbContext.Proposals.Add(proposal);
        await DbContext.SaveChangesAsync(CancellationToken.None);

        var cut = Bunit.Render<InboxDialogTestHost>();
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Proposal details", StringComparison.OrdinalIgnoreCase)).Click();
        var deletePayload = cut.FindComponents<MudBlazor.MudTextField<string>>()
            .Single(field => field.Instance.Label == "Payload to apply when accepted (JSON)");
        Assert.True(deletePayload.Instance.ReadOnly);

        cut.FindAll("button").First(button =>
            string.Equals(button.TextContent.Trim(), "Accept", StringComparison.OrdinalIgnoreCase)).Click();

        // Audit PB-12: approving a Delete proposal confirms first, naming the object.
        cut.WaitForAssertion(() =>
            Assert.Contains("PERMANENTLY deletes", cut.Markup));
        cut.FindAll(".mud-dialog-actions button").Single(button =>
            string.Equals(button.TextContent.Trim(), "Approve", StringComparison.OrdinalIgnoreCase)).Click();

        cut.WaitForAssertion(async () =>
        {
            var saved = await DbContext.Proposals.AsNoTracking().SingleAsync(
                item => item.Id == proposal.Id, CancellationToken.None);
            Assert.Equal(ProposalStatus.Accepted, saved.Status);
        });
        Assert.False(await DbContext.ContextSections.AsNoTracking().AnyAsync(
            item => item.Id == section.Id, CancellationToken.None));
        var history = await DbContext.ContentVersions
            .Where(item => item.TargetKind == ContentTargetKind.ContextSection
                && item.TargetId == section.Id)
            .OrderBy(item => item.Revision)
            .ToListAsync(CancellationToken.None);
        Assert.Equal(new[] { baseRevision, baseRevision + 1 }, history.Select(item => item.Revision).ToArray());
        Assert.Equal(proposal.Id, history[^1].ProposalId);
        using var tombstone = System.Text.Json.JsonDocument.Parse(history[^1].ContentJson);
        Assert.True(tombstone.RootElement.GetProperty("deleted").GetBoolean());
    }

    [Fact]
    public async Task Inbox_BatchAcceptance_RefreshesConflictsAndShowsEachItemResult()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        var baseSnapshot = """{"description":null}""";
        var baseHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(baseSnapshot))).ToLowerInvariant();
        DbContext.ContentVersions.Add(ContentVersion.Create(
            projectId,
            ContentTargetKind.ProjectDescription,
            projectId,
            1,
            baseSnapshot,
            "Human",
            userId.ToString("D")));

        var conflicted = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.ProjectDescription, projectId,
            ProposalOperation.Update, 1, new string('a', 64),
            """{"description":"This base is stale"}""",
            "Proposes content based on a stale snapshot.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-batch-conflict-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);
        var accepted = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.ProjectDescription, projectId,
            ProposalOperation.Update, 1, baseHash,
            """{"description":"The accepted project goal"}""",
            "Clarifies the project goal.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-batch-accepted-" + Guid.NewGuid().ToString("N"), DateTime.UtcNow);
        DbContext.Proposals.AddRange(conflicted, accepted);
        DbContext.SaveChanges();

        var cut = Bunit.Render<InboxDialogTestHost>();
        var checkboxes = cut.FindComponents<MudBlazor.MudCheckBox<bool>>();
        Assert.Equal(2, checkboxes.Count);

        await cut.InvokeAsync(async () =>
        {
            foreach (var checkbox in checkboxes)
                await checkbox.Instance.ValueChanged.InvokeAsync(true);
        });

        cut.FindAll("button").First(button =>
            button.TextContent.Contains("Accept selected", StringComparison.OrdinalIgnoreCase)).Click();

        // Audit PB-12: bulk approval confirms first (no Delete proposals here).
        cut.WaitForAssertion(() =>
            Assert.Contains("Approve the selected proposals (2)", cut.Markup));
        cut.FindAll(".mud-dialog-actions button").Single(button =>
            string.Equals(button.TextContent.Trim(), "Approve", StringComparison.OrdinalIgnoreCase)).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Conflicted: 1", cut.Markup);
            Assert.Contains("ProjectDescription " + conflicted.Id.ToString("N")[..8], cut.Markup);
            Assert.Contains("ProjectDescription " + accepted.Id.ToString("N")[..8], cut.Markup);
            Assert.Contains("Conflicted", cut.Markup);
        });

        var savedProject = await DbContext.Projects.SingleAsync(
            project => project.Id == projectId, CancellationToken.None);
        await DbContext.Entry(savedProject).ReloadAsync(CancellationToken.None);
        Assert.Equal("The accepted project goal", savedProject.Description);

        var savedConflict = await DbContext.Proposals.SingleAsync(
            proposal => proposal.Id == conflicted.Id, CancellationToken.None);
        await DbContext.Entry(savedConflict).ReloadAsync(CancellationToken.None);
        Assert.Equal(ProposalStatus.Conflicted, savedConflict.Status);
        var savedAcceptance = await DbContext.Proposals.SingleAsync(
            proposal => proposal.Id == accepted.Id, CancellationToken.None);
        await DbContext.Entry(savedAcceptance).ReloadAsync(CancellationToken.None);
        Assert.Equal(ProposalStatus.Accepted, savedAcceptance.Status);
    }

    [Fact]
    public async Task Inbox_AcceptedProposal_RendersAppliedRevisionAndAcceptedPayload()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        var now = DateTime.UtcNow;
        const string acceptedPayload = """{"description":"The accepted project goal"}""";
        DbContext.ContentVersions.Add(ContentVersion.Create(
            projectId,
            ContentTargetKind.ProjectDescription,
            projectId,
            1,
            """{"description":"The previous project goal"}""",
            "Human",
            userId.ToString("D")));
        var accepted = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.ProjectDescription, projectId,
            ProposalOperation.Update, 1, new string('c', 64),
            acceptedPayload,
            "Clarifies the agreed project goal.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-render-accepted", now);
        accepted.AutoAccept(2, acceptedPayload, now);
        DbContext.Proposals.Add(accepted);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();
        await cut.InvokeAsync(() => cut.FindComponents<MudBlazor.MudSelect<string>>()[0].Instance.ValueChanged.InvokeAsync(string.Empty));

        Assert.Contains("Accepted", cut.Markup);
        Assert.Contains("Applied revision: 2", cut.Markup);
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Proposal details", StringComparison.OrdinalIgnoreCase)).Click();
        Assert.Contains("The accepted project goal", cut.Markup);
        Assert.Contains("Clarifies the agreed project goal.", cut.Markup);
        var acceptedPayloadField = cut.FindComponents<MudBlazor.MudTextField<string>>()
            .Single(field => field.Instance.Label == "Payload to apply when accepted (JSON)");
        Assert.True(acceptedPayloadField.Instance.ReadOnly);
        Assert.Equal(acceptedPayload, acceptedPayloadField.Instance.GetState(state => state.Value));
    }

    [Fact]
    public async Task Inbox_ProcessedProposals_CollapseIntoCompletedSummaryRow()
    {
        var (userId, projectId) = AuthenticateAsProjectOwner();
        var now = DateTime.UtcNow;
        const string acceptedPayload = """{"description":"The accepted project goal"}""";
        DbContext.ContentVersions.Add(ContentVersion.Create(
            projectId,
            ContentTargetKind.ProjectDescription,
            projectId,
            1,
            """{"description":"The previous project goal"}""",
            "Human",
            userId.ToString("D")));
        var accepted = Proposal.Create(
            projectId, null, null, null,
            ContentTargetKind.ProjectDescription, projectId,
            ProposalOperation.Update, 1, new string('c', 64),
            acceptedPayload,
            "Clarifies the agreed project goal.",
            ProposalAuthorKind.Human, userId, null, null, "Human",
            "inbox-render-completed-row", now);
        accepted.AutoAccept(2, acceptedPayload, now);
        DbContext.Proposals.Add(accepted);
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Proposals.Inbox>();
        await cut.InvokeAsync(() => cut.FindComponents<MudBlazor.MudSelect<string>>()[0].Instance.ValueChanged.InvokeAsync(string.Empty));

        // PB-67: processed proposals collapse into one summary row instead of filling the list.
        var panel = cut.Find("[data-testid='inbox-processed-proposals']");
        Assert.Contains("Completed (1)", panel.TextContent);
        Assert.Contains("Accepted", panel.TextContent);
    }

}
