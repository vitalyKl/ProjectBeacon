using ProjectBeacon.Application.Authorization;
using ProjectBeacon.Application.Common;
using ProjectBeacon.Application.Persistence;
using ProjectBeacon.Domain.Enums;

namespace ProjectBeacon.Web.Tests.Bunit;

/// <summary>
/// IAuthorizationService decorator that holds CanAsync until <see cref="Release"/> is called
/// (after <see cref="ArmBlocking"/>). PipelineDialog.Save reaches authorization through
/// CreateSubtaskHandler without touching the authentication provider, so this is the
/// blocking point for its mid-save tests (PB-09).
/// </summary>
internal sealed class GatedAuthorizationService : IAuthorizationService
{
    private readonly AuthorizationService _inner = new();
    private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _blocking;

    public void ArmBlocking() => _blocking = true;

    public void Release() => _gate.TrySetResult(true);

    public Task<Result> CanAsync(
        IBeaconDb db, ActorContext actor,
        ResourceType resource, AuthAction action,
        Guid? projectId = null, Guid? orgId = null,
        CancellationToken ct = default)
    {
        if (!_blocking)
            return _inner.CanAsync(db, actor, resource, action, projectId, orgId, ct);
        return GateThenAsync(() => _inner.CanAsync(db, actor, resource, action, projectId, orgId, ct));
    }

    public Task<Result> CanAddMemberAsync(
        IBeaconDb db, ActorContext actor, Guid projectId,
        Guid targetUserId, MemberRole targetRole,
        CancellationToken ct = default)
        => _inner.CanAddMemberAsync(db, actor, projectId, targetUserId, targetRole, ct);

    public Task<Result> CanAddMemberAsync(
        IBeaconDb db, ActorContext actor, Guid projectId,
        MemberRole targetRole,
        CancellationToken ct = default)
        => _inner.CanAddMemberAsync(db, actor, projectId, targetRole, ct);

    public Task<Result> CanAddOrgMemberAsync(
        IBeaconDb db, ActorContext actor, Guid orgId,
        MemberRole targetRole,
        CancellationToken ct = default)
        => _inner.CanAddOrgMemberAsync(db, actor, orgId, targetRole, ct);

    public Task<Result> CanRemoveMemberAsync(
        IBeaconDb db, ActorContext actor, Guid projectId,
        Guid targetUserId,
        CancellationToken ct = default)
        => _inner.CanRemoveMemberAsync(db, actor, projectId, targetUserId, ct);

    public Task<Result> CanCreateTokenAsync(
        IBeaconDb db, ActorContext actor, Guid projectId,
        ApiTokenCapability requestedCapabilities,
        CancellationToken ct = default)
        => _inner.CanCreateTokenAsync(db, actor, projectId, requestedCapabilities, ct);

    public bool HasCapability(ActorContext actor, ApiTokenCapability required) =>
        _inner.HasCapability(actor, required);

    private async Task<Result> GateThenAsync(Func<Task<Result>> action)
    {
        await _gate.Task;
        return await action();
    }
}