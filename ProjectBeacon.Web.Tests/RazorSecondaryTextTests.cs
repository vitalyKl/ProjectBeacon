namespace ProjectBeacon.Web.Tests;

using System.Text.RegularExpressions;

/// <summary>
/// Contrast regression guard: MudText with Color="Color.Secondary" paints the palette
/// Secondary surface colour as text (measured 1.2:1 in the dark theme), which is invisible.
/// The readable convention is the mud-text-secondary class (measured 8.3:1 and up). Buttons
/// keep Color.Secondary because there the palette colour is the background, not the text.
/// </summary>
public sealed class RazorSecondaryTextTests
{
    private static readonly Regex MudTextSecondary = new(
        @"<MudText\b[^>]*?Color=""Color\.Secondary""",
        RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>
    /// Razor silently drops attributes written after a component closing tag, so a misplaced
    /// Class attribute compiles clean and never applies. Fail on that shape too.
    /// </summary>
    private static readonly Regex AttributeAfterClosingTag = new(
        @"</MudText\s+[A-Za-z@]",
        RegexOptions.Compiled);

    [Fact]
    public void RazorSources_DoNotPaintMudTextWithTheSecondarySurfaceColour()
    {
        var root = FindRepositoryRoot();
        var webRoot = Path.Combine(root, "ProjectBeacon.Web");
        Assert.True(Directory.Exists(webRoot), $"Missing Web project directory: {webRoot}");

        var offenders = Directory.EnumerateFiles(webRoot, "*.razor", SearchOption.AllDirectories)
            .Select(file => new { File = file, Matches = MudTextSecondary.Matches(File.ReadAllText(file)).Count })
            .Where(entry => entry.Matches > 0)
            .Select(entry => Path.GetRelativePath(root, entry.File).Replace('\\', '/'))
            .ToArray();

        Assert.Empty(offenders);
    }

    [Fact]
    public void RazorSources_DoNotWriteAttributesAfterAMudTextClosingTag()
    {
        var root = FindRepositoryRoot();
        var webRoot = Path.Combine(root, "ProjectBeacon.Web");
        Assert.True(Directory.Exists(webRoot), $"Missing Web project directory: {webRoot}");

        var offenders = Directory.EnumerateFiles(webRoot, "*.razor", SearchOption.AllDirectories)
            .Select(file => new { File = file, Matches = AttributeAfterClosingTag.Matches(File.ReadAllText(file)).Count })
            .Where(entry => entry.Matches > 0)
            .Select(entry => Path.GetRelativePath(root, entry.File).Replace('\\', '/'))
            .ToArray();

        Assert.Empty(offenders);
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "ProjectBeacon.sln")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException(
            "Could not locate ProjectBeacon.sln while checking MudText secondary text.");
    }
}