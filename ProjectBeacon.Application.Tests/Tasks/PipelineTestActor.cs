namespace ProjectBeacon.Application.Tests;

using ProjectBeacon.Application.Authorization;
using Domain.Enums;

/// <summary>
/// Explicit actor used by pipeline behavior tests that exercise state transitions rather
/// than authorization. Authorization-specific tests use normal project members or scoped tokens.
/// </summary>
internal static class PipelineTestActor
{
    public static ActorContext AdminFor(Guid projectId) => new(
        ActorType.ApiToken,
        UserId: null,
        IsAdmin: false,
        TokenId: Guid.NewGuid(),
        DeviceId: null,
        ProjectId: projectId,
        OrgId: null,
        Capabilities: ApiTokenCapability.Admin | ApiTokenCapability.TaskRead | ApiTokenCapability.TaskWrite | ApiTokenCapability.SessionDrive);

    public static ActorContext HumanAdminFor(Guid projectId) => new(
        ActorType.Human,
        UserId: Guid.NewGuid(),
        IsAdmin: true,
        TokenId: null,
        DeviceId: null,
        ProjectId: projectId,
        OrgId: null,
        Capabilities: ApiTokenCapability.None);

    public static ActorContext ReviewerFor(Guid projectId, Guid taskId, Guid sessionId) => new(
        ActorType.ApiToken,
        UserId: null,
        IsAdmin: false,
        TokenId: Guid.NewGuid(),
        DeviceId: null,
        ProjectId: projectId,
        OrgId: null,
        Capabilities: ApiTokenCapability.SessionDrive,
        PipelineRole: PipelineRole.Review,
        PipelineTaskId: taskId,
        PipelineSubtaskId: null,
        PipelineSessionId: sessionId);
}
