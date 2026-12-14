using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Context;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Domain.Entities.Projects;
using ProjectBeacon.Domain.Entities.Roadmap;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class RoadmapGovernanceAffordanceRenderTests : BUnitRenderBase
{
    private (Guid UserId, Guid ProjectId, Guid MilestoneId) SeedRoadmapAs(MemberRole role)
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();
        var member = DbContext.ProjectMembers.Single(item =>
            item.ProjectId == project.Id && item.UserId == user.Id);

        if (member.Role != role)
        {
            DbContext.ProjectMembers.Remove(member);
            DbContext.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, role));
        }

        var milestone = Milestone.Create(
            "Roadmap governance milestone",
            "A milestone description visible to project members.",
            project.Id,
            1);
        DbContext.Milestones.Add(milestone);
        new ContentWriter().AddVersion(DbContext, milestone, "Human", user.Id.ToString("D"));
        DbContext.SaveChanges();

        var auth = Bunit.Services.GetRequiredService<FakeAuthenticationStateProvider>();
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

        return (user.Id, project.Id, milestone.Id);
    }

    [Fact]
    public void Roadmap_ProjectMemberCannotManageMilestoneOrRestoreHistory()
    {
        var (_, _, milestoneId) = SeedRoadmapAs(MemberRole.Member);
        var cut = Bunit.RenderComponent<RoadmapDialogTestHost>();

        Assert.DoesNotContain("roadmap-create-milestone", cut.Markup);
        Assert.DoesNotContain("roadmap-milestone-governance-actions", cut.Markup);
        Assert.Contains("roadmap-milestone-governance-readonly-hint", cut.Markup);

        cut.Find($"[data-testid='open-milestone-{milestoneId:D}']").Click();
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Content history", StringComparison.OrdinalIgnoreCase)).Click();

        Assert.DoesNotContain("restore-milestone-revision-1", cut.Markup);
        Assert.Contains("roadmap-milestone-history-readonly-hint", cut.Markup);
    }

    [Fact]
    public void Roadmap_ProjectMemberCannotRestoreDeletedMilestone()
    {
        var (userId, _, milestoneId) = SeedRoadmapAs(MemberRole.Member);
        var milestone = DbContext.Milestones.Single(item => item.Id == milestoneId);
        milestone.Delete();
        DbContext.Milestones.Remove(milestone);
        new ContentWriter().AddVersion(
            DbContext, milestone, "Human", userId.ToString("D"), deleted: true);
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<RoadmapDialogTestHost>();

        cut.WaitForAssertion(() =>
            Assert.Contains("roadmap-deleted-milestone-readonly-hint", cut.Markup));
        Assert.DoesNotContain("roadmap-deleted-milestone-restore", cut.Markup);
    }

    [Fact]
    public void Roadmap_ProjectOwnerCanRestoreDeletedMilestone()
    {
        var (userId, _, milestoneId) = SeedRoadmapAs(MemberRole.Owner);
        var milestone = DbContext.Milestones.Single(item => item.Id == milestoneId);
        milestone.Delete();
        DbContext.Milestones.Remove(milestone);
        new ContentWriter().AddVersion(
            DbContext, milestone, "Human", userId.ToString("D"), deleted: true);
        DbContext.SaveChanges();

        var cut = Bunit.RenderComponent<RoadmapDialogTestHost>();

        cut.WaitForAssertion(() =>
            Assert.Contains("roadmap-deleted-milestone-restore", cut.Markup));
        Assert.DoesNotContain("roadmap-deleted-milestone-readonly-hint", cut.Markup);
    }

    [Fact]
    public void Roadmap_ProjectOwnerCanManageMilestonesAndRestoreHistory()
    {
        var (_, _, milestoneId) = SeedRoadmapAs(MemberRole.Owner);
        var cut = Bunit.RenderComponent<RoadmapDialogTestHost>();

        Assert.Contains("roadmap-create-milestone", cut.Markup);
        Assert.Contains("roadmap-milestone-governance-actions", cut.Markup);
        Assert.DoesNotContain("roadmap-milestone-governance-readonly-hint", cut.Markup);

        cut.Find($"[data-testid='open-milestone-{milestoneId:D}']").Click();
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Content history", StringComparison.OrdinalIgnoreCase)).Click();

        Assert.Contains("restore-milestone-revision-1", cut.Markup);
    }
}
