namespace ProjectBeacon.Infrastructure.Data;

using Application.Persistence;
using Microsoft.EntityFrameworkCore;
using Domain.Entities.Agents;
using Domain.Entities.Attention;
using Domain.Entities.Billing;
using Domain.Entities.Audit;
using Domain.Entities.Email;
using Domain.Entities.Chat;
using Domain.Entities.Content;
using Domain.Entities.Context;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Readiness;
using Domain.Entities.Reports;
using Domain.Entities.Roadmap;
using Domain.Entities.Tasks;
using Domain.Entities.Evals;
using Domain.Enums;
/// <summary>
/// EF context behind IBeaconDb. Tenant filters come from the bound tenant or TenantScope. A null project or org filter returns no rows unless the scope is unscoped.
/// </summary>
public class BeaconDbContext : DbContext, IBeaconDb
{
    public DbSet<User> Users => Set<User>();
    public DbSet<AgentProviderConnection> AgentProviderConnections => Set<AgentProviderConnection>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<Org> Orgs => Set<Org>();
    public DbSet<OrgMember> OrgMembers => Set<OrgMember>();
    public DbSet<OrgInvite> OrgInvites => Set<OrgInvite>();
    public DbSet<PasswordResetToken> PasswordResetTokens => Set<PasswordResetToken>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();
    public DbSet<ProjectInvite> ProjectInvites => Set<ProjectInvite>();
    public DbSet<ApiToken> ApiTokens => Set<ApiToken>();
    public DbSet<TaskItem> Tasks => Set<TaskItem>();
    public DbSet<Label> Labels => Set<Label>();
    public DbSet<LabelPath> LabelPaths => Set<LabelPath>();
    public DbSet<Report> Reports => Set<Report>();
    public DbSet<Milestone> Milestones => Set<Milestone>();
    public DbSet<Release> Releases => Set<Release>();
    public DbSet<ReleaseCandidateSnapshot> ReleaseCandidateSnapshots => Set<ReleaseCandidateSnapshot>();
    public DbSet<TaskDependency> TaskDependencies => Set<TaskDependency>();
    public DbSet<TaskComment> TaskComments => Set<TaskComment>();
    public DbSet<TaskAttachment> TaskAttachments => Set<TaskAttachment>();
    public DbSet<TaskAttachmentContent> TaskAttachmentContents => Set<TaskAttachmentContent>();
    public DbSet<TaskWorkspaceSection> TaskWorkspaceSections => Set<TaskWorkspaceSection>();
    public DbSet<Constraint> Constraints => Set<Constraint>();
    public DbSet<Decision> Decisions => Set<Decision>();
    public DbSet<DecisionTask> DecisionTasks => Set<DecisionTask>();
    public DbSet<LocalModelBackend> LocalModelBackends => Set<LocalModelBackend>();
    public DbSet<AgentTemplate> AgentTemplates => Set<AgentTemplate>();
    public DbSet<AgentProfile> AgentProfiles => Set<AgentProfile>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<PlatformEmailSettings> PlatformEmailSettings => Set<PlatformEmailSettings>();
    public DbSet<EmailDeliveryLog> EmailDeliveryLogs => Set<EmailDeliveryLog>();
    public DbSet<BillingPlan> BillingPlans => Set<BillingPlan>();
    public DbSet<TaskKind> TaskKinds => Set<TaskKind>();
    public DbSet<TaskKindPhase> TaskKindPhases => Set<TaskKindPhase>();
    public DbSet<TaskPhase> TaskPhases => Set<TaskPhase>();
    public DbSet<RoleBinding> RoleBindings => Set<RoleBinding>();
    public DbSet<Subtask> Subtasks => Set<Subtask>();
    public DbSet<PipelineSession> PipelineSessions => Set<PipelineSession>();
    public DbSet<ReviewVerdict> ReviewVerdicts => Set<ReviewVerdict>();
    public DbSet<LandingAttempt> LandingAttempts => Set<LandingAttempt>();
    public DbSet<DaemonDevice> DaemonDevices => Set<DaemonDevice>();
    public DbSet<WorkstationCommand> WorkstationCommands => Set<WorkstationCommand>();
    public DbSet<ProjectRuntime> ProjectRuntimes => Set<ProjectRuntime>();
    public DbSet<DeviceHostSample> DeviceHostSamples => Set<DeviceHostSample>();
    public DbSet<DeviceRuntimeMetricSample> DeviceRuntimeMetricSamples => Set<DeviceRuntimeMetricSample>();
    public DbSet<TaskStep> TaskSteps => Set<TaskStep>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    public DbSet<ChatPart> ChatParts => Set<ChatPart>();

    public DbSet<EvalRun> EvalRuns => Set<EvalRun>();
    public DbSet<ReviewRun> ReviewRuns => Set<ReviewRun>();
    public DbSet<RemoteLandingProof> RemoteLandingProofs => Set<RemoteLandingProof>();

    public DbSet<ContextSection> ContextSections => Set<ContextSection>();
    public DbSet<ContextRevision> ContextRevisions => Set<ContextRevision>();
    public DbSet<ContentVersion> ContentVersions => Set<ContentVersion>();
    public DbSet<Proposal> Proposals => Set<Proposal>();
    public DbSet<CustomerAttentionItem> CustomerAttentionItems => Set<CustomerAttentionItem>();
    public DbSet<ReadinessCheck> ReadinessChecks => Set<ReadinessCheck>();
    public DbSet<TaskReviewerAssignment> TaskReviewerAssignments => Set<TaskReviewerAssignment>();

    private readonly ITenantContext? _tenant;

    public BeaconDbContext(DbContextOptions<BeaconDbContext> options) : this(options, null) { }

    public BeaconDbContext(DbContextOptions<BeaconDbContext> options, ITenantContext? tenant) : base(options)
    {
        _tenant = tenant;
    }

    public Guid? FilterProjectId => _tenant?.ProjectId ?? TenantScope.CurrentProjectId;
    public IDisposable EnterProjectScope(Guid projectId) => TenantScope.EnterProjectScope(projectId);
    public Guid? FilterOrgId => _tenant?.OrgId ?? TenantScope.CurrentOrgId;
    public bool FilterUnscoped => (_tenant?.Unscoped ?? false) || TenantScope.IsUnscoped;
    public bool FilterOrganizationLifecycleAllowsAccess =>
        _tenant?.LifecycleEnforced != true
        || _tenant.LifecycleStatus == OrganizationLifecycleStatus.Active;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(BeaconDbContext).Assembly);
        TenantScopedQueryFilterConvention.Apply(modelBuilder, this);

        // Audit events may be organization-scoped, project-scoped, or platform-wide.
        // Platform-wide rows are visible only through an explicit unscoped operator path.
        modelBuilder.Entity<AuditEvent>().HasQueryFilter(e =>
            FilterUnscoped
            || (FilterOrgId != null
                && e.OrgId == FilterOrgId
                && (FilterProjectId == null || e.ProjectId == FilterProjectId)));

        // A tenant-bound Web circuit must not continue reading an organization after it is
        // suspended or closed. Explicit operator/unscoped flows continue to see all records.
        // Show active organizations so a customer can switch away from a suspended tenant.
        // The inactive current tenant itself stays hidden, while operator/unscoped paths
        // can inspect every lifecycle state.
        modelBuilder.Entity<Org>().HasQueryFilter(e =>
            FilterUnscoped
            || !(_tenant != null && _tenant.LifecycleEnforced)
            || e.LifecycleStatus == OrganizationLifecycleStatus.Active);
        modelBuilder.Entity<Project>().HasQueryFilter(e =>
            FilterUnscoped
            || (e.DeletedAtUtc == null
                && FilterOrgId != null
                && e.OrgId == FilterOrgId
                && FilterOrganizationLifecycleAllowsAccess));

        // Platform configuration and outgoing mail metadata are global records.
        modelBuilder.Entity<PlatformEmailSettings>().HasQueryFilter(e => FilterUnscoped);
        modelBuilder.Entity<EmailDeliveryLog>().HasQueryFilter(e => FilterUnscoped);
        modelBuilder.Entity<BillingPlan>().HasQueryFilter(plan => FilterUnscoped);
    }
}
