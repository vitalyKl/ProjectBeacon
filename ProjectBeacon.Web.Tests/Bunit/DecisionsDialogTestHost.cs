namespace ProjectBeacon.Web.Tests.Bunit;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;
using DecisionsPage = ProjectBeacon.Web.Features.Decisions.Decisions;

/// <summary>
/// Renders Decisions with the dialog provider normally supplied by MainLayout.
/// </summary>
internal sealed class DecisionsDialogTestHost : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<MudDialogProvider>(0);
        builder.CloseComponent();

        builder.OpenComponent<DecisionsPage>(1);
        builder.CloseComponent();
    }
}
