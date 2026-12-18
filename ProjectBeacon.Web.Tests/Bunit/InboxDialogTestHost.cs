namespace ProjectBeacon.Web.Tests.Bunit;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;
using InboxPage = ProjectBeacon.Web.Features.Proposals.Inbox;

/// <summary>
/// Renders the Proposal Inbox with the dialog provider normally supplied by MainLayout,
/// so tests that confirm destructive actions (audit PB-12) see the confirmation dialog.
/// </summary>
internal sealed class InboxDialogTestHost : ComponentBase
{
    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<MudDialogProvider>(0);
        builder.CloseComponent();

        builder.OpenComponent<InboxPage>(1);
        builder.CloseComponent();
    }
}