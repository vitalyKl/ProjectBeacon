using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Domain.Entities.Projects;
using ProjectBeacon.Domain.Entities.Roadmap;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class RoadmapRenderTests : BUnitRenderBase
{
    [Fact]
    public void Roadmap_ProjectMemberCanSeeTasksAssignedToMilestones()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var ownerMembership = DbContext.ProjectMembers.Single(
            item => item.ProjectId == project.Id && item.Role == MemberRole.Owner);
        DbContext.ProjectMembers.Remove(ownerMembership);
        DbContext.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Member));

        var milestone = Milestone.Create("Quarterly delivery", "Planned work.", project.Id, 1);
        var task = DbContext.Tasks.Single(item => item.Title == "Task One");
        task.SetMilestone(milestone.Id);
        DbContext.Milestones.Add(milestone);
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
                new Claim("org_id", project.OrgId.ToString("D"))
            },
            "TestAuth");

        var cut = Bunit.RenderComponent<Features.Roadmap.Roadmap>();

        Assert.Contains("Quarterly delivery", cut.Markup);
        Assert.Contains("Task One", cut.Markup);
        Assert.Contains("href=\"/delivery\"", cut.Markup);
        Assert.Contains("href=\"/project/settings?tab=delivery\"", cut.Markup);
    }
}
