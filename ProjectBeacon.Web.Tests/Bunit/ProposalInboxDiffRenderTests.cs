using Bunit;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Domain.Entities.Content;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ProposalInboxDiffRenderTests : BUnitRenderBase
{
    [Fact]
    public void Inbox_CompareBaseRevisionRendersRemovedAndAddedLines()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        project.Update(description: "Original description");
        var baseRevision = project.Revision;
        new ContentWriter().AddVersion(
            DbContext, project, "Human", user.Id.ToString("D"));

        var proposal = Proposal.Create(
            project.Id,
            null,
            null,
            null,
            ContentTargetKind.ProjectDescription,
            project.Id,
            ProposalOperation.Update,
            baseRevision,
            new string('a', 64),
            """{"description":"Updated project description"}""",
            "A reviewable project description change.",
            ProposalAuthorKind.Human,
            user.Id,
            null,
            null,
            "Human",
            "inbox-diff-preview-" + Guid.NewGuid().ToString("N"),
            DateTime.UtcNow);
        DbContext.Proposals.Add(proposal);
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<Features.Proposals.Inbox>();

        var details = cut.FindAll(".mud-expand-panel-header")
            .First(header => header.TextContent.Contains("Proposal details", StringComparison.OrdinalIgnoreCase));
        details.Click();

        cut.WaitForAssertion(() =>
            Assert.Single(cut.FindAll("[data-testid='compare-base-revision'] button")));

        cut.Find("[data-testid='compare-base-revision'] button").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.NotEmpty(cut.FindAll(".proposal-diff-line.is-removed"));
            Assert.NotEmpty(cut.FindAll(".proposal-diff-line.is-added"));
            Assert.Contains("Original description", cut.Markup);
            Assert.Contains("Updated project description", cut.Markup);
        });
    }
}
