namespace ProjectBeacon.Cli.Tests;

using ProjectBeacon.Cli.Client;
using System.Text.Json;

public sealed class WorkstationBrowseTests
{
    [Fact]
    public void ListDir_ExecutablePath_ListsContainingDirectory()
    {
        var dir = Path.Combine(Path.GetTempPath(), "beacon-browse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var exe = Path.Combine(dir, "basalt.exe");
        File.WriteAllBytes(exe, new byte[1]);
        try
        {
            var result = WorkstationBrowse.ListDir(null, exe);

            Assert.True(result.Success);
            using var doc = JsonDocument.Parse(result.Value!);
            Assert.Equal(dir, doc.RootElement.GetProperty("path").GetString());
            Assert.Contains(
                doc.RootElement.GetProperty("entries").EnumerateArray(),
                entry => entry.GetProperty("name").GetString() == "basalt.exe"
                    && !entry.GetProperty("isDirectory").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ListDir_DirectoryPath_ListsEntries()
    {
        var dir = Path.Combine(Path.GetTempPath(), "beacon-browse-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        try
        {
            var result = WorkstationBrowse.ListDir(null, dir);

            Assert.True(result.Success);
            using var doc = JsonDocument.Parse(result.Value!);
            Assert.Equal(dir, doc.RootElement.GetProperty("path").GetString());
            Assert.Contains(
                doc.RootElement.GetProperty("entries").EnumerateArray(),
                entry => entry.GetProperty("name").GetString() == "sub"
                    && entry.GetProperty("isDirectory").GetBoolean());
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ListDir_MissingPath_Fails()
    {
        var missing = Path.Combine(Path.GetTempPath(), "beacon-missing-" + Guid.NewGuid().ToString("N"));

        var result = WorkstationBrowse.ListDir(null, missing);

        Assert.False(result.Success);
    }
}