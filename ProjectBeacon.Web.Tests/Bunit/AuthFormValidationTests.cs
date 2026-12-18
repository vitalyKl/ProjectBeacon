using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using ProjectBeacon.Web.Features.Auth;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-02/PB-03: the auth forms validate client-side with localized inline errors instead of
/// silently doing nothing, and the cookie-login pages map the rate-limit rejection to a readable
/// message (the 429 redirect itself is covered by AuthRateLimiter).
/// </summary>
public sealed class AuthFormValidationTests : BUnitRenderBase
{
    public AuthFormValidationTests()
    {
        // Register/Reset/Forgot inject HttpClient; the negative tests never call it, but DI must
        // resolve it for the component to construct.
        Bunit.Services.AddSingleton(new HttpClient());
        // ControlLogin is host-gated; point the control host at the bUnit navigation host.
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Control:Host"] = "localhost"
            })
            .Build());
    }

    private static void ClickButton<T>(IRenderedComponent<T> fragment, string text)
        where T : IComponent =>
        fragment.FindAll("button")
            .Single(b => string.Equals(b.TextContent.Trim(), text, StringComparison.Ordinal))
            .Click();

    [Fact]
    public void Register_EmptyFields_ShowsAllRequiredErrors()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/register?token=test-invite-token");
        var cut = Bunit.Render<Register>();

        ClickButton(cut, "Create account");

        cut.WaitForAssertion(() =>
        {
            Assert.Contains("Enter a username.", cut.Markup);
            Assert.Contains("Enter an email address.", cut.Markup);
            Assert.Contains("Enter a password.", cut.Markup);
        });
    }

    [Fact]
    public async Task Register_ShortPassword_ShowsTooShortError()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/register?token=test-invite-token");
        var cut = Bunit.Render<Register>();

        var login = cut.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "Username");
        var email = cut.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "Email");
        var password = cut.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "Password");
        await cut.InvokeAsync(() => login.Instance.ValueChanged.InvokeAsync("tester"));
        await cut.InvokeAsync(() => email.Instance.ValueChanged.InvokeAsync("t@example.com"));
        await cut.InvokeAsync(() => password.Instance.ValueChanged.InvokeAsync("short"));

        ClickButton(cut, "Create account");

        cut.WaitForAssertion(() => Assert.Contains("Password must be at least 8 characters.", cut.Markup));
    }

    [Fact]
    public async Task Reset_ShortPassword_ShowsTooShortError()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/reset?token=test-reset-token");
        var cut = Bunit.Render<Reset>();

        var password = cut.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "New password");
        await cut.InvokeAsync(() => password.Instance.ValueChanged.InvokeAsync("short"));

        ClickButton(cut, "Set a new password");

        cut.WaitForAssertion(() => Assert.Contains("Password must be at least 8 characters.", cut.Markup));
    }

    [Fact]
    public void Forgot_EmptyEmail_ShowsRequiredError()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/forgot");
        var cut = Bunit.Render<Forgot>();

        ClickButton(cut, "Forgot password");

        cut.WaitForAssertion(() => Assert.Contains("Enter an email address.", cut.Markup));
    }

    [Fact]
    public void Login_RateLimitedError_ShowsLocalizedError()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/login?error=rate_limited");
        var cut = Bunit.Render<Login>();

        cut.WaitForAssertion(() =>
            Assert.Contains("Too many attempts. Please wait a moment and try again.", cut.Markup));
    }

    [Fact]
    public void Login_RequiredFieldsRenderNativeRequiredAttribute()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/login");
        var cut = Bunit.Render<Login>();

        Assert.True(cut.Find("input[name='login']").HasAttribute("required"));
        Assert.True(cut.Find("input[name='password']").HasAttribute("required"));
    }

    [Fact]
    public void ControlLogin_RateLimitedError_ShowsLocalizedError()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/control/login?error=rate_limited");
        var cut = Bunit.Render<ControlLogin>();

        cut.WaitForAssertion(() =>
            Assert.Contains("Too many attempts. Please wait a moment and try again.", cut.Markup));
    }
}