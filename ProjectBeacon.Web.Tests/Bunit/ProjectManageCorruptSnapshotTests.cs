using System.Security.Claims;
using Bunit;
using Bunit.TestDoubles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ProjectBeacon.Application.Persistence;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-17 (ProjectManage.razor): a corrupt project description history snapshot must
/// keep its benign degradation — the affected revision's preview stays empty — but the parse
/// failure may no longer be silent: it is logged as a warning naming the version.
/// </summary>
public sealed class ProjectManageCorruptSnapshotTests : BUnitRenderBase
{
    private readonly WarningCapture _warnings = new();

    public ProjectManageCorruptSnapshotTests()
    {
        Bunit.Services.AddSingleton<ILoggerProvider>(new CapturingLoggerProvider(_warnings));
    }

    [Fact]
    public async Task ProjectSettings_CorruptDescriptionSnapshot_DegradesToEmptyPreviewAndLogsWarning()
    {
        var user = DbContext.Users.Single();
        var project = DbContext.Projects.Single();
        var org = DbContext.Orgs.Single();
        Bunit.Services.GetRequiredService<BunitAuthenticationStateProvider>()
            .TriggerAuthenticationStateChanged(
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

        var writer = new ContentWriter();
        writer.AddVersion(DbContext, project, "Human", user.Id.ToString("D"));
        await DbContext.SaveChangesAsync(CancellationToken.None);
        var originalRevision = project.Revision;

        project.Update(description: "Current project description.");
        var saved = await writer.SaveAsync(
            DbContext, project, "Human", user.Id.ToString("D"), CancellationToken.None);
        Assert.True(saved.Success, saved.Error);

        // Corrupt the older snapshot directly in the store, the way a data fault would.
        DbContext.Database.ExecuteSqlRaw(
            "UPDATE \"ContentVersions\" SET \"ContentJson\" = '@@corrupt@@' WHERE \"TargetId\" = {0} AND \"Revision\" = {1}",
            project.Id,
            originalRevision);
        DbContext.ChangeTracker.Clear();

        var cut = Bunit.Render<Features.Projects.ProjectManage>();

        cut.FindAll("button").First(button =>
            button.TextContent.Contains("Content history", StringComparison.OrdinalIgnoreCase)).Click();

        cut.WaitForAssertion(() =>
        {
            // Both revisions still list and the intact one still renders its description;
            // only the corrupt revision's preview degrades to empty.
            Assert.Contains("Content history (2)", cut.Markup);
            Assert.Contains("Current project description.", cut.Markup);
            Assert.Contains($"rev. {originalRevision}", cut.Markup);
        });

        lock (_warnings.Warnings)
        {
            Assert.Contains(_warnings.Warnings, warning =>
                warning.Category == typeof(Features.Projects.ProjectManage).FullName
                && warning.Message.Contains("Could not parse project description history snapshot", StringComparison.Ordinal)
                && warning.Message.Contains($"Revision={originalRevision}", StringComparison.Ordinal));
        }
    }

    private sealed class WarningCapture
    {
        public List<(string Category, string Message)> Warnings { get; } = [];
    }

    private sealed class CapturingLoggerProvider(WarningCapture capture) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, capture);

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(string category, WarningCapture capture) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Warning)
                lock (capture.Warnings)
                    capture.Warnings.Add((category, formatter(state, exception)));
        }
    }
}