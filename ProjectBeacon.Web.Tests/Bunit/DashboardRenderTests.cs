using Bunit;

namespace ProjectBeacon.Web.Tests.Bunit;

public sealed class DashboardRenderTests : BUnitRenderBase
{
    [Fact]
    public void Dashboard_RecentActivityUsesBrowserTimezoneMarkup()
    {
        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Dashboard.Dashboard>();

        var timestamps = cut.FindAll(".beacon-activity-row time[data-local-time]");
        Assert.NotEmpty(timestamps);
        Assert.All(timestamps, timestamp =>
            Assert.Equal("g", timestamp.GetAttribute("data-local-time-format")));
    }

    [Fact]
    public void Dashboard_CurrentlyRunningListsInProgressTask_ForAuthenticatedMember()
    {
        var cut = Bunit.RenderComponent<ProjectBeacon.Web.Features.Dashboard.Dashboard>();

        // The dashboard load is asynchronous. The seeded InProgress task must
        // appear in the "Currently running" panel for the authenticated member.
        // Regression guard: ListTasksByStatusCommand must carry the caller's
        // ActorContext; without it the Task/Read authorization check rejects an
        // anonymous actor and the panel stays empty (plus a spurious permission
        // toast) for every role.
        cut.WaitForState(() => cut.FindAll("a.beacon-run-row").Count > 0, TimeSpan.FromSeconds(10));

        var rows = cut.FindAll("a.beacon-run-row");
        Assert.Contains(rows, row => row.TextContent.Contains("Task Two"));
    }
}
