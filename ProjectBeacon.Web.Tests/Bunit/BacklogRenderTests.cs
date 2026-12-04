using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Domain.Entities.Projects;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class BacklogRenderTests : BUnitRenderBase
{
    [Fact]
    public void Backlog_LoadsTasksForAuthenticatedActor()
    {
        var cut = Bunit.RenderComponent<Features.Backlog.Backlog>();

        Assert.Contains("Task One", cut.Markup);
        Assert.Contains("Task Two", cut.Markup);
        Assert.Contains("Task Three", cut.Markup);
    }

    [Fact]
    public void Backlog_ProjectMemberCanReadTasksButCannotSeeDeleteActions()
    {
        AuthenticateAsProjectMember();

        var cut = Bunit.RenderComponent<Features.Backlog.Backlog>();

        Assert.Contains("Task One", cut.Markup);
        Assert.Contains("Task Two", cut.Markup);
        Assert.Empty(cut.FindAll("[data-testid='backlog-delete-task']"));
    }

    [Fact]
    public void Backlog_ProjectOwnerCanSeeDeleteActions()
    {
        var cut = Bunit.RenderComponent<Features.Backlog.Backlog>();

        Assert.NotEmpty(cut.FindAll("[data-testid='backlog-delete-task']"));
    }

    private void AuthenticateAsProjectMember()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var ownerMembership = DbContext.ProjectMembers.Single(
            item => item.ProjectId == project.Id && item.Role == MemberRole.Owner);
        DbContext.ProjectMembers.Remove(ownerMembership);
        DbContext.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Member));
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
    }
}
