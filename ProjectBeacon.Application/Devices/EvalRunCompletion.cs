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

internal sealed class EvalRunCompletion : ICommandCompletion
{
    public async Task ApplyAsync(IBeaconDb db, WorkstationCommand row, bool success, string? resultJson, string? error, CancellationToken ct)
    {
        if (success)
            await CompleteAsync(db, row, resultJson, ct);
        else
            await FailAsync(db, row, error ?? "Command failed.", ct);
    }

    private static async Task CompleteAsync(IBeaconDb db, WorkstationCommand row, string? resultJson, CancellationToken ct)
    {
        var runId = DevicePayloadReader.ReadGuid(row.PayloadJson, "evalRunId") ?? DevicePayloadReader.ReadGuid(resultJson, "evalRunId");
        if (runId is null || string.IsNullOrWhiteSpace(resultJson))
            return;
        try
        {
            using var doc = JsonDocument.Parse(resultJson);
            var r = doc.RootElement;
            var promptTokens = DevicePayloadReader.ReadInt(r, "promptTokens");
            var completionTokens = DevicePayloadReader.ReadInt(r, "completionTokens");
            var turnCount = DevicePayloadReader.ReadInt(r, "turnCount");
            var interrupted = r.TryGetProperty("interrupted", out var interruptedElement)
                && interruptedElement.ValueKind == JsonValueKind.True;
            int? exitCode = interrupted ? null : DevicePayloadReader.ReadNullableInt(r, "exitCode");
            string? checkOutput = r.TryGetProperty("checkOutput", out var outputElement) && outputElement.ValueKind == JsonValueKind.String
                ? outputElement.GetString()
                : null;
            string? transcriptRef = r.TryGetProperty("transcriptRef", out var transcriptElement) && transcriptElement.ValueKind == JsonValueKind.String
                ? transcriptElement.GetString()
                : null;
            await CompleteRunAsync(db, runId.Value, promptTokens, completionTokens, turnCount, exitCode, transcriptRef, checkOutput, ct);
        }
        catch (JsonException)
        {
        }
    }

    private static async Task FailAsync(IBeaconDb db, WorkstationCommand row, string error, CancellationToken ct)
    {
        if (row.Kind != WorkstationCommandKind.RunEvalTurn)
            return;
        var runId = DevicePayloadReader.ReadGuid(row.PayloadJson, "evalRunId");
        if (runId is null)
            return;
        await CompleteRunAsync(db, runId.Value, 0, 0, 0, null, null, error, ct);
    }

    private static async Task CompleteRunAsync(
        IBeaconDb db, Guid runId, int promptTokens, int completionTokens, int turnCount,
        int? exitCode, string? transcriptRef, string? checkOutput, CancellationToken ct)
    {
        var run = await db.EvalRuns.IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(e => e.Id == runId, ct);
        if (run is null || run.CompletedAt is not null)
            return;
        run.Complete(promptTokens, completionTokens, turnCount, exitCode, transcriptRef, checkOutput);
        // Guarded: only the first completion of the run is stored.
        await db.EvalRuns.IgnoreQueryFilters()
            .Where(e => e.Id == runId && e.CompletedAt == null)
            .ExecuteUpdateAsync(s => s
                .SetProperty(e => e.PromptTokens, run.PromptTokens)
                .SetProperty(e => e.CompletionTokens, run.CompletionTokens)
                .SetProperty(e => e.TurnCount, run.TurnCount)
                .SetProperty(e => e.CheckExitCode, run.CheckExitCode)
                .SetProperty(e => e.CheckOutput, run.CheckOutput)
                .SetProperty(e => e.Passed, run.Passed)
                .SetProperty(e => e.CompletedAt, run.CompletedAt)
                .SetProperty(e => e.TranscriptRef, run.TranscriptRef), ct);
    }
}
