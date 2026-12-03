namespace ProjectBeacon.Cli.Tests;

using ProjectBeacon.Application.Runtime;
using ProjectBeacon.Cli.Client.AgentHarness;
using Xunit;

public sealed class ProjectMcpRuntimeIdentityTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "beacon-mcp-identity-" + Guid.NewGuid().ToString("N"));

    public ProjectMcpRuntimeIdentityTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public void RuntimeIdentity_UsesAbsoluteInterpreterPath_AndHashesTheScriptContents()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        var script = Path.Combine(_root, "server.js");
        File.WriteAllText(interpreter, "interpreter placeholder");
        File.WriteAllText(script, "console.log('first');");
        var config = new McpServerConfiguration("test", "stdio", interpreter, ["server.js"]);

        var first = ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root);
        File.WriteAllText(script, "console.log('changed');");
        var second = ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root);

        Assert.Equal(ProjectMcpRuntimeIdentity.ResolveExecutable(interpreter, _root), first.ExecutablePath);
        Assert.Equal("server.js", first.CodeFilePath);
        Assert.NotNull(first.CodeSha256);
        Assert.NotEqual(first.CodeSha256, second.CodeSha256);
    }

    [Theory]
    [InlineData("python3.12")]
    [InlineData("pypy3.10")]
    [InlineData("ruby3.3")]
    [InlineData("node20")]
    [InlineData("java17")]
    public void RuntimeIdentity_HashesScriptsForVersionedInterpreterNames(string interpreterName)
    {
        var executableName = OperatingSystem.IsWindows() ? interpreterName + ".exe" : interpreterName;
        var interpreter = Path.Combine(_root, executableName);
        var script = Path.Combine(_root, "server.js");
        File.WriteAllText(interpreter, "versioned interpreter placeholder");
        File.WriteAllText(script, "console.log('first');");
        var config = new McpServerConfiguration("test", "stdio", interpreter, ["server.js"]);

        var first = ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root);
        File.WriteAllText(script, "console.log('changed');");
        var second = ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root);

        Assert.Equal("server.js", first.CodeFilePath);
        Assert.NotNull(first.CodeSha256);
        Assert.NotEqual(first.CodeSha256, second.CodeSha256);
    }

    [Fact]
    public void RuntimeIdentity_IsStableAcrossDifferentSessionWorktreePaths()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        var firstWorktree = Path.Combine(_root, "session-one");
        var secondWorktree = Path.Combine(_root, "session-two");
        Directory.CreateDirectory(firstWorktree);
        Directory.CreateDirectory(secondWorktree);
        File.WriteAllText(interpreter, "interpreter placeholder");
        foreach (var worktree in new[] { firstWorktree, secondWorktree })
        {
            File.WriteAllText(Path.Combine(worktree, "server.js"), "console.log('same server');");
            File.WriteAllText(Path.Combine(worktree, "uv.lock"), "version = 1");
        }

        var config = new McpServerConfiguration("test", "stdio", interpreter, ["server.js"]);
        var projectId = Guid.NewGuid();

        var first = ProjectMcpRuntimeIdentity.Create(projectId, config, firstWorktree);
        var second = ProjectMcpRuntimeIdentity.Create(projectId, config, secondWorktree);

        Assert.Equal(first.DescriptorFingerprint, second.DescriptorFingerprint);
        Assert.Equal(first.ApprovalFingerprint, second.ApprovalFingerprint);
        Assert.Equal("server.js", first.CodeFilePath);
        Assert.Equal(first.CodeFilePath, second.CodeFilePath);
    }

    [Fact]
    public void RuntimeIdentity_FingerprintsMainScriptWhenLoaderScriptIsAlsoPassedInArguments()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        var loader = Path.Combine(_root, "hook.js");
        var server = Path.Combine(_root, "server.js");
        File.WriteAllText(interpreter, "interpreter placeholder");
        File.WriteAllText(loader, "module.exports = {};");
        File.WriteAllText(server, "console.log('first');");
        var config = new McpServerConfiguration(
            "test", "stdio", interpreter, ["--require=hook.js", "server.js"]);
        var projectId = Guid.NewGuid();

        var first = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);
        File.WriteAllText(server, "console.log('changed main entrypoint');");
        var second = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);

        Assert.NotNull(first.CodeSha256);
        Assert.NotEqual(first.CodeSha256, second.CodeSha256);
    }

    [Fact]
    public void RuntimeIdentity_HashesShellScriptEntrypoints()
    {
        var shell = Path.Combine(_root, OperatingSystem.IsWindows() ? "bash.exe" : "bash");
        var script = Path.Combine(_root, "server.sh");
        File.WriteAllText(shell, "shell interpreter");
        File.WriteAllText(script, "echo first");
        var config = new McpServerConfiguration("test", "stdio", shell, ["server.sh"]);
        var projectId = Guid.NewGuid();

        Assert.True(ProjectMcpRuntimeIdentity.IsInterpreterName(Path.GetFileName(shell)));
        var first = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);
        File.WriteAllText(script, "echo second");
        var second = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);

        Assert.NotNull(first.CodeSha256);
        Assert.NotEqual(first.CodeSha256, second.CodeSha256);
    }

    [Fact]
    public void RuntimeIdentity_RequiresPinnedCorepackPackageManagerAndNestedDownloadPackage()
    {
        var corepack = Path.Combine(_root, OperatingSystem.IsWindows() ? "corepack.exe" : "corepack");
        File.WriteAllText(corepack, "corepack executable");
        var config = new McpServerConfiguration("test", "stdio", corepack, ["pnpm", "exec", "server"]);
        var projectId = Guid.NewGuid();

        File.WriteAllText(Path.Combine(_root, "package.json"), """{"name":"test"}""");
        Assert.Throws<InvalidOperationException>(() =>
            ProjectMcpRuntimeIdentity.Create(projectId, config, _root));

        File.WriteAllText(Path.Combine(_root, "package.json"),
            """{"name":"test","packageManager":"pnpm@9.0.0"}""");
        ProjectMcpRuntimeIdentity.Create(projectId, config, _root);

        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("corepack", ["pnpm", "dlx", "server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("corepack", ["pnpm", "dlx", "server@1.2.3"]));
        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("corepack", ["yarn", "dlx", "server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("corepack", ["yarn", "dlx", "server@1.2.3"]));
    }

    [Theory]
    [InlineData("https://mcp.example.test/server?token=legacy-secret")]
    [InlineData("https://user:password@mcp.example.test/server")]
    [InlineData("https://mcp.example.test/server#legacy-fragment")]
    public void RuntimeIdentity_RejectsLegacyRemoteHttpEndpointCredentials(string endpoint)
    {
        var config = new McpServerConfiguration(
            "remote", "streamable-http", Endpoint: endpoint);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root));

        Assert.Contains("without user-info, query strings, or fragments", exception.Message);
        Assert.DoesNotContain("legacy-secret", exception.Message);
        Assert.DoesNotContain("password", exception.Message);
    }

    [Fact]
    public void RuntimeIdentity_RejectsRemoteDenoScriptUrls()
    {
        var deno = Path.Combine(_root, OperatingSystem.IsWindows() ? "deno.exe" : "deno");
        File.WriteAllText(deno, "deno runtime");
        var config = new McpServerConfiguration(
            "test", "stdio", deno, ["run", "https://example.test/mcp-server.ts"]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root));

        Assert.Contains("local, reviewed entrypoint", exception.Message);
    }

    [Fact]
    public void RuntimeIdentity_ChangesWhenProjectManifestChangesWithoutALockFile()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        var script = Path.Combine(_root, "server.js");
        var manifest = Path.Combine(_root, "package.json");
        File.WriteAllText(interpreter, "node interpreter");
        File.WriteAllText(script, "console.log('server')");
        File.WriteAllText(manifest, """{"scripts":{"mcp":"node server.js"}}""");
        var config = new McpServerConfiguration("test", "stdio", interpreter, ["server.js"]);
        var projectId = Guid.NewGuid();

        var first = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);
        File.WriteAllText(manifest, """{"scripts":{"mcp":"node other.js"}}""");
        var second = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);

        Assert.NotEqual(first.ApprovalFingerprint, second.ApprovalFingerprint);
    }

    [Fact]
    public void RuntimeIdentity_ChangesWhenNestedScriptManifestChanges()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        var nestedRoot = Path.Combine(_root, "tools", "mcp");
        Directory.CreateDirectory(nestedRoot);
        var script = Path.Combine(nestedRoot, "server.js");
        var manifest = Path.Combine(nestedRoot, "package.json");
        File.WriteAllText(interpreter, "node interpreter");
        File.WriteAllText(script, "console.log('server')");
        File.WriteAllText(manifest, """{"name":"mcp-server","dependencies":{"one":"1.0.0"}}""");
        var config = new McpServerConfiguration("test", "stdio", interpreter, ["tools/mcp/server.js"]);
        var projectId = Guid.NewGuid();

        var first = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);
        File.WriteAllText(manifest, """{"name":"mcp-server","dependencies":{"two":"2.0.0"}}""");
        var second = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);

        Assert.NotEqual(first.ApprovalFingerprint, second.ApprovalFingerprint);
    }

    [Fact]
    public void RuntimeIdentity_DoesNotPinInterpreterBinaryContents()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "python.exe" : "python");
        var script = Path.Combine(_root, "server.py");
        File.WriteAllText(interpreter, "first interpreter bytes");
        File.WriteAllText(script, "print('hello')");
        var config = new McpServerConfiguration("test", "stdio", interpreter, ["server.py"]);

        var first = ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root);
        File.WriteAllText(interpreter, "updated interpreter bytes");
        var second = ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root);

        Assert.Equal(first.CodeSha256, second.CodeSha256);
        Assert.Equal(first.ExecutablePath, second.ExecutablePath);
    }

    [Fact]
    public void RuntimeIdentity_ChangesWhenDependencyLockfileChanges()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "python.exe" : "python");
        var script = Path.Combine(_root, "server.py");
        var lockFile = Path.Combine(_root, "uv.lock");
        File.WriteAllText(interpreter, "python interpreter");
        File.WriteAllText(script, "print('hello')");
        File.WriteAllText(lockFile, "version = 1");
        var config = new McpServerConfiguration("test", "stdio", interpreter, ["server.py"]);
        var projectId = Guid.NewGuid();

        var first = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);
        File.WriteAllText(lockFile, "version = 2");
        var second = ProjectMcpRuntimeIdentity.Create(projectId, config, _root);

        Assert.NotEqual(first.ApprovalFingerprint, second.ApprovalFingerprint);
    }

    [Fact]
    public void RuntimeIdentity_RejectsScriptEntrypointsOutsideTheWorktree()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        var script = Path.Combine(Directory.GetParent(_root)!.FullName, "outside-mcp-server.js");
        File.WriteAllText(interpreter, "interpreter");
        File.WriteAllText(script, "console.log('outside')");
        try
        {
            var config = new McpServerConfiguration("test", "stdio", interpreter, ["../outside-mcp-server.js"]);
            Assert.Throws<InvalidOperationException>(() =>
                ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root));
        }
        finally
        {
            try { File.Delete(script); } catch { }
        }
    }

    [Fact]
    public void RuntimeIdentity_RejectsScriptReachedThroughSymlinkedParentOutsideTheWorktree()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        var outside = Path.Combine(Directory.GetParent(_root)!.FullName, "beacon-mcp-outside-" + Guid.NewGuid().ToString("N"));
        var linkedDirectory = Path.Combine(_root, "linked");
        Directory.CreateDirectory(outside);
        File.WriteAllText(interpreter, "interpreter");
        File.WriteAllText(Path.Combine(outside, "server.js"), "console.log('outside')");
        try
        {
            try
            {
                Directory.CreateSymbolicLink(linkedDirectory, outside);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                return;
            }

            var config = new McpServerConfiguration("test", "stdio", interpreter, ["linked/server.js"]);
            Assert.Throws<InvalidOperationException>(() =>
                ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root));
        }
        finally
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
            try { Directory.Delete(outside, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RuntimeIdentity_RejectsUnpinnedPackageLaunchers()
    {
        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("npx.cmd", ["-y", "@vendor/server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("npx.cmd", ["-y", "@vendor/server@1.2.3"]));
        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("bun", ["x", "server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("bun", ["x", "server@1.2.3"]));
        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("npm", ["exec", "--", "server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("npm", ["exec", "--package", "server@1.2.3", "--", "server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("npm", ["run", "start"]));
        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("pnpm", ["dlx", "server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("pnpm", ["dlx", "server@1.2.3"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("pnpm", ["exec", "server"]));
        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("yarn", ["dlx", "server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("yarn", ["dlx", "server@1.2.3"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("yarn", ["start"]));
        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("uvx", ["server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("uvx", ["--from", "server==1.2.3", "server"]));
        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("pipx", ["run", "server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("pipx", ["run", "--spec", "server==1.2.3", "server"]));
        Assert.True(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("uv", ["tool", "run", "server"]));
        Assert.False(ProjectMcpRuntimeIdentity.IsUnpinnedLauncher("uv", ["tool", "run", "server==1.2.3"]));
    }

    [Fact]
    public void RuntimeIdentity_RejectsCredentialValuesInCommandArguments()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        File.WriteAllText(interpreter, "interpreter");
        var config = new McpServerConfiguration(
            "test", "stdio", interpreter, ["--token", "sensitive-value"]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root));

        Assert.Contains("Store credentials in encrypted environment variables or HTTP headers", exception.Message);
        Assert.DoesNotContain("sensitive-value", exception.Message);
    }

    [Theory]
    [InlineData("--user=alice:secret")]
    [InlineData("--basic-auth=alice:secret")]
    [InlineData("--auth=Bearer secret")]
    public void RuntimeIdentity_RejectsInlineCredentialArguments(string argument)
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        File.WriteAllText(interpreter, "interpreter");
        var config = new McpServerConfiguration("test", "stdio", interpreter, [argument]);

        var exception = Assert.Throws<InvalidOperationException>(() =>
            ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root));

        Assert.Contains("Store credentials in encrypted environment variables or HTTP headers", exception.Message);
        Assert.DoesNotContain("secret", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RuntimeIdentity_RejectsProjectOverridesOfLoaderEnvironment()
    {
        var interpreter = Path.Combine(_root, OperatingSystem.IsWindows() ? "node.exe" : "node");
        File.WriteAllText(interpreter, "interpreter");
        var config = new McpServerConfiguration(
            "test", "stdio", interpreter, [],
            Environment: new Dictionary<string, string> { ["NODE_OPTIONS"] = "--require ./hook.js" });

        Assert.Throws<InvalidOperationException>(() =>
            ProjectMcpRuntimeIdentity.Create(Guid.NewGuid(), config, _root));
    }
}
