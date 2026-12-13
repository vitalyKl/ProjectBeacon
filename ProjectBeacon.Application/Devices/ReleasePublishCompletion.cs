namespace ProjectBeacon.Application.Devices;

using System.Security.Cryptography;
using System.Text;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Application.Audit;
using Application.Authorization;
using Domain.Entities.Content;
using Domain.Entities.Audit;
using Domain.Entities.Chat;
using Domain.Entities.Devices;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Entities.Roadmap;
using Domain.Enums;
using Application.Persistence;
using Application.Proposals;
using Application.Projects;
using Application.Releases;
using Application.Tasks;
using Microsoft.EntityFrameworkCore;

internal sealed class ReleasePublishCompletion : ICommandCompletion
{
    public async Task ApplyAsync(
        IBeaconDb db,
        WorkstationCommand row,
        bool success,
        string? resultJson,
        string? error,
        CancellationToken ct)
    {
        if (row.Kind != WorkstationCommandKind.PublishRelease || row.ProjectId is not { } projectId)
            return;
        if (!TryObject(row.PayloadJson, out var payload))
            return;

        var releaseId = ReadGuid(payload, "releaseId");
        var candidateId = ReadGuid(payload, "candidateId");
        if (releaseId == Guid.Empty || candidateId == Guid.Empty)
            return;

        var release = await db.Releases.IgnoreQueryFilters()
            .FirstOrDefaultAsync(item => item.Id == releaseId && item.ProjectId == projectId, ct);
        if (release is null
            || release.PublicationStatus != ReleasePublicationStatus.Queued
            || release.PublicationCommandId != row.Id
            || release.PublicationDeviceId != row.DeviceId
            || release.PreparationDeviceId != row.DeviceId
            || release.CandidateId != candidateId)
            return;

        var project = await db.Projects.IgnoreQueryFilters()
            .FirstOrDefaultAsync(item => item.Id == projectId, ct);
        if (project is null)
            return;

        var candidate = await db.ReleaseCandidateSnapshots.IgnoreQueryFilters()
            .FirstOrDefaultAsync(item => item.ProjectId == projectId
                && item.ReleaseId == releaseId && item.CandidateId == candidateId, ct);
        if (candidate is null)
        {
            release.RecordPublicationFailure(row.Id,
                "Immutable Candidate snapshot was not found while processing publication completion.",
                tagPushed: true);
            AddAudit(db, project, releaseId, "project.release.publish_failed",
                PublicationAuditDetails(candidateId, tagPushed: true, resultCode: "CandidateSnapshotMissing"));
            return;
        }

        var hasResult = TryObject(resultJson, out var result);
        var trustedResult = hasResult && IsPublicationResultForPayload(payload, result);
        var tagPushed = ReadTagPushedEvidence(payload, resultJson);
        var runId = trustedResult ? ReadLong(result, "workflowRunId") : null;
        var runUrl = trustedResult ? ReadString(result, "workflowRunUrl") : null;

        if (!success)
        {
            var reportedError = trustedResult ? ReadString(result, "error") : null;
            release.RecordPublicationFailure(row.Id,
                reportedError ?? error ?? row.Error ?? "Release publication workstation command failed.",
                tagPushed, runId, runUrl);
            AddAudit(db, project, releaseId, "project.release.publish_failed",
                PublicationAuditDetails(
                    candidateId,
                    release.PublicationTagPushed,
                    resultCode: "PublicationFailed",
                    workflowRunId: release.DeploymentWorkflowRunId));
            return;
        }

        if (!TryValidateResult(payload, resultJson, release, candidate, row.DeviceId,
            out var proof, out var invalidReason))
        {
            release.RecordPublicationFailure(row.Id,
                invalidReason ?? "Workstation returned invalid deployment evidence.",
                tagPushed: true, runId, runUrl);
            AddAudit(db, project, releaseId, "project.release.publish_failed",
                PublicationAuditDetails(
                    candidateId, tagPushed: true, resultCode: "InvalidPublicationEvidence",
                    workflowRunId: release.DeploymentWorkflowRunId));
            return;
        }

        try
        {
            // CandidateSnapshot is a separate immutable table row, not an EF navigation.
            // Reattach the exact row loaded above before the aggregate validates deployment proof.
            release.AttachCandidateSnapshot(candidate);
            release.CompletePublication(
                row.Id,
                proof.TagName,
                proof.WorkflowRunId,
                proof.WorkflowRunUrl,
                proof.DeployedVersion,
                proof.DeployedCommitSha,
                proof.DeployedAtUtc,
                resultJson!);
            AddAudit(db, project, releaseId, "project.release.published",
                new
                {
                    candidateId,
                    tagPushed = true,
                    targetVersion = proof.DeployedVersion,
                    tagName = proof.TagName,
                    candidateSha = candidate.CandidateSha,
                    deployedSha = proof.DeployedCommitSha,
                    workflowRunId = proof.WorkflowRunId
                });
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            release.RecordPublicationFailure(row.Id,
                "Deployment evidence was rejected: " + Clip(exception.Message),
                tagPushed: true, proof.WorkflowRunId, proof.WorkflowRunUrl);
            AddAudit(db, project, releaseId, "project.release.publish_failed",
                PublicationAuditDetails(
                    candidateId, tagPushed: true, resultCode: "DeploymentEvidenceRejected",
                    workflowRunId: proof.WorkflowRunId));
        }
    }

