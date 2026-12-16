namespace ProjectBeacon.Application.Attention;

using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Domain.Common;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Family 2 of the customer attention feed (notifications contract 2026-12-16 §10.1): a
/// pipeline session that entered WaitingForUser with an unanswered form. The audience is not
/// the project's review gate — it is exactly the responders of the form-pinned workstation,
/// mirroring ListWaitingPipelineTasksHandler: the owner of the non-revoked device named in the
/// activity snapshot, still attached to the session's project runtime, holding effective
/// Pipeline/Execute access. Staging and feed visibility share these helpers so the badge and
/// the list cannot disagree about who is eligible.
/// </summary>
internal static class PipelineFormAttention
{
    /// <summary>
    /// Whether the snapshot carries at least one unanswered form. The workstation session id is
    /// required, mirroring the canonical waiting screen and the reply path, which both refuse to
    /// drive a session without it: a pointer for such a session would point the feed at a screen
    /// that can never answer it.
    /// </summary>
    internal static bool HasUnansweredForm(PipelineActivityV1? activity) =>
        activity is not null
        && !string.IsNullOrWhiteSpace(activity.ExternalSessionId)
        && activity.Forms.Any(form => !string.IsNullOrWhiteSpace(form.Id) && form.Answer is null);

    internal static bool TryGetFormDeviceId(PipelineActivityV1? activity, out Guid deviceId)
    {
        deviceId = Guid.Empty;
        if (activity is null || string.IsNullOrWhiteSpace(activity.DeviceId))
            return false;
        return Guid.TryParse(activity.DeviceId, out deviceId);
    }

    /// <summary>
    /// The recipients of a waiting-form pointer for one session: the owner of the pinned device
    /// when that device is still a valid responder for the project, otherwise nobody. The device
    /// owner is resolved without query filters (the staging unit of work may run inside a
    /// transaction on a context whose filters would hide the device row), and every eligibility
    /// gate below re-runs the responder rules the reply path enforces.
    /// </summary>
    internal static async Task<IReadOnlyList<Guid>> ResolveRecipientsAsync(
        IBeaconDb db,
        IAuthorizationService authorization,
        Guid projectId,
        Guid deviceId,
        CancellationToken ct)
    {
        var device = await db.DaemonDevices.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(row => row.Id == deviceId, ct);
        if (device is null || device.RevokedAt is not null)
            return [];

        var attached = await db.ProjectRuntimes.IgnoreQueryFilters().AsNoTracking()
            .AnyAsync(row => row.ProjectId == projectId && row.DeviceId == deviceId, ct);
        if (!attached)
            return [];

        var actor = new ActorContext(
            ActorType.Human, device.UserId, false, null, null, projectId, null,
            ApiTokenCapability.None);
        var access = await authorization.CanAsync(
            db, actor, ResourceType.Pipeline, AuthAction.Execute, projectId: projectId, ct: ct);
        return access.Success ? [device.UserId] : [];
    }

    /// <summary>
    /// Whether the signed-in actor may answer the form pinned in a waiting session's snapshot:
    /// the same responder rules as ResolveRecipientsAsync, evaluated against the caller.
    /// </summary>
    internal static async Task<bool> IsEligibleResponderAsync(
        IBeaconDb db,
        IAuthorizationService authorization,
        ActorContext actor,
        Guid projectId,
        Guid deviceId,
        CancellationToken ct)
    {
        if (!actor.IsHuman || actor.UserId is not { } userId)
            return false;
        if (await ResolveRecipientsAsync(db, authorization, projectId, deviceId, ct) is not [var recipient])
            return false;
        return recipient == userId;
    }
}