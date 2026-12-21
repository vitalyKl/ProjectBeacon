using ProjectBeacon.Application;
using ProjectBeacon.Application.Common;
using ProjectBeacon.Application.Organizations;
using ProjectBeacon.Domain.Entities.Devices;
using ProjectBeacon.Domain.Entities.Identity;
using Organization = ProjectBeacon.Domain.Entities.Identity.Org;
using ProjectBeacon.Domain.Entities.Projects;
using ProjectBeacon.Domain.Entities.Tasks;
using ProjectBeacon.Domain.Enums;
using ProjectBeacon.Infrastructure;
using ProjectBeacon.Infrastructure.Data;
using ProjectBeacon.Infrastructure.Audit;
using ProjectBeacon.Application.Audit;
using ProjectBeacon.Infrastructure.Attachments;
using ProjectBeacon.Application.Mail;
using ProjectBeacon.Web;
using ProjectBeacon.Web.Shared;
using Bunit;
using Bunit.TestDoubles;
using TestContext = Bunit.BunitContext; // bUnit 2 renamed TestContext to BunitContext; the alias keeps existing signatures.
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using MudBlazor;
using MudBlazor.Services;
using System.Security.Claims;

namespace ProjectBeacon.Web.Tests.Bunit;

using Application.Persistence;

public abstract class BUnitRenderBase : IAsyncDisposable
{
    private readonly SqliteConnection _sqliteConnection;
    private readonly DbContextOptions<BeaconDbContext> _options;
    private TestContext _bunit;

    protected TestContext Bunit => _bunit;
    protected BeaconDbContext DbContext => _dbContext;

    private readonly BeaconDbContext _dbContext;
    private readonly System.Globalization.CultureInfo _previousCulture;
    private readonly System.Globalization.CultureInfo _previousUICulture;

    protected BUnitRenderBase()
    {
        // The render tests assert English resource strings; the host machine's
        // culture must not leak into them. The process-wide default is set once
        // at module init (TestCultureInitializer); here the current thread is
        // pinned and the previous value remembered for DisposeAsync, so a later
        // test on the same thread does not inherit this one's culture.
        _previousCulture = System.Globalization.CultureInfo.CurrentCulture;
        _previousUICulture = System.Globalization.CultureInfo.CurrentUICulture;
        var testCulture = new System.Globalization.CultureInfo("en");
        System.Globalization.CultureInfo.CurrentCulture = testCulture;
        System.Globalization.CultureInfo.CurrentUICulture = testCulture;

        _sqliteConnection = new SqliteConnection("Data Source=:memory:");
        _sqliteConnection.Open();

        _options = new DbContextOptionsBuilder<BeaconDbContext>()
          .UseSqlite(_sqliteConnection)
          .Options;

        var tenant = new TenantContext();
        tenant.Assign(null, null, true);

        _dbContext = new BeaconDbContext(_options, tenant);
        _dbContext.Database.EnsureCreated();

        using var scope = TenantScope.EnterUnscoped();
        SeedData(_dbContext);

        _bunit = new TestContext();
        _bunit.JSInterop.Mode = JSRuntimeMode.Loose;
        _bunit.Services.AddOptions();
        _bunit.Services.AddDbContext<BeaconDbContext>(o => o.UseSqlite(_sqliteConnection));
        _bunit.Services.AddScoped<IDbContextFactory<BeaconDbContext>, BeaconDbFactory>(_ => new BeaconDbFactory(_options, tenant));
        _bunit.Services.AddScoped<IBeaconDbFactory>(sp => (IBeaconDbFactory)sp.GetRequiredService<IDbContextFactory<BeaconDbContext>>());
        _bunit.Services.AddApplicationPorts();
        _bunit.Services.AddScoped<IAuditWriter, EfAuditWriter>();
        _bunit.Services.AddScoped<IAttachmentService, FakeAttachmentService>();
        _bunit.Services.AddScoped<IOrganizationDataExportService, DisabledOrganizationDataExportService>();
        _bunit.Services.AddApplicationHandlers();
        _bunit.Services.AddMudServices();
        _bunit.Services.AddUiNotifications();
        _bunit.Services.AddLocalization();
        _bunit.Services.AddLogging();
        _bunit.Services.AddHttpContextAccessor();
        _bunit.Services.AddScoped<ProjectBeacon.Web.Theme.BeaconThemeState>();
        _bunit.Services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskDetailState>();
        _bunit.Services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskWorkspaceState>();
        _bunit.Services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskReviewersState>();
        _bunit.Services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskProposalsState>();
        _bunit.Services.AddScoped<ProjectBeacon.Web.Features.Tasks.TaskContentHistoryState>();
        _bunit.Services.AddSingleton(tenant);
        _bunit.Services.AddSingleton<ITenantContext>(tenant);
        _bunit.Services.AddScoped(_ => TenantScope.EnterUnscoped());

        var authProvider = new BunitAuthenticationStateProvider();
        _bunit.Services.AddSingleton<AuthenticationStateProvider>(authProvider);
        _bunit.Services.AddSingleton(authProvider);

        _bunit.Services.AddSingleton<IEmailSender, FakeEmailSender>();
        _bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        _bunit.Services.AddSingleton<IHostEnvironment>(new TestHostEnvironment("Testing"));

        var seededUserId = _dbContext.Users.Select(user => user.Id).Single();
        var seededProject = _dbContext.Projects.Select(project => new { project.Id, project.OrgId }).Single();
        authProvider.TriggerAuthenticationStateChanged(
          "tester",
          Array.Empty<string>(),
          new[]
          {
        new Claim(ClaimTypes.NameIdentifier, seededUserId.ToString()),
        new Claim("isAdmin", "false"),
        new Claim("project_id", seededProject.Id.ToString()),
        new Claim("org_id", seededProject.OrgId.ToString())
          },
          "TestAuth");
    }

