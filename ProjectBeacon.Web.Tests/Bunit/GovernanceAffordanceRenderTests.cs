using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Context;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Domain.Entities.Context;
using ProjectBeacon.Domain.Entities.Projects;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class GovernanceAffordanceRenderTests : BUnitRenderBase
{
    private (Guid UserId, Guid ProjectId) AuthenticateAs(MemberRole role)
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();
        var membership = DbContext.ProjectMembers.Single(item =>
            item.ProjectId == project.Id && item.UserId == user.Id);

        if (membership.Role != role)
        {
            DbContext.ProjectMembers.Remove(membership);
            DbContext.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, role));
            DbContext.SaveChanges();
        }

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

    [Fact]
    public async Task Decisions_ProjectMemberCanProposeButCannotSeeGovernanceActionsOrRestore()
    {
        var (userId, projectId) = AuthenticateAs(MemberRole.Member);
        var decision = Decision.Create(
            "Member proposal",
            "A project member proposal",
            "Use the proposed approach.",
            projectId);
        DbContext.Decisions.Add(decision);
        new ContentWriter().AddVersion(DbContext, decision, "Human", userId.ToString("D"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<DecisionsDialogTestHost>();

        Assert.Contains("decision-create-proposal", cut.Markup);
        await cut.InvokeAsync(() => cut.Find("[data-testid='decision-open']").Click());
        cut.WaitForAssertion(() =>
            Assert.Contains(cut.FindAll(".mud-expand-panel-header"), header =>
                header.TextContent.Contains("Content history", StringComparison.OrdinalIgnoreCase)));
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Content history", StringComparison.OrdinalIgnoreCase)).Click();

        Assert.Contains("decision-governance-readonly-hint", cut.Markup);
        Assert.DoesNotContain("decision-governance-actions", cut.Markup);
        Assert.DoesNotContain("decision-governance-restore", cut.Markup);
    }

    [Fact]
    public async Task Decisions_ProjectOwnerCanSeeGovernanceActionsAndRestore()
    {
        var (userId, projectId) = AuthenticateAs(MemberRole.Owner);
        var decision = Decision.Create(
            "Owner review",
            "A project decision",
            "Use the approved approach.",
            projectId);
        DbContext.Decisions.Add(decision);
        new ContentWriter().AddVersion(DbContext, decision, "Human", userId.ToString("D"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<DecisionsDialogTestHost>();

        await cut.InvokeAsync(() => cut.Find("[data-testid='decision-open']").Click());
        cut.WaitForAssertion(() =>
            Assert.Contains(cut.FindAll(".mud-expand-panel-header"), header =>
                header.TextContent.Contains("Content history", StringComparison.OrdinalIgnoreCase)));
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Content history", StringComparison.OrdinalIgnoreCase)).Click();

        Assert.Contains("decision-governance-actions", cut.Markup);
        Assert.Contains("decision-governance-restore", cut.Markup);
        Assert.DoesNotContain("decision-governance-readonly-hint", cut.Markup);
    }

    [Fact]
    public void Context_ProjectMemberCanProposeConstraintButCannotActivateRejectOrRestore()
    {
        var (userId, projectId) = AuthenticateAs(MemberRole.Member);
        var constraint = Constraint.Create(
            "Member-proposed constraint",
            ConstraintKind.Must,
            projectId);
        DbContext.Constraints.Add(constraint);
        new ContentWriter().AddVersion(DbContext, constraint, "Human", userId.ToString("D"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Context.Context>();

        Assert.Contains("context-constraint-create", cut.Markup);
        Assert.Contains("Member-proposed constraint", cut.Markup);
        cut.FindAll("button").First(button =>
            button.TextContent.Contains("Content history", StringComparison.OrdinalIgnoreCase)).Click();
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Content history:", StringComparison.OrdinalIgnoreCase)).Click();

        Assert.Contains("context-constraint-governance-readonly-hint", cut.Markup);
        Assert.DoesNotContain("context-constraint-governance-actions", cut.Markup);
        Assert.DoesNotContain("context-constraint-governance-restore", cut.Markup);
    }

    [Fact]
    public void Context_ProjectOwnerCanActivateRejectAndRestoreConstraint()
    {
        var (userId, projectId) = AuthenticateAs(MemberRole.Owner);
        var constraint = Constraint.Create(
            "Owner-review constraint",
            ConstraintKind.Must,
            projectId);
        DbContext.Constraints.Add(constraint);
        new ContentWriter().AddVersion(DbContext, constraint, "Human", userId.ToString("D"));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Context.Context>();

        cut.FindAll("button").First(button =>
            button.TextContent.Contains("Content history", StringComparison.OrdinalIgnoreCase)).Click();
        cut.FindAll(".mud-expand-panel-header").First(header =>
            header.TextContent.Contains("Content history:", StringComparison.OrdinalIgnoreCase)).Click();

        Assert.Contains("context-constraint-governance-actions", cut.Markup);
        Assert.Contains("context-constraint-governance-restore", cut.Markup);
        Assert.DoesNotContain("context-constraint-governance-readonly-hint", cut.Markup);
    }

    [Fact]
    public void Agents_ProjectMemberSeesReadOnlyHintAndNoRuntimeControls()
    {
        // Audit PB-16 (Agents.razor): the model proxy reload/unload actions are hidden from
        // users without the project Administer right, and a read-only hint explains why —
        // the denial is visible instead of a silently inert click.
        AuthenticateAs(MemberRole.Member);

        var cut = Bunit.Render<Features.Agents.Agents>();

        cut.WaitForAssertion(
            () => Assert.NotEmpty(cut.FindAll(".mud-tab")),
            TimeSpan.FromSeconds(10));
        cut.FindAll(".mud-tab").Single(tab =>
            tab.TextContent.Contains("Model runtime", StringComparison.OrdinalIgnoreCase)).Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Contains(
                "Only a project or organization Owner/Admin may decide governance items.",
                cut.Markup,
                StringComparison.Ordinal);
            var buttonTexts = cut.FindAll("button").Select(button => button.TextContent.Trim()).ToList();
            Assert.DoesNotContain("Reload", buttonTexts);
            Assert.DoesNotContain("Unload", buttonTexts);
        });
    }
}
