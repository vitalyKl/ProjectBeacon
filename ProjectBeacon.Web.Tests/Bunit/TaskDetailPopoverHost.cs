using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Renders <see cref="Features.Tasks.TaskDetail"/> next to a <see cref="MudPopoverProvider"/>.
/// MudBlazor 9 teleports popover content (MudMenu items, select dropdowns and similar) into
/// the provider, which subscribes to the popover service. Without a provider in the render
/// tree the popover content is never rendered: a menu can open (aria-expanded becomes true)
/// but its items never appear in the DOM. Tests that open a menu and assert on its items
/// must render through this host instead of rendering the page component directly.
/// Verified empirically for MudBlazor 9.15.0: MudMenu.razor wraps its items in MudPopover,
/// and MudPopover renders only an empty placeholder div in its own tree.
/// </summary>
internal sealed class TaskDetailPopoverHost : ComponentBase
{
    [Parameter] public Guid TaskId { get; set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<MudPopoverProvider>(0);
        builder.CloseComponent();
        builder.OpenComponent<Features.Tasks.TaskDetail>(1);
        builder.AddAttribute(2, nameof(Features.Tasks.TaskDetail.TaskId), TaskId);
        builder.CloseComponent();
    }
}