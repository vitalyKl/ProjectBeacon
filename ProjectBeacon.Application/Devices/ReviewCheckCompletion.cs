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

internal sealed class ReviewCheckCompletion : ICommandCompletion
{
    public async Task ApplyAsync(IBeaconDb db, WorkstationCommand row, bool success, string? resultJson, string? error, CancellationToken ct)
    {
        if (row.Kind != WorkstationCommandKind.RunReviewCheck)
            return;
        var reviewRunId = DevicePayloadReader.ReadGuid(row.PayloadJson, "reviewRunId");
        if (reviewRunId is null)
            return;
        var run = await db.ReviewRuns.IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(r => r.Id == reviewRunId.Value, ct);
        if (run is null || run.Status != ReviewRunStatus.Started)
            return;
        if (row.ProjectId is Guid projectId && run.ProjectId != projectId)
            return;
        if (DevicePayloadReader.ReadGuid(row.PayloadJson, "taskId") != run.TaskId
            || row.DeviceId == Guid.Empty)
            return;

        if (!success)
        {
            run.Fail(error);
        }
        else
        {
            int? exitCode = null;
            string? output = null;
            string? sourceSha = null;
            string? treeSha = null;
            string? reportedCommandHash = null;
            string? checkedBaseBranch = null;
            try
            {
                using var result = JsonDocument.Parse(resultJson ?? "{}");
                var root = result.RootElement;
                exitCode = DevicePayloadReader.ReadNullableInt(root, "exitCode");
                output = root.TryGetProperty("checkOutput", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()
                    : null;
                sourceSha = root.TryGetProperty("checkedSourceSha", out var source) && source.ValueKind == JsonValueKind.String
                    ? source.GetString()
                    : null;
                treeSha = root.TryGetProperty("checkedTreeSha", out var tree) && tree.ValueKind == JsonValueKind.String
                    ? tree.GetString()
                    : null;
                reportedCommandHash = root.TryGetProperty("checkCommandHash", out var hash) && hash.ValueKind == JsonValueKind.String
                    ? hash.GetString()
                    : null;
                checkedBaseBranch = root.TryGetProperty("checkedBaseBranch", out var branch) && branch.ValueKind == JsonValueKind.String
                    ? branch.GetString()
                    : null;
            }
            catch (JsonException)
            {
                exitCode = null;
            }

            var trustedCommand = DevicePayloadReader.ReadString(row.PayloadJson, "checkCommand");
            var actualCommandHash = string.IsNullOrWhiteSpace(trustedCommand)
                ? null
                : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(trustedCommand))).ToLowerInvariant();
            var commandMatches = actualCommandHash is not null
                && string.Equals(actualCommandHash, run.CheckCommandHash, StringComparison.OrdinalIgnoreCase)
                && (reportedCommandHash is null
                    || string.Equals(actualCommandHash, reportedCommandHash, StringComparison.OrdinalIgnoreCase));
            var hasAnyGitEvidence = sourceSha is not null || treeSha is not null
                || reportedCommandHash is not null || checkedBaseBranch is not null;
            var hasCompleteGitEvidence = IsGitSha(sourceSha)
                && IsGitSha(treeSha)
                && string.Equals(actualCommandHash, reportedCommandHash, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrWhiteSpace(checkedBaseBranch)
                && checkedBaseBranch.Length <= 200
                && !checkedBaseBranch.Contains("..", StringComparison.Ordinal)
                && !checkedBaseBranch.Contains('\\');

            if (exitCode == 0 && commandMatches && hasCompleteGitEvidence)
                run.CompleteCheck(output, $"cmd:{row.Id:D}", sourceSha!, treeSha!, row.DeviceId, checkedBaseBranch!);
            else if (exitCode == 0 && commandMatches && !hasAnyGitEvidence)
                // Legacy Snapshot-mode review remains a valid review result, but cannot be
                // used as a landing proof because it is not bound to a task-branch commit.
                run.Complete(output, $"cmd:{row.Id:D}");
            else
                run.Fail(exitCode == 0
                    ? "Review check result did not prove the pinned command and checked Git revision."
                    : string.IsNullOrWhiteSpace(output) ? "Check did not pass." : output);
        }

        // Guarded: only the first completion of the started run is stored.
        await db.ReviewRuns.IgnoreQueryFilters()
            .Where(r => r.Id == run.Id && r.Status == ReviewRunStatus.Started)
            .ExecuteUpdateAsync(s => s
                .SetProperty(r => r.Findings, run.Findings)
                .SetProperty(r => r.ArtifactRef, run.ArtifactRef)
                .SetProperty(r => r.TranscriptRef, run.TranscriptRef)
                .SetProperty(r => r.Status, run.Status)
                .SetProperty(r => r.CompletedAt, run.CompletedAt)
                .SetProperty(r => r.CheckCommandHash, run.CheckCommandHash)
                .SetProperty(r => r.CheckedSourceSha, run.CheckedSourceSha)
                .SetProperty(r => r.CheckedTreeSha, run.CheckedTreeSha)
                .SetProperty(r => r.CheckedDeviceId, run.CheckedDeviceId)
                .SetProperty(r => r.CheckedBaseBranch, run.CheckedBaseBranch), ct);
    }

    private static string? ReadString(string json, string name)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool IsGitSha(string? value) =>
        value is { Length: 40 or 64 } && value.All(Uri.IsHexDigit);
}
