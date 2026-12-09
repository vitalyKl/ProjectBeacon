namespace ProjectBeacon.Application.Releases;

using System.Text.Json;
using Domain.Entities.Roadmap;

/// <summary>
/// Projects the immutable Candidate snapshot into a safe, read-only customer DTO.
/// Private review findings, artifacts/transcripts, actors, device ids, command hashes,
/// local paths and policy snapshots are intentionally not copied to the DTO.
/// </summary>
internal static class ReleaseCandidateEvidenceMapper
{
    public static ReleaseCandidateEvidenceDto ToDto(ReleaseCandidateSnapshot snapshot)
    {
        using var document = JsonDocument.Parse(snapshot.SnapshotJson);
        var root = document.RootElement;
        var schemaVersion = Integer(root, "schemaVersion");
        var milestoneCount = Integer(root, "milestoneCount");
        var taskCount = Integer(root, "taskCount");
        var warnings = ReadStringArray(root, "warnings");
        var tasks = new List<ReleaseCandidateTaskEvidenceDto>();

        if (TryArray(root, "milestones", out var milestones))
        {
            foreach (var milestone in milestones.EnumerateArray())
            {
                var milestoneId = GuidValue(milestone, "milestoneId");
                if (!TryArray(milestone, "tasks", out var milestoneTasks))
                    continue;

                foreach (var task in milestoneTasks.EnumerateArray())
                {
                    if (task.ValueKind != JsonValueKind.Object)
                        continue;

                    var evidence = Property(task, "deliveryEvidence");
                    tasks.Add(new ReleaseCandidateTaskEvidenceDto(
                        GuidValue(task, "taskId"),
                        milestoneId,
                        Text(task, "title"),
                        Text(task, "status"),
                        ReadReviewRun(Property(evidence, "latestReviewRun")),
                        ReadLandingAttempt(Property(evidence, "latestLocalLandingAttempt")),
                        ReadRemoteProof(Property(evidence, "externalMergeProof"))));
                }
            }
        }

        return new ReleaseCandidateEvidenceDto(
            snapshot.CandidateId,
            snapshot.Version,
            snapshot.TagName,
            snapshot.TargetBranch,
            snapshot.BaseSha,
            snapshot.PreparedCommitSha,
            snapshot.CandidateSha,
            snapshot.CandidateTreeSha,
            snapshot.VersionPolicyRevision,
            snapshot.ReleaseRevision,
            snapshot.ManifestSha256,
            snapshot.PreparedAtUtc,
            schemaVersion,
            milestoneCount,
            taskCount,
            warnings,
            tasks);
    }

    private static ReleaseReviewEvidenceDto? ReadReviewRun(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return null;

        return new ReleaseReviewEvidenceDto(
            GuidValue(value, "id"),
            Text(value, "status"),
            Text(value, "reviewerType"),
            Date(value, "startedAt") ?? DateTime.UnixEpoch,
            Date(value, "completedAt"),
            Boolean(value, "isCheckProof"),
            Boolean(value, "isLandingProof"),
            NullableText(value, "checkedSourceSha"),
            NullableText(value, "checkedTreeSha"),
            NullableText(value, "checkedBaseBranch"));
    }

    private static ReleaseLocalLandingEvidenceDto? ReadLandingAttempt(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return null;

        return new ReleaseLocalLandingEvidenceDto(
            GuidValue(value, "id"),
            GuidValue(value, "reviewRunId"),
            Text(value, "status"),
            Text(value, "sourceBranch"),
            Text(value, "sourceSha"),
            Text(value, "targetBranch"),
            NullableText(value, "targetHeadSha"),
            NullableText(value, "candidateTreeSha"),
            NullableText(value, "mergeCommitSha"),
            NullableText(value, "revertCommitSha"),
            NullableInteger(value, "postMergeCheckExitCode"),
            Date(value, "createdAt") ?? DateTime.UnixEpoch,
            Date(value, "updatedAt") ?? DateTime.UnixEpoch,
            Date(value, "previewedAt"),
            Date(value, "executedAt"),
            Date(value, "revertedAt"));
    }

    private static ReleaseExternalMergeEvidenceDto? ReadRemoteProof(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return null;

        return new ReleaseExternalMergeEvidenceDto(
            GuidValue(value, "id"),
            GuidValue(value, "reviewRunId"),
            Text(value, "repository"),
            Integer(value, "pullRequestNumber"),
            Text(value, "pullRequestUrl"),
            Text(value, "sourceBranch"),
            Text(value, "targetBranch"),
            Text(value, "sourceSha"),
            Text(value, "mergeCommitSha"),
            Text(value, "remoteBaseSha"),
            Date(value, "mergedAtUtc") ?? DateTime.UnixEpoch,
            Date(value, "verifiedAtUtc") ?? DateTime.UnixEpoch);
    }

    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property)
            ? property
            : default;

    private static bool TryArray(JsonElement value, string name, out JsonElement array)
    {
        array = Property(value, name);
        return array.ValueKind == JsonValueKind.Array;
    }

    private static string Text(JsonElement value, string name) =>
        NullableText(value, name) ?? string.Empty;

    private static string? NullableText(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind == JsonValueKind.String ? property.GetString() : null;
    }

    private static Guid GuidValue(JsonElement value, string name) =>
        Guid.TryParse(Text(value, name), out var id) ? id : Guid.Empty;

    private static int Integer(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number)
            ? number
            : 0;
    }

    private static int? NullableInteger(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind == JsonValueKind.Number && property.TryGetInt32(out var number)
            ? number
            : null;
    }

    private static bool Boolean(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind is JsonValueKind.True;
    }

    private static DateTime? Date(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind == JsonValueKind.String && property.TryGetDateTime(out var date)
            ? date
            : null;
    }

    private static IReadOnlyList<string> ReadStringArray(JsonElement value, string name)
    {
        if (!TryArray(value, name, out var array))
            return [];

        return array.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString() ?? string.Empty)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .ToArray();
    }
}
