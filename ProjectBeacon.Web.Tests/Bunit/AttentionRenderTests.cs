using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Domain.Entities.Attention;
using ProjectBeacon.Domain.Entities.Content;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// The customer attention route surface (notifications contract §5/§9 step 6/§10.9): the
/// page shows the recipient's unread count, lists active pointers with read/dismiss actions
/// and links into the source screen; dismissing removes the pointer from the active feed.
/// </summary>
public sealed class AttentionRenderTests : BUnitRenderBase
{
    private Guid AuthenticateAsProjectOwner()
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

        return user.Id;
    }

    private Guid SeedAwaitingReviewProposal(Guid projectId)
    {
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
            "{}",
            "Attention fixture proposal",
            ProposalAuthorKind.Human,
            DbContext.Users.Single().Id,
            null,
            null,
            "Human",
            "attention-fixture",
            DateTime.UtcNow);
        DbContext.Proposals.Add(proposal);
        DbContext.SaveChanges();
        return proposal.Id;
    }

    [Fact]
    public void Attention_PageShowsUnreadCountAndPointerActions()
    {
        var userId = AuthenticateAsProjectOwner();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();
        var proposalId = SeedAwaitingReviewProposal(project.Id);
        DbContext.CustomerAttentionItems.Add(CustomerAttentionItem.Create(
            org.Id,
            project.Id,
            AttentionSourceKind.Proposal,
            proposalId,
            AttentionEventKind.ProposalAwaitingReview,
            1,
            userId,
            DateTime.UtcNow));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Attention.Attention>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Unread: 1", cut.Markup);
            Assert.Contains("A proposal awaits review", cut.Markup);
            Assert.Single(cut.FindAll("[data-testid='attention-mark-read']"));
            Assert.Single(cut.FindAll("[data-testid='attention-dismiss']"));
            Assert.Single(cut.FindAll("a[href='/inbox']"));
        }, TimeSpan.FromSeconds(10));

        cut.Find("[data-testid='attention-dismiss']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("No active items need your attention.", cut.Markup);
            Assert.Contains("Unread: 0", cut.Markup);
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Attention_PageShowsEmptyStateWithoutPointers()
    {
        AuthenticateAsProjectOwner();

        var cut = Bunit.Render<Features.Attention.Attention>();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("No active items need your attention.", cut.Markup);
            Assert.Contains("Unread: 0", cut.Markup);
        }, TimeSpan.FromSeconds(10));
    }
}