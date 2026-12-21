namespace ProjectBeacon.Application.Proposals;

using System.Text.Json;
using Application.Persistence;
using Domain.Entities.Content;
using Domain.Entities.Context;
using Domain.Entities.Projects;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Domain.Enums;
using Microsoft.EntityFrameworkCore;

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
