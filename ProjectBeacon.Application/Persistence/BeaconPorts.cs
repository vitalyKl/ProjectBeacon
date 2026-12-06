namespace ProjectBeacon.Application.Persistence;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Domain.Entities.Agents;
using Domain.Entities.Billing;
using Domain.Entities.Audit;
using Domain.Entities.Chat;
using Domain.Entities.Content;
using Domain.Entities.Context;
using Domain.Entities.Devices;
using Domain.Entities.Evals;
using Domain.Entities.Email;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Reports;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Domain.Enums;

// Owned by Application so handlers do not reference the Infrastructure assembly.
// The EF context in Infrastructure implements this port.
/// <summary>Application port over the EF context so handlers do not reference the Infrastructure assembly.</summary>
public interface IBeaconDb : IAsyncDisposable
{
    DbSet<User> Users { get; }
    DbSet<AgentProviderConnection> AgentProviderConnections { get; }
    DbSet<UserSession> Sessions { get; }
    DbSet<Org> Orgs { get; }
    DbSet<OrgMember> OrgMembers { get; }
    DbSet<OrgInvite> OrgInvites { get; }
    DbSet<PasswordResetToken> PasswordResetTokens { get; }
    DbSet<DataProtectionKey> DataProtectionKeys { get; }
    DbSet<Project> Projects { get; }
    DbSet<ProjectMember> ProjectMembers { get; }
    DbSet<ProjectInvite> ProjectInvites { get; }
    DbSet<ApiToken> ApiTokens { get; }
    DbSet<TaskItem> Tasks { get; }
    DbSet<Label> Labels { get; }
    DbSet<LabelPath> LabelPaths { get; }
    DbSet<Report> Reports { get; }
    DbSet<Milestone> Milestones { get; }
    DbSet<Release> Releases { get; }
    DbSet<ReleaseCandidateSnapshot> ReleaseCandidateSnapshots { get; }
    DbSet<TaskDependency> TaskDependencies { get; }
    DbSet<TaskComment> TaskComments { get; }
    DbSet<TaskAttachment> TaskAttachments { get; }
    DbSet<TaskAttachmentContent> TaskAttachmentContents { get; }
    DbSet<TaskWorkspaceSection> TaskWorkspaceSections { get; }
    DbSet<Constraint> Constraints { get; }
    DbSet<Decision> Decisions { get; }
    DbSet<DecisionTask> DecisionTasks { get; }
    DbSet<LocalModelBackend> LocalModelBackends { get; }
    DbSet<AgentTemplate> AgentTemplates { get; }
    DbSet<AgentProfile> AgentProfiles { get; }
    DbSet<AuditEvent> AuditEvents { get; }
    DbSet<PlatformEmailSettings> PlatformEmailSettings { get; }
    DbSet<EmailDeliveryLog> EmailDeliveryLogs { get; }
    DbSet<BillingPlan> BillingPlans { get; }
    DbSet<TaskKind> TaskKinds { get; }
    DbSet<TaskKindPhase> TaskKindPhases { get; }
    DbSet<TaskPhase> TaskPhases { get; }
    DbSet<RoleBinding> RoleBindings { get; }
    DbSet<Subtask> Subtasks { get; }
    DbSet<PipelineSession> PipelineSessions { get; }
    DbSet<ReviewVerdict> ReviewVerdicts { get; }
    DbSet<LandingAttempt> LandingAttempts { get; }
    DbSet<DaemonDevice> DaemonDevices { get; }
    DbSet<WorkstationCommand> WorkstationCommands { get; }
    DbSet<ProjectRuntime> ProjectRuntimes { get; }
    DbSet<DeviceHostSample> DeviceHostSamples { get; }
    DbSet<TaskStep> TaskSteps { get; }
    DbSet<ChatSession> ChatSessions { get; }
    DbSet<ChatPart> ChatParts { get; }
    DbSet<EvalRun> EvalRuns { get; }
    DbSet<ReviewRun> ReviewRuns { get; }
    DbSet<RemoteLandingProof> RemoteLandingProofs { get; }
    DbSet<ContextSection> ContextSections { get; }
    DbSet<ContextRevision> ContextRevisions { get; }
    DbSet<ContentVersion> ContentVersions { get; }
    DbSet<Proposal> Proposals { get; }

    Guid? FilterProjectId { get; }
    IDisposable EnterProjectScope(Guid projectId);
    Guid? FilterOrgId { get; }
    bool FilterUnscoped { get; }
    DatabaseFacade Database { get; }
    ChangeTracker ChangeTracker { get; }
    EntityEntry<TEntity> Entry<TEntity>(TEntity entity) where TEntity : class;
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

/// <summary>Creates <see cref="IBeaconDb"/> instances.</summary>
public interface IBeaconDbFactory
{
    IBeaconDb CreateDbContext();

    /// <summary>
    /// Creates a context bound to the given tenant instead of the scoped one. The scoped
    /// tenant is left untouched, so concurrent operations on the same circuit are unaffected.
    /// </summary>
    IBeaconDb CreateDbContext(ITenantContext tenant);

    Task<IBeaconDb> CreateDbContextAsync(CancellationToken cancellationToken = default)
        => Task.FromResult(CreateDbContext());
}

/// <summary>Project and org ids, plus an unscoped flag, assigned onto a database session.</summary>
public interface ITenantContext
{
    Guid? ProjectId { get; }
    Guid? OrgId { get; }
    /// <summary>
    /// Optional identity for the narrowly scoped OrgMembers self-read policy.
    /// It does not grant access to projects or other organization records.
    /// </summary>
    Guid? UserId { get; }
    bool Unscoped { get; }
    OrganizationLifecycleStatus? LifecycleStatus { get; }
    bool LifecycleEnforced { get; }
    void Assign(Guid? projectId, Guid? orgId, bool unscoped, Guid? userId = null);
    void SetLifecycleStatus(OrganizationLifecycleStatus? status, bool enforced);
}

/// <summary>Mutable tenant assignment, including an optional self-membership read scope.</summary>
public sealed class TenantContext : ITenantContext
{
    public Guid? ProjectId { get; private set; }
    public Guid? OrgId { get; private set; }
    public Guid? UserId { get; private set; }
    public bool Unscoped { get; private set; }
    public OrganizationLifecycleStatus? LifecycleStatus { get; private set; }
    public bool LifecycleEnforced { get; private set; }

    public void Assign(Guid? projectId, Guid? orgId, bool unscoped, Guid? userId = null)
    {
        ProjectId = projectId;
        OrgId = orgId;
        UserId = unscoped ? null : userId;
        Unscoped = unscoped;
        LifecycleStatus = null;
        LifecycleEnforced = false;
    }

    public void SetLifecycleStatus(OrganizationLifecycleStatus? status, bool enforced)
    {
        LifecycleStatus = status;
        LifecycleEnforced = enforced;
    }
}
