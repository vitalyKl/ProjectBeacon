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

internal sealed class ChatSessionCompletion : ICommandCompletion
{
    public async Task ApplyAsync(IBeaconDb db, WorkstationCommand row, bool success, string? resultJson, string? error, CancellationToken ct)
    {
        // Resolves a streaming session only on a confirmed ChatPrompt failure; never claims success.
        if (success || row.Kind != WorkstationCommandKind.ChatPrompt)
            return;
        var sessionId = DevicePayloadReader.ReadGuid(row.PayloadJson, "chatSessionId");
        if (sessionId is null)
            return;
        // Guarded: a concurrent completion or device write that already left Streaming wins.
        await db.ChatSessions.IgnoreQueryFilters()
            .Where(s => s.Id == sessionId.Value && s.Status == ChatSessionStatus.Streaming)
            .ExecuteUpdateAsync(s => s
                .SetProperty(s => s.Status, ChatSessionStatus.Idle)
                .SetProperty(s => s.UpdatedAt, DateTime.UtcNow), ct);
    }
}