    private sealed record PublicationProof(
        string TagName,
        long WorkflowRunId,
        string WorkflowRunUrl,
        string DeployedVersion,
        string DeployedCommitSha,
        DateTime DeployedAtUtc);

    private static bool TryValidateResult(
        JsonObject payload,
        string? resultJson,
        Release release,
        ReleaseCandidateSnapshot candidate,
        Guid deviceId,
        out PublicationProof proof,
        out string? error)
    {
        proof = null!;
        error = null;
        if (!TryObject(resultJson, out var result))
            return Fail("PublishRelease result is not a JSON object.", out error);

        var tagName = ReadString(result, "tagName");
        var version = ReadString(result, "version");
        var candidateSha = ReadString(result, "candidateSha");
        var deployedVersion = ReadString(result, "deployedVersion");
        var deployedSha = ReadString(result, "deployedCommitSha");
        var workflowRunId = ReadLong(result, "workflowRunId");
        var workflowRunUrl = ReadString(result, "workflowRunUrl");
        var deployedAtRaw = ReadString(result, "deployedAtUtc");
        var workflowStatus = ReadString(result, "workflowStatus");
        var workflowConclusion = ReadString(result, "workflowConclusion");
        var deploymentStatus = ReadString(result, "deploymentStatus");

        if (ReadString(result, "action") != "Publish"
            || ReadGuid(result, "projectId") != ReadGuid(payload, "projectId")
            || ReadGuid(result, "releaseId") != ReadGuid(payload, "releaseId")
            || ReadGuid(result, "candidateId") != ReadGuid(payload, "candidateId")
            || !string.Equals(tagName, ReadString(payload, "tagName"), StringComparison.Ordinal)
            || !string.Equals(tagName, candidate.TagName, StringComparison.Ordinal)
            || !string.Equals(version, ReadString(payload, "version"), StringComparison.Ordinal)
            || !string.Equals(version, candidate.Version, StringComparison.Ordinal)
            || !string.Equals(candidateSha, ReadString(payload, "candidateSha"), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(candidateSha, candidate.CandidateSha, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(deployedVersion, candidate.Version, StringComparison.Ordinal)
            || !string.Equals(deployedSha, candidate.CandidateSha, StringComparison.OrdinalIgnoreCase)
            || workflowRunId is null or <= 0
            || !IsGitHubActionsRunUrl(workflowRunUrl)
            || !string.Equals(workflowStatus, "completed", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(workflowConclusion, "success", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(deploymentStatus, "in_sync", StringComparison.Ordinal)
            || !ReadBool(result, "tagPushed")
            || release.PublicationDeviceId != deviceId
            || candidate.PreparedByDeviceId != deviceId
            || !DateTime.TryParse(deployedAtRaw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var deployedAt))
            return Fail("PublishRelease result does not prove the exact immutable Candidate tag, successful workflow and production version/gitSha.", out error);

        proof = new PublicationProof(
            tagName, workflowRunId.Value, workflowRunUrl, deployedVersion, deployedSha,
            DateTime.SpecifyKind(deployedAt, DateTimeKind.Utc));
        return true;
    }

    /// <summary>
    /// Missing or mismatched failure evidence is conservative: the immutable tag may
    /// already exist. A negative assertion is accepted only for the exact queued Publish.
    /// </summary>
    internal static bool ReadTagPushedEvidence(JsonObject payload, string? resultJson)
    {
        if (!TryObject(resultJson, out var result)
            || !IsPublicationResultForPayload(payload, result)
            || !TryReadBool(result, "tagPushed", out var tagPushed))
            return true;
        return tagPushed;
    }

    private static bool IsPublicationResultForPayload(JsonObject payload, JsonObject result) =>
        ReadString(result, "action") == "Publish"
        && ReadGuid(result, "projectId") != Guid.Empty
        && ReadGuid(result, "projectId") == ReadGuid(payload, "projectId")
        && ReadGuid(result, "releaseId") != Guid.Empty
        && ReadGuid(result, "releaseId") == ReadGuid(payload, "releaseId")
        && ReadGuid(result, "candidateId") != Guid.Empty
        && ReadGuid(result, "candidateId") == ReadGuid(payload, "candidateId")
        && !string.IsNullOrWhiteSpace(ReadString(result, "version"))
        && string.Equals(ReadString(result, "version"), ReadString(payload, "version"), StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(ReadString(result, "tagName"))
        && string.Equals(ReadString(result, "tagName"), ReadString(payload, "tagName"), StringComparison.Ordinal)
        && !string.IsNullOrWhiteSpace(ReadString(result, "candidateSha"))
        && string.Equals(ReadString(result, "candidateSha"), ReadString(payload, "candidateSha"), StringComparison.OrdinalIgnoreCase);

    private static bool TryReadBool(JsonObject value, string name, out bool flag)
    {
        flag = false;
        return value[name] is JsonValue element && element.TryGetValue<bool>(out flag);
    }

    private static Dictionary<string, object> PublicationAuditDetails(
        Guid candidateId,
        bool tagPushed,
        string resultCode,
        long? workflowRunId = null)
    {
        var details = new Dictionary<string, object>
        {
            ["candidateId"] = candidateId,
            ["tagPushed"] = tagPushed,
            ["resultCode"] = resultCode
        };
        if (workflowRunId is > 0)
            details["workflowRunId"] = workflowRunId.Value;
        return details;
    }

    private static void AddAudit(IBeaconDb db, Project project, Guid releaseId, string action, object details)
    {
        var actor = new ActorContext(
            ActorType.Worker, null, false, null, null, project.Id, project.OrgId, ApiTokenCapability.None);
        db.AuditEvents.Add(AuditEventFactory.ForActor(
            actor, action, "Release", releaseId.ToString("D"), project.OrgId, project.Id,
            detailsJson: JsonSerializer.Serialize(details)));
    }

    private static bool TryObject(string? json, out JsonObject value)
    {
        value = new JsonObject();
        try
        {
            value = JsonNode.Parse(json ?? string.Empty) as JsonObject ?? new JsonObject();
            return value.Count > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string ReadString(JsonObject value, string name) =>
        value[name] is JsonValue element && element.TryGetValue<string>(out var text) ? text ?? string.Empty : string.Empty;

    private static Guid ReadGuid(JsonObject value, string name) =>
        Guid.TryParse(ReadString(value, name), out var id) ? id : Guid.Empty;

    private static long? ReadLong(JsonObject value, string name) =>
        value[name] is JsonValue element && element.TryGetValue<long>(out var number) ? number : null;

    private static bool ReadBool(JsonObject value, string name) =>
        value[name] is JsonValue element && element.TryGetValue<bool>(out var flag) && flag;

    private static bool IsGitHubActionsRunUrl(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && uri.Scheme == Uri.UriSchemeHttps
        && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
        && Regex.IsMatch(uri.AbsolutePath, @"/[^/]+/[^/]+/actions/runs/[1-9][0-9]*$", RegexOptions.CultureInvariant);

    private static bool Fail(string message, out string? error)
    {
        error = message;
        return false;
    }

    private static string Clip(string value) => value.Length <= 4000 ? value : value[..4000];
}
