namespace ProjectBeacon.API.Endpoints;

using ProjectBeacon.API;
using ProjectBeacon.API.Auth;

using Application.Common;
using Application.Identity;
using Application.Projects;
using Application.Organizations;
using Infrastructure.Data;
using Domain.Entities.Identity;
using Domain.Enums;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Organization and org-invite HTTP endpoints.
/// </summary>
public static class OrgEndpoints
{
    /// <summary>
    /// Maps every route in this method with <c>RequireHuman</c>, including the owner-only data archive download at <c>GET /v1/orgs/{orgId:guid}/export.zip</c>.
    /// </summary>
    public static IEndpointRouteBuilder MapOrgEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/orgs", CreateOrg).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapPut("/v1/orgs/{orgId:guid}", UpdateOrg).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/orgs/{orgId:guid}", GetOrg).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/orgs", ListOrgs).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/orgs/administrable", ListAdministrableOrgs)
            .RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/orgs/{orgId:guid}/export.zip", ExportOrganizationData)
            .RequireAuthorization().DisableAntiforgery().RequireHuman().RequireRateLimiting("auth-read");
        app.MapGet("/v1/orgs/{orgId:guid}/members", ListMembers).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapPut("/v1/orgs/{orgId:guid}/members/{userId:guid}/role", ChangeMemberRole).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapDelete("/v1/orgs/{orgId:guid}/members/{userId:guid}", RemoveMember).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapPost("/v1/orgs/{orgId:guid}/invites", CreateInvite).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapGet("/v1/orgs/{orgId:guid}/invites", ListInvites).RequireAuthorization().DisableAntiforgery().RequireHuman();
        app.MapDelete("/v1/orgs/{orgId:guid}/invites/{inviteId:guid}", RevokeInvite).RequireAuthorization().DisableAntiforgery().RequireHuman();

        return app;
    }

    private static async Task<IResult> CreateOrg(
        [FromBody] CreateOrgRequest request,
        HttpContext ctx,
        CreateOrgHandler handler)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(command: new CreateOrgCommand(request, actor));

        return result.Success
            ? Results.Ok(MapOrgResponse(result.Value!))
            : result.FromResult();
    }

    private static async Task<IResult> UpdateOrg(Guid orgId, [FromBody] UpdateOrgRequest request, UpdateOrgHandler handler, HttpContext ctx)
    {
        if (orgId != request.OrgId)
            return ProblemResults.Bad("OrgId mismatch.");

        var result = await handler.HandleAsync(new UpdateOrgCommand(request, ctx.GetActor()));

        return result.Success
            ? Results.Ok(MapOrgResponse(result.Value!))
            : result.FromResult(404);
    }

    private static async Task<IResult> GetOrg(Guid orgId, GetOrgHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            new GetOrgCommand(new GetOrgRequest(orgId), ctx.GetActor()), ct);

        return result.Success
            ? Results.Ok(MapOrgResponse(result.Value!))
            : result.FromResult(404);
    }

    private static async Task<IResult> ListOrgs(ListOrgsHandler handler, HttpContext ctx, CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            new ListOrgsCommand(new ListOrgsRequest(), ctx.GetActor()), ct);

        return result.Success
            ? Results.Ok(result.Value?.Select(MapOrgResponse))
            : result.FromResult();
    }

    private static async Task<IResult> ListAdministrableOrgs(
        ListAdministrableOrgsHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            new ListAdministrableOrgsCommand(ctx.GetActor()), ct);

        return result.Success
            ? Results.Ok(result.Value)
            : result.FromResult();
    }

    private static OrgDto MapOrgResponse(OrgDto dto) =>
        new(dto.Id, dto.Name, dto.Description, dto.CreatedAt, dto.UpdatedAt);

    private static async Task<IResult> ListMembers(
        Guid orgId,
        ListOrgMembersHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            new ListOrgMembersCommand(new ListOrgMembersRequest(orgId), ctx.GetActor()), ct);
        return result.Success
            ? Results.Ok(result.Value)
            : result.FromResult();
    }

    private static async Task<IResult> ChangeMemberRole(
        Guid orgId,
        Guid userId,
        [FromBody] ChangeOrgMemberRoleBody body,
        ChangeOrgMemberRoleHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            new ChangeOrgMemberRoleCommand(
                new ChangeOrgMemberRoleRequest(orgId, userId, body.Role),
                ctx.GetActor()),
            ct);
        return result.Success
            ? Results.Ok(result.Value)
            : result.FromResult();
    }

    private static async Task<IResult> RemoveMember(
        Guid orgId,
        Guid userId,
        RemoveOrgMemberHandler handler,
        HttpContext ctx,
        CancellationToken ct)
    {
        var result = await handler.HandleAsync(
            new RemoveOrgMemberCommand(new RemoveOrgMemberRequest(orgId, userId), ctx.GetActor()), ct);
        return result.Success
            ? Results.NoContent()
            : result.FromResult();
    }

    private static async Task<IResult> ExportOrganizationData(
        Guid orgId,
        HttpContext ctx,
        IOrganizationDataExportService exportService,
        CancellationToken ct)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var result = await exportService.ExportAsync(orgId, ctx.GetActor(), ct);
        return result.Success
            ? Results.File(result.Value!.Content, "application/zip", result.Value.FileName)
            : result.FromResult();
    }

    private static async Task<IResult> CreateInvite(
        Guid orgId, [FromBody] CreateInviteBody body, CreateOrgInviteHandler handler, HttpContext ctx)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(new CreateOrgInviteRequest(
            orgId, body.Email, body.Role, actor));
        if (result.Success)
            return Results.Ok(result.Value);
        return result.FromResult();
    }

    private static async Task<IResult> ListInvites(Guid orgId, ListOrgInvitesHandler handler, HttpContext ctx)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(new ListInvitesRequest(orgId, actor));
        return result.Success
            ? Results.Ok(result.Value)
            : result.FromResult();
    }

    private static async Task<IResult> RevokeInvite(Guid orgId, Guid inviteId, RevokeOrgInviteHandler handler, HttpContext ctx)
    {
        var actor = ctx.GetActor();
        var result = await handler.HandleAsync(new RevokeInviteRequest(inviteId, actor));
        return result.Success
            ? Results.NoContent()
            : result.FromResult(404);
    }

    /// <summary>JSON body for <c>POST /v1/orgs/{orgId:guid}/invites</c>.</summary>
    public record CreateInviteBody(string Email, MemberRole Role);
    /// <summary>JSON body for <c>PUT /v1/orgs/{orgId:guid}/members/{userId:guid}/role</c>.</summary>
    public record ChangeOrgMemberRoleBody(MemberRole Role);
}
