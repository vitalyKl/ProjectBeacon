namespace ProjectBeacon.Application.Agents;

using System.Security.Cryptography;
using Application.Common;
using Application.Devices;
using Application.Security;
using Domain.Entities.Agents;
using Domain.Enums;
using Application.Persistence;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// A provider connection without the API key. HasApiKey is true when one is stored. Several
/// connections may share one provider key; Name is the per-user display identity.
/// </summary>
public record AgentProviderConnectionDto(
    Guid Id,
    string ProviderId,
    string ModelId,
    string BaseUrl,
    bool HasApiKey,
    string Name = "",
    ModelProtocol Protocol = ModelProtocol.OpenAiCompatible,
    ExecutionLocation ExecutionLocation = ExecutionLocation.Remote,
    Guid? WorkstationId = null,
    bool Enabled = true);
/// <summary>
/// The same connection including the API key. Returned only to the enrolled device. Protocol
/// and location travel as enum-name strings so every consumer reads them without a converter.
/// </summary>
public record AgentProviderConnectionSecretDto(
    Guid ConnectionId,
    string ProviderId,
    string ModelId,
    string BaseUrl,
    string? ApiKey,
    string Name = "",
    string Protocol = "OpenAiCompatible",
    string ExecutionLocation = "Remote");
/// <summary>
/// Provider, model, optional base URL, and optional API key for one user. Id null creates a new
/// connection (one provider may have several); Id targets one exact connection to update. An
/// empty BaseUrl keeps the stored URL on update and falls back to the provider default on
/// create; a custom provider without a default must supply one. ClearApiKey explicitly removes
/// a stored key; a null/empty ApiKey otherwise keeps the stored cipher (keep/replace/clear).
/// A blank Name falls back to the provider id; local execution locations require WorkstationId.
/// </summary>
public record SaveAgentProviderConnectionRequest(
    Guid UserId,
    string ProviderId,
    string ModelId,
    string? BaseUrl,
    string? ApiKey,
    bool ClearApiKey = false,
    Guid? Id = null,
    string? Name = null,
    ModelProtocol? Protocol = null,
    ExecutionLocation? ExecutionLocation = null,
    Guid? WorkstationId = null,
    bool? Enabled = null);
/// <summary>
/// Command for saving a provider connection.
/// </summary>
public record SaveAgentProviderConnectionCommand(SaveAgentProviderConnectionRequest Request) : ICommand<Result<AgentProviderConnectionDto>>;
/// <summary>
/// Fields for deleting a provider connection.
/// </summary>
public record DeleteAgentProviderConnectionRequest(Guid UserId, Guid Id);
/// <summary>
/// Command for deleting a provider connection.
/// </summary>
public record DeleteAgentProviderConnectionCommand(DeleteAgentProviderConnectionRequest Request) : ICommand<Result>;
/// <summary>
/// Command for listing provider connections.
/// </summary>
public record ListAgentProviderConnectionsCommand(Guid UserId) : ICommand<Result<IList<AgentProviderConnectionDto>>>;
/// <summary>
/// Device asking for its owner's provider connections, including secrets.
/// </summary>
public record DeviceProviderConnectionsCommand(Guid DeviceId) : ICommand<Result<IList<AgentProviderConnectionSecretDto>>>;
/// <summary>
/// Lists the user's provider connections without returning stored API keys.
/// </summary>
public sealed class ListAgentProviderConnectionsHandler : ICommandHandler<ListAgentProviderConnectionsCommand, Result<IList<AgentProviderConnectionDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public ListAgentProviderConnectionsHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<IList<AgentProviderConnectionDto>>> HandleAsync(ListAgentProviderConnectionsCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var rows = await db.AgentProviderConnections
            .Where(c => c.UserId == command.UserId)
            .OrderBy(c => c.ProviderId)
            .ThenBy(c => c.Name)
            .ToListAsync(ct);
        return Result.Ok<IList<AgentProviderConnectionDto>>(rows.Select(Map).ToList());
    }

    internal static AgentProviderConnectionDto Map(AgentProviderConnection row) =>
        new(row.Id, row.ProviderId, row.ModelId, row.BaseUrl, !string.IsNullOrEmpty(row.ApiKeyCipher),
            row.Name, row.Protocol, row.ExecutionLocation, row.WorkstationId, row.Enabled);
}
/// <summary>
/// Creates or updates one provider connection. A create never replaces another connection of
/// the same provider; the display name is unique per user. Provider id is immutable on update.
/// </summary>
public sealed class SaveAgentProviderConnectionHandler : ICommandHandler<SaveAgentProviderConnectionCommand, Result<AgentProviderConnectionDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ISecretProtector _secrets;

    public SaveAgentProviderConnectionHandler(IBeaconDbFactory dbFactory, ISecretProtector secrets)
    {
        _dbFactory = dbFactory;
        _secrets = secrets;
    }

    public async Task<Result<AgentProviderConnectionDto>> HandleAsync(SaveAgentProviderConnectionCommand command, CancellationToken ct = default)
    {
        var request = command.Request;
        var provider = request.ProviderId?.Trim().ToLowerInvariant() ?? "";
        var model = request.ModelId?.Trim() ?? "";
        if (request.UserId == Guid.Empty)
            return Result.Failure<AgentProviderConnectionDto>("Account is not resolved.");
        if (!ProviderConnectionDefaults.IsValidProviderToken(provider))
            return Result.Failure<AgentProviderConnectionDto>("Provider id is a single token, like xai or openai.");
        if (!ProviderConnectionDefaults.IsValidModelId(model) || model.Length > 120)
            return Result.Failure<AgentProviderConnectionDto>("Provider and model are required.");
        var explicitBaseUrl = string.IsNullOrWhiteSpace(request.BaseUrl) ? null : request.BaseUrl.Trim();
        if (explicitBaseUrl is not null && !ProviderConnectionDefaults.IsValidBaseUrl(explicitBaseUrl))
            return Result.Failure<AgentProviderConnectionDto>("Base URL must be an absolute HTTP(S) URL (max 500 characters).");
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length > ProviderConnectionDefaults.MaxNameLength)
            return Result.Failure<AgentProviderConnectionDto>(
                $"Connection name is too long (max {ProviderConnectionDefaults.MaxNameLength} characters).");
        var protocol = request.Protocol ?? ProviderConnectionDefaults.DefaultProtocol(provider);
        var location = request.ExecutionLocation ?? ExecutionLocation.Remote;

        await using var db = _dbFactory.CreateDbContext();
        var cipher = request.ClearApiKey
            ? string.Empty
            : string.IsNullOrWhiteSpace(request.ApiKey) ? null : _secrets.Seal(request.ApiKey.Trim());

        AgentProviderConnection row;
        if (request.Id is { } id)
        {
            var existing = await db.AgentProviderConnections.FirstOrDefaultAsync(c => c.Id == id && c.UserId == request.UserId, ct);
            if (existing is null)
                return Result.Failure<AgentProviderConnectionDto>("Connection not found.", ErrorKind.NotFound);
            var nextName = string.IsNullOrEmpty(name) ? existing.Name : name;
            if (!string.Equals(nextName, existing.Name, StringComparison.OrdinalIgnoreCase)
                && await db.AgentProviderConnections.AnyAsync(
                    c => c.UserId == request.UserId && c.Name == nextName && c.Id != id, ct))
                return Result.Failure<AgentProviderConnectionDto>(
                    $"A connection named '{nextName}' already exists.", ErrorKind.Conflict);
            var nextLocation = request.ExecutionLocation ?? existing.ExecutionLocation;
            var nextWorkstation = request.WorkstationId ?? existing.WorkstationId;
            if ((nextLocation is ExecutionLocation.ManagedLocal or ExecutionLocation.AttachedLocal)
                && nextWorkstation is null)
                return Result.Failure<AgentProviderConnectionDto>(
                    "A local connection must name its workstation.");
            if (nextWorkstation is { } updateWorkstation
                && !await DeviceOwnershipAsync(db, request.UserId, updateWorkstation, ct))
                return Result.Failure<AgentProviderConnectionDto>("Workstation not found.", ErrorKind.NotFound);
            // Update: an empty field never overwrites the stored URL; a legacy empty URL is
            // healed with the provider default when one exists.
            var baseUrl = explicitBaseUrl
                ?? (string.IsNullOrWhiteSpace(existing.BaseUrl)
                    ? ProviderConnectionDefaults.DefaultBaseUrl(provider)
                    : existing.BaseUrl);
            existing.Update(model, baseUrl, cipher, nextName, protocol, nextLocation, nextWorkstation, request.Enabled);
            row = existing;
        }
        else
        {
            // Create: an explicit URL wins; a known provider falls back to its default; a custom
            // provider must supply one (TZ §5.2) instead of storing an unusable empty URL.
            var baseUrl = explicitBaseUrl ?? ProviderConnectionDefaults.DefaultBaseUrl(provider);
            if (string.IsNullOrWhiteSpace(baseUrl))
                return Result.Failure<AgentProviderConnectionDto>(
                    $"Base URL is required for provider '{provider}'. Add one or pick a built-in preset.");
            var nextName = string.IsNullOrEmpty(name) ? provider : name;
            if (await db.AgentProviderConnections.AnyAsync(
                c => c.UserId == request.UserId && c.Name == nextName, ct))
                return Result.Failure<AgentProviderConnectionDto>(
                    $"A connection named '{nextName}' already exists.", ErrorKind.Conflict);
            if ((location is ExecutionLocation.ManagedLocal or ExecutionLocation.AttachedLocal)
                && request.WorkstationId is null)
                return Result.Failure<AgentProviderConnectionDto>(
                    "A local connection must name its workstation.");
            if (request.WorkstationId is { } createWorkstation
                && !await DeviceOwnershipAsync(db, request.UserId, createWorkstation, ct))
                return Result.Failure<AgentProviderConnectionDto>("Workstation not found.", ErrorKind.NotFound);
            row = AgentProviderConnection.Create(
                request.UserId, provider, model, baseUrl, cipher ?? "",
                nextName, protocol, location, request.WorkstationId, request.Enabled ?? true);
            db.AgentProviderConnections.Add(row);
        }

        await DesiredState.BumpUserAsync(db, request.UserId, ct);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The (UserId, Name) unique index is the final guard behind the pre-checks: a
            // concurrent create with the same name loses here instead of escaping as a 500.
            return Result.Failure<AgentProviderConnectionDto>(
                "A connection with this name already exists.", ErrorKind.Conflict);
        }
        return Result.Ok(ListAgentProviderConnectionsHandler.Map(row));
    }

    private static async Task<bool> DeviceOwnershipAsync(IBeaconDb db, Guid userId, Guid workstationId, CancellationToken ct) =>
        await db.DaemonDevices.AnyAsync(
            d => d.Id == workstationId && d.UserId == userId && d.RevokedAt == null, ct);
}
/// <summary>
/// Deletes one of the user's provider connections. Refused while model definitions still
/// reference it (TZ §15.1): rebind or delete those first.
/// </summary>
public sealed class DeleteAgentProviderConnectionHandler : ICommandHandler<DeleteAgentProviderConnectionCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;

    public DeleteAgentProviderConnectionHandler(IBeaconDbFactory dbFactory)
    {
        _dbFactory = dbFactory;
    }

    public async Task<Result> HandleAsync(DeleteAgentProviderConnectionCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var row = await db.AgentProviderConnections.FirstOrDefaultAsync(c => c.Id == command.Request.Id && c.UserId == command.Request.UserId, ct);
        if (row is null)
            return Result.Failure("Connection not found.");
        var dependentModels = await db.LocalModelBackends.CountAsync(b => b.ConnectionId == row.Id, ct);
        if (dependentModels > 0)
            return Result.Failure(
                $"Connection is used by {dependentModels} model definition(s). Delete or rebind them first.",
                ErrorKind.Conflict);
        db.AgentProviderConnections.Remove(row);
        await DesiredState.BumpUserAsync(db, command.Request.UserId, ct);
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }
}
/// <summary>
/// Returns the device owner's provider connections, including secrets, for the enrolled device.
/// Ordered by provider then name so a runtime that matches by provider resolves deterministically
/// even when several connections share one provider key. Fails when the device is missing.
/// </summary>
public sealed class DeviceProviderConnectionsHandler : ICommandHandler<DeviceProviderConnectionsCommand, Result<IList<AgentProviderConnectionSecretDto>>>
{
    private readonly IBeaconDbFactory _dbFactory;

    private readonly ISecretProtector _secrets;

    public DeviceProviderConnectionsHandler(IBeaconDbFactory dbFactory, ISecretProtector secrets)
    {
        _dbFactory = dbFactory;
        _secrets = secrets;
    }

    public async Task<Result<IList<AgentProviderConnectionSecretDto>>> HandleAsync(DeviceProviderConnectionsCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        var device = await db.DaemonDevices.FirstOrDefaultAsync(d => d.Id == command.DeviceId && d.RevokedAt == null, ct);
        if (device is null)
            return Result.Failure<IList<AgentProviderConnectionSecretDto>>("Device not found.");
        var rows = await db.AgentProviderConnections
            .Where(c => c.UserId == device.UserId)
            .OrderBy(c => c.ProviderId)
            .ThenBy(c => c.Name)
            .ToListAsync(ct);
        var list = rows.Select(row =>
        {
            string? api = null;
            if (!string.IsNullOrEmpty(row.ApiKeyCipher))
            {
                try { api = _secrets.Open(row.ApiKeyCipher); }
                catch (CryptographicException) { api = null; }
            }
            return new AgentProviderConnectionSecretDto(
                row.Id, row.ProviderId, row.ModelId, row.BaseUrl, api,
                row.Name, row.Protocol.ToString(), row.ExecutionLocation.ToString());
        }).ToList();
        return Result.Ok<IList<AgentProviderConnectionSecretDto>>(list);
    }
}