namespace ProjectBeacon.Application.Agents;

using Application.Common;
using Application.Authorization;
using Application.Devices;
using Application.Security;
using Domain.Enums;
using Domain.Entities.Agents;
using Domain.Entities.Projects;
using Application.Persistence;
using Application.Runtime;
using Microsoft.EntityFrameworkCore;
/// <summary>
/// Reads the current project id from the database tenant filter. Null or empty is unresolved.
/// </summary>
public static class ModelProjectScope
{
    public static bool TryGet(IBeaconDb db, out Guid projectId)
    {
        projectId = Guid.Empty;
        var scope = db.FilterProjectId;
        if (scope is null || scope == Guid.Empty)
            return false;
        projectId = scope.Value;
        return true;
    }

    /// <summary>
    /// Uses the resolved tenant first. A requested id is only a candidate for human actors
    /// when middleware failed closed; callers must authorize it before accessing project data.
    /// </summary>
    public static bool TryGetAuthorizedCandidate(
        IBeaconDb db,
        Guid? requestedProjectId,
        bool allowRequestedCandidate,
        out Guid projectId)
    {
        if (TryGet(db, out projectId))
            return true;

        projectId = Guid.Empty;
        if (!allowRequestedCandidate
            || requestedProjectId is not { } requested
            || requested == Guid.Empty)
            return false;

        projectId = requested;
        return true;
    }

    public static async Task<bool> CanAdministerProxyAsync(
        IBeaconDbFactory dbFactory,
        IAuthorizationService authorization,
        ActorContext actor,
        Guid? requestedProjectId,
        CancellationToken ct)
    {
        if (actor is not { IsHuman: true, UserId: not null })
            return false;

        await using var db = dbFactory.CreateDbContext();
        if (!TryGet(db, out var projectId)
            || requestedProjectId is { } requested && requested != projectId)
            return false;

        var permission = await authorization.CanAsync(
            db, actor, ResourceType.Project, AuthAction.Administer,
            projectId: projectId, ct: ct);
        return permission.Success;
    }
}

internal static class ModelAccount
{
    public const string Unresolved = "Account is not resolved.";

    public static bool TryGet(Guid userId) => userId != Guid.Empty;
}

internal static class ModelBackendMappers
{
    public static LocalModelBackendDto ToDto(LocalModelBackend backend, AgentProviderConnection? connection = null) =>
        new(backend.Id, backend.Name, backend.BackendType, backend.LaunchCommand,
            backend.ContextSize, backend.Ttl, backend.ExtraFlags, backend.UserId, backend.UpdatedAt, backend.Concurrent, backend.Note, backend.ProviderModelId,
            ConnectionBaseUrl(backend, connection),
            connection is not null && !string.IsNullOrEmpty(connection.ApiKeyCipher),
            connection?.Id,
            connection?.Name ?? string.Empty,
            connection?.Protocol.ToString() ?? string.Empty,
            connection?.ExecutionLocation.ToString() ?? string.Empty);

    private static string ConnectionBaseUrl(LocalModelBackend backend, AgentProviderConnection? connection)
    {
        if (connection is not null && !string.IsNullOrWhiteSpace(connection.BaseUrl))
            return connection.BaseUrl;
        if (backend.BackendType.IsLocalEngine()
            || !ProviderConnectionDefaults.TrySplitProviderModel(backend.ProviderModelId, out var provider, out _))
            return string.Empty;
        return ProviderConnectionDefaults.DefaultBaseUrl(provider) ?? string.Empty;
    }

    public static AgentTemplateDto ToDto(AgentTemplate template) =>
        new(template.Id, template.Name, template.Mode, template.SoloBackendId,
            template.PlannerBackendId, template.ActorBackendId, template.ReviewBackendId,
            template.PlannerInstructions, template.ActorInstructions, template.ReviewInstructions);

    public static RoleBindingDto ToDto(RoleBinding binding) =>
        new(binding.Id, binding.Role, binding.ModelBackendId, binding.ProjectId, binding.ProfileInstructions);
}
/// <summary>
/// Creates or updates a user-owned model backend. Name is required and at most 200 characters.
/// Local engine backends (llama.cpp, Basalt, Strata) require a launch command; remote types
/// require a provider model id. Context size and TTL must be non-negative.
/// </summary>
public sealed class UpsertLocalModelBackendHandler : ICommandHandler<UpsertLocalModelBackendCommand, Result<LocalModelBackendDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly ISecretProtector _secrets;

    public UpsertLocalModelBackendHandler(IBeaconDbFactory dbFactory, ISecretProtector secrets)
    {
        _dbFactory = dbFactory;
        _secrets = secrets;
    }

    public async Task<Result<LocalModelBackendDto>> HandleAsync(UpsertLocalModelBackendCommand command, CancellationToken ct = default)
    {
        var request = command.Request;
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > 200)
            return Result.Failure<LocalModelBackendDto>("Name is required (max 200 characters).");
        var providerModelId = request.ProviderModelId?.Trim() ?? string.Empty;
        var launch = request.BackendType.IsLocalEngine()
            ? request.LaunchCommand?.Trim() ?? string.Empty
            : string.Empty;
        if (request.BackendType.IsLocalEngine())
        {
            if (string.IsNullOrWhiteSpace(launch) || launch.Length > 1000)
                return Result.Failure<LocalModelBackendDto>("LaunchCommand is required (max 1000 characters).");
        }
        else if (providerModelId.Length == 0 || providerModelId.Length > 200
            || (!ProviderConnectionDefaults.TrySplitProviderModel(providerModelId, out _, out _)
                && !ProviderConnectionDefaults.IsValidModelId(providerModelId)))
        {
            return Result.Failure<LocalModelBackendDto>("Provider model id is required, like xai/grok-3.");
        }
        var baseUrl = request.BaseUrl?.Trim() ?? string.Empty;
        if (!request.BackendType.IsLocalEngine() && baseUrl.Length > 0
            && !ProviderConnectionDefaults.IsValidBaseUrl(baseUrl))
            return Result.Failure<LocalModelBackendDto>("Base URL must be an absolute HTTP(S) URL (max 500 characters).");
        if ((request.Note?.Length ?? 0) > 2000)
            return Result.Failure<LocalModelBackendDto>("Note is too long (max 2000 characters).");
        if (request.ContextSize < 0 || request.Ttl < 0)
            return Result.Failure<LocalModelBackendDto>("ContextSize and Ttl must be non-negative.");

        if (!ModelAccount.TryGet(request.UserId))
            return Result.Failure<LocalModelBackendDto>(ModelAccount.Unresolved);

        await using var db = _dbFactory.CreateDbContext();
        if (request.BackendType.IsLocalEngine())
        {
            var normalizedName = name.ToUpperInvariant();
            var duplicate = await db.LocalModelBackends.AnyAsync(backend =>
                backend.UserId == request.UserId
                && backend.BackendType == request.BackendType
                && backend.Name.ToUpper() == normalizedName
                && (request.Id == null || backend.Id != request.Id.Value), ct);
            if (duplicate)
                return Result.Failure<LocalModelBackendDto>(
                    "A local model with this engine and name already exists. Use a distinct name to keep runtime routing unambiguous.",
                    ErrorKind.Conflict);
        }

        // A remote backend resolves the provider connection that serves it (TZ §4.2): an
        // explicit ConnectionId links directly and the connection keeps owning its URL and
        // credential; the legacy provider/model string resolves by provider key and is never
        // guessed when several connections share that key (§4.3).
        AgentProviderConnection? connection = null;
        Guid? connectionId = null;
        var effectiveProviderModelId = providerModelId;
        if (request.BackendType.IsLocalEngine())
        {
            if (request.ConnectionId is not null)
                return Result.Failure<LocalModelBackendDto>(
                    "Local engine models are not bound to provider connections.", ErrorKind.Conflict);
        }
        else if (request.ConnectionId is { } requestedConnectionId)
        {
            connection = await db.AgentProviderConnections.FirstOrDefaultAsync(
                c => c.Id == requestedConnectionId && c.UserId == request.UserId, ct);
            if (connection is null)
                return Result.Failure<LocalModelBackendDto>("Connection not found.", ErrorKind.NotFound);
            if (!connection.Enabled)
                return Result.Failure<LocalModelBackendDto>(
                    $"Connection '{connection.Name}' is disabled.", ErrorKind.Conflict);
            if (ProviderConnectionDefaults.TrySplitProviderModel(providerModelId, out var legacyProvider, out var legacyModel))
            {
                if (!string.Equals(legacyProvider, connection.ProviderId, StringComparison.OrdinalIgnoreCase))
                    return Result.Failure<LocalModelBackendDto>(
                        $"Model '{legacyProvider}/{legacyModel}' does not match connection '{connection.Name}' (provider '{connection.ProviderId}').");
                effectiveProviderModelId = $"{connection.ProviderId}/{legacyModel}";
            }
            else if (ProviderConnectionDefaults.IsValidModelId(providerModelId))
            {
                // The connection already determines the provider; a bare id is the model part.
                effectiveProviderModelId = $"{connection.ProviderId}/{providerModelId.Trim()}";
            }
            else
            {
                return Result.Failure<LocalModelBackendDto>("Provider model id is required, like xai/grok-3.");
            }
            connectionId = connection.Id;
        }
        else if (ProviderConnectionDefaults.TrySplitProviderModel(providerModelId, out var providerId, out var modelId))
        {
            var matches = await db.AgentProviderConnections
                .Where(c => c.UserId == request.UserId && c.ProviderId == providerId)
                .OrderBy(c => c.Name)
                .ToListAsync(ct);
            if (matches.Count > 1)
                return Result.Failure<LocalModelBackendDto>(
                    $"Multiple connections exist for provider '{providerId}'. Select one explicitly.", ErrorKind.Conflict);
            if (matches.Count == 1 && !matches[0].Enabled)
                return Result.Failure<LocalModelBackendDto>(
                    $"Connection '{matches[0].Name}' is disabled.", ErrorKind.Conflict);
            var upserted = await UpsertProviderConnectionAsync(
                db, request.UserId, providerId, modelId, baseUrl, request.ApiKey, request.ClearApiKey,
                matches.Count == 1 ? matches[0] : null, ct);
            if (!upserted.Success)
                return Result.Failure<LocalModelBackendDto>(upserted.Error!);
            connection = upserted.Value!;
            connectionId = connection.Id;
        }

        if (!request.BackendType.IsLocalEngine() && connectionId is null)
            return Result.Failure<LocalModelBackendDto>(
                "Provider model id must use provider/model format, or select a connection.", ErrorKind.Conflict);

        if (request.Id is { } id)
        {
            var existing = await db.LocalModelBackends.FirstOrDefaultAsync(b => b.Id == id && b.UserId == request.UserId, ct);
            if (existing is null)
                return Result.Failure<LocalModelBackendDto>("Model backend not found.", ErrorKind.NotFound);
            existing.Update(name, request.BackendType, launch, request.ContextSize, request.Ttl, request.ExtraFlags, request.Concurrent, request.Note, effectiveProviderModelId, connectionId);
            await DesiredState.BumpUserAsync(db, request.UserId, ct);
            await DesiredState.BumpUserProjectsAsync(db, request.UserId, ct);
            await db.SaveChangesAsync(ct);
            return Result.Ok(ModelBackendMappers.ToDto(existing, connection));
        }

        var backend = LocalModelBackend.Create(name, request.BackendType, launch,
            request.ContextSize, request.Ttl, request.UserId, request.ExtraFlags, request.Concurrent, request.Note, effectiveProviderModelId, connectionId);
        db.LocalModelBackends.Add(backend);
        await DesiredState.BumpUserAsync(db, request.UserId, ct);
        await DesiredState.BumpUserProjectsAsync(db, request.UserId, ct);
        await db.SaveChangesAsync(ct);
        return Result.Ok(ModelBackendMappers.ToDto(backend, connection));
    }

    private async Task<Result<AgentProviderConnection>> UpsertProviderConnectionAsync(
        IBeaconDb db, Guid userId, string providerId, string modelId,
        string baseUrl, string? apiKey, bool clearApiKey,
        AgentProviderConnection? existing, CancellationToken ct)
    {
        var explicitBaseUrl = string.IsNullOrWhiteSpace(baseUrl) ? null : baseUrl.Trim();
        var cipher = clearApiKey
            ? string.Empty
            : string.IsNullOrWhiteSpace(apiKey) ? null : _secrets.Seal(apiKey.Trim());
        if (existing is null)
        {
            // Create: explicit URL wins, a known provider falls back to its default, a custom
            // provider must supply one (TZ §5.2) — never store an unusable empty URL.
            var effectiveBaseUrl = explicitBaseUrl ?? ProviderConnectionDefaults.DefaultBaseUrl(providerId);
            if (string.IsNullOrWhiteSpace(effectiveBaseUrl))
                return Result.Failure<AgentProviderConnection>(
                    $"Base URL is required for provider '{providerId}'. Set one in the model settings or in Settings → Provider connections.");
            var created = AgentProviderConnection.Create(userId, providerId, modelId, effectiveBaseUrl, cipher ?? string.Empty);
            db.AgentProviderConnections.Add(created);
            return Result.Ok(created);
        }

        // Update: editing a model must not rewrite the connection's default model, and an empty
        // URL field never overwrites the stored one; a legacy empty URL is healed with the
        // provider default when one exists.
        var resolvedBaseUrl = explicitBaseUrl
            ?? (string.IsNullOrWhiteSpace(existing.BaseUrl)
                ? ProviderConnectionDefaults.DefaultBaseUrl(providerId)
                : existing.BaseUrl);
        existing.Update(existing.ModelId, resolvedBaseUrl, cipher);
        return Result.Ok(existing);
    }
}
/// <summary>
/// Deletes a backend owned by the user. Fails when a role binding still points at it.
/// </summary>
public sealed class DeleteLocalModelBackendHandler : ICommandHandler<DeleteLocalModelBackendCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;

    public DeleteLocalModelBackendHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result> HandleAsync(DeleteLocalModelBackendCommand command, CancellationToken ct = default)
    {
        if (!ModelAccount.TryGet(command.Request.UserId))
            return Result.Failure(ModelAccount.Unresolved);

        await using var db = _dbFactory.CreateDbContext();
        var backend = await db.LocalModelBackends.FirstOrDefaultAsync(
            b => b.Id == command.Request.Id && b.UserId == command.Request.UserId, ct);
        if (backend is null)
            return Result.Failure("Model backend not found.", ErrorKind.NotFound);

        var boundRoles = await db.RoleBindings.IgnoreQueryFilters()
            .Where(r => r.ModelBackendId == backend.Id)
            .Select(r => r.Role)
            .ToListAsync(ct);
        if (boundRoles.Count > 0)
            return Result.Failure($"Model backend is bound to role(s): {string.Join(", ", boundRoles.Select(r => r.ToString().ToLowerInvariant()))}. Unbind first.", ErrorKind.Conflict);

        db.LocalModelBackends.Remove(backend);
        await DesiredState.BumpUserAsync(db, command.Request.UserId, ct);
        await DesiredState.BumpUserProjectsAsync(db, command.Request.UserId, ct);
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }
}
/// <summary>
/// Binds a pipeline role in the current project to a model backend the project owner can use. Fails when project scope or the backend is missing.
/// </summary>
public sealed class SetRoleBindingHandler : ICommandHandler<SetRoleBindingCommand, Result<RoleBindingDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public SetRoleBindingHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
    }

    public async Task<Result<RoleBindingDto>> HandleAsync(SetRoleBindingCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        if (!ModelProjectScope.TryGet(db, out var projectId))
            return Result.Forbidden<RoleBindingDto>();

        var access = command.Actor.IsApiToken
            ? await _authorization.CanAsync(
                db, command.Actor, ResourceType.Pipeline, AuthAction.Update, projectId: projectId, ct: ct)
            : await _authorization.CanAsync(
                db, command.Actor, ResourceType.Project, AuthAction.Administer, projectId: projectId, ct: ct);
        if (!access.Success)
            return Result.Forbidden<RoleBindingDto>();

        if (command.Request.ProfileInstructions is { Length: > 8000 })
            return Result.Failure<RoleBindingDto>("Role profile instructions cannot exceed 8000 characters.");

        var backendOwner = await db.LocalModelBackends
            .Where(b => b.Id == command.Request.ModelBackendId)
            .Select(b => (Guid?)b.UserId)
            .FirstOrDefaultAsync(ct);
        if (backendOwner is null)
            return Result.Failure<RoleBindingDto>("Model backend not found.", ErrorKind.NotFound);
        var ownerIsMember = await db.ProjectMembers.IgnoreQueryFilters()
            .AnyAsync(m => m.ProjectId == projectId && m.UserId == backendOwner.Value, ct);
        if (!ownerIsMember)
            return Result.Failure<RoleBindingDto>("Model backend not found.");

        var binding = await db.RoleBindings.FirstOrDefaultAsync(r => r.Role == command.Request.Role, ct);
        if (binding is null)
        {
            binding = RoleBinding.Create(command.Request.Role, command.Request.ModelBackendId, projectId,
                command.Request.ProfileInstructions);
            db.RoleBindings.Add(binding);
        }
        else
        {
            binding.ChangeBackend(command.Request.ModelBackendId);
            if (command.Request.ProfileInstructions is not null)
                binding.ChangeProfileInstructions(command.Request.ProfileInstructions);
        }

        await DesiredState.BumpProjectAsync(db, projectId, ct);
        await db.SaveChangesAsync(ct);
        return Result.Ok(ModelBackendMappers.ToDto(binding));
    }
}
/// <summary>
/// Removes the current project's binding for a pipeline role and bumps desired workstation state.
/// </summary>
public sealed class RemoveRoleBindingHandler : ICommandHandler<RemoveRoleBindingCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;

    public RemoveRoleBindingHandler(IBeaconDbFactory dbFactory, IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _authorization = authorization;
    }

    public async Task<Result> HandleAsync(RemoveRoleBindingCommand command, CancellationToken ct = default)
    {
        await using var db = _dbFactory.CreateDbContext();
        if (!ModelProjectScope.TryGet(db, out var projectId))
            return Result.Forbidden();

        var access = command.Actor.IsApiToken
            ? await _authorization.CanAsync(
                db, command.Actor, ResourceType.Pipeline, AuthAction.Update, projectId: projectId, ct: ct)
            : await _authorization.CanAsync(
                db, command.Actor, ResourceType.Project, AuthAction.Administer, projectId: projectId, ct: ct);
        if (!access.Success)
            return Result.Forbidden();

        var binding = await db.RoleBindings.FirstOrDefaultAsync(r => r.Role == command.Request.Role, ct);
        if (binding is null)
            return Result.Failure("Role binding not found.", ErrorKind.NotFound);

        db.RoleBindings.Remove(binding);
        await DesiredState.BumpProjectAsync(db, projectId, ct);
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }
}
/// <summary>
/// Lists the user's backends, templates, and the project's role bindings.
/// </summary>
public sealed class GetModelRegistryHandler : ICommandHandler<GetModelRegistryCommand, Result<ModelRegistryDto>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public GetModelRegistryHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<ModelRegistryDto>> HandleAsync(GetModelRegistryCommand command, CancellationToken ct = default)
    {
        if (!ModelAccount.TryGet(command.UserId))
            return Result.Failure<ModelRegistryDto>(ModelAccount.Unresolved);

        await using var db = _dbFactory.CreateDbContext();
        var backends = await db.LocalModelBackends
            .Where(b => b.UserId == command.UserId)
            .OrderBy(b => b.Name)
            .ToListAsync(ct);
        var templates = await db.AgentTemplates
            .Where(t => t.UserId == command.UserId)
            .OrderBy(t => t.Name)
            .ToListAsync(ct);
        var bindings = ModelProjectScope.TryGet(db, out _)
            ? await db.RoleBindings.OrderBy(r => r.Role).ToListAsync(ct)
            : [];
        // The model's own ConnectionId decides which connection describes it; provider-key
        // matching is gone, so several connections per provider never collide for display.
        var connectionsById = (await db.AgentProviderConnections
                     .Where(c => c.UserId == command.UserId)
                     .ToListAsync(ct))
            .ToDictionary(c => c.Id);

        return Result.Ok(new ModelRegistryDto(
            command.UserId,
            backends.Select(backend => backend.ConnectionId is { } connectionId
                && connectionsById.TryGetValue(connectionId, out var connection)
                    ? ModelBackendMappers.ToDto(backend, connection)
                    : ModelBackendMappers.ToDto(backend)).ToList(),
            bindings.Select(ModelBackendMappers.ToDto).ToList(),
            templates.Select(ModelBackendMappers.ToDto).ToList()));
    }
}
/// <summary>
/// Creates or updates a user-owned agent template. Name is required and at most 200 characters. Referenced backends must exist.
/// </summary>
public sealed class SaveAgentTemplateHandler : ICommandHandler<SaveAgentTemplateCommand, Result<AgentTemplateDto>>
{
    private readonly IBeaconDbFactory _dbFactory;

    public SaveAgentTemplateHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result<AgentTemplateDto>> HandleAsync(SaveAgentTemplateCommand command, CancellationToken ct = default)
    {
        var request = command.Request;
        var name = request.Name?.Trim() ?? string.Empty;
        if (!ModelAccount.TryGet(request.UserId))
            return Result.Failure<AgentTemplateDto>(ModelAccount.Unresolved);
        if (name.Length == 0 || name.Length > 200)
            return Result.Failure<AgentTemplateDto>("Name is required (max 200 characters).");

        if ((request.PlannerInstructions?.Length ?? 0) > 8000
            || (request.ActorInstructions?.Length ?? 0) > 8000
            || (request.ReviewInstructions?.Length ?? 0) > 8000)
            return Result.Failure<AgentTemplateDto>("Role profile instructions cannot exceed 8000 characters.");

        await using var db = _dbFactory.CreateDbContext();
        var ids = new[] { request.SoloBackendId, request.PlannerBackendId, request.ActorBackendId, request.ReviewBackendId }
            .Where(id => id is not null)
            .Select(id => id!.Value)
            .Distinct()
            .ToList();
        if (ids.Count > 0)
        {
            var owned = await db.LocalModelBackends.CountAsync(b => ids.Contains(b.Id) && b.UserId == request.UserId, ct);
            if (owned != ids.Count)
                return Result.Failure<AgentTemplateDto>("Model backend not found.");
        }

        if (request.Id is { } id)
        {
            var existing = await db.AgentTemplates.FirstOrDefaultAsync(t => t.Id == id && t.UserId == request.UserId, ct);
            if (existing is null)
                return Result.Failure<AgentTemplateDto>("Template not found.");
            existing.Update(name, request.Mode, request.SoloBackendId, request.PlannerBackendId, request.ActorBackendId, request.ReviewBackendId,
                request.PlannerInstructions, request.ActorInstructions, request.ReviewInstructions);
            await db.SaveChangesAsync(ct);
            return Result.Ok(ModelBackendMappers.ToDto(existing));
        }

        var created = AgentTemplate.Create(request.UserId, name, request.Mode, request.SoloBackendId, request.PlannerBackendId, request.ActorBackendId, request.ReviewBackendId,
            request.PlannerInstructions, request.ActorInstructions, request.ReviewInstructions);
        db.AgentTemplates.Add(created);
        await db.SaveChangesAsync(ct);
        return Result.Ok(ModelBackendMappers.ToDto(created));
    }
}
/// <summary>
/// Deletes a template owned by the user.
/// </summary>
public sealed class DeleteAgentTemplateHandler : ICommandHandler<DeleteAgentTemplateCommand, Result>
{
    private readonly IBeaconDbFactory _dbFactory;

    public DeleteAgentTemplateHandler(IBeaconDbFactory dbFactory) => _dbFactory = dbFactory;

    public async Task<Result> HandleAsync(DeleteAgentTemplateCommand command, CancellationToken ct = default)
    {
        if (!ModelAccount.TryGet(command.Request.UserId))
            return Result.Failure(ModelAccount.Unresolved);

        await using var db = _dbFactory.CreateDbContext();
        var template = await db.AgentTemplates.FirstOrDefaultAsync(
            t => t.Id == command.Request.Id && t.UserId == command.Request.UserId, ct);
        if (template is null)
            return Result.Failure("Template not found.");
        db.AgentTemplates.Remove(template);
        await db.SaveChangesAsync(ct);
        return Result.Ok();
    }
}
/// <summary>
/// Returns local model runtime status from the workstation proxy.
/// </summary>
public sealed class GetProxyStatusHandler : ICommandHandler<GetProxyStatusCommand, Result<ModelRuntimeStatusDto>>
{
    private readonly IModelProxy _proxy;

    public GetProxyStatusHandler(IModelProxy proxy) => _proxy = proxy;

    public async Task<Result<ModelRuntimeStatusDto>> HandleAsync(GetProxyStatusCommand command, CancellationToken ct = default)
    {
        var status = await _proxy.GetStatusAsync(command.DeviceId, ct);
        return Result.Ok(status);
    }
}
/// <summary>
/// Asks the workstation proxy to reload the local model runtime.
/// </summary>
public sealed class ReloadProxyHandler : ICommandHandler<ReloadProxyCommand, Result<ModelRuntimeStatusDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IModelProxy _proxy;

    public ReloadProxyHandler(
        IBeaconDbFactory dbFactory,
        IModelProxy proxy,
        IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _proxy = proxy;
        _authorization = authorization;
    }

    public async Task<Result<ModelRuntimeStatusDto>> HandleAsync(ReloadProxyCommand command, CancellationToken ct = default)
    {
        if (!await ModelProjectScope.CanAdministerProxyAsync(
            _dbFactory, _authorization, command.Actor, command.RequestedProjectId, ct))
            return Result.Forbidden<ModelRuntimeStatusDto>(
                "Only a project or organization Owner/Admin can reload the workstation model proxy.");

        var ok = await _proxy.ReloadAsync(command.DeviceId, ct);
        var status = await _proxy.GetStatusAsync(command.DeviceId, ct);
        if (!ok)
            return Result.Failure<ModelRuntimeStatusDto>(status.Error ?? "Proxy reload failed.");
        return Result.Ok(status);
    }
}
/// <summary>
/// Asks the workstation proxy to unload the local models.
/// </summary>
public sealed class UnloadProxyHandler : ICommandHandler<UnloadProxyCommand, Result<ModelRuntimeStatusDto>>
{
    private readonly IBeaconDbFactory _dbFactory;
    private readonly IAuthorizationService _authorization;
    private readonly IModelProxy _proxy;

    public UnloadProxyHandler(
        IBeaconDbFactory dbFactory,
        IModelProxy proxy,
        IAuthorizationService authorization)
    {
        _dbFactory = dbFactory;
        _proxy = proxy;
        _authorization = authorization;
    }

    public async Task<Result<ModelRuntimeStatusDto>> HandleAsync(UnloadProxyCommand command, CancellationToken ct = default)
    {
        if (!await ModelProjectScope.CanAdministerProxyAsync(
            _dbFactory, _authorization, command.Actor, command.RequestedProjectId, ct))
            return Result.Forbidden<ModelRuntimeStatusDto>(
                "Only a project or organization Owner/Admin can unload the workstation model proxy.");

        var ok = await _proxy.UnloadAsync(command.DeviceId, ct);
        var status = await _proxy.GetStatusAsync(command.DeviceId, ct);
        if (!ok)
            return Result.Failure<ModelRuntimeStatusDto>(status.Error ?? "Proxy unload failed.");
        return Result.Ok(status);
    }
}
