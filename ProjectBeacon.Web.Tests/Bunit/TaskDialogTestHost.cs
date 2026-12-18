namespace ProjectBeacon.Web.Tests.Bunit;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;
using ProjectBeacon.Web.Features.Tasks;

/// <summary>
/// Renders MudDialogProvider and opens a create-mode <see cref="TaskDialog"/> for the project.
/// PB-01/PB-03 validation tests click Save and assert the inline error keeps the dialog open.
/// </summary>
internal sealed class TaskDialogTestHost : ComponentBase
{
    [Parameter] public Guid ProjectId { get; set; }
    [Inject] private IDialogService Dialogs { get; set; } = default!;

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<MudDialogProvider>(0);
        builder.CloseComponent();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            await Dialogs.ShowAsync(
                typeof(TaskDialog),
                "Task",
                new DialogParameters { { nameof(TaskDialog.ProjectId), ProjectId } },
                new DialogOptions { FullWidth = true });
        }
    }
}