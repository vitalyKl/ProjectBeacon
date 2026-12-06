namespace ProjectBeacon.Web.Tests.Bunit;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;
using ContextPage = ProjectBeacon.Web.Features.Context.Context;

/// <summary>
/// Renders Context with the dialog provider normally supplied by MainLayout.
/// </summary>
internal sealed class ContextDialogTestHost : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<MudDialogProvider>(0);
        builder.CloseComponent();

        builder.OpenComponent<ContextPage>(1);
        builder.CloseComponent();
    }
}
