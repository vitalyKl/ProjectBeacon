using Bunit;
using ProjectBeacon.Domain.Entities.Content;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class ProposalInboxRenderTests : BUnitRenderBase
{
    [Fact]
    public void Inbox_UsesSelectedBrowserTimezoneForProposalCreatedAt()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var createdAt = new DateTime(2026, 12, 12, 8, 15, 0, DateTimeKind.Utc);
        var proposal = Proposal.Create(
            project.Id,
            null,
            null,
            null,
            ContentTargetKind.ProjectDescription,
            project.Id,
            ProposalOperation.Update,
            1,
            new string('a', 64),
            """{"description":"Updated project description"}""",
            "A reviewable project description change.",
            ProposalAuthorKind.Human,
            user.Id,
            null,
            null,
            "Human",
            "inbox-proposal-local-time",
            createdAt);
        DbContext.Proposals.Add(proposal);
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Proposals.Inbox>();

        cut.WaitForAssertion(() =>
        {
            var time = cut.Find("time[data-local-time]");
            Assert.Equal(createdAt.ToString("O"), time.GetAttribute("data-local-time"));
            Assert.Equal("g", time.GetAttribute("data-local-time-format"));
        });
    }
}
