namespace ProjectBeacon.Cli.Tests;

using System.Text.Json;
using ProjectBeacon.Cli.Client;

public sealed class ClientStoreTests : IDisposable
{
    private readonly string _dir;

    public ClientStoreTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "beacon-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private string StorePath => Path.Combine(_dir, "client.json");

    [Fact]
    public void SaveLoad_Roundtrip_PreservesCredentials()
    {
        var device = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var store = new ClientStore { Url = "http://localhost:5083", Token = "bcd_roundtrip", DeviceId = device };
        store.Save(StorePath);

        var loaded = ClientStore.Load(StorePath);
        Assert.Equal("http://localhost:5083", loaded.Url);
        Assert.Equal("bcd_roundtrip", loaded.Token);
        Assert.Equal(device, loaded.DeviceId);
        Assert.True(loaded.HasCredentials);
    }

    [Fact]
    public void Save_OnWindows_FileDoesNotContainPlaintextToken()
    {
        if (!OperatingSystem.IsWindows())
            return;
        const string token = "bcd_supersecret_device_token";
        new ClientStore { Url = "http://localhost:5083", Token = token }.Save(StorePath);

        var raw = File.ReadAllText(StorePath);
        Assert.DoesNotContain(token, raw);
        Assert.DoesNotContain("bcd_", raw);
    }

