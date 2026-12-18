using Bunit;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-01/PB-03: ProjectMembersPanel no longer silently no-ops on an empty invite email. It
/// surfaces a localized inline error and creates no invite.
/// </summary>
public sealed class ProjectMembersPanelValidationTests : BUnitRenderBase
{
    [Fact]
    public void MembersPanel_EmptyInviteEmail_ShowsErrorAndCreatesNoInvite()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();
        var actor = new ActorContext(
            ActorType.Human, user.Id, false, null, null, project.Id, org.Id, ApiTokenCapability.None);
        var invitesBefore = DbContext.ProjectInvites.Count();

        var cut = Bunit.Render<Features.Projects.ProjectMembersPanel>(parameters => parameters
            .Add(component => component.ProjectId, project.Id)
            .Add(component => component.Actor, actor)
            .Add(component => component.UserId, user.Id)
            .Add(component => component.CanManage, true)
            .Add(component => component.CanGrantOwner, false));

        // The invite controls render only after the async project-member permission check passes.
        cut.WaitForAssertion(() =>
            Assert.Single(cut.FindAll("[data-testid='project-members-invite-controls']")));

        cut.FindAll("button")
            .Single(b => string.Equals(b.TextContent.Trim(), "Invite", StringComparison.Ordinal))
            .Click();

        cut.WaitForAssertion(() => Assert.Contains("Enter an email address.", cut.Markup));
        Assert.Equal(invitesBefore, DbContext.ProjectInvites.Count());
    }
}