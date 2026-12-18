using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using MudBlazor;
using ProjectBeacon.Application.Chat;
using ProjectBeacon.Web.Features.Chat;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Renders MudDialogProvider and opens <see cref="RenameChatSessionDialog"/> for the supplied
/// session, capturing the dialog reference so tests can assert how the dialog was dismissed.
/// The dialog is opened after the first render so MudDialogProvider (which subscribes in
/// OnInitialized) is ready to receive it.
/// </summary>
internal sealed class RenameChatSessionDialogTestHost : ComponentBase
{
    [Parameter] public ChatSessionDto? Session { get; set; }
    [Inject] private IDialogService Dialogs { get; set; } = default!;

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
                typeof(RenameChatSessionDialog),
                "Rename",
                new DialogParameters { { nameof(RenameChatSessionDialog.Session), Session } },
                new DialogOptions { FullWidth = true });
        }
    }
}