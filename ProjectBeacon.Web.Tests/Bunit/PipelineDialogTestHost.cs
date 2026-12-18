namespace ProjectBeacon.Web.Tests.Bunit;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;
using ProjectBeacon.Web.Features.Tasks;

/// <summary>
/// Renders MudDialogProvider and opens <see cref="PipelineDialog"/> with the supplied params.
/// PB-01/PB-03 validation tests click Save on the fresh dialog and assert the inline error keeps
/// it open. The dialog is opened after the first render so MudDialogProvider (which subscribes in
/// OnInitialized) is ready to receive it.
/// </summary>
internal sealed class PipelineDialogTestHost : ComponentBase
{
    [Parameter] public PipelineDialogParams Params { get; set; } = default!;
    [Inject] private IDialogService Dialogs { get; set; } = default!;

    /// <summary>The dialog reference, so tests can assert how the dialog was dismissed.</summary>
    public IDialogReference? Reference { get; private set; }

    protected override void BuildRenderTree(RenderTreeBuilder builder)
    {
        builder.OpenComponent<MudDialogProvider>(0);
        builder.CloseComponent();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender)
        {
            Reference = await Dialogs.ShowAsync(
                typeof(PipelineDialog),
                "Pipeline",
                new DialogParameters { { nameof(PipelineDialog.Params), Params } },
                new DialogOptions { FullWidth = true });
        }
    }
}