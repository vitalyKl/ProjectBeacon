namespace ProjectBeacon.Application.Releases;

using System.Text.Json;
using Domain.Entities.Roadmap;

/// <summary>
/// Safe, read-only projection of an immutable Candidate snapshot. It deliberately omits
/// task descriptions/review notes, transcripts/artifact references, check-command hashes,
/// and user/workstation identifiers.
/// </summary>
public sealed record ReleaseCandidateEvidenceDto(
    int SnapshotSchemaVersion,
    string Version,
    string TagName,
    string TargetBranch,
    string BaseSha,
    string PreparedCommitSha,
    string CandidateSha,
    string CandidateTreeSha,
    string ManifestSha256,
    DateTime PreparedAtUtc,
    bool TaskEvidenceCaptured,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<ReleaseCandidateTaskEvidenceDto> Tasks);

public sealed record ReleaseCandidateTaskEvidenceDto(
    Guid TaskId,
    Guid MilestoneId,
    string Title,
    string Status,
    ReleaseTaskReviewProofDto? ReviewProof,
    ReleaseTaskLocalLandingDto? LocalLanding,
    ReleaseTaskExternalMergeDto? ExternalMerge);

public sealed record ReleaseTaskReviewProofDto(
    Guid ReviewRunId,
    string Status,
    string ReviewerType,
    bool IsLandingProof,
    string? SourceSha,
    string? TreeSha,
    string? BaseBranch,
    DateTime? CompletedAtUtc);

public sealed record ReleaseTaskLocalLandingDto(
    Guid LandingAttemptId,
    Guid ReviewRunId,
    string Status,
    string SourceSha,
    string TargetBranch,
    string? CandidateTreeSha,
    string? MergeCommitSha,
    int? PostMergeCheckExitCode,
    DateTime? UpdatedAtUtc);

public sealed record ReleaseTaskExternalMergeDto(
    Guid RemoteLandingProofId,
    Guid ReviewRunId,
    string Repository,
    int PullRequestNumber,
    string PullRequestUrl,
    string SourceSha,
    string TargetBranch,
    string MergeCommitSha,
    string RemoteBaseSha,
    DateTime? MergedAtUtc,
    DateTime? VerifiedAtUtc);

internal static class ReleaseCandidateEvidenceProjection
{
    public static ReleaseCandidateEvidenceDto ToDto(ReleaseCandidateSnapshot snapshot)
    {
        try
        {
            return ToDtoCore(snapshot);
        }
        catch (JsonException)
        {
            return new ReleaseCandidateEvidenceDto(
                0,
                snapshot.Version,
                snapshot.TagName,
                snapshot.TargetBranch,
                snapshot.BaseSha,
                snapshot.PreparedCommitSha,
                snapshot.CandidateSha,
                snapshot.CandidateTreeSha,
                snapshot.ManifestSha256,
                snapshot.PreparedAtUtc,
                false,
                ["Candidate evidence snapshot is invalid; per-task details are unavailable."],
                []);
        }
    }

    private static ReleaseCandidateEvidenceDto ToDtoCore(ReleaseCandidateSnapshot snapshot)
    {
        using var document = JsonDocument.Parse(snapshot.SnapshotJson);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Candidate evidence snapshot root must be an object.");
        var schemaVersion = ReadInt(root, "schemaVersion");
        var warnings = ReadStrings(root, "warnings").ToList();
        var tasks = new List<ReleaseCandidateTaskEvidenceDto>();

        if (root.TryGetProperty("milestones", out var milestones)
            && milestones.ValueKind == JsonValueKind.Array)
        {
            foreach (var milestone in milestones.EnumerateArray())
            {
                var milestoneId = ReadGuid(milestone, "milestoneId");
                if (!milestone.TryGetProperty("tasks", out var taskArray)
                    || taskArray.ValueKind != JsonValueKind.Array)
                    continue;

                foreach (var task in taskArray.EnumerateArray())
                {
                    var taskId = ReadGuid(task, "taskId");
                    if (taskId == Guid.Empty)
                        continue;

                    var evidence = TryGet(task, "evidence");
                    var review = evidence is { } reviewEvidence
                        ? MapReview(TryGet(reviewEvidence, "reviewProof"))
                        : null;
                    var local = evidence is { } localEvidence
                        ? MapLocalLanding(TryGet(localEvidence, "localLanding"))
                        : null;
                    var external = evidence is { } externalEvidence
                        ? MapExternalMerge(TryGet(externalEvidence, "externalMerge"))
                        : null;

                    tasks.Add(new ReleaseCandidateTaskEvidenceDto(
                        taskId,
                        milestoneId,
                        ReadString(task, "title") ?? "Untitled task",
                        ReadString(task, "status") ?? "Unknown",
                        review,
                        local,
                        external));
                }
            }
        }

        if (schemaVersion < 2)
            warnings.Add("This Candidate predates per-task ReviewRun and landing evidence capture.");
        else if (schemaVersion != 2)
            warnings.Add("This Candidate uses an unsupported per-task evidence schema version.");

        return new ReleaseCandidateEvidenceDto(
            schemaVersion,
            snapshot.Version,
            snapshot.TagName,
            snapshot.TargetBranch,
            snapshot.BaseSha,
            snapshot.PreparedCommitSha,
            snapshot.CandidateSha,
            snapshot.CandidateTreeSha,
            snapshot.ManifestSha256,
            snapshot.PreparedAtUtc,
            schemaVersion == 2,
            warnings.Distinct(StringComparer.Ordinal).ToArray(),
            tasks);
    }

    private static ReleaseTaskReviewProofDto? MapReview(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
            return null;
        var value = element.Value;
        var id = ReadGuid(value, "reviewRunId");
        if (id == Guid.Empty)
            return null;
        return new ReleaseTaskReviewProofDto(
            id,
            ReadString(value, "status") ?? "Unknown",
            ReadString(value, "reviewerType") ?? "Unknown",
            ReadBool(value, "isLandingProof"),
            ReadString(value, "sourceSha"),
            ReadString(value, "treeSha"),
            ReadString(value, "baseBranch"),
            ReadDate(value, "completedAtUtc"));
    }

    private static ReleaseTaskLocalLandingDto? MapLocalLanding(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
            return null;
        var value = element.Value;
        var id = ReadGuid(value, "landingAttemptId");
        if (id == Guid.Empty)
            return null;
        return new ReleaseTaskLocalLandingDto(
            id,
            ReadGuid(value, "reviewRunId"),
            ReadString(value, "status") ?? "Unknown",
            ReadString(value, "sourceSha") ?? string.Empty,
            ReadString(value, "targetBranch") ?? string.Empty,
            ReadString(value, "candidateTreeSha"),
            ReadString(value, "mergeCommitSha"),
            ReadNullableInt(value, "postMergeCheckExitCode"),
            ReadDate(value, "updatedAtUtc"));
    }

    private static ReleaseTaskExternalMergeDto? MapExternalMerge(JsonElement? element)
    {
        if (element is null || element.Value.ValueKind != JsonValueKind.Object)
            return null;
        var value = element.Value;
        var id = ReadGuid(value, "remoteLandingProofId");
        if (id == Guid.Empty)
            return null;
        return new ReleaseTaskExternalMergeDto(
            id,
            ReadGuid(value, "reviewRunId"),
            ReadString(value, "repository") ?? string.Empty,
            ReadInt(value, "pullRequestNumber"),
            ReadString(value, "pullRequestUrl") ?? string.Empty,
            ReadString(value, "sourceSha") ?? string.Empty,
            ReadString(value, "targetBranch") ?? string.Empty,
            ReadString(value, "mergeCommitSha") ?? string.Empty,
            ReadString(value, "remoteBaseSha") ?? string.Empty,
            ReadDate(value, "mergedAtUtc"),
            ReadDate(value, "verifiedAtUtc"));
    }

    private static JsonElement? TryGet(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(property, out var value)
                ? value
                : null;

    private static string? ReadString(JsonElement element, string property)
    {
        var value = TryGet(element, property);
        return value is { } item && item.ValueKind == JsonValueKind.String
            ? item.GetString()
            : null;
    }

    private static Guid ReadGuid(JsonElement element, string property) =>
        Guid.TryParse(ReadString(element, property), out var value) ? value : Guid.Empty;

    private static int ReadInt(JsonElement element, string property)
    {
        var value = TryGet(element, property);
        return value is { } item && item.ValueKind == JsonValueKind.Number
            && item.TryGetInt32(out var number) ? number : 0;
    }

    private static int? ReadNullableInt(JsonElement element, string property)
    {
        var value = TryGet(element, property);
        return value is { } item && item.ValueKind == JsonValueKind.Number
            && item.TryGetInt32(out var number) ? number : null;
    }

    private static bool ReadBool(JsonElement element, string property)
    {
        var value = TryGet(element, property);
        return value is { } item && item.ValueKind == JsonValueKind.True;
    }

    private static DateTime? ReadDate(JsonElement element, string property)
    {
        var value = TryGet(element, property);
        return value is { } item && item.ValueKind == JsonValueKind.String
            && item.TryGetDateTime(out var date) ? date : null;
    }

    private static IEnumerable<string> ReadStrings(JsonElement element, string property)
    {
        var value = TryGet(element, property);
        if (value is null || value.Value.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return value.Value.EnumerateArray()
            .Where(item => item.ValueKind == JsonValueKind.String)
            .Select(item => item.GetString())
            .OfType<string>()
            .Where(value => !string.IsNullOrWhiteSpace(value));
    }
}
