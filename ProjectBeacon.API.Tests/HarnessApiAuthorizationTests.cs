namespace ProjectBeacon.API.Tests;

using System.Security.Claims;
using Application.Authorization;
using Domain.Common;
using Domain.Enums;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using ProjectBeacon.API.Auth;
using ProjectBeacon.API.Endpoints;

public sealed class HarnessApiAuthorizationTests
{
    private readonly Guid _projectId = Guid.NewGuid();
    private readonly Guid _taskId = Guid.NewGuid();
    private readonly Guid _subtaskId = Guid.NewGuid();

    [Fact]
    public void HarnessTokenCapabilities_AreCommandSpecificAndLeastPrivilege()
    {
        Assert.Equal(
            ApiTokenCapability.ContextRead | ApiTokenCapability.TaskRead | ApiTokenCapability.TaskWrite,
            HarnessApiTokenCapabilities.For(WorkstationCommandKind.ChatPrompt));
        Assert.Equal(
            ApiTokenCapability.ContextRead | ApiTokenCapability.TaskRead
                | ApiTokenCapability.TaskWrite | ApiTokenCapability.SessionDrive,
            HarnessApiTokenCapabilities.For(WorkstationCommandKind.RunPipelineSession));
        Assert.Equal(
            ApiTokenCapability.ContextRead | ApiTokenCapability.TaskRead,
            HarnessApiTokenCapabilities.For(WorkstationCommandKind.RunEvalTurn));

        Assert.False(HarnessApiTokenCapabilities.Chat.HasFlag(ApiTokenCapability.SessionDrive));
        Assert.True(HarnessApiTokenCapabilities.Pipeline.HasFlag(ApiTokenCapability.SessionDrive));
    }

    [Fact]
    public void ActorToken_IsBoundToItsOwnSubtaskLifecycleRoutes()
    {
        var resultPath = $"/v1/tasks/{_taskId:D}/subtasks/{_subtaskId:D}/result";
        var failPath = $"/v1/tasks/{_taskId:D}/subtasks/{_subtaskId:D}/fail";

        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/pipeline", _taskId, _subtaskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{Guid.NewGuid():D}/pipeline", _taskId, _subtaskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/workspace", _taskId, _subtaskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{Guid.NewGuid():D}/workspace", _taskId, _subtaskId,
            [McpToolNames.WorkspaceIndex]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/workspace", _taskId, _subtaskId,
            [McpToolNames.WorkspaceIndex]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/workspace/report%2Fabc", _taskId, _subtaskId,
            [McpToolNames.WorkspaceRead]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/workspace", _taskId, _subtaskId,
            [McpToolNames.WorkspaceIndex]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/workspace", _taskId, _subtaskId,
            [McpToolNames.WorkspaceCreateNote]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/workspace", _taskId, _subtaskId,
            [McpToolNames.WorkspaceAppendNote]));
        // Allowlists persisted before the workspace note split still grant the legacy name.
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/workspace", _taskId, _subtaskId,
            [McpToolNames.WorkspaceWrite]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, resultPath, _taskId, _subtaskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, failPath, _taskId, _subtaskId));

        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/subtasks/{Guid.NewGuid():D}/result", _taskId, _subtaskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, $"/v1/tasks/{Guid.NewGuid():D}/subtasks/{_subtaskId:D}/result", _taskId, _subtaskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/pipeline/approve", _taskId, _subtaskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/pipeline/verdict", _taskId, _subtaskId));
    }

    [Fact]
    public void ActorKnowledgeWriteRoutesRequireTheirExactMcpToolGrant()
    {
        var routes = new (string Path, string Tool)[]
        {
            ($"/v1/projects/{_projectId:D}/context/drafts", McpToolNames.ContextCreateDraft),
            ($"/v1/projects/{_projectId:D}/constraints/propose", McpToolNames.ConstraintPropose),
            ($"/v1/projects/{_projectId:D}/decisions/propose", McpToolNames.DecisionPropose),
            ($"/v1/projects/{_projectId:D}/proposals", McpToolNames.KnowledgePropose),
            ($"/v1/projects/{_projectId:D}/proposals/{Guid.NewGuid():D}/withdraw", McpToolNames.KnowledgeWithdraw)
        };

        foreach (var (path, requiredTool) in routes)
        {
            Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
                HttpMethods.Post, path, _taskId, _subtaskId));
            Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
                HttpMethods.Post, path, _taskId, _subtaskId, [McpToolNames.GetContextNode]));
            Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
                HttpMethods.Post, path, _taskId, _subtaskId, [requiredTool]));

            var foreignProjectPath = path.Replace(
                $"/projects/{_projectId:D}/",
                $"/projects/{Guid.NewGuid():D}/",
                StringComparison.Ordinal);
            Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
                HttpMethods.Post, foreignProjectPath, _taskId, _subtaskId, [requiredTool]));
        }
    }

    [Fact]
    public void DocsWriterCannotUseLegacyKnowledgeWritesEvenWithPersistedOldGrants()
    {
        var legacyWrites = new (string Path, string Tool)[]
        {
            ($"/v1/projects/{_projectId:D}/context/drafts", McpToolNames.ContextCreateDraft),
            ($"/v1/projects/{_projectId:D}/constraints/propose", McpToolNames.ConstraintPropose),
            ($"/v1/projects/{_projectId:D}/decisions/propose", McpToolNames.DecisionPropose)
        };

        foreach (var (path, tool) in legacyWrites)
        {
            var staleGrant = new[] { tool };
            Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
                HttpMethods.Post, path, _taskId, _subtaskId, staleGrant, "knowledge-curator"));
            Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
                HttpMethods.Post, path, _taskId, _subtaskId, staleGrant, "docs-writer"));
        }
    }

    [Fact]
    public void PlannerToken_CanOrchestrateOnlyItsPinnedTask()
    {
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/workspace", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/workspace", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/subtasks", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/subtasks/{_subtaskId:D}/session", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/pipeline/review/start", _taskId));

        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Post, $"/v1/tasks/{Guid.NewGuid():D}/subtasks", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/pipeline/approve", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/subtasks/{_subtaskId:D}/result", _taskId, _subtaskId));
    }

    [Fact]
    public void PlannerCannotLaunchActorSession()
    {
        var sessionId = Guid.NewGuid();
        var path = $"/v1/sessions/{sessionId:D}/launch";

        Assert.False(ApiTokenAuthMiddleware.IsHarnessRequestAllowed(
            WorkstationCommandKind.RunPipelineSession,
            PipelineRole.Planner,
            _projectId,
            _taskId,
            null,
            HttpMethods.Post,
            path,
            _taskId,
            PipelineRole.Actor,
            SessionStatus.Ready));

        Assert.False(ApiTokenAuthMiddleware.IsHarnessRequestAllowed(
            WorkstationCommandKind.RunPipelineSession,
            PipelineRole.Planner,
            _projectId,
            _taskId,
            null,
            HttpMethods.Post,
            path,
            Guid.NewGuid(),
            PipelineRole.Actor,
            SessionStatus.Ready));

        Assert.False(ApiTokenAuthMiddleware.IsHarnessRequestAllowed(
            WorkstationCommandKind.RunPipelineSession,
            PipelineRole.Planner,
            _projectId,
            _taskId,
            null,
            HttpMethods.Post,
            path,
            _taskId,
            PipelineRole.Review,
            SessionStatus.Ready));

        Assert.False(ApiTokenAuthMiddleware.IsHarnessRequestAllowed(
            WorkstationCommandKind.RunPipelineSession,
            PipelineRole.Planner,
            _projectId,
            _taskId,
            null,
            HttpMethods.Post,
            path,
            _taskId,
            PipelineRole.Actor,
            SessionStatus.Active));
    }

    [Fact]
    public void ReviewerToken_CanReviewButCannotPlanOrExecuteActorWork()
    {
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/workspace", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/workspace", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/pipeline/verdict", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/pipeline/review/check", _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsHarnessRequestAllowed(
            WorkstationCommandKind.RunPipelineSession, PipelineRole.Review, _projectId, _taskId, null,
            HttpMethods.Post, $"/v1/tasks/{Guid.NewGuid():D}/pipeline/review/check"));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/pipeline/approve", _taskId));

        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/subtasks", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/subtasks/{_subtaskId:D}/result", _taskId, _subtaskId));
    }

    [Fact]
    public void ActorVersionTools_RequireExplicitTaskAndProjectToolGrants()
    {
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/version-policy", _taskId, _subtaskId,
            [McpToolNames.VersionCheck]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/version-policy", _taskId, _subtaskId,
            [McpToolNames.WriteFile]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/version-policy", _taskId, _subtaskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/milestones", _taskId, _subtaskId,
            [McpToolNames.ReleaseContext]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/releases", _taskId, _subtaskId,
            [McpToolNames.ReleaseContext]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/releases", _taskId, _subtaskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/version-impact", _taskId, _subtaskId,
            [McpToolNames.ReleaseContext]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/version-impact", _taskId, _subtaskId,
            [McpToolNames.GetTaskVersionImpact]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/version-impact", _taskId, _subtaskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Put, $"/v1/tasks/{_taskId:D}/version-impact", _taskId, _subtaskId,
            [McpToolNames.VersionImpact]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Put, $"/v1/tasks/{_taskId:D}/version-impact", _taskId, _subtaskId,
            [McpToolNames.GetTaskVersionImpact]));
    }

    [Fact]
    public void ActorReleaseContext_CanReadOnlyItsOwnTask()
    {
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}", _taskId, _subtaskId,
            [McpToolNames.ReleaseContext]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}", _taskId, _subtaskId,
            [McpToolNames.VersionCheck]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{Guid.NewGuid():D}", _taskId, _subtaskId,
            [McpToolNames.ReleaseContext]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}", _taskId, _subtaskId));
    }

    [Fact]
    public void ReviewerVersionImpactConfirmation_IsAvailableOnlyToReviewerRole()
    {
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/version-policy", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/releases", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/version-impact", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/version-impact/review", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/version-impact/review", _taskId, _subtaskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/version-impact/review", _taskId));
    }

    [Fact]
    public void ReleaseContext_ReadsReleasesOnlyWithinPipelineRoleAndToolGrant()
    {
        var releases = $"/v1/projects/{_projectId:D}/releases";
        var milestones = $"/v1/projects/{_projectId:D}/milestones";

        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, releases, _taskId, _subtaskId, [McpToolNames.ReleaseContext]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, releases, _taskId, _subtaskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, milestones, _taskId, _subtaskId, [McpToolNames.ReleaseContext]));

        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Get, releases, _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Get, releases, _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, releases, _taskId, _subtaskId, [McpToolNames.ReleaseContext]));
    }

    [Fact]
    public void PlannerAndReviewer_CanReadVersionContextButCannotDeclareActorImpact()
    {
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/version-policy", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/releases", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}/version-impact", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner,
            HttpMethods.Put, $"/v1/tasks/{_taskId:D}/version-impact", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Review,
            HttpMethods.Put, $"/v1/tasks/{_taskId:D}/version-impact", _taskId));
    }

    [Fact]
    public void EvalToken_IsReadOnlyAndCannotAccessPipelineLifecycle()
    {
        Assert.True(Allowed(WorkstationCommandKind.RunEvalTurn, null,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/tasks", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.RunEvalTurn, null,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/context/nodes", _taskId));

        Assert.False(Allowed(WorkstationCommandKind.RunEvalTurn, null,
            HttpMethods.Post, $"/v1/projects/{_projectId:D}/tasks", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunEvalTurn, null,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/pipeline/start", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.RunEvalTurn, null,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/subtasks", _taskId));
    }

    [Fact]
    public void CookieUploadOriginMustMatchSchemeHostAndPort()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("beacon.example.com");
        context.Request.Headers["Origin"] = "https://beacon.example.com";
        Assert.True(TaskAttachmentEndpoints.IsSameOriginUpload(context.Request));

        context.Request.Headers["Origin"] = "https://evil.beacon.example.com";
        Assert.False(TaskAttachmentEndpoints.IsSameOriginUpload(context.Request));

        context.Request.Headers["Origin"] = "http://beacon.example.com";
        Assert.False(TaskAttachmentEndpoints.IsSameOriginUpload(context.Request));

        context.Request.Headers["Origin"] = "https://beacon.example.com:444";
        Assert.False(TaskAttachmentEndpoints.IsSameOriginUpload(context.Request));

        context.Request.Headers.Remove("Origin");
        Assert.False(TaskAttachmentEndpoints.IsSameOriginUpload(context.Request));
    }

    [Fact]
    public void CookieAttachmentUpload_RequiresOriginBasedOnAuthenticatedSchemeNotHeaderPresence()
    {
        var cookieContext = new DefaultHttpContext();
        cookieContext.User = new ClaimsPrincipal(
            new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme));
        Assert.True(TaskAttachmentEndpoints.UsesCookieAuthentication(cookieContext));

        var jwtContext = new DefaultHttpContext();
        jwtContext.User = new ClaimsPrincipal(new ClaimsIdentity("Bearer"));
        Assert.False(TaskAttachmentEndpoints.UsesCookieAuthentication(jwtContext));

        var apiTokenContext = new DefaultHttpContext();
        apiTokenContext.User = new ClaimsPrincipal(new ClaimsIdentity("ApiToken"));
        Assert.False(TaskAttachmentEndpoints.UsesCookieAuthentication(apiTokenContext));
    }

    [Fact]
    public void CookieAttachmentUpload_AcceptsExactSameOrigin()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("beacon.example.com");
        context.Request.Headers["Origin"] = "https://beacon.example.com";

        Assert.True(TaskAttachmentEndpoints.IsSameOriginUpload(context.Request));
    }

    [Theory]
    [InlineData("https://evil.example.com", "https", "beacon.example.com", 443)]
    [InlineData("https://beacon.example.com.evil.test", "https", "beacon.example.com", 443)]
    [InlineData("http://beacon.example.com", "https", "beacon.example.com", 443)]
    [InlineData("https://beacon.example.com:8443", "https", "beacon.example.com", 443)]
    [InlineData("https://beacon.example.com/upload", "https", "beacon.example.com", 443)]
    [InlineData("https://beacon.example.com", "https", "beacon.example.com", 8443)]
    public void CookieAttachmentUpload_RejectsOriginMismatch(
        string origin, string requestScheme, string requestHost, int requestPort)
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = requestScheme;
        context.Request.Host = new HostString(requestHost, requestPort);
        context.Request.Headers["Origin"] = origin;

        Assert.False(TaskAttachmentEndpoints.IsSameOriginUpload(context.Request));
    }

    [Fact]
    public void CookieAttachmentUpload_RejectsMissingOrMalformedOrigin()
    {
        var context = new DefaultHttpContext();
        context.Request.Scheme = "https";
        context.Request.Host = new HostString("beacon.example.com");

        Assert.False(TaskAttachmentEndpoints.IsSameOriginUpload(context.Request));

        context.Request.Headers["Origin"] = "null";
        Assert.False(TaskAttachmentEndpoints.IsSameOriginUpload(context.Request));
    }

    [Fact]
    public void ActorCanReadTaskAttachmentsOnlyWhenEachToolIsExplicitlyGranted()
    {
        var listPath = $"/v1/projects/{_projectId:D}/tasks/{_taskId:D}/attachments";
        var readPath = $"{listPath}/{Guid.NewGuid():D}";

        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, listPath, _taskId, _subtaskId));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, readPath, _taskId, _subtaskId,
            [McpToolNames.TaskListAttachments]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, listPath, _taskId, _subtaskId,
            [McpToolNames.TaskListAttachments]));
        Assert.True(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, readPath, _taskId, _subtaskId,
            [McpToolNames.TaskReadAttachment]));

        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/projects/{Guid.NewGuid():D}/tasks/{_taskId:D}/attachments",
            _taskId, _subtaskId, [McpToolNames.TaskListAttachments]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/tasks/{Guid.NewGuid():D}/attachments",
            _taskId, _subtaskId, [McpToolNames.TaskListAttachments]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Post, listPath, _taskId, _subtaskId, [McpToolNames.TaskListAttachments]));
        Assert.False(Allowed(WorkstationCommandKind.RunPipelineSession, PipelineRole.Actor,
            HttpMethods.Get, $"{listPath}/not-a-guid", _taskId, _subtaskId,
            [McpToolNames.TaskReadAttachment]));
    }

    [Fact]
    public void PlannerReviewerAndEvalCanReadOnlyAttachmentsForTheirPinnedTask()
    {
        var listPath = $"/v1/projects/{_projectId:D}/tasks/{_taskId:D}/attachments";
        var readPath = $"{listPath}/{Guid.NewGuid():D}";
        var wrongProjectPath = $"/v1/projects/{Guid.NewGuid():D}/tasks/{_taskId:D}/attachments";
        var wrongTaskPath = $"/v1/projects/{_projectId:D}/tasks/{Guid.NewGuid():D}/attachments";

        var allowedRoles = new (WorkstationCommandKind Kind, PipelineRole? Role)[]
        {
            (WorkstationCommandKind.RunPipelineSession, PipelineRole.Planner),
            (WorkstationCommandKind.RunPipelineSession, PipelineRole.Review),
            (WorkstationCommandKind.RunEvalTurn, null)
        };

        foreach (var (kind, role) in allowedRoles)
        {
            Assert.True(Allowed(kind, role, HttpMethods.Get, listPath, _taskId));
            Assert.True(Allowed(kind, role, HttpMethods.Get, readPath, _taskId));
            Assert.False(Allowed(kind, role, HttpMethods.Get, wrongProjectPath, _taskId));
            Assert.False(Allowed(kind, role, HttpMethods.Get, wrongTaskPath, _taskId));
            Assert.False(Allowed(kind, role, HttpMethods.Post, listPath, _taskId));
        }
    }

    [Fact]
    public void PlannerContextCompileMustStayPinnedToItsPipelineTask()
    {
        var matchingTask = System.Text.Json.JsonSerializer.Serialize(new
        {
            taskId = _taskId,
            includeHandoff = false
        });
        var differentTask = System.Text.Json.JsonSerializer.Serialize(new { taskId = Guid.NewGuid() });
        var taskOmitted = System.Text.Json.JsonSerializer.Serialize(new { includeHandoff = false });

        Assert.True(ApiTokenAuthMiddleware.IsContextCompileBodyScoped(matchingTask, _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsContextCompileBodyScoped(differentTask, _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsContextCompileBodyScoped(taskOmitted, _taskId));
    }

    [Fact]
    public void TaskBoundChat_IsLimitedToItsTaskAndSelectedProjectContext()
    {
        Assert.True(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Get, $"/v1/tasks/{_taskId:D}", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Put, $"/v1/tasks/{_taskId:D}", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Patch, $"/v1/tasks/{_taskId:D}/status", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/context/nodes", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/milestones", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/tasks/{_taskId:D}/attachments", _taskId));
        Assert.True(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Post, "/v1/work/finish_work", _taskId));

        // Task-bound chat must not enumerate or mutate other tasks, nor list project tasks.
        Assert.False(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Get, $"/v1/tasks/{Guid.NewGuid():D}", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Put, $"/v1/tasks/{Guid.NewGuid():D}", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/tasks", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Get, $"/v1/projects/{Guid.NewGuid():D}/context/nodes", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Post, $"/v1/tasks/{_taskId:D}/status", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Delete, $"/v1/tasks/{_taskId:D}", _taskId));
        Assert.False(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/reports", _taskId));
    }

    [Fact]
    public void TaskBoundChat_BodyScopedOperationsMustRepeatTheBoundTaskId()
    {
        var matching = System.Text.Json.JsonSerializer.Serialize(new
        {
            taskId = _taskId,
            includeHandoff = false
        });
        var different = System.Text.Json.JsonSerializer.Serialize(new { taskId = Guid.NewGuid() });
        var omitted = System.Text.Json.JsonSerializer.Serialize(new { includeHandoff = false });
        var malformed = """{"taskId":""";

        Assert.True(ApiTokenAuthMiddleware.IsContextCompileBodyScoped(matching, _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsContextCompileBodyScoped(different, _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsContextCompileBodyScoped(omitted, _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsContextCompileBodyScoped(malformed, _taskId));

        Assert.True(ApiTokenAuthMiddleware.IsTaskBodyScoped(matching, _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsTaskBodyScoped(different, _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsTaskBodyScoped(omitted, _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsTaskBodyScoped(malformed, _taskId));
        Assert.False(ApiTokenAuthMiddleware.IsTaskBodyScoped(matching, Guid.Empty));
    }

    [Fact]
    public void UnboundChat_RetainsExistingProjectWideToolSurface()
    {
        // A null TaskId is deliberate for free project chats. This remains distinct from
        // task-bound routing and is constrained by the token's project/capability checks.
        Assert.True(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Get, $"/v1/projects/{_projectId:D}/tasks", taskId: null));
        Assert.True(Allowed(WorkstationCommandKind.ChatPrompt, null,
            HttpMethods.Post, $"/v1/tasks/{Guid.NewGuid():D}/status", taskId: null));
    }

    [Fact]
    public void AllHarnessRequestsAreBoundToTheTokenProject()
    {
        Assert.False(ApiTokenAuthMiddleware.IsHarnessRequestAllowed(
            WorkstationCommandKind.RunEvalTurn,
            null,
            _projectId,
            _taskId,
            null,
            HttpMethods.Get,
            $"/v1/projects/{Guid.NewGuid():D}/tasks"));
    }

    [Fact]
    public void HarnessPipelineClaims_AreAttachedToTheIdentityBeforeActorContextIsCreated()
    {
        var tokenId = Guid.NewGuid();
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var subtaskId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var identity = new ClaimsIdentity(ActorContextFactory.ApiTokenAuthType);
        identity.AddClaim(new Claim("token_id", tokenId.ToString("D")));
        identity.AddClaim(new Claim("project_id", projectId.ToString("D")));
        identity.AddClaim(new Claim("capabilities", ((long)ApiTokenCapability.SessionDrive).ToString()));

        ApiTokenAuthMiddleware.ApplyHarnessPipelineClaims(
            identity, PipelineRole.Actor, taskId, subtaskId, sessionId);

        var actor = ActorContextFactory.FromPrincipal(new ClaimsPrincipal(identity));
        Assert.Equal(PipelineRole.Actor, actor.PipelineRole);
        Assert.Equal(taskId, actor.PipelineTaskId);
        Assert.Equal(subtaskId, actor.PipelineSubtaskId);
        Assert.Equal(sessionId, actor.PipelineSessionId);
    }

    private bool Allowed(
        WorkstationCommandKind commandKind,
        PipelineRole? role,
        string method,
        string path,
        Guid? taskId = null,
        Guid? subtaskId = null,
        IReadOnlyList<string>? allowedMcpTools = null,
        string? actorProfileKey = "knowledge-curator")
        => ApiTokenAuthMiddleware.IsHarnessRequestAllowed(
            commandKind,
            role,
            _projectId,
            taskId,
            subtaskId,
            method,
            path,
            allowedMcpTools: allowedMcpTools,
            actorProfileKey: actorProfileKey);
}
