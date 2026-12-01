namespace ProjectBeacon.Application.Tests;

using Application.Authorization;
using Domain.Enums;

public static class TestActorFactory
{
    public static ActorContext MemberFor(Guid projectId, Guid userId) =>
        new(
            ActorType.Human,
            UserId: userId,
            IsAdmin: false,
            TokenId: null,
            DeviceId: null,
            ProjectId: projectId,
            OrgId: null,
            Capabilities: ApiTokenCapability.None);

    public static ActorContext AdminFor(Guid projectId) =>
        new(
            ActorType.ApiToken,
            UserId: null,
            IsAdmin: false,
            TokenId: Guid.NewGuid(),
            DeviceId: null,
            ProjectId: projectId,
            OrgId: null,
            Capabilities: ApiTokenCapability.Admin | ApiTokenCapability.TaskRead | ApiTokenCapability.TaskWrite | ApiTokenCapability.SessionDrive);
}
