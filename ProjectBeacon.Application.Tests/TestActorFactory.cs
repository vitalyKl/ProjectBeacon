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
}
