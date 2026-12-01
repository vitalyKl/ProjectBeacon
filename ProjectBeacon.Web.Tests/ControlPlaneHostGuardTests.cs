namespace ProjectBeacon.Web.Tests;

using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using ProjectBeacon.Web.Authentication;

public sealed class ControlPlaneHostGuardTests
{
    [Fact]
    public void ControlHostname_IsAllowed()
    {
        var navigation = Navigation(
            "https://control.projectbeacon.tech/",
            "https://control.projectbeacon.tech/admin/audit");

        Assert.True(ControlPlaneHostGuard.IsCurrentHost(
            navigation, Configuration("control.projectbeacon.tech")));
    }

    [Fact]
    public void CustomerHostname_IsRejectedEvenForControlRoute()
    {
        var navigation = Navigation(
            "https://app.projectbeacon.tech/",
            "https://app.projectbeacon.tech/admin/audit");

        Assert.False(ControlPlaneHostGuard.IsCurrentHost(
            navigation, Configuration("control.projectbeacon.tech")));
    }

    [Fact]
    public void LocalControlHostname_IsConfigurable()
    {
        var navigation = Navigation(
            "http://control.localhost:5083/",
            "http://control.localhost:5083/control/login");

        Assert.True(ControlPlaneHostGuard.IsCurrentHost(
            navigation, Configuration("control.localhost")));
    }

    [Theory]
    [InlineData("https://app.projectbeacon.tech/dashboard", true)]
    [InlineData("https://app.projectbeacon.tech/login", true)]
    [InlineData("https://app.projectbeacon.tech/admin/audit", false)]
    [InlineData("https://app.projectbeacon.tech/control/login", false)]
    [InlineData("https://control.projectbeacon.tech/dashboard", false)]
    [InlineData("https://other.projectbeacon.tech/dashboard", false)]
    public void CustomerMode_BlocksWrongHostAndControlRoutes(string uri, bool expected)
    {
        var navigation = Navigation("https://app.projectbeacon.tech/", uri);
        var configuration = Configuration(
            "control.projectbeacon.tech",
            "customer",
            "app.projectbeacon.tech");

        Assert.Equal(expected, ControlPlaneHostGuard.IsRouteAllowed(navigation, configuration));
    }

    [Theory]
    [InlineData("https://control.projectbeacon.tech/admin/audit", true)]
    [InlineData("https://control.projectbeacon.tech/control/login", true)]
    [InlineData("https://control.projectbeacon.tech/dashboard", false)]
    [InlineData("https://control.projectbeacon.tech/v1/tasks", false)]
    [InlineData("https://app.projectbeacon.tech/dashboard", false)]
    [InlineData("https://app.projectbeacon.tech/admin/audit", false)]
    public void ControlMode_BlocksCustomerRoutesAndWrongHosts(string uri, bool expected)
    {
        var navigation = Navigation("https://control.projectbeacon.tech/", uri);
        var configuration = Configuration(
            "control.projectbeacon.tech",
            "control",
            "app.projectbeacon.tech");

        Assert.Equal(expected, ControlPlaneHostGuard.IsRouteAllowed(navigation, configuration));
    }

    [Theory]
    [InlineData("https://app.projectbeacon.tech/dashboard", true)]
    [InlineData("https://app.projectbeacon.tech/admin/audit", false)]
    [InlineData("https://control.projectbeacon.tech/admin/audit", true)]
    [InlineData("https://control.projectbeacon.tech/dashboard", false)]
    public void CombinedMode_PreservesLegacyHostSeparation(string uri, bool expected)
    {
        var navigation = Navigation("https://app.projectbeacon.tech/", uri);
        var configuration = Configuration("control.projectbeacon.tech");

        Assert.Equal(expected, ControlPlaneHostGuard.IsRouteAllowed(navigation, configuration));
    }

    [Fact]
    public void UnknownDeploymentMode_FailsClosed()
    {
        var navigation = Navigation(
            "https://app.projectbeacon.tech/",
            "https://app.projectbeacon.tech/dashboard");

        Assert.False(ControlPlaneHostGuard.IsRouteAllowed(
            navigation,
            Configuration("control.projectbeacon.tech", "unknown", "app.projectbeacon.tech")));
    }

    [Fact]
    public void CustomerMode_FailsClosedWithoutConfiguredCustomerHost()
    {
        var navigation = Navigation(
            "https://app.projectbeacon.tech/",
            "https://app.projectbeacon.tech/dashboard");

        Assert.False(ControlPlaneHostGuard.IsRouteAllowed(
            navigation,
            Configuration("control.projectbeacon.tech", "customer")));
    }

    private static IConfiguration Configuration(
        string controlHost,
        string? deploymentMode = null,
        string? customerHost = null)
    {
        var values = new Dictionary<string, string?>
        {
            ["Control:Host"] = controlHost
        };
        if (deploymentMode is not null)
            values["Control:DeploymentMode"] = deploymentMode;
        if (customerHost is not null)
            values["Control:CustomerHost"] = customerHost;

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static TestNavigationManager Navigation(string baseUri, string uri)
    {
        var target = new Uri(uri, UriKind.Absolute);
        var targetBaseUri = new UriBuilder(target.Scheme, target.Host, target.Port)
        {
            Path = "/",
            Query = string.Empty,
            Fragment = string.Empty
        };
        return new TestNavigationManager(targetBaseUri.Uri.AbsoluteUri, uri);
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager(string baseUri, string uri) => Initialize(baseUri, uri);

        protected override void NavigateToCore(string uri, bool forceLoad)
        {
        }
    }
}
