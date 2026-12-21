namespace ProjectBeacon.Application.Proposals;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Application.Attention;
using Application.Audit;
using Application.Agents;
using Application.Authorization;
using Application.Common;
using Application.Persistence;
using Application.Tasks;
using Domain.Common;
using Domain.Entities.Content;
using Domain.Entities.Context;
using Domain.Entities.Projects;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

public sealed record ProposalDto(
    Guid Id,
    Guid ProjectId,
    Guid? TaskId,
    Guid? SubtaskId,
    Guid? SessionId,
    ContentTargetKind TargetKind,
    Guid TargetId,
    ProposalOperation Operation,
    int BaseRevision,
    string BaseHash,
    string PayloadJson,
    string RationaleMarkdown,
    ProposalStatus Status,
    string AuthorKind,
    Guid? AuthorUserId,
    Guid? AuthorTokenId,
    string? AuthorProfileKey,
    string? AuthorRole,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    DateTime? DecidedAt,
    Guid? DecidedByUserId,
    string? DecisionNote,
    string? AcceptedPayloadJson,
    int? AppliedRevision,
    int? ConflictRevision,
    string? ConflictReason,
    Guid? SupersededById,
    int StateRevision,
    Guid? ApplyCommandId = null,
    string? AuthorModel = null);

internal static class ProposalProjectAuthorization
{
    /// <summary>
    /// Milestone lifecycle changes and deletion of authoritative ContextSections require a
    /// project or organization Owner/Admin decision. Ordinary ContextSection edits remain
    /// member-reviewable; Decision and Constraint governance always remains manager-only.
    /// </summary>
    public static bool RequiresProjectAdministration(Proposal proposal) =>
        ProposalReviewPolicy.RequiresProjectAdministration(
            proposal.TargetKind, proposal.Operation);

    /// <summary>
    /// Human writes require the canonical active-project read permission. Actor submissions
    /// require the exact project-bound ContextRead capability and pass through the same
    /// organization/project lifecycle gate before any content is written.
    /// </summary>
    public static async Task<bool> CanSubmitAsync(
        IBeaconDb db,
        ActorContext actor,
        Guid projectId,
        string requiredMcpTool,
        CancellationToken ct)
    {
        if (actor.IsHuman)
            return await CanWriteAsync(db, actor, projectId, ct);

        var permission = await KnowledgeWriteAuthorization.CanWriteAsync(
            db,
            new AuthorizationService(),
            actor,
            ResourceType.Context,
            AuthAction.Create,
            projectId,
            requiredMcpTool,
            ct);
        return permission.Success;
    }

    /// <summary>
    /// Ordinary proposal access follows the canonical project read boundary. Project Members
    /// and inherited organization Owner/Admin can access the project; organization Members
    /// without direct project membership cannot. The authorization service also rejects
    /// suspended/closed organizations and soft-deleted projects.
    /// </summary>
    public static async Task<bool> CanWriteAsync(
        IBeaconDb db,
        ActorContext actor,
        Guid projectId,
        CancellationToken ct)
    {
        var permission = await new AuthorizationService().CanAsync(
            db, actor, ResourceType.Project, AuthAction.Read,
            projectId: projectId, ct: ct);
        return permission.Success;
    }
}

internal static class ProposalMapper
{
    public static ProposalDto Map(Proposal proposal) => new(
        proposal.Id, proposal.ProjectId, proposal.TaskId, proposal.SubtaskId, proposal.SessionId,
        proposal.TargetKind, proposal.TargetId, proposal.Operation, proposal.BaseRevision, proposal.BaseHash,
        proposal.PayloadJson, proposal.RationaleMarkdown, proposal.Status,
        proposal.AuthorKind.ToString(), proposal.AuthorUserId, proposal.AuthorTokenId,
        proposal.AuthorProfileKey, proposal.AuthorRole, proposal.CreatedAt, proposal.ExpiresAt,
        proposal.DecidedAt, proposal.DecidedByUserId, proposal.DecisionNote, proposal.AcceptedPayloadJson,
        proposal.AppliedRevision, proposal.ConflictRevision, proposal.ConflictReason,
        proposal.SupersededById, proposal.StateRevision, proposal.ApplyCommandId, proposal.AuthorModel);
}

/// <summary>Strict target-specific proposal payload validation and content application.</summary>
internal static class ProposalContentValidation
{
    public static bool TryValidateCreatePayload(ContentTargetKind kind, string? payload, out string? error)
    {
        error = null;
        try
        {
            Proposal.ValidatePayload(payload);
            using var document = JsonDocument.Parse(payload!);
            var root = document.RootElement;
            if (kind != ContentTargetKind.Milestone)
                throw new ArgumentException("Only Milestone creation proposals are supported.");
            Exact(root, "name", "description", "order");
            Required(root, "name", 200);
            Optional(root, "description", 5_000);
            if (!root.GetProperty("order").TryGetInt32(out _))
                throw new ArgumentException("Milestone order must be an integer.");
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidOperationException)
        {
            error = exception.Message;
            return false;
        }
    }

    public static bool TryValidateDeletePayload(string? payload, out string? error)
    {
        error = null;
        try
        {
            Proposal.ValidatePayload(payload);
            using var document = JsonDocument.Parse(payload!);
            Exact(document.RootElement);
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidOperationException)
        {
            error = exception.Message;
            return false;
        }
    }

    public static bool TryValidatePayload(ContentTargetKind kind, string? payload, out string? error)
    {
        error = null;
        try
        {
            Proposal.ValidatePayload(payload);
            using var document = JsonDocument.Parse(payload!);
            var root = document.RootElement;
            switch (kind)
            {
                case ContentTargetKind.ContextSection:
                    if (root.TryGetProperty("edits", out var edits))
                    {
                        Exact(root, "edits");
                        if (!ProposalMarkdownEditApplier.TryValidate(edits, out var editsError))
                            throw new ArgumentException(editsError);
                    }
                    else
                    {
                        Exact(root, "title", "bodyMarkdown");
                        Required(root, "title", 500);
                        Required(root, "bodyMarkdown", 30_000);
                    }
                    break;
                case ContentTargetKind.Decision:
                    Exact(root, "title", "context", "decisionBody", "consequences");
                    Required(root, "title", 200);
                    Required(root, "context", 5_000);
                    Required(root, "decisionBody", 20_000);
                    Optional(root, "consequences", 5_000);
                    break;
                case ContentTargetKind.Constraint:
                    Exact(root, "body", "scopePath");
                    Required(root, "body", 5_000);
                    Optional(root, "scopePath", 1_000);
                    break;
                case ContentTargetKind.Milestone:
                    Exact(root, "name", "description", "order");
                    Required(root, "name", 200);
                    Optional(root, "description", 5_000);
                    if (!root.GetProperty("order").TryGetInt32(out _))
                        throw new ArgumentException("Milestone order must be an integer.");
                    break;
                case ContentTargetKind.ProjectDescription:
                    Exact(root, "description");
                    Optional(root, "description", 20_000);
                    break;
                case ContentTargetKind.TaskDescription:
                    Exact(root, "description", "reviewNotes");
                    Optional(root, "description", 20_000);
                    Optional(root, "reviewNotes", 20_000);
                    break;
                default:
                    throw new ArgumentException("This target kind does not support content proposals.");
            }
            return true;
        }
        catch (Exception exception) when (exception is ArgumentException or JsonException or InvalidOperationException)
        {
            error = exception.Message;
            return false;
        }
    }

    public static async Task<ProposalTarget?> LoadTargetAsync(
        IBeaconDb db, Guid projectId, ContentTargetKind kind, Guid targetId, CancellationToken ct)
    {
        switch (kind)
        {
            case ContentTargetKind.ContextSection:
                {
                    var target = await db.ContextSections.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision,
                        target.ReviewState == ContextReviewState.Reviewed);
                }
            case ContentTargetKind.Decision:
                {
                    var target = await db.Decisions.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision,
                        target.Status == DecisionStatus.Accepted);
                }
            case ContentTargetKind.Constraint:
                {
                    var target = await db.Constraints.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision,
                        target.Status == ConstraintStatus.Active);
                }
            case ContentTargetKind.Milestone:
                {
                    var target = await db.Milestones.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision, true);
                }
            case ContentTargetKind.ProjectDescription:
                {
                    if (targetId != projectId)
                        return null;
                    var target = await db.Projects.FirstOrDefaultAsync(item => item.Id == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.Revision, true);
                }
            case ContentTargetKind.TaskDescription:
                {
                    var target = await db.Tasks.FirstOrDefaultAsync(
                        item => item.Id == targetId && item.ProjectId == projectId, ct);
                    return target is null ? null : new ProposalTarget(target, target.ContentRevision, true);
                }
            default:
                return null;
        }
    }

    public static void Apply(object target, ContentTargetKind kind, string payload, string changedByType, string changedById)
    {
        using var document = JsonDocument.Parse(payload);
        var root = document.RootElement;
        switch (kind)
        {
            case ContentTargetKind.ContextSection:
                var section = (ContextSection)target;
                if (root.TryGetProperty("edits", out var edits))
                {
                    if (!ProposalMarkdownEditApplier.TryApply(
                            section.BodyMarkdown, edits, out var updatedBody, out var editError))
                        throw new ArgumentException(editError ?? "Markdown section edits could not be applied.");
                    section.Update(section.Title, updatedBody, changedByType, changedById);
                }
                else
                {
                    section.Update(Required(root, "title", 500), Required(root, "bodyMarkdown", 30_000),
                        changedByType, changedById);
                }
                break;
            case ContentTargetKind.Decision:
                ((Decision)target).UpdateContent(Required(root, "title", 200), Required(root, "context", 5_000),
                    Required(root, "decisionBody", 20_000), Optional(root, "consequences", 5_000));
                break;
            case ContentTargetKind.Constraint:
                ((Constraint)target).UpdateContent(Required(root, "body", 5_000), Optional(root, "scopePath", 1_000));
                break;
            case ContentTargetKind.Milestone:
                ((Milestone)target).Update(Required(root, "name", 200), Optional(root, "description", 5_000),
                    root.GetProperty("order").GetInt32());
                break;
            case ContentTargetKind.ProjectDescription:
                ((Project)target).RestoreDescriptionFromHistory(Optional(root, "description", 20_000));
                break;
            case ContentTargetKind.TaskDescription:
                ((TaskItem)target).RestoreContentFromHistory(Optional(root, "description", 20_000),
                    Optional(root, "reviewNotes", 20_000));
                break;
            default:
                throw new ArgumentException("This target kind does not support content proposals.");
        }
    }

    public static int GetRevision(object target) => target switch
    {
        ContextSection section => section.Revision,
        Decision decision => decision.Revision,
        Constraint constraint => constraint.Revision,
        Milestone milestone => milestone.Revision,
        Project project => project.Revision,
        TaskItem task => task.ContentRevision,
        _ => throw new ArgumentException("Unknown revisioned target.", nameof(target))
    };

    private static void Exact(JsonElement root, params string[] names)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Proposal payload must be a JSON object.");
        var actual = root.EnumerateObject().Select(property => property.Name).ToHashSet(StringComparer.Ordinal);
        if (actual.Count != names.Length || names.Any(name => !actual.Contains(name)))
            throw new ArgumentException("Proposal payload contains missing or unsupported fields.");
    }

    private static string Required(JsonElement root, string name, int maximum)
    {
        var property = root.GetProperty(name);
        if (property.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"'{name}' must be a string.");
        var value = property.GetString()!;
        if (string.IsNullOrWhiteSpace(value) || value.Length > maximum)
            throw new ArgumentException($"'{name}' must contain 1-{maximum} characters.");
        return value;
    }

    private static string? Optional(JsonElement root, string name, int maximum)
    {
        var property = root.GetProperty(name);
        if (property.ValueKind == JsonValueKind.Null)
            return null;
        if (property.ValueKind != JsonValueKind.String)
            throw new ArgumentException($"'{name}' must be a string or null.");
        var value = property.GetString();
        if (value?.Length > maximum)
            throw new ArgumentException($"'{name}' must not exceed {maximum} characters.");
        return value;
    }

    public sealed record ProposalTarget(object Entity, int Revision, bool Reviewable);
}