    private static void SeedData(BeaconDbContext context)
    {
        var org = Organization.Create("Acme");
        context.Orgs.Add(org);

        var user = User.Create("tester", "t@example.com", "pw_hashed");
        context.Users.Add(user);

        var project = Project.Create("TestProject", null, org.Id);
        context.Projects.Add(project);

        context.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));

        context.Labels.Add(Label.Create("UX", "#405189", project.Id));
        context.Labels.Add(Label.Create("API", "#326800", project.Id, "src/api"));

        var task1 = TaskItem.Create("Task One", project.Id);
        context.Tasks.Add(task1);

        var task2 = TaskItem.Create("Task Two", project.Id);
        task2.TransitionTo(TaskItemStatus.InProgress);
        context.Tasks.Add(task2);

        var task3 = TaskItem.Create("Task Three", project.Id);
        task3.SetReviewNotes("Reviewed and approved.");
        task3.TransitionTo(TaskItemStatus.Done);
        context.Tasks.Add(task3);

        var device = DaemonDevice.Create("test-device-1", user.Id, "fp123", "hash1", "bcd_test");
        context.Set<DaemonDevice>().Add(device);

        context.SaveChanges();
    }

    public async ValueTask DisposeAsync()
    {
        // Dispose the renderer first so component timers/poll loops and scoped
        // DbContexts stop while the shared in-memory SQLite connection is still open.
        // Disposing the connection first races outstanding SQLite command cleanup on
        // Windows (SqliteConnection.Close can observe a prepared-statement collection
        // being modified by a poll that is concurrently being torn down).
        // bUnit 2's BunitContext also owns IAsyncDisposable services (MudBlazor
        // registers several), so the synchronous Dispose path throws here.
        await _bunit.DisposeAsync();
        _dbContext.Dispose();
        _sqliteConnection.Dispose();
        // xunit v3 disposes the test class on the same thread that ran it, so
        // restoring here returns the thread to the culture the harness had.
        System.Globalization.CultureInfo.CurrentCulture = _previousCulture;
        System.Globalization.CultureInfo.CurrentUICulture = _previousUICulture;
    }

    private sealed class TestHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string ApplicationName { get; set; } = "BeaconTests";
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
        public string EnvironmentName { get; set; } = environmentName;
    }
}

public sealed class FakeEmailSender : IEmailSender
{
    public bool IsConfigured => true;
    public System.Threading.Tasks.Task SendAsync(string to, string subject, string textBody, System.Threading.CancellationToken ct = default) => System.Threading.Tasks.Task.CompletedTask;
}


internal sealed class FakeAttachmentService : IAttachmentService
{
    public Task<TaskAttachmentDto?> UploadTaskAsync(
        Guid projectId, Guid taskId, ProjectBeacon.Application.Authorization.ActorContext actor,
        Stream content, string fileName, string? contentType, long? length, CancellationToken ct = default)
        => Task.FromResult<TaskAttachmentDto?>(null);

    public Task<IReadOnlyList<TaskAttachmentDto>> ListTaskAsync(
        Guid projectId, Guid taskId, ProjectBeacon.Application.Authorization.ActorContext actor,
        CancellationToken ct = default)
        => Task.FromResult<IReadOnlyList<TaskAttachmentDto>>([]);

    public Task<(TaskAttachmentDto Attachment, byte[] Content)?> ReadTaskAsync(
        Guid projectId, Guid taskId, Guid attachmentId,
        ProjectBeacon.Application.Authorization.ActorContext actor,
        CancellationToken ct = default, long? maxBytes = null)
        => Task.FromResult<(TaskAttachmentDto Attachment, byte[] Content)?>(null);
}

internal sealed class DisabledOrganizationDataExportService : IOrganizationDataExportService
{
    public Task<bool> CanExportAsync(
        Guid orgId,
        ProjectBeacon.Application.Authorization.ActorContext actor,
        CancellationToken ct = default) =>
        Task.FromResult(false);

    public Task<Result<OrganizationDataExport>> ExportAsync(
        Guid orgId,
        ProjectBeacon.Application.Authorization.ActorContext actor,
        CancellationToken ct = default) =>
        throw new NotSupportedException("Organization export is disabled in BUnit render tests.");
}
