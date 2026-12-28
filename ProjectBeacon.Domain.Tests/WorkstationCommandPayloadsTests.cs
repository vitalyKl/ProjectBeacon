namespace ProjectBeacon.Domain.Tests;

using System.Text.Json;
using ProjectBeacon.Domain.Common;
using ProjectBeacon.Domain.Enums;
using Xunit;

public sealed class WorkstationCommandPayloadsTests
{
    [Fact]
    public void PipelineSession_ParsesAllScopeFields()
    {
        var projectId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var subtaskId = Guid.NewGuid();
        var json = $$"""{"projectId":"{{projectId}}","taskId":"{{taskId}}","sessionId":"{{sessionId}}","role":"actor","subtaskId":"{{subtaskId}}"}""";

        var parsed = WorkstationCommandPayloads.TryReadPipelineSession(json, out var payload);

        Assert.True(parsed);
        Assert.Equal(projectId, payload.ProjectId);
        Assert.Equal(taskId, payload.TaskId);
        Assert.Equal(sessionId, payload.SessionId);
        Assert.Equal(PipelineRole.Actor, payload.Role);
        Assert.Equal(subtaskId, payload.SubtaskId);
        Assert.Equal("native", payload.Runtime);
    }

    [Theory]
    [InlineData("maf")]
    [InlineData(" MAF ")]
    public void PipelineSession_AcceptsAndNormalizesMafRuntime(string runtime)
    {
        var json = JsonSerializer.Serialize(new
        {
            projectId = Guid.NewGuid(),
            taskId = Guid.NewGuid(),
            sessionId = Guid.NewGuid(),
            role = "Planner",
            runtime
        });

        Assert.True(WorkstationCommandPayloads.TryReadPipelineSession(json, out var payload));
        Assert.Equal("maf", payload.Runtime);
    }

    [Theory]
    [InlineData("opencode")]
    [InlineData("shell")]
    [InlineData("")]
    public void PipelineSession_RejectsUnsupportedRuntime(string runtime)
    {
        var json = JsonSerializer.Serialize(new
        {
            projectId = Guid.NewGuid(),
            taskId = Guid.NewGuid(),
            sessionId = Guid.NewGuid(),
            role = "Planner",
            runtime
        });

        Assert.False(WorkstationCommandPayloads.TryReadPipelineSession(json, out _));
    }

    [Fact]
    public void PipelineSession_AllowsMissingSubtaskForSupervisorRoles()
    {
        var json = $$"""{"projectId":"{{Guid.NewGuid()}}","taskId":"{{Guid.NewGuid()}}","sessionId":"{{Guid.NewGuid()}}","role":"Planner"}""";

        var parsed = WorkstationCommandPayloads.TryReadPipelineSession(json, out var payload);

        Assert.True(parsed);
        Assert.Equal(PipelineRole.Planner, payload.Role);
        Assert.Null(payload.SubtaskId);
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("")]
    public void PipelineSession_RejectsUnknownRole(string role)
    {
        var json = $$"""{"projectId":"{{Guid.NewGuid()}}","taskId":"{{Guid.NewGuid()}}","sessionId":"{{Guid.NewGuid()}}","role":"{{role}}"}""";

        Assert.False(WorkstationCommandPayloads.TryReadPipelineSession(json, out _));
    }

    [Fact]
    public void EvalTurn_NormalizesSupportedRuntime()
    {
        var evalRunId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var json = $$"""{"evalRunId":"{{evalRunId}}","taskId":"{{taskId}}","runtime":" Native "}""";

        var parsed = WorkstationCommandPayloads.TryReadEvalTurn(json, out var payload);

        Assert.True(parsed);
        Assert.Equal(evalRunId, payload.EvalRunId);
        Assert.Equal(taskId, payload.TaskId);
        Assert.Equal("native", payload.Runtime);
    }

    [Theory]
    [InlineData("maf")]
    [InlineData(" MAF ")]
    public void EvalTurn_AcceptsMafRuntime(string runtime)
    {
        var json = JsonSerializer.Serialize(new
        {
            evalRunId = Guid.NewGuid(),
            taskId = Guid.NewGuid(),
            runtime
        });

        var parsed = WorkstationCommandPayloads.TryReadEvalTurn(json, out var payload);

        Assert.True(parsed);
        Assert.Equal("maf", payload.Runtime);
    }

    [Theory]
    [InlineData("shell")]
    [InlineData("opencode")]
    [InlineData("unknown")]
    public void EvalTurn_RejectsUnsupportedRuntime(string runtime)
    {
        var json = JsonSerializer.Serialize(new
        {
            evalRunId = Guid.NewGuid(),
            taskId = Guid.NewGuid(),
            runtime
        });

        Assert.False(WorkstationCommandPayloads.TryReadEvalTurn(json, out _));
    }

    [Fact]
    public void ChatPrompt_RequiresExternalSessionId()
    {
        var sessionId = Guid.NewGuid();
        var taskId = Guid.NewGuid();
        var json = JsonSerializer.Serialize(new { chatSessionId = sessionId, externalSessionId = "ext-123", taskId });

        var parsed = WorkstationCommandPayloads.TryReadChatPrompt(json, out var payload);

        Assert.True(parsed);
        Assert.Equal(sessionId, payload.ChatSessionId);
        Assert.Equal("ext-123", payload.ExternalSessionId);
        Assert.Equal(taskId, payload.TaskId);

        var freeChat = JsonSerializer.Serialize(new { chatSessionId = sessionId, externalSessionId = "ext-123", taskId = (Guid?)null });
        Assert.True(WorkstationCommandPayloads.TryReadChatPrompt(freeChat, out var freePayload));
        Assert.Null(freePayload.TaskId);

        var invalidTask = JsonSerializer.Serialize(new { chatSessionId = sessionId, externalSessionId = "ext-123", taskId = "not-a-guid" });
        Assert.False(WorkstationCommandPayloads.TryReadChatPrompt(invalidTask, out _));
        var whitespaceExternalId = JsonSerializer.Serialize(new { chatSessionId = sessionId, externalSessionId = " " });
        Assert.False(WorkstationCommandPayloads.TryReadChatPrompt(whitespaceExternalId, out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("null")]
    public void Readers_RejectMalformedOrNonObjectPayloads(string json)
    {
        Assert.False(WorkstationCommandPayloads.TryReadPipelineSession(json, out _));
        Assert.False(WorkstationCommandPayloads.TryReadEvalTurn(json, out _));
        Assert.False(WorkstationCommandPayloads.TryReadChatPrompt(json, out _));
    }
}
