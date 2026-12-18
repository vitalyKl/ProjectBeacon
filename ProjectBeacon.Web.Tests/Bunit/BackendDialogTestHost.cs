namespace ProjectBeacon.Web.Tests.Bunit;

using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;
using ProjectBeacon.Web.Features.Agents;

/// <summary>
/// Renders MudDialogProvider and opens <see cref="BackendDialog"/> for the given user/device.
/// Used to exercise the dialog's dismiss behavior (the PB-09 Cancel guard and the GGUF-scan
/// decoupling) with a live IMudDialogInstance. The dialog is opened after the first render so
/// MudDialogProvider (which subscribes in OnInitialized) is ready to receive it.
/// </summary>
internal sealed class BackendDialogTestHost : ComponentBase
{
    [Parameter] public Guid UserId { get; set; }
    [Parameter] public Guid? DeviceId { get; set; }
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
                typeof(BackendDialog),
                "Model",
                new DialogParameters
                {
                    { nameof(BackendDialog.UserId), UserId },
                    { nameof(BackendDialog.DeviceId), DeviceId }
                },
                new DialogOptions { FullWidth = true });
        }
    }
}