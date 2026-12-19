using Bunit;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Application.Identity;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Application.Projects;
using ProjectBeacon.Domain.Entities.Identity;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-14: project creation with "initialize on device" waits up to ~20 s for the
/// workstation command (New.razor WaitAsync polls GetCommand every 500 ms). The form must
/// show a real progress indicator during that wait — an indeterminate bar plus a phase
/// caption driven by the actual command status — and return to the idle state on completion.
/// The real handlers run against the shared SQLite database; the test stands in for the
/// workstation daemon by claiming/succeeding the queued command through the domain entity.
/// </summary>
public sealed class NewProjectProgressRenderTests : BUnitRenderBase
{
    public NewProjectProgressRenderTests()
    {
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AUTH_LOCAL_INVITE_ONLY"] = "false"
            })
            .Build());
        Bunit.Services.AddScoped<IAuthorizationService, AuthorizationService>();
        Bunit.Services.AddTransient<ListAdministrableOrgsHandler>(services =>
            new ListAdministrableOrgsHandler(services.GetRequiredService<IBeaconDbFactory>()));
        Bunit.Services.AddSingleton<ITenantContext>(services =>
            services.GetRequiredService<TenantContext>());
        Bunit.Services.AddTransient<CreateProjectHandler>(services => new CreateProjectHandler(
            services.GetRequiredService<IBeaconDbFactory>(),
            services.GetRequiredService<IAuthorizationService>(),
            services.GetRequiredService<ITenantContext>()));
    }

    private void SeedOwnerAndOnlineDevice()
    {
        var user = DbContext.Users.Single();
        var org = DbContext.Orgs.Single();
        DbContext.OrgMembers.Add(OrgMember.Create(org.Id, user.Id, MemberRole.Owner));
        var device = DbContext.DaemonDevices.Single(d => d.UserId == user.Id);
        // A recent heartbeat keeps the device online; projectsRoot feeds the folder field
        // so the create flow attaches a runtime and queues the InitProject command.
        device.Heartbeat(workstationJson: """{"projectsRoot":"projects"}""");
        DbContext.SaveChanges();
    }

    private IRenderedComponent<Features.Projects.New> RenderWithProjectName(string name)
    {
        var cut = Bunit.Render<Features.Projects.New>();
        var nameField = cut.FindComponents<MudBlazor.MudTextField<string>>()
            .Single(f => f.Instance.Label == "Project name");
        cut.InvokeAsync(() => nameField.Instance.ValueChanged.InvokeAsync(name));
        return cut;
    }

    [Fact]
    public void NewProject_DeviceInitialization_ShowsProgressDuringWaitAndCompletes()
    {
        SeedOwnerAndOnlineDevice();
        var cut = RenderWithProjectName("Beacon UX Project");

        var submit = cut.Find("[data-testid='create-project-submit']");
        Assert.False(submit.HasAttribute("disabled"));
        submit.Click();

        // The wait phase: the indeterminate bar and the status caption must be visible
        // while the InitProject command is still queued for the workstation.
        cut.WaitForState(
            () => cut.FindAll("[data-testid='create-project-progress']").Count > 0
                && cut.FindAll("[data-testid='create-project-phase']")
                    .Any(e => e.TextContent.Contains("Waiting for the workstation")),
            TimeSpan.FromSeconds(15));
        Assert.True(cut.Find("[data-testid='create-project-submit']").HasAttribute("disabled"));

        // The workstation (stood in by the test) completes the command.
        var command = DbContext.WorkstationCommands.Single();
        Assert.Equal(WorkstationCommandKind.InitProject, command.Kind);
        command.Succeed("{}");
        DbContext.SaveChanges();

        // Completed state: the progress UI is gone and the form is idle again.
        cut.WaitForState(
            () => cut.FindAll("[data-testid='create-project-progress']").Count == 0
                && cut.FindAll("[data-testid='create-project-phase']").Count == 0,
            TimeSpan.FromSeconds(15));
        Assert.False(cut.Find("[data-testid='create-project-submit']").HasAttribute("disabled"));
        Assert.Contains(DbContext.Projects, p => p.Name == "Beacon UX Project");
    }

    [Fact]
    public void NewProject_DeviceInitialization_PhaseFollowsRealCommandStatus()
    {
        SeedOwnerAndOnlineDevice();
        var cut = RenderWithProjectName("Beacon Phase Project");

        cut.Find("[data-testid='create-project-submit']").Click();

        cut.WaitForState(
            () => cut.FindAll("[data-testid='create-project-phase']")
                .Any(e => e.TextContent.Contains("Waiting for the workstation")),
            TimeSpan.FromSeconds(15));

        // The daemon claims the command: the caption must follow the real status.
        var command = DbContext.WorkstationCommands.Single();
        command.Claim(TimeSpan.FromMinutes(5));
        DbContext.SaveChanges();

        cut.WaitForState(
            () => cut.FindAll("[data-testid='create-project-phase']")
                .Any(e => e.TextContent.Contains("Initializing the project on the workstation")),
            TimeSpan.FromSeconds(15));

        command.Succeed("{}");
        DbContext.SaveChanges();

        cut.WaitForState(
            () => cut.FindAll("[data-testid='create-project-progress']").Count == 0,
            TimeSpan.FromSeconds(15));
        Assert.Contains(DbContext.Projects, p => p.Name == "Beacon Phase Project");
    }
}