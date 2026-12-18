using ProjectBeacon.Web.Theme;

namespace ProjectBeacon.Web.Tests;

/// <summary>
/// WCAG 2.1 AA contrast regression guard for the pairs flagged by the 2026-12-18 UI/UX
/// audit (PB-19): light-theme muted text and semantic text on tinted backgrounds sat below
/// 4.5:1, and the tokens were darkened until every pair below passes. Ratios are computed
/// from the token constants — the single source of truth behind DesignTokens.RootCss and
/// BeaconTheme — so a token regression fails here before it reaches the UI.
/// </summary>
public sealed class ThemeContrastTests
{
    private static double Channel(double value) =>
        value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);

    private static double RelativeLuminance(string hex)
    {
        hex = hex.TrimStart('#');
        var r = Convert.ToInt32(hex.Substring(0, 2), 16) / 255.0;
        var g = Convert.ToInt32(hex.Substring(2, 2), 16) / 255.0;
        var b = Convert.ToInt32(hex.Substring(4, 2), 16) / 255.0;
        return 0.2126 * Channel(r) + 0.7152 * Channel(g) + 0.0722 * Channel(b);
    }

    private static double ContrastRatio(string foreground, string background)
    {
        var lf = RelativeLuminance(foreground);
        var lb = RelativeLuminance(background);
        var lighter = Math.Max(lf, lb);
        var darker = Math.Min(lf, lb);
        return (lighter + 0.05) / (darker + 0.05);
    }

    // Normal-size text requires 4.5:1 (WCAG 1.4.3). Every pair below is normal text or a control label.

    [Theory]
    // Muted text: page subtitles, placeholders, kanban counts (surface-3), MudBlazor action/gray palette.
    [InlineData(DesignTokens.TextMuted, DesignTokens.Surface2)]
    [InlineData(DesignTokens.TextMuted, DesignTokens.Surface1)]
    [InlineData(DesignTokens.TextMuted, DesignTokens.BgApp)]
    [InlineData(DesignTokens.TextMuted, DesignTokens.Surface3)]
    public void Light_MutedText_MeetsWcagAA(string foreground, string background) =>
        AssertRatio(foreground, background);

    [Theory]
    // Filled status chips and alert banners: semantic text on its tinted background.
    [InlineData(DesignTokens.Success, DesignTokens.SuccessBackground)]
    [InlineData(DesignTokens.Warning, DesignTokens.WarningBackground)]
    [InlineData(DesignTokens.Danger, DesignTokens.DangerBackground)]
    [InlineData(DesignTokens.Info, DesignTokens.InfoBackground)]
    public void Light_SemanticTextOnTint_MeetsWcagAA(string foreground, string background) =>
        AssertRatio(foreground, background);

    [Theory]
    // Filled controls: contrast text on the accent and semantic fills.
    [InlineData(DesignTokens.OnAccent, DesignTokens.Accent)]
    [InlineData(DesignTokens.OnAccent, DesignTokens.Success)]
    [InlineData(DesignTokens.OnAccent, DesignTokens.Warning)]
    [InlineData(DesignTokens.OnAccent, DesignTokens.Danger)]
    public void Light_FilledControlText_MeetsWcagAA(string foreground, string background) =>
        AssertRatio(foreground, background);

    [Theory]
    // Dark theme already passed when PB-19 was fixed; pinned so later token edits cannot regress it.
    [InlineData(DesignTokens.Dark.TextMuted, DesignTokens.Dark.Surface2)]
    [InlineData(DesignTokens.Dark.TextMuted, DesignTokens.Dark.Surface1)]
    [InlineData(DesignTokens.Dark.TextMuted, DesignTokens.Dark.BgApp)]
    [InlineData(DesignTokens.Dark.TextMuted, DesignTokens.Dark.Surface3)]
    [InlineData(DesignTokens.Dark.Success, DesignTokens.Dark.SuccessBackground)]
    [InlineData(DesignTokens.Dark.Warning, DesignTokens.Dark.WarningBackground)]
    [InlineData(DesignTokens.Dark.Danger, DesignTokens.Dark.DangerBackground)]
    [InlineData(DesignTokens.Dark.Info, DesignTokens.Dark.InfoBackground)]
    [InlineData(DesignTokens.Dark.OnAccent, DesignTokens.Dark.Accent)]
    [InlineData(DesignTokens.Dark.OnSuccess, DesignTokens.Dark.Success)]
    [InlineData(DesignTokens.Dark.OnWarning, DesignTokens.Dark.Warning)]
    [InlineData(DesignTokens.Dark.OnDanger, DesignTokens.Dark.Danger)]
    public void Dark_PinnedPairs_MeetWcagAA(string foreground, string background) =>
        AssertRatio(foreground, background);

    private static void AssertRatio(string foreground, string background)
    {
        var ratio = ContrastRatio(foreground, background);
        Assert.True(ratio >= 4.5,
            $"{foreground} on {background} = {ratio:0.00}:1, below the WCAG AA 4.5:1 for normal text.");
    }
}