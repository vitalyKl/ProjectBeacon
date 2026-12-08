namespace ProjectBeacon.Application.Projects;

using Application.Authorization;
using Application.Common;
/// <summary>
/// Name, optional description, and the org the project belongs to.
/// </summary>
public record CreateProjectRequest(string Name, string? Description, Guid OrgId);
/// <summary>
/// Command for create project.
/// </summary>
public record CreateProjectCommand(CreateProjectRequest Request, ActorContext Actor) : ICommand<Result<ProjectDto>>;
/// <summary>
/// Project to rename. An empty name fails. Requires project administer.
/// ReviewCheckCommand is the trusted shell command for token review checks: null keeps the current value, empty clears it.
/// </summary>
public record UpdateProjectRequest(Guid ProjectId, string? Name, string? Description, string? ReviewCheckCommand = null, int? ExpectedRevision = null);
/// <summary>
/// Command for update project.
/// </summary>
public record UpdateProjectCommand(UpdateProjectRequest Request, ActorContext Actor) : ICommand<Result<ProjectDto>>;
/// <summary>
/// Project to place in the 30-calendar-day recovery window. Only the Organization Owner
/// or System Admin may delete it; Project Owner/Admin and Organization Admin are insufficient.
/// The result is true when the soft-delete transaction commits.
/// </summary>
public record DeleteProjectCommand(Guid ProjectId, ActorContext Actor) : ICommand<Result<bool>>;
/// <summary>
/// Fields for get project.
/// </summary>
public record GetProjectRequest(Guid ProjectId);
/// <summary>
/// Command for get project.
/// </summary>
public record GetProjectCommand(GetProjectRequest Request, ActorContext Actor) : ICommand<Result<ProjectDto>>;
/// <summary>
/// Fields for list projects.
/// </summary>
public record ListProjectsRequest(Guid? OrgId);
/// <summary>
/// Command for list projects.
/// </summary>
public record ListProjectsCommand(ListProjectsRequest Request, ActorContext Actor) : ICommand<Result<IList<ProjectDto>>>;
/// <summary>
/// A project's id, name, description, org, timestamps, and the trusted review check command.
/// </summary>
public record ProjectDto(
    Guid Id,
    string Name,
    string? Description,
    Guid OrgId,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    string? ReviewCheckCommand = null,
    int Revision = 1);
