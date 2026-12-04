namespace ProjectBeacon.Application.Identity;

using Application.Authorization;
using Application.Common;
using Domain.Enums;

/// <summary>Organization whose members are listed.</summary>
public sealed record ListOrgMembersRequest(Guid OrgId);
/// <summary>Lists members visible to organization managers.</summary>
public sealed record ListOrgMembersCommand(ListOrgMembersRequest Request, ActorContext Actor)
    : ICommand<Result<IList<OrgMemberDto>>>;

/// <summary>Organization member and replacement role.</summary>
public sealed record ChangeOrgMemberRoleRequest(Guid OrgId, Guid UserId, MemberRole Role);
/// <summary>Changes one member's organization role.</summary>
public sealed record ChangeOrgMemberRoleCommand(ChangeOrgMemberRoleRequest Request, ActorContext Actor)
    : ICommand<Result<OrgMemberDto>>;

/// <summary>Organization and member to remove. A user may remove their own membership.</summary>
public sealed record RemoveOrgMemberRequest(Guid OrgId, Guid UserId);
/// <summary>Removes one organization membership.</summary>
public sealed record RemoveOrgMemberCommand(RemoveOrgMemberRequest Request, ActorContext Actor)
    : ICommand<Result>;

/// <summary>Organization membership fields exposed to an authorized organization manager.</summary>
public sealed record OrgMemberDto(
    Guid Id,
    Guid UserId,
    MemberRole Role,
    DateTime JoinedAt,
    string? Login,
    string? Email);
