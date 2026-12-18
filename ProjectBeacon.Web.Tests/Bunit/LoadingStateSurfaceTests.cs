using System.Security.Claims;
using Bunit;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Admin;
using ProjectBeacon.Domain.Entities.Agents;
using ProjectBeacon.Domain.Entities.Projects;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-13/PB-15: a surface must show the shared LoadingState while its data is still
/// loading — never the empty/"nothing here" state — and only fall back to the empty state
/// after the load completes with a genuinely empty result. Backlog/Board/Dashboard also
/// replace their hand-rolled MudProgressLinear with LoadingState.
///
/// The initial load is held mid-flight with GatedAuthenticationStateProvider: every page
/// resolves the caller as its first await in OnInitializedAsync, so arming the gate before
/// Render keeps the component in its loading state (Blazor renders the intermediate state
/// while OnInitializedAsync yields — ComponentBase.RunInitAndSetParametersAsync calls
/// StateHasChanged before awaiting the init task). Release() lets the real handlers finish,
/// and the tests then assert the loaded state. The empty-state assertions run against the
/// real in-memory database, so "empty" is only shown once the load truly returned nothing.
/// </summary>
public sealed class LoadingStateSurfaceTests : BUnitRenderBase
{
    /// <summary>
    /// Registers a gate as the abstract AuthenticationStateProvider after the base provider,
    /// so the last registration wins for the pages' injected AuthenticationStateProvider.
    /// </summary>
    private GatedAuthenticationStateProvider UseGatedAuth(params Claim[] extraClaims)
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim("isAdmin", "false"),
            new Claim("project_id", project.Id.ToString()),
            new Claim("org_id", org.Id.ToString())
        };
        claims.AddRange(extraClaims);
        var gate = new GatedAuthenticationStateProvider(
            new ClaimsPrincipal(new ClaimsIdentity(claims, "TestAuth")));
        Bunit.Services.AddSingleton<AuthenticationStateProvider>(gate);
        return gate;
    }

    [Fact]
    public void Dashboard_LoadingStateShownWhileInitialLoadInFlight()
    {
        var gate = UseGatedAuth();
        gate.ArmBlocking();

        var cut = Bunit.Render<Features.Dashboard.Dashboard>();

        Assert.NotEmpty(cut.FindAll(".beacon-loader"));
        // PB-15: the hand-rolled MudProgressLinear must be gone in favour of LoadingState.
        Assert.DoesNotContain("mud-progress-linear", cut.Markup);

        gate.Release();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("a.beacon-run-row")), TimeSpan.FromSeconds(10));
        Assert.Empty(cut.FindAll(".beacon-loader"));
    }

    [Fact]
    public void Backlog_LoadingStateShownWhileInitialLoadInFlight()
    {
        var gate = UseGatedAuth();
        gate.ArmBlocking();

        var cut = Bunit.Render<Features.Backlog.Backlog>();

        Assert.NotEmpty(cut.FindAll(".beacon-loader"));
        // PB-15: the hand-rolled MudProgressLinear must be gone in favour of LoadingState.
        Assert.DoesNotContain("mud-progress-linear", cut.Markup);
        // PB-13 guard: the empty state must not appear while the load is in flight.
        Assert.DoesNotContain("No tasks found.", cut.Markup);

        gate.Release();
        cut.WaitForAssertion(() => Assert.Contains("Task One", cut.Markup), TimeSpan.FromSeconds(10));
        Assert.Empty(cut.FindAll(".beacon-loader"));
    }

    [Fact]
    public void Board_LoadingStateShownWhileInitialLoadInFlight()
    {
        var gate = UseGatedAuth();
        gate.ArmBlocking();

        var cut = Bunit.Render<Features.Board.Board>();

        Assert.NotEmpty(cut.FindAll(".beacon-loader"));
        // PB-15: the hand-rolled MudProgressLinear must be gone in favour of LoadingState.
        Assert.DoesNotContain("mud-progress-linear", cut.Markup);

        gate.Release();
        cut.WaitForAssertion(() => Assert.Contains("kanban-board", cut.Markup), TimeSpan.FromSeconds(10));
        Assert.Empty(cut.FindAll(".beacon-loader"));
    }

    [Fact]
    public void AgentProviderConnections_LoadingStateThenEmptyStateAfterLoad()
    {
        var gate = UseGatedAuth();
        gate.ArmBlocking();

        var cut = Bunit.Render<Features.Settings.AgentProviderConnections>();

        Assert.NotEmpty(cut.FindAll(".beacon-loader"));
        // PB-13: the "no connections" state must not flash before the list loads.
        Assert.DoesNotContain("No connections yet.", cut.Markup);

        gate.Release();
        // The seeded database has no provider connections: the empty state is correct,
        // but only after the load completed.
        cut.WaitForAssertion(() => Assert.Contains("No connections yet.", cut.Markup), TimeSpan.FromSeconds(10));
        Assert.Empty(cut.FindAll(".beacon-loader"));
    }

    [Fact]
    public void AgentProviderConnections_LoadingStateThenRowsWhenConnectionExists()
    {
        var user = DbContext.Users.Single();
        DbContext.AgentProviderConnections.Add(
            AgentProviderConnection.Create(user.Id, "openai", "gpt-4.1", null, null));
        DbContext.SaveChanges();

        var gate = UseGatedAuth();
        gate.ArmBlocking();

        var cut = Bunit.Render<Features.Settings.AgentProviderConnections>();

        Assert.NotEmpty(cut.FindAll(".beacon-loader"));
        Assert.DoesNotContain("openai/gpt-4.1", cut.Markup);

        gate.Release();
        cut.WaitForAssertion(() => Assert.Contains("openai/gpt-4.1", cut.Markup), TimeSpan.FromSeconds(10));
        Assert.DoesNotContain("No connections yet.", cut.Markup);
        Assert.Empty(cut.FindAll(".beacon-loader"));
    }

    [Fact]
    public void ContextCostReport_LoadingStateShownWhileTasksLoad()
    {
        var project = DbContext.Projects.Single();
        var gate = UseGatedAuth();
        gate.ArmBlocking();

        var cut = Bunit.Render<Features.Reports.ContextCostReport>(
            parameters => parameters.Add(component => component.ProjectId, project.Id));

        Assert.NotEmpty(cut.FindAll(".beacon-loader"));
        // PB-13: the "no tasks" state must not flash before the task list loads.
        Assert.DoesNotContain("No tasks are available", cut.Markup);

        gate.Release();
        cut.WaitForAssertion(
            () => Assert.NotEmpty(cut.FindAll(".beacon-report-task-select")),
            TimeSpan.FromSeconds(10));
        Assert.Empty(cut.FindAll(".beacon-loader"));
    }

    [Fact]
    public void ContextCostReport_EmptyStateShownOnlyAfterLoadForProjectWithoutTasks()
    {
        var org = DbContext.Orgs.Single();
        var user = DbContext.Users.Single();
        var emptyProject = Project.Create("EmptyProject", null, org.Id);
        DbContext.Projects.Add(emptyProject);
        DbContext.ProjectMembers.Add(ProjectMember.Create(emptyProject.Id, user.Id, MemberRole.Owner));
        DbContext.SaveChanges();

        var cut = Bunit.Render<Features.Reports.ContextCostReport>(
            parameters => parameters.Add(component => component.ProjectId, emptyProject.Id));

        // The load completes with a genuinely empty task list: now the empty state is correct.
        cut.WaitForAssertion(() =>
        {
            Assert.Contains("No tasks are available for this project.", cut.Markup);
            Assert.Empty(cut.FindAll(".beacon-loader"));
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Agents_LoadingStateShownWhileInitialLoadInFlight()
    {
        var gate = UseGatedAuth();
        gate.ArmBlocking();

        var cut = Bunit.Render<Features.Agents.Agents>();

        Assert.NotEmpty(cut.FindAll(".beacon-loader"));
        // PB-13: neither the "no project" text nor the (data-free) tabs may render mid-load.
        Assert.DoesNotContain("No project available. Create a project first.", cut.Markup);
        Assert.DoesNotContain("mud-tabs", cut.Markup);

        gate.Release();
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll(".mud-tabs")), TimeSpan.FromSeconds(10));
        Assert.Empty(cut.FindAll(".beacon-loader"));
    }

    [Fact]
    public void Settings_LoadingStateShownWhileDataPanelsLoad()
    {
        var gate = UseGatedAuth();
        gate.ArmBlocking();

        var cut = Bunit.Render<Features.Settings.Settings>();

        // The data-dependent panels (authenticator, chat model) show the loader...
        Assert.NotEmpty(cut.FindAll(".beacon-loader"));
        // ...instead of the "authenticator off" false state or the empty chat-model form.
        Assert.DoesNotContain("Turn on authenticator", cut.Markup);
        Assert.DoesNotContain("Chat model", cut.Markup);
        // The static Preferences tab does not depend on the handlers and stays visible.
        Assert.Contains("settings-preferences-tab", cut.Markup);

        gate.Release();
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll(".beacon-loader"));
            // The seeded user has no TOTP: the "off" state is correct only after the load.
            Assert.Contains("Turn on authenticator", cut.Markup);
            Assert.Contains("Chat model", cut.Markup);
        }, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void Security_LoadingStateShownWhileOperatorSecurityLoads()
    {
        Bunit.Services.AddScoped<IAdminGate, DatabaseAdminGate>();
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Control:Host"] = "localhost"
            })
            .Build());

        var user = DbContext.Users.Single();
        user.AssignOperatorRole(nameof(OperatorRole.SystemAdministrator));
        DbContext.SaveChanges();

        var gate = new GatedAuthenticationStateProvider(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new Claim("isAdmin", "true"),
            new Claim("control_plane", "true")
        ], "TestAuth")));
        Bunit.Services.AddSingleton<AuthenticationStateProvider>(gate);
        gate.ArmBlocking();

        var cut = Bunit.Render<Features.Admin.Security>();

        Assert.NotEmpty(cut.FindAll(".beacon-loader"));
        // PB-13: the "no permission" alert must not flash while the gate/status load.
        Assert.DoesNotContain("You do not have permission", cut.Markup);

        gate.Release();
        cut.WaitForAssertion(() =>
        {
            Assert.Empty(cut.FindAll(".beacon-loader"));
            // The seeded operator has no TOTP: the setup prompt is correct only after the load.
            Assert.Contains("Protect operator actions", cut.Markup);
        }, TimeSpan.FromSeconds(10));
    }
}