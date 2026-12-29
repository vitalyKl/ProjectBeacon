namespace ProjectBeacon.Application.Agents;

using Application.Common;
using Application.Authorization;
using Domain.Enums;
using Application.Runtime;
/// <summary>
/// One user-owned model backend, including whether it may stay resident with other models.
/// ConnectionId/ConnectionName link a remote model to the provider connection that serves it;
/// the connection descriptor fields are enum names and stay empty when no connection is linked.
/// </summary>
public record LocalModelBackendDto(
    Guid Id,
    string Name,
    ModelBackendType BackendType,
    string LaunchCommand,
    int ContextSize,
    int Ttl,
    IReadOnlyList<string> ExtraFlags,
    Guid UserId,
    DateTime? UpdatedAt,
    bool Concurrent = false,
    string Note = "",
    string ProviderModelId = "",
    string BaseUrl = "",
    bool HasApiKey = false,
    Guid? ConnectionId = null,
    string ConnectionName = "",
    string ConnectionProtocol = "",
    string ConnectionExecutionLocation = "");
/// <summary>
/// A project pipeline role bound to a model backend.
/// </summary>
public record RoleBindingDto(
    Guid Id,
    PipelineRole Role,
    Guid ModelBackendId,
    Guid ProjectId,
    string ProfileInstructions = "");
/// <summary>
/// A saved solo, planner, actor, and review backend selection.
/// </summary>
public record AgentTemplateDto(
    Guid Id,
    string Name,
    AgentRunMode Mode,
    Guid? SoloBackendId,
    Guid? PlannerBackendId,
    Guid? ActorBackendId,
    Guid? ReviewBackendId,
    string PlannerInstructions = "",
    string ActorInstructions = "",
    string ReviewInstructions = "");
/// <summary>
/// The user's backends and templates plus the current project's role bindings.
/// </summary>
public record ModelRegistryDto(
    Guid UserId,
    IReadOnlyList<LocalModelBackendDto> Backends,
    IReadOnlyList<RoleBindingDto> Bindings,
    IReadOnlyList<AgentTemplateDto> Templates);
/// <summary>
/// Create or update a backend. Id is null on create. Concurrent marks the resident group.
/// A remote backend with an explicit ConnectionId links to that owned connection
/// and never rewrites its URL or credential; the ProviderModelId may then be the bare model id
/// (the connection supplies the provider) or a legacy "provider/model" string that must match.
/// Without a ConnectionId the legacy flow applies BaseUrl/ApiKey/ClearApiKey to the provider's
/// connection in the same transaction (auto-created when missing, refused when ambiguous).
/// An empty BaseUrl keeps the stored connection URL; a null/empty ApiKey keeps the stored cipher
/// unless ClearApiKey removes it. Local engine backends (llama.cpp, Basalt, Strata) never carry
/// a connection and require a launch command.
/// </summary>
public record UpsertLocalModelBackendRequest(
    Guid? Id,
    string Name,
    ModelBackendType BackendType,
    string LaunchCommand,
    int ContextSize,
    int Ttl,
    Guid UserId,
    IReadOnlyList<string>? ExtraFlags = null,
    bool Concurrent = false,
    string? Note = null,
    string? ProviderModelId = null,
    string? BaseUrl = null,
    string? ApiKey = null,
    bool ClearApiKey = false,
    Guid? ConnectionId = null);
/// <summary>
/// Command for upsert local model backend.
/// </summary>
public record UpsertLocalModelBackendCommand(UpsertLocalModelBackendRequest Request) : ICommand<Result<LocalModelBackendDto>>;
/// <summary>
/// Fields for delete local model backend.
/// </summary>
public record DeleteLocalModelBackendRequest(Guid Id, Guid UserId);
/// <summary>
/// Command for delete local model backend.
/// </summary>
public record DeleteLocalModelBackendCommand(DeleteLocalModelBackendRequest Request) : ICommand<Result>;
/// <summary>
/// Fields for set role binding.
/// </summary>
public record SetRoleBindingRequest(PipelineRole Role, Guid ModelBackendId, string? ProfileInstructions = null);
/// <summary>
/// Command for set role binding.
/// </summary>
public record SetRoleBindingCommand(
    SetRoleBindingRequest Request,
    ActorContext Actor,
    Guid? RequestedProjectId = null) : ICommand<Result<RoleBindingDto>>;
/// <summary>
/// Fields for remove role binding.
/// </summary>
public record RemoveRoleBindingRequest(PipelineRole Role);
/// <summary>
/// Command for remove role binding.
/// </summary>
public record RemoveRoleBindingCommand(
    RemoveRoleBindingRequest Request,
    ActorContext Actor,
    Guid? RequestedProjectId = null) : ICommand<Result>;
/// <summary>
/// Command for get model registry.
/// </summary>
public record GetModelRegistryCommand(Guid UserId) : ICommand<Result<ModelRegistryDto>>;
/// <summary>
/// Fields for save agent template.
/// </summary>
public record SaveAgentTemplateRequest(
    Guid? Id,
    Guid UserId,
    string Name,
    AgentRunMode Mode,
    Guid? SoloBackendId,
    Guid? PlannerBackendId,
    Guid? ActorBackendId,
    Guid? ReviewBackendId,
    string? PlannerInstructions = null,
    string? ActorInstructions = null,
    string? ReviewInstructions = null);
/// <summary>
/// Command for save agent template.
/// </summary>
public record SaveAgentTemplateCommand(SaveAgentTemplateRequest Request) : ICommand<Result<AgentTemplateDto>>;
/// <summary>
/// Fields for delete agent template.
/// </summary>
public record DeleteAgentTemplateRequest(Guid Id, Guid UserId);
/// <summary>
/// Command for delete agent template.
/// </summary>
public record DeleteAgentTemplateCommand(DeleteAgentTemplateRequest Request) : ICommand<Result>;
/// <summary>
/// Reads local model runtime status from one project-attached workstation. When DeviceId is omitted,
/// the proxy selects automatically only if exactly one attached workstation is online.
/// </summary>
public record GetProxyStatusCommand(Guid? DeviceId = null) : ICommand<Result<ModelRuntimeStatusDto>>;
/// <summary>
/// Asks the selected project-attached workstation to reload the local model runtime. If DeviceId is omitted,
/// the proxy proceeds only when exactly one attached workstation is online. Requires Project Owner/Admin.
/// </summary>
public record ReloadProxyCommand(
    ActorContext Actor,
    Guid? RequestedProjectId = null,
    Guid? DeviceId = null) : ICommand<Result<ModelRuntimeStatusDto>>;
/// <summary>
/// Asks the selected project-attached workstation to unload the local models. If DeviceId is omitted,
/// the proxy proceeds only when exactly one attached workstation is online. Requires Project Owner/Admin.
/// </summary>
public record UnloadProxyCommand(
    ActorContext Actor,
    Guid? RequestedProjectId = null,
    Guid? DeviceId = null) : ICommand<Result<ModelRuntimeStatusDto>>;
