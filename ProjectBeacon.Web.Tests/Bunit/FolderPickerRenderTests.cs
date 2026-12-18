using Bunit;
using Microsoft.AspNetCore.Components;
using MudBlazor;
using ProjectBeacon.Web.Shared;
using MudBlazor.Extensions;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// Audit PB-06: FolderPicker used to hide the typed path field inside an
/// "AdvancedDiagnostics" expansion panel (AdvancedPath mode) on the project and workstation
/// pages. The path input is now first-class in the normal flow on every call site, and the
/// AdvancedPath parameter is gone.
/// </summary>
public sealed class FolderPickerRenderTests : BUnitRenderBase
{
    [Fact]
    public void FolderPicker_PathInputIsVisibleWithoutExpandingAnything()
    {
        var cut = Bunit.Render<FolderPicker>(p => p
            .Add(x => x.UserId, DbContext.Users.Single().Id)
            .Add(x => x.Path, "/repos/beacon")
            .Add(x => x.Label, "Project directory"));

        // The typed path field is rendered in the normal flow, not gated behind a panel.
        var field = cut.FindComponents<MudTextField<string>>().Single();
        Assert.Equal("/repos/beacon", field.Instance.GetState(x => x.Value));
        Assert.Single(cut.FindAll("input"));
        Assert.Empty(cut.FindAll(".mud-expansion-panel"));

        // Browse sits next to the field as in the previous non-advanced layout.
        var browse = cut.FindAll("button").Single();
        Assert.Equal("Browse", browse.TextContent.Trim());
    }

    [Fact]
    public void FolderPicker_TypedPath_RaisesPathChanged()
    {
        string? changed = null;
        var cut = Bunit.Render<FolderPicker>(p => p
            .Add(x => x.UserId, DbContext.Users.Single().Id)
            .Add(x => x.Path, string.Empty)
            .Add(x => x.Label, "Project directory")
            .Add(x => x.PathChanged,
                EventCallback.Factory.Create<string>(this, value => changed = value)));

        var field = cut.FindComponents<MudTextField<string>>().Single();
        cut.InvokeAsync(() => field.Instance.ValueChanged.InvokeAsync("/repos/new-path"));

        Assert.Equal("/repos/new-path", changed);
    }
}