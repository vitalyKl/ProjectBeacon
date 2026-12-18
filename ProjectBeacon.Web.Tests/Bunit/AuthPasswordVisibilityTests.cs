using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MudBlazor;
using ProjectBeacon.Web.Features.Auth;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-05: the auth password fields and the bootstrap token field offer a show/hide toggle
/// (MudTextField has no built-in one, so an end-adornment icon button flips InputType), carry the
/// HTML autocomplete hints password managers rely on, and state the only real password requirement
/// (minimum length of 8 characters) as helper text — no complexity rules are invented.
/// </summary>
public sealed class AuthPasswordVisibilityTests : BUnitRenderBase
{
    public AuthPasswordVisibilityTests()
    {
        // Register/Reset/Bootstrap inject HttpClient; the render tests never call it, but DI must
        // resolve it for the components to construct.
        Bunit.Services.AddSingleton(new HttpClient());
        // Bootstrap is host-gated; point the control host at the bUnit navigation host.
        Bunit.Services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Control:Host"] = "localhost"
            })
            .Build());
    }

    [Fact]
    public void Register_Inputs_RenderAutocompleteAttributesOnInnerInput()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/register?token=test-invite-token");
        var cut = Bunit.Render<Register>();

        var login = cut.Find("input[autocomplete='username']");
        var email = cut.Find("input[autocomplete='email']");
        var password = cut.Find("input[autocomplete='new-password']");

        Assert.Equal("text", login.GetAttribute("type"));
        Assert.Equal("text", email.GetAttribute("type"));
        Assert.Equal("password", password.GetAttribute("type"));
    }

    [Fact]
    public void Register_PasswordField_ShowsMinimumLengthHint()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/register?token=test-invite-token");
        var cut = Bunit.Render<Register>();

        Assert.Contains("Choose a password with at least 8 characters.", cut.Markup);
    }

    [Fact]
    public void Register_ToggleVisibility_FlipsInputTypeAndToggleLabel()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/register?token=test-invite-token");
        var cut = Bunit.Render<Register>();

        var passwordField = cut.FindComponents<MudTextField<string>>().Single(f => f.Instance.Label == "Password");
        Assert.Equal(InputType.Password, passwordField.Instance.InputType);
        Assert.Equal("password", cut.Find("input[autocomplete='new-password']").GetAttribute("type"));

        cut.Find("button[aria-label='Show password']").Click();

        // bUnit element references re-resolve their selector on each access, so the assertions
        // re-query by the autocomplete attribute, which survives the InputType flip.
        cut.WaitForAssertion(() =>
        {
            Assert.Equal(InputType.Text, passwordField.Instance.InputType);
            Assert.Equal("text", cut.Find("input[autocomplete='new-password']").GetAttribute("type"));
            Assert.NotNull(cut.Find("button[aria-label='Hide password']"));
        });

        cut.Find("button[aria-label='Hide password']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal(InputType.Password, passwordField.Instance.InputType);
            Assert.Equal("password", cut.Find("input[autocomplete='new-password']").GetAttribute("type"));
        });
    }

    [Fact]
    public void Reset_PasswordField_HasAutocompleteHintAndToggle()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/reset?token=test-reset-token");
        var cut = Bunit.Render<Reset>();

        Assert.Equal("new-password", cut.Find("input[autocomplete='new-password']").GetAttribute("autocomplete"));
        Assert.Equal("password", cut.Find("input[autocomplete='new-password']").GetAttribute("type"));
        Assert.Contains("Choose a password with at least 8 characters.", cut.Markup);

        cut.Find("button[aria-label='Show password']").Click();
        cut.WaitForAssertion(() =>
            Assert.Equal("text", cut.Find("input[autocomplete='new-password']").GetAttribute("type")));

        cut.Find("button[aria-label='Hide password']").Click();
        cut.WaitForAssertion(() =>
            Assert.Equal("password", cut.Find("input[autocomplete='new-password']").GetAttribute("type")));
    }

    [Fact]
    public void Bootstrap_TokenField_TogglesVisibility()
    {
        Bunit.Services.GetRequiredService<NavigationManager>().NavigateTo("/control/bootstrap");
        var cut = Bunit.Render<Bootstrap>();

        // The token field is the only text input on the initial bootstrap state.
        Assert.Equal("password", cut.Find("input").GetAttribute("type"));

        cut.Find("button[aria-label='Show token']").Click();

        cut.WaitForAssertion(() =>
        {
            Assert.Equal("text", cut.Find("input").GetAttribute("type"));
            Assert.NotNull(cut.Find("button[aria-label='Hide token']"));
        });

        cut.Find("button[aria-label='Hide token']").Click();

        cut.WaitForAssertion(() => Assert.Equal("password", cut.Find("input").GetAttribute("type")));
    }
}