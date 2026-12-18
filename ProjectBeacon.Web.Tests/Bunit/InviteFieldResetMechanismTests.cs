using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Batch-4a cold-review finding: ProjectMembersPanel.SendInvite clears _inviteEmail after a
/// successful invite. MudForm.ValidateAsync marks every field Touched, and MudBaseInput
/// re-validates a Touched field when its Value changes from the parent
/// (OnValueParameterChangedAsync), so the required error reappears under the success alert.
/// These tests reproduce that mechanism in isolation and verify which reset call suppresses
/// the stale error. The real CreateInvite path takes PostgreSQL advisory locks and cannot run
/// under bUnit/SQLite, so the fix is verified here, not end to end.
/// </summary>
public sealed class InviteFieldResetMechanismTests : BUnitRenderBase
{
    private const string RequiredError = "Enter an email address.";

    private IRenderedComponent<InviteResetTestHost> RenderHost() =>
        Bunit.Render<InviteResetTestHost>();

    /// <summary>Types an email and validates, exactly like SendInvite before its success branch.</summary>
    private static void FillAndValidate(IRenderedComponent<InviteResetTestHost> cut)
    {
        var field = cut.FindComponents<MudTextField<string>>().Single();
        var form = cut.FindComponent<MudForm>();
        cut.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync("member@example.com"));
        cut.InvokeAsync(() => form.Instance.ValidateAsync());
        cut.WaitForAssertion(() => Assert.DoesNotContain(RequiredError, cut.Markup));
        // The precondition the bug depends on: ValidateAsync marks the field Touched.
        Assert.True(field.Instance.Touched);
    }

    [Fact]
    public void ClearingTouchedFieldFromParent_ResurfacesRequiredError()
    {
        var cut = RenderHost();
        FillAndValidate(cut);

        // Success path (pre-fix): the parent clears the bound value only. Blazor re-renders
        // the component after the event handler, which propagates the new value to the field.
        cut.InvokeAsync(() =>
        {
            cut.Instance.ClearEmail();
            cut.Instance.Rerender();
        });

        // The field is still Touched, so the parent-originated value change re-runs the
        // required validation and the error reappears under the success alert.
        cut.WaitForAssertion(() => Assert.Contains(RequiredError, cut.Markup));
    }

    [Fact]
    public void FormResetValidation_DoesNotSuppressStaleRequiredError()
    {
        var cut = RenderHost();
        FillAndValidate(cut);

        // The old ProjectLabelsPanel.CancelLabelEdit approach: clear, then reset the form,
        // then re-render. ResetValidationAsync clears errors but not Touched, and the
        // re-validation happens at render time when the field receives the new value, so
        // the error is produced again after the reset already ran.
        cut.InvokeAsync(async () =>
        {
            cut.Instance.ClearEmail();
            await cut.FindComponent<MudForm>().Instance.ResetValidationAsync();
            cut.Instance.Rerender();
        });

        cut.WaitForAssertion(() => Assert.Contains(RequiredError, cut.Markup));
    }

    [Fact]
    public void FieldResetAsync_SuppressesStaleRequiredError()
    {
        var cut = RenderHost();
        FillAndValidate(cut);

        // The applied fix (SendInvite + CancelLabelEdit): reset the field first, which clears
        // value, Touched and errors, then clear the parent-bound value and re-render. The
        // parent-originated change arrives with Touched=false, so no re-validation runs.
        cut.InvokeAsync(async () =>
        {
            await cut.FindComponents<MudTextField<string>>().Single().Instance.ResetAsync();
            cut.Instance.ClearEmail();
            cut.Instance.Rerender();
        });

        cut.WaitForAssertion(() => Assert.DoesNotContain(RequiredError, cut.Markup));
        cut.WaitForAssertion(() => Assert.Equal(string.Empty, cut.Instance.Email));
    }

    /// <summary>
    /// Mirrors the invite form: a MudForm with one required MudTextField bound to a parent
    /// field. The tests drive the success branch (clear + reset strategy) the same way the
    /// panel's event handler does.
    /// </summary>
    private sealed class InviteResetTestHost : ComponentBase
    {
        private string _email = string.Empty;

        public string Email => _email;

        /// <summary>
        /// Clears the parent-bound value the way the success branch of SendInvite does. It
        /// does not re-render by itself; <see cref="Rerender"/> models the re-render Blazor
        /// performs after an event handler completes.
        /// </summary>
        public void ClearEmail() => _email = string.Empty;

        /// <summary>
        /// Re-renders the host, propagating the current value to the MudTextField's Value
        /// parameter exactly like a real event handler's implicit re-render.
        /// </summary>
        public void Rerender() => StateHasChanged();

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenComponent<MudForm>(0);
            builder.AddComponentParameter(1, "ChildContent", (RenderFragment)(fb =>
            {
                fb.OpenComponent<MudTextField<string>>(0);
                fb.AddComponentParameter(1, "Value", _email);
                fb.AddComponentParameter(2, "ValueChanged",
                    EventCallback.Factory.Create<string>(this, value => _email = value ?? string.Empty));
                fb.AddComponentParameter(3, "Required", true);
                fb.AddComponentParameter(4, "RequiredError", RequiredError);
                fb.AddComponentParameter(5, "Label", "Email");
                fb.CloseComponent();
            }));
            builder.CloseComponent();
        }
    }
}