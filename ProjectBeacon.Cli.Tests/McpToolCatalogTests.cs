namespace ProjectBeacon.Cli.Tests;

using ProjectBeacon.Cli.Mcp;
using ProjectBeacon.Domain.Common;
using Xunit;

public sealed class McpToolCatalogTests
{
    [Fact]
    public void BuiltInServerDefinitions_MatchRegistryExactly()
    {
        var serverNames = McpStdioServer.Tools()
            .Select(tool => tool?["name"]?.GetValue<string>() ?? throw new InvalidOperationException("Tool has no name."))
            .ToArray();
        var catalogNames = McpToolCatalog.All.Select(descriptor => descriptor.Name).ToArray();

        Assert.Equal(serverNames.Length, serverNames.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(catalogNames.OrderBy(name => name, StringComparer.Ordinal),
            serverNames.OrderBy(name => name, StringComparer.Ordinal));
    }

    [Fact]
    public void ApiToolDefinitions_MatchApiHandlerDescriptorsExactly()
    {
        var apiNames = McpApiTools.Definitions()
            .Select(tool => tool["name"]?.GetValue<string>() ?? throw new InvalidOperationException("API tool has no name."))
            .ToArray();
        var registeredNames = McpToolCatalog.All
            .Where(descriptor => descriptor.Handler == McpToolHandler.Api)
            .Select(descriptor => descriptor.Name)
            .ToArray();

        Assert.Equal(registeredNames.OrderBy(name => name, StringComparer.Ordinal),
            apiNames.OrderBy(name => name, StringComparer.Ordinal));
        Assert.All(apiNames, name => Assert.True(McpApiTools.IsApiTool(name)));
    }

    [Fact]
    public void LandingExecuteTool_IsNotExposedBeforeServerLandingPolicyExists()
    {
        Assert.DoesNotContain(
            McpToolCatalog.All,
            descriptor => descriptor.Name == McpToolNames.PipelineLandExecute);
        Assert.DoesNotContain(
            McpApiTools.Definitions(),
            definition => string.Equals(
                definition["name"]?.GetValue<string>(),
                McpToolNames.PipelineLandExecute,
                StringComparison.Ordinal));
    }

    [Fact]
    public void TaskAttachmentTool_IsWriteScopedToTaskWrite()
    {
        var descriptor = McpToolCatalog.Get(McpToolNames.TaskAttachFile);

        Assert.Equal(McpToolScope.Write, descriptor.Scope);
        Assert.Equal(ProjectBeacon.Domain.Enums.ApiTokenCapability.TaskWrite, descriptor.Capability);
        Assert.Equal(McpToolHandler.Api, descriptor.Handler);
    }

    [Fact]
    public void TaskAttachmentReadTools_AreReadScopedToTaskRead()
    {
        foreach (var name in new[] { McpToolNames.TaskListAttachments, McpToolNames.TaskReadAttachment })
        {
            var descriptor = McpToolCatalog.Get(name);
            Assert.Equal(McpToolScope.Read, descriptor.Scope);
            Assert.Equal(ProjectBeacon.Domain.Enums.ApiTokenCapability.TaskRead, descriptor.Capability);
            Assert.Equal(McpToolHandler.Api, descriptor.Handler);
        }
    }

    [Fact]
    public void VersionTools_AreScopedToProjectTaskCapabilitiesAndReviewPipeline()
    {
        foreach (var name in new[]
        {
            McpToolNames.VersionCheck,
            McpToolNames.ReleaseContext,
            McpToolNames.GetTaskVersionImpact
        })
        {
            var descriptor = McpToolCatalog.Get(name);
            Assert.Equal(McpToolScope.Read, descriptor.Scope);
            Assert.Equal(ProjectBeacon.Domain.Enums.ApiTokenCapability.TaskRead, descriptor.Capability);
            Assert.Equal(McpToolHandler.Api, descriptor.Handler);
        }

        var impact = McpToolCatalog.Get(McpToolNames.VersionImpact);
        Assert.Equal(McpToolScope.Write, impact.Scope);
        Assert.Equal(ProjectBeacon.Domain.Enums.ApiTokenCapability.TaskWrite, impact.Capability);
        Assert.Equal(McpToolHandler.Api, impact.Handler);

        var review = McpToolCatalog.Get(McpToolNames.ReviewVersionImpact);
        Assert.Equal(McpToolScope.Write, review.Scope);
        Assert.Equal(ProjectBeacon.Domain.Enums.ApiTokenCapability.TaskWrite, review.Capability);
        Assert.Equal(McpToolHandler.Api, review.Handler);
        Assert.True((review.Surface & McpToolSurface.Pipeline) != 0);
    }

    [Fact]
    public void WorkspaceNoteTools_AreSplitApiDescriptorsAndLegacyWriteHasNoDescriptor()
    {
        foreach (var name in new[]
        {
            McpToolNames.WorkspaceCreateNote,
            McpToolNames.WorkspaceAppendNote,
            McpToolNames.WorkspaceReplaceNote
        })
        {
            var descriptor = McpToolCatalog.Get(name);
            Assert.Equal(McpToolScope.Write, descriptor.Scope);
            Assert.Equal(ProjectBeacon.Domain.Enums.ApiTokenCapability.TaskWrite, descriptor.Capability);
            Assert.Equal(McpToolHandler.Api, descriptor.Handler);
        }

        Assert.False(McpToolCatalog.TryGet(McpToolNames.WorkspaceWrite, out _));
        Assert.False(McpToolCatalog.TryResolve(McpToolNames.WorkspaceWrite, out _));
    }

    [Fact]
    public void KnowledgeDraftTools_ReflectTheirActualHarnessTokenRequirements()
    {
        Assert.Equal(
            ProjectBeacon.Domain.Enums.ApiTokenCapability.SessionDrive,
            McpToolCatalog.Get(McpToolNames.ContextCreateDraft).Capability);
        Assert.Equal(
            ProjectBeacon.Domain.Enums.ApiTokenCapability.SessionDrive,
            McpToolCatalog.Get(McpToolNames.ConstraintPropose).Capability);

        foreach (var name in new[]
        {
            McpToolNames.DecisionPropose,
            McpToolNames.KnowledgePropose,
            McpToolNames.KnowledgeWithdraw
        })
        {
            Assert.Equal(
                ProjectBeacon.Domain.Enums.ApiTokenCapability.ContextRead,
                McpToolCatalog.Get(name).Capability);
        }
    }

    [Fact]
    public void RegistryAliases_ResolveToTheirCanonicalDescriptor()
    {
        foreach (var descriptor in McpToolCatalog.All)
        {
            Assert.True(McpToolCatalog.TryGet(descriptor.Name, out var canonical));
            Assert.Same(descriptor, canonical);
            Assert.Contains("beacon_" + descriptor.Name, descriptor.Aliases);
            foreach (var alias in descriptor.Aliases)
            {
                Assert.True(McpToolCatalog.TryResolve(alias, out var resolved));
                Assert.Same(descriptor, resolved);
            }
        }
    }
}
