namespace ProjectBeacon.Web.Tests.Bunit;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;
using OperatorsPage = ProjectBeacon.Web.Features.Admin.Operators;

/// <summary>
/// Renders the Operators page with the dialog and snackbar providers normally supplied
/// by ControlLayout, so denial feedback (snackbars, confirmation dialogs) renders into
/// the test markup.
/// </summary>
internal sealed class OperatorsControlTestHost : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<MudDialogProvider>(0);
        builder.CloseComponent();

        builder.OpenComponent<MudSnackbarProvider>(1);
        builder.CloseComponent();

        builder.OpenComponent<OperatorsPage>(2);
        builder.CloseComponent();
    }
}