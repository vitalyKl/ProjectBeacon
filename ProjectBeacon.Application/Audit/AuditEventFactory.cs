namespace ProjectBeacon.Application.Audit;

using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Domain.Entities.Audit;

/// <summary>Maps a trusted request actor to the immutable domain audit envelope.</summary>
public static class AuditEventFactory
{
    /// <summary>Creates a system-originated audit event for trusted internal workflows.</summary>
    public static AuditEvent ForSystem(
        string action,
        string targetType,
        string? targetId,
        Guid? orgId = null,
        Guid? projectId = null,
        AuditOutcome outcome = AuditOutcome.Success,
        string? detailsJson = null) =>
        AuditEvent.Create(
            DateTime.UtcNow,
            AuditActorKind.System,
            null,
            null,
            null,
            action,
            targetType,
            targetId,
            orgId,
            projectId,
            outcome,
            detailsJson: detailsJson);

    public static AuditEvent ForActor(
        ActorContext actor,
        string action,
        string targetType,
        string? targetId,
        Guid? orgId,
        Guid? projectId,
        AuditOutcome outcome = AuditOutcome.Success,
        string? detailsJson = null)
    {
        var actorKind = actor.Type switch
        {
            ActorType.Human => AuditActorKind.Human,
            ActorType.ApiToken => AuditActorKind.ApiToken,
            ActorType.Device => AuditActorKind.Device,
            ActorType.Worker => AuditActorKind.Worker,
            _ => throw new ArgumentOutOfRangeException(nameof(actor), "Unknown actor type.")
        };

        // AuditEvent stores one principal per event. An API-token ActorContext may
        // retain the owning user id for authorization, but the audit identity is the token.
        var actorUserId = actor.Type == ActorType.Human ? actor.UserId : null;
        var actorTokenId = actor.Type == ActorType.ApiToken ? actor.TokenId : null;
        var actorDeviceId = actor.Type == ActorType.Device ? actor.DeviceId : null;

        return AuditEvent.Create(
            DateTime.UtcNow,
            actorKind,
            actorUserId,
            actorTokenId,
            actorDeviceId,
            action,
            targetType,
            targetId,
            orgId,
            projectId,
            outcome,
            detailsJson: detailsJson);
    }
}