    [Fact]
    public void Save_OnUnix_FileHasMode600()
    {
        if (OperatingSystem.IsWindows())
            return;
        new ClientStore { Url = "http://localhost:5083", Token = "bcd_unix" }.Save(StorePath);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(StorePath));
    }

    [Fact]
    public void Load_LegacyPlaintextFile_ReadsToken_AndSaveMigratesToProtectedFormat()
    {
        var legacy = """{"url":"http://localhost:5083","token":"bcd_legacy","deviceId":"22222222-2222-2222-2222-222222222222"}""";
        File.WriteAllText(StorePath, legacy);

        var loaded = ClientStore.Load(StorePath);
        Assert.Equal("http://localhost:5083", loaded.Url);
        Assert.Equal("bcd_legacy", loaded.Token);
        Assert.True(loaded.HasCredentials);

        loaded.Save(StorePath);
        var raw = File.ReadAllText(StorePath);
        Assert.Contains("\"version\": 2", raw);
        if (OperatingSystem.IsWindows())
            Assert.DoesNotContain("bcd_legacy", raw);

        var reloaded = ClientStore.Load(StorePath);
        Assert.Equal("bcd_legacy", reloaded.Token);
        Assert.True(reloaded.HasCredentials);
    }

    [Fact]
    public void Load_MissingFile_ReturnsEmptyStore()
    {
        var loaded = ClientStore.Load(Path.Combine(_dir, "nope.json"));
        Assert.False(loaded.HasCredentials);
        Assert.True(ClientStore.NeedsWizard(loaded));
    }

    [Fact]
    public void Load_OnWindows_CorruptedSecret_FailsClosed()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var broken = """{"url":"http://localhost:5083","token":"!!!not-a-dpapi-blob!!!","deviceId":"33333333-3333-3333-3333-333333333333","version":2}""";
        File.WriteAllText(StorePath, broken);

        var loaded = ClientStore.Load(StorePath);
        Assert.Equal("http://localhost:5083", loaded.Url);
        Assert.False(loaded.HasCredentials);
    }

    [Fact]
    public void WorkstationSettings_TryRead_Missing_ReturnsDefaults()
    {
        var (settings, error) = WorkstationSettings.TryRead(Path.Combine(_dir, "missing.json"));
        Assert.Null(error);
        Assert.Equal(WorkstationSettings.DefaultModelsRoot, settings.ModelsRoot);
        Assert.False(settings.AllowProjectMcpServers);
    }

    [Fact]
    public void WorkstationSettings_PersistsWorkstationCommandPolicyAndDefaultsToAsk()
    {
        var file = Path.Combine(_dir, "workstation-command-policy.json");
        var defaults = WorkstationSettings.Load(file);
        Assert.Equal("ask", defaults.CommandPolicy);

        defaults.CommandPolicy = "auto";
        defaults.Save(file);
        Assert.Equal("auto", WorkstationSettings.Load(file).CommandPolicy);

        var disabled = WorkstationSettings.Load(file);
        disabled.CommandPolicy = "off";
        disabled.Save(file);
        Assert.Equal("off", WorkstationSettings.Load(file).CommandPolicy);
    }

    [Fact]
    public void WorkstationSetup_SaveWorkstation_PersistsProjectMcpMasterSwitch()
    {
        var file = Path.Combine(_dir, "workstation-mcp-consent.json");
        var defaults = WorkstationSettings.Load(file);
        Assert.False(defaults.AllowProjectMcpServers);

        WorkstationSetup.SaveWorkstation(
            """{"allowProjectMcpServers":true}""", file);
        Assert.True(WorkstationSettings.Load(file).AllowProjectMcpServers);

        WorkstationSetup.SaveWorkstation(
            """{"allowProjectMcpServers":false}""", file);
        Assert.False(WorkstationSettings.Load(file).AllowProjectMcpServers);
    }

    [Fact]
    public void WorkstationSettings_TryRead_InvalidHtml_ReturnsDefaultsAndError()
    {
        var file = Path.Combine(_dir, "workstation.json");
        File.WriteAllText(file, "<html></html>");

        var (settings, error) = WorkstationSettings.TryRead(file);

        Assert.NotNull(error);
        Assert.Contains(file, error);
        Assert.Equal(8080, settings.ModelRuntimePort);
    }

    [Fact]
    public void WorkstationSettings_Load_InvalidFile_ThrowsActionableError()
    {
        var file = Path.Combine(_dir, "workstation.json");
        File.WriteAllText(file, "<html></html>");

        var ex = Assert.Throws<InvalidDataException>(() => WorkstationSettings.Load(file));

        Assert.Contains(file, ex.Message);
        Assert.Contains("Delete the file", ex.Message);
    }

    [Fact]
    public void WorkstationSettings_TryRead_CachesByWriteTime_AndReloadsAfterChange()
    {
        var file = Path.Combine(_dir, "workstation-cache.json");
        File.WriteAllText(file, """{"agentRuntime":"maf"}""");

        var (first, firstError) = WorkstationSettings.TryRead(file);
        Assert.Null(firstError);
        Assert.Equal("maf", first.AgentRuntime);

        var (second, secondError) = WorkstationSettings.TryRead(file);
        Assert.Null(secondError);
        Assert.NotSame(first, second); // Unchanged file: the cached parse is served as a copy.
        Assert.Equal("maf", second.AgentRuntime);

        Thread.Sleep(20);
        File.WriteAllText(file, """{"agentRuntime":"native"}""");

        var (third, thirdError) = WorkstationSettings.TryRead(file);
        Assert.Null(thirdError);
        Assert.Equal("native", third.AgentRuntime);
    }

    [Fact]
    public void WorkstationSettings_TryRead_ParseErrorsAreNotCached_AndReloadsAfterRepair()
    {
        var file = Path.Combine(_dir, "workstation-corrupt.json");
        File.WriteAllText(file, "<html></html>");

        var (settings, error) = WorkstationSettings.TryRead(file);
        Assert.NotNull(error);

        var (settings2, error2) = WorkstationSettings.TryRead(file);
        Assert.NotSame(settings, settings2);
        Assert.Equal(error, error2);

        Thread.Sleep(20);
        File.WriteAllText(file, """{"agentRuntime":"native"}""");

        var (repaired, repairedError) = WorkstationSettings.TryRead(file);
        Assert.Null(repairedError);
        Assert.Equal("native", repaired.AgentRuntime);
    }

    [Fact]
    public void WorkstationSettings_TryRead_MutationOfReturnedInstance_DoesNotLeakIntoTheCache()
    {
        var file = Path.Combine(_dir, "workstation-phantom.json");
        File.WriteAllText(file, """{"agentRuntime":"maf"}""");

        var (first, firstError) = WorkstationSettings.TryRead(file);
        Assert.Null(firstError);
        first.ModelsRoot = @"D:\phantom"; // A SaveWorkstation-style caller mutates, then aborts.

        var (second, secondError) = WorkstationSettings.TryRead(file);
        Assert.Null(secondError);
        Assert.NotSame(first, second);
        Assert.Null(second.ModelsRoot); // The aborted mutation never reaches the cached parse.
        Assert.Equal("maf", second.AgentRuntime);
    }

    [Fact]
    public void WorkstationSettings_TryRead_SameWriteTimeDifferentLength_Reloads()
    {
        var file = Path.Combine(_dir, "workstation-same-tick.json");
        var sharedWriteTime = new DateTime(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);
        File.WriteAllText(file, """{"agentRuntime":"native"}""");
        File.SetLastWriteTimeUtc(file, sharedWriteTime);

        var (first, firstError) = WorkstationSettings.TryRead(file);
        Assert.Null(firstError);
        Assert.Equal("native", first.AgentRuntime);

        // Filesystems can quantize write times, so two quick rewrites share one timestamp.
        // The length half of the cache key must still force a reload - a CI regression served
        // the stale cached parse here when both writes landed inside one timestamp tick.
        File.WriteAllText(file, """{"agentRuntime":"maf"}""");
        File.SetLastWriteTimeUtc(file, sharedWriteTime);

        var (second, secondError) = WorkstationSettings.TryRead(file);
        Assert.Null(secondError);
        Assert.NotSame(first, second);
        Assert.Equal("maf", second.AgentRuntime);
    }

    [Fact]
    public void WorkstationSettings_Save_Atomic_LeavesNoTempFiles()
    {
        var file = Path.Combine(_dir, "workstation.json");
        new WorkstationSettings { ModelRuntimePort = 9090 }.Save(file);

        Assert.True(File.Exists(file));
        Assert.Empty(Directory.EnumerateFiles(_dir, Path.GetFileName(file) + ".tmp-*"));
    }

    [Fact]
    public void WorkstationSetup_SaveWorkstation_MigratesLegacyTranscriptDirectoryAndNormalizesUnsupportedRuntime()
    {
        var file = Path.Combine(_dir, "workstation.json");
        var legacyDirectory = Path.Combine(_dir, "old-transcripts");

        WorkstationSetup.SaveWorkstation(
            JsonSerializer.Serialize(new { agentRuntime = "opencode", opencodeDataDir = legacyDirectory }),
            file);

        var settings = WorkstationSettings.Load(file);
        Assert.Equal(legacyDirectory, settings.AgentDataDir);
        Assert.Equal("native", settings.AgentRuntime);

        using var saved = JsonDocument.Parse(File.ReadAllText(file));
        Assert.Equal("native", saved.RootElement.GetProperty("agentRuntime").GetString());
        Assert.DoesNotContain("opencodeDataDir", saved.RootElement.GetRawText());
    }

}
