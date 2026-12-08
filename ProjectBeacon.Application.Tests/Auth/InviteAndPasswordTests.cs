namespace ProjectBeacon.Application.Tests;

using Application.Auth;
using Application.Common;
using Application.Authorization;
using Application.Entitlements;
using Application.Identity;
using Application.Persistence;
using Application.Projects;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Enums;
using Infrastructure.Data;
using Infrastructure.Audit;
using Infrastructure.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

public sealed class InviteAndPasswordTests : IDisposable
{
    private readonly BeaconDbContext _db;
    private readonly SqliteConnection _connection;
    private readonly IDisposable _unscoped;
    private readonly CapturingEmailSender _mail = new();
    private readonly IConfiguration _open;
    private readonly IConfiguration _inviteOnly;
    private readonly IAuthorizationService _auth = new AuthorizationService();

    public InviteAndPasswordTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
        _open = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AUTH_LOCAL_INVITE_ONLY"] = "false",
            ["BEACON_PUBLIC_URL"] = "http://beacon.test"
        }).Build();
        _inviteOnly = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AUTH_LOCAL_INVITE_ONLY"] = "true",
            ["BEACON_PUBLIC_URL"] = "http://beacon.test"
        }).Build();
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    private BeaconDbFactory Factory() => HandlerSqlite.Factory(_connection);

    private async Task<User> SeedAdminAsync()
    {
        var user = User.Create("admin", "admin@beacon.local", "hash", isAdmin: true);
        _db.Users.Add(user);
        await _db.SaveChangesAsync();
        return user;
    }

    private static ActorContext Human(Guid userId, bool isAdmin) =>
        new(ActorType.Human, userId, isAdmin, null, null, null, null, ApiTokenCapability.None);

    [Fact]
    public async Task Register_OrgOwnerInvite_RejectsWhenInviterWasDemoted()
    {
        var owner = User.Create("registration-org-owner", "registration-org-owner@example.test", "hash");
        var org = Org.Create("Org registration owner invite");
        var membership = OrgMember.Create(org.Id, owner.Id, MemberRole.Owner);
        _db.Users.Add(owner);
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(membership);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(
                org.Id, "new-org-owner@example.test", MemberRole.Owner, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        membership.ChangeRole(MemberRole.Admin);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var registered = await new RegisterHandler(
            Factory(), new BcryptPasswordHasher(), _inviteOnly, authorization: _auth).HandleAsync(
                new RegisterCommand(new RegisterRequest(
                    "new-org-owner", "new-org-owner@example.test", "password1", created.Value!.Token)),
                TestContext.Current.CancellationToken);

        Assert.False(registered.Success);
        Assert.False(await _db.Users.AnyAsync(
            item => item.Login == "new-org-owner", TestContext.Current.CancellationToken));
        Assert.False(await _db.OrgMembers.IgnoreQueryFilters().AnyAsync(
            item => item.OrgId == org.Id && item.Role == MemberRole.Owner
                && item.UserId != owner.Id,
            TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.OrgInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.OrgId == org.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task Register_ProjectOwnerInvite_RejectsWhenInviterWasDemoted()
    {
        var owner = User.Create("registration-project-owner", "registration-project-owner@example.test", "hash");
        var org = Org.Create("Project registration owner invite");
        var project = Project.Create("Project", null, org.Id);
        _db.Users.Add(owner);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        var ownerMembership = ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner);
        _db.ProjectMembers.Add(ownerMembership);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateProjectInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateProjectInviteRequest(
                project.Id, "new-project-owner@example.test", MemberRole.Owner, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        _db.ProjectMembers.Remove(ownerMembership);
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Admin));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var registered = await new RegisterHandler(
            Factory(), new BcryptPasswordHasher(), _inviteOnly, authorization: _auth).HandleAsync(
                new RegisterCommand(new RegisterRequest(
                    "new-project-owner", "new-project-owner@example.test", "password1", created.Value!.Token)),
                TestContext.Current.CancellationToken);

        Assert.False(registered.Success);
        Assert.False(await _db.Users.AnyAsync(
            item => item.Login == "new-project-owner", TestContext.Current.CancellationToken));
        Assert.False(await _db.ProjectMembers.IgnoreQueryFilters().AnyAsync(
            item => item.ProjectId == project.Id && item.Role == MemberRole.Owner
                && item.UserId != owner.Id,
            TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.ProjectInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.ProjectId == project.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task Register_InviteOnly_WithoutToken_Fails()
    {
        var result = await new RegisterHandler(Factory(), new BcryptPasswordHasher(), _inviteOnly).HandleAsync(
            new RegisterCommand(new RegisterRequest("bob", "bob@test.com", "password1")), TestContext.Current.CancellationToken);
        Assert.False(result.Success);
        Assert.Equal("Invite required.", result.Error);
    }

    [Fact]
    public async Task Register_WithProjectInvite_CreatesOnlyProjectMembership()
    {
        var admin = await SeedAdminAsync();
        var org = Org.Create("Acme");
        var project = Project.Create("P", null, org.Id);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var orgInvite = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, "bob@test.com", MemberRole.Admin, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);
        Assert.True(orgInvite.Success, orgInvite.Error);

        var invited = await new CreateProjectInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateProjectInviteRequest(project.Id, "bob@test.com", MemberRole.Member, Human(admin.Id, true)), TestContext.Current.CancellationToken);
        Assert.True(invited.Success, invited.Error);
        Assert.Contains("invite?token=", invited.Value!.Url);

        var registered = await new RegisterHandler(Factory(), new BcryptPasswordHasher(), _inviteOnly).HandleAsync(
            new RegisterCommand(new RegisterRequest("bob", "bob@test.com", "password1", invited.Value.Token)), TestContext.Current.CancellationToken);
        Assert.True(registered.Success, registered.Error);

        Assert.True(await _db.ProjectMembers.IgnoreQueryFilters()
            .AnyAsync(m => m.ProjectId == project.Id && m.UserId == registered.Value!.UserId, TestContext.Current.CancellationToken));
        Assert.False(await _db.OrgMembers.IgnoreQueryFilters()
            .AnyAsync(m => m.OrgId == org.Id && m.UserId == registered.Value!.UserId, TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.OrgInvites.IgnoreQueryFilters()
            .SingleAsync(invite => invite.Id == orgInvite.Value!.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task CreateOrgOwnerInvite_RequiresOrgOwnerOrSystemAdmin()
    {
        var orgAdmin = User.Create("org-admin", "org-admin@example.test", "hash");
        var orgOwner = User.Create("org-owner", "org-owner@example.test", "hash");
        var invitedUser = User.Create("invited-org-owner", "invited-org-owner@example.test", "hash");
        var org = Org.Create("Org owner invite organization");
        _db.Users.AddRange(orgAdmin, orgOwner, invitedUser);
        _db.Orgs.Add(org);
        _db.OrgMembers.AddRange(
            OrgMember.Create(org.Id, orgAdmin.Id, MemberRole.Admin),
            OrgMember.Create(org.Id, orgOwner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new CreateOrgInviteHandler(Factory(), _mail, _auth, _open);
        var denied = await handler.HandleAsync(
            new CreateOrgInviteRequest(
                org.Id, invitedUser.Email, MemberRole.Owner, Human(orgAdmin.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.False(denied.Success);
        Assert.Equal("Only an Owner or system admin can grant Owner role.", denied.Error);
        Assert.Empty(await _db.OrgInvites.IgnoreQueryFilters()
            .Where(item => item.OrgId == org.Id)
            .ToListAsync(TestContext.Current.CancellationToken));

        var allowed = await handler.HandleAsync(
            new CreateOrgInviteRequest(
                org.Id, invitedUser.Email, MemberRole.Owner, Human(orgOwner.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.True(allowed.Success, allowed.Error);
        Assert.Equal(MemberRole.Owner, allowed.Value!.Role);
        Assert.Single(await _db.OrgInvites.IgnoreQueryFilters()
            .Where(item => item.OrgId == org.Id)
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AcceptOrgOwnerInvite_RejectsWhenInviterNoLongerHasOwnerAuthority()
    {
        var orgAdmin = User.Create("org-admin", "legacy-org-owner@invite.test", "hash");
        var invitedUser = User.Create("invited-org-owner", "invited-org-owner@invite.test", "hash");
        var org = Org.Create("Legacy org owner invite organization");
        var ownerMembership = OrgMember.Create(org.Id, orgAdmin.Id, MemberRole.Owner);
        _db.Users.AddRange(orgAdmin, invitedUser);
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(ownerMembership);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(
                org.Id, invitedUser.Email, MemberRole.Owner, Human(orgAdmin.Id, false)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        ownerMembership.ChangeRole(MemberRole.Admin);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var accepted = await new AcceptInviteHandler(Factory(), authorization: _auth).HandleAsync(
            new AcceptInviteRequest(created.Value!.Token, Human(invitedUser.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.False(accepted.Success);
        Assert.Equal(ErrorCodes.InviteInvalidOrExpired, accepted.ErrorCode);
        Assert.False(await _db.OrgMembers.IgnoreQueryFilters().AnyAsync(
            item => item.OrgId == org.Id && item.UserId == invitedUser.Id,
            TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.OrgInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.OrgId == org.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task AcceptOrgOwnerInvite_SucceedsWhenInviterIsStillOrgOwner()
    {
        var owner = User.Create("org-owner", "valid-org-owner@invite.test", "hash");
        var invitedUser = User.Create("invited-org-owner", "invited-org-owner@invite.test", "hash");
        var org = Org.Create("Valid org owner invite organization");
        _db.Users.AddRange(owner, invitedUser);
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(
                org.Id, invitedUser.Email, MemberRole.Owner, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var accepted = await new AcceptInviteHandler(Factory(), authorization: _auth).HandleAsync(
            new AcceptInviteRequest(created.Value!.Token, Human(invitedUser.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.True(accepted.Success, accepted.Error);
        var member = await _db.OrgMembers.IgnoreQueryFilters()
            .SingleAsync(item => item.OrgId == org.Id && item.UserId == invitedUser.Id,
                TestContext.Current.CancellationToken);
        Assert.Equal(MemberRole.Owner, member.Role);
    }

    [Fact]
    public async Task CreateProjectOwnerInvite_RequiresProjectOwnerOrSystemAdmin()
    {
        var projectAdmin = User.Create("project-admin", "project-admin@example.test", "hash");
        var projectOwner = User.Create("project-owner", "project-owner@example.test", "hash");
        var invitedUser = User.Create("invited-owner", "invited-owner@example.test", "hash");
        var org = Org.Create("Project owner invite organization");
        var project = Project.Create("Project", null, org.Id);
        _db.Users.AddRange(projectAdmin, projectOwner, invitedUser);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(project.Id, projectAdmin.Id, MemberRole.Admin),
            ProjectMember.Create(project.Id, projectOwner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var handler = new CreateProjectInviteHandler(Factory(), _mail, _auth, _open);
        var denied = await handler.HandleAsync(
            new CreateProjectInviteRequest(
                project.Id, invitedUser.Email, MemberRole.Owner, Human(projectAdmin.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.False(denied.Success);
        Assert.Equal("Only an Owner or system admin can grant Owner role.", denied.Error);
        Assert.Empty(await _db.ProjectInvites.IgnoreQueryFilters()
            .Where(item => item.ProjectId == project.Id)
            .ToListAsync(TestContext.Current.CancellationToken));

        var allowed = await handler.HandleAsync(
            new CreateProjectInviteRequest(
                project.Id, invitedUser.Email, MemberRole.Owner, Human(projectOwner.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.True(allowed.Success, allowed.Error);
        Assert.Equal(MemberRole.Owner, allowed.Value!.Role);
        Assert.Single(await _db.ProjectInvites.IgnoreQueryFilters()
            .Where(item => item.ProjectId == project.Id)
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AcceptProjectOwnerInvite_RejectsWhenInviterNoLongerHasOwnerAuthority()
    {
        var projectAdmin = User.Create("project-admin", "project-admin@legacy-invite.test", "hash");
        var invitedUser = User.Create("invited-owner", "invited-owner@legacy-invite.test", "hash");
        var org = Org.Create("Legacy owner invite organization");
        var project = Project.Create("Project", null, org.Id);
        const string token = "legacy-owner-invite-token";
        _db.Users.AddRange(projectAdmin, invitedUser);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, projectAdmin.Id, MemberRole.Admin));
        _db.ProjectInvites.Add(ProjectInvite.Create(
            project.Id,
            invitedUser.Email,
            MemberRole.Owner,
            projectAdmin.Id,
            OpaqueToken.Hash(token)));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var accepted = await new AcceptInviteHandler(Factory(), authorization: _auth).HandleAsync(
            new AcceptInviteRequest(token, Human(invitedUser.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.False(accepted.Success);
        Assert.Equal(ErrorCodes.InviteInvalidOrExpired, accepted.ErrorCode);
        Assert.False(await _db.ProjectMembers.IgnoreQueryFilters().AnyAsync(
            item => item.ProjectId == project.Id && item.UserId == invitedUser.Id,
            TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.ProjectInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.ProjectId == project.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task AcceptProjectOwnerInvite_SucceedsWhenInviterIsStillProjectOwner()
    {
        var owner = User.Create("project-owner", "project-owner@valid-invite.test", "hash");
        var invitedUser = User.Create("invited-owner", "invited-owner@valid-invite.test", "hash");
        var org = Org.Create("Valid owner invite organization");
        var project = Project.Create("Project", null, org.Id);
        _db.Users.AddRange(owner, invitedUser);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateProjectInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateProjectInviteRequest(
                project.Id, invitedUser.Email, MemberRole.Owner, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var accepted = await new AcceptInviteHandler(Factory(), authorization: _auth).HandleAsync(
            new AcceptInviteRequest(created.Value!.Token, Human(invitedUser.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.True(accepted.Success, accepted.Error);
        var member = await _db.ProjectMembers.IgnoreQueryFilters()
            .SingleAsync(item => item.ProjectId == project.Id && item.UserId == invitedUser.Id,
                TestContext.Current.CancellationToken);
        Assert.Equal(MemberRole.Owner, member.Role);
    }

    [Fact]
    public async Task Register_InviteAcceptance_EnforcesReservedMemberCapacity()
    {
        var owner = User.Create("capacity-owner", "capacity-owner@example.test", "hash");
        var org = Org.Create("Registration capacity organization");
        _db.Users.Add(owner);
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var inviteHandler = new CreateOrgInviteHandler(Factory(), _mail, _auth, _open);
        var existingReservation = await inviteHandler.HandleAsync(
            new CreateOrgInviteRequest(
                org.Id, "existing-reservation@example.test", MemberRole.Member, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);
        var registrationInvite = await inviteHandler.HandleAsync(
            new CreateOrgInviteRequest(
                org.Id, "new-registrant@example.test", MemberRole.Member, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);
        Assert.True(existingReservation.Success, existingReservation.Error);
        Assert.True(registrationInvite.Success, registrationInvite.Error);

        var registered = await new RegisterHandler(
            Factory(),
            new BcryptPasswordHasher(),
            _open,
            auditWriter: new EfAuditWriter(),
            entitlements: new MemberLimitEvaluator(1)).HandleAsync(
                new RegisterCommand(new RegisterRequest(
                    "new-registrant", "new-registrant@example.test", "a-strong-password",
                    registrationInvite.Value!.Token)),
                TestContext.Current.CancellationToken);

        Assert.False(registered.Success);
        Assert.Equal("entitlement_limit_exceeded", registered.ErrorCode);
        Assert.Equal(ErrorKind.Conflict, registered.Kind);
        Assert.False(await _db.Users.IgnoreQueryFilters().AnyAsync(
            user => user.Email == "new-registrant@example.test",
            TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.OrgInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == registrationInvite.Value.Id,
                TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task Register_InviteEmailMismatch_Fails()
    {
        var admin = await SeedAdminAsync();
        var org = Org.Create("Acme");
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var invited = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, "bob@test.com", MemberRole.Member, Human(admin.Id, true)), TestContext.Current.CancellationToken);
        Assert.True(invited.Success, invited.Error);

        var registered = await new RegisterHandler(Factory(), new BcryptPasswordHasher(), _open).HandleAsync(
            new RegisterCommand(new RegisterRequest("bob", "other@test.com", "password1", invited.Value!.Token)), TestContext.Current.CancellationToken);
        Assert.False(registered.Success);
        Assert.Equal("Email does not match invite.", registered.Error);
        Assert.Equal(ErrorCodes.InviteEmailMismatch, registered.ErrorCode);
        Assert.Equal(ErrorKind.Forbidden, registered.Kind);
    }

    [Fact]
    public async Task ForgotPassword_DoesNotEnumerate_AndResetWorks()
    {
        var admin = await SeedAdminAsync();
        var unknown = await new ForgotPasswordHandler(Factory(), _mail, _open).HandleAsync(
            new ForgotPasswordRequest("nobody@test.com"), TestContext.Current.CancellationToken);
        Assert.True(unknown.Success);
        Assert.Empty(_mail.Sent);

        var forgot = await new ForgotPasswordHandler(Factory(), _mail, _open).HandleAsync(
            new ForgotPasswordRequest(admin.Email), TestContext.Current.CancellationToken);
        Assert.True(forgot.Success);
        Assert.Single(_mail.Sent);
        var body = _mail.Sent[0].Body;
        var token = body.Split("token=", 2)[1].Split('\n', 2)[0].Trim();

        var reset = await new ResetPasswordHandler(Factory(), new BcryptPasswordHasher()).HandleAsync(
            new ResetPasswordRequest(token, "newpass12"), TestContext.Current.CancellationToken);
        Assert.True(reset.Success, reset.Error);

        var login = await new LoginHandler(Factory(), new BcryptPasswordHasher(), new JwtTokenIssuer()).HandleAsync(
            new LoginCommand(new LoginRequest("admin", "newpass12")), TestContext.Current.CancellationToken);
        Assert.True(login.Success, login.Error);
    }

    [Fact]
    public async Task ChangePassword_RequiresCurrent()
    {
        var hash = Infrastructure.Security.PasswordHasher.Hash("oldpass12");
        var user = User.Create("alice", "alice@test.com", hash);
        _db.Users.Add(user);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var bad = await new ChangePasswordHandler(Factory(), new BcryptPasswordHasher()).HandleAsync(
            new ChangePasswordRequest(user.Id, "wrong", "newpass12"), TestContext.Current.CancellationToken);
        Assert.False(bad.Success);

        var ok = await new ChangePasswordHandler(Factory(), new BcryptPasswordHasher()).HandleAsync(
            new ChangePasswordRequest(user.Id, "oldpass12", "newpass12"), TestContext.Current.CancellationToken);
        Assert.True(ok.Success, ok.Error);
    }

    [Fact]
    public async Task AcceptInvite_LoggedInUser()
    {
        var admin = await SeedAdminAsync();
        var bob = User.Create("bob", "bob@test.com", "hash");
        _db.Users.Add(bob);
        var org = Org.Create("Acme");
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var invited = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, "bob@test.com", MemberRole.Admin, Human(admin.Id, true)), TestContext.Current.CancellationToken);
        Assert.True(invited.Success, invited.Error);

        var accepted = await new AcceptInviteHandler(Factory(), authorization: _auth).HandleAsync(
            new AcceptInviteRequest(invited.Value!.Token, Human(bob.Id, false)), TestContext.Current.CancellationToken);
        Assert.True(accepted.Success, accepted.Error);
        var member = await _db.OrgMembers.IgnoreQueryFilters()
            .SingleAsync(m => m.OrgId == org.Id && m.UserId == bob.Id, TestContext.Current.CancellationToken);
        Assert.Equal(MemberRole.Admin, member.Role);
    }

    [Fact]
    public async Task CreateOrgInvite_ReservesConfiguredMemberCapacity()
    {
        var admin = await SeedAdminAsync();
        var org = Org.Create("Seat limited org");
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var evaluator = new MemberLimitEvaluator(2);
        var handler = new CreateOrgInviteHandler(
            Factory(), _mail, _auth, _open, entitlements: evaluator);

        var first = await handler.HandleAsync(
            new CreateOrgInviteRequest(org.Id, "first@test.com", MemberRole.Member, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        var second = await handler.HandleAsync(
            new CreateOrgInviteRequest(org.Id, "second@test.com", MemberRole.Member, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);

        Assert.False(second.Success);
        Assert.Equal("entitlement_limit_exceeded", second.ErrorCode);
        Assert.Equal(2L, evaluator.LastRequirement?.CurrentUsage);
        Assert.Equal(1, await _db.OrgInvites.IgnoreQueryFilters()
            .CountAsync(invite => invite.OrgId == org.Id && invite.Status == InviteStatus.Pending,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateOrgInvite_CountsProjectMembershipAndDeduplicatesWorkspaceSeats()
    {
        var owner = User.Create("seat-owner", "seat-owner@workspace.test", "hash");
        var org = Org.Create("Shared seat organization");
        var project = Project.Create("Shared seat project", null, org.Id);
        _db.Users.Add(owner);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var evaluator = new MemberLimitEvaluator(2);
        var created = await new CreateOrgInviteHandler(
            Factory(), _mail, _auth, _open, entitlements: evaluator).HandleAsync(
                new CreateOrgInviteRequest(org.Id, "new-seat@workspace.test", MemberRole.Member, Human(owner.Id, false)),
                TestContext.Current.CancellationToken);

        Assert.True(created.Success, created.Error);
        Assert.Equal(1L, evaluator.LastRequirement?.CurrentUsage);
    }

    [Fact]
    public async Task CreateOrgInvite_DoesNotCountMembershipInSoftDeletedProjectAsActiveSeat()
    {
        var owner = User.Create("active-seat-owner", "active-owner@workspace.test", "hash");
        var trashedOnlyMember = User.Create("trashed-only-member", "trashed-member@workspace.test", "hash");
        var org = Org.Create("Trash seat organization");
        var activeProject = Project.Create("Active project", null, org.Id);
        var deletedProject = Project.Create("Deleted project", null, org.Id);
        deletedProject.SoftDelete(DateTime.UtcNow);
        _db.Users.AddRange(owner, trashedOnlyMember);
        _db.Orgs.Add(org);
        _db.Projects.AddRange(activeProject, deletedProject);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(activeProject.Id, owner.Id, MemberRole.Owner),
            ProjectMember.Create(deletedProject.Id, trashedOnlyMember.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var evaluator = new MemberLimitEvaluator(2);
        var created = await new CreateOrgInviteHandler(
            Factory(), _mail, _auth, _open, entitlements: evaluator).HandleAsync(
                new CreateOrgInviteRequest(
                    org.Id, trashedOnlyMember.Email, MemberRole.Member, Human(owner.Id, false)),
                TestContext.Current.CancellationToken);

        Assert.True(created.Success, created.Error);
        Assert.Equal(1L, evaluator.LastRequirement?.CurrentUsage);
        Assert.Equal(1, await _db.OrgInvites.IgnoreQueryFilters()
            .CountAsync(invite => invite.OrgId == org.Id && invite.Status == InviteStatus.Pending,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateProjectInvite_ReservesSharedWorkspaceSeat()
    {
        var owner = User.Create("project-seat-owner", "project-seat-owner@workspace.test", "hash");
        var org = Org.Create("Project invite capacity organization");
        var project = Project.Create("Project", null, org.Id);
        _db.Users.Add(owner);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var evaluator = new MemberLimitEvaluator(1);
        var created = await new CreateProjectInviteHandler(
            Factory(), _mail, _auth, _open, entitlements: evaluator).HandleAsync(
                new CreateProjectInviteRequest(project.Id, "another-seat@workspace.test", MemberRole.Member, Human(owner.Id, false)),
                TestContext.Current.CancellationToken);

        Assert.False(created.Success);
        Assert.Equal("entitlement_limit_exceeded", created.ErrorCode);
        Assert.Equal(1L, evaluator.LastRequirement?.CurrentUsage);
        Assert.Empty(await _db.ProjectInvites.IgnoreQueryFilters()
            .Where(invite => invite.ProjectId == project.Id && invite.Status == InviteStatus.Pending)
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task CreateProjectInvite_CountsMembersFromSiblingProjectsOutsideCallerProjectScope()
    {
        var owner = User.Create("sibling-project-owner", "sibling-owner@workspace.test", "hash");
        var siblingMember = User.Create("sibling-project-member", "sibling-member@workspace.test", "hash");
        var org = Org.Create("Sibling project capacity organization");
        var project = Project.Create("Invite target", null, org.Id);
        var siblingProject = Project.Create("Existing member project", null, org.Id);
        _db.Users.AddRange(owner, siblingMember);
        _db.Orgs.Add(org);
        _db.Projects.AddRange(project, siblingProject);
        _db.ProjectMembers.AddRange(
            ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner),
            ProjectMember.Create(siblingProject.Id, siblingMember.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var tenant = new TenantContext();
        tenant.Assign(project.Id, org.Id, unscoped: false);
        // Override HandlerSqlite.Open's default unscoped test scope so the mutation
        // context sees only this project; the capacity helper must explicitly widen
        // its own read context to count the sibling project's membership.
        using var projectScope = TenantScope.EnterProjectScope(project.Id);
        var evaluator = new MemberLimitEvaluator(2);
        var created = await new CreateProjectInviteHandler(
            HandlerSqlite.Factory(_connection, tenant), _mail, _auth, _open, entitlements: evaluator).HandleAsync(
                new CreateProjectInviteRequest(project.Id, "third-seat@workspace.test", MemberRole.Member, Human(owner.Id, false)),
                TestContext.Current.CancellationToken);

        Assert.False(created.Success);
        Assert.Equal("entitlement_limit_exceeded", created.ErrorCode);
        Assert.Equal(2L, evaluator.LastRequirement?.CurrentUsage);
        Assert.Empty(await _db.ProjectInvites.IgnoreQueryFilters()
            .Where(invite => invite.ProjectId == project.Id && invite.Status == InviteStatus.Pending)
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AddProjectMember_CannotBypassSharedWorkspaceSeatLimit()
    {
        var owner = User.Create("direct-seat-owner", "direct-seat-owner@workspace.test", "hash");
        var member = User.Create("direct-seat-member", "direct-seat-member@workspace.test", "hash");
        var org = Org.Create("Direct project member capacity organization");
        var project = Project.Create("Project", null, org.Id);
        _db.Users.AddRange(owner, member);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var evaluator = new MemberLimitEvaluator(1);
        var result = await new AddProjectMemberHandler(
            Factory(), _auth, entitlements: evaluator).HandleAsync(
                new AddProjectMemberCommand(
                    new AddProjectMemberRequest(project.Id, member.Id, MemberRole.Member),
                    Human(owner.Id, false)),
                TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("entitlement_limit_exceeded", result.ErrorCode);
        Assert.Equal(1L, evaluator.LastRequirement?.CurrentUsage);
        Assert.False(await _db.ProjectMembers.IgnoreQueryFilters()
            .AnyAsync(item => item.ProjectId == project.Id && item.UserId == member.Id,
                TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AcceptOrgInvite_RechecksMemberCapacityAndLeavesInvitePendingWhenFull()
    {
        var admin = await SeedAdminAsync();
        var invitedUser = User.Create("member", "member@seat-limited.test", "hash");
        var org = Org.Create("Full org");
        _db.Users.Add(invitedUser);
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, invitedUser.Email, MemberRole.Member, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var accepted = await new AcceptInviteHandler(
            Factory(), entitlements: new MemberLimitEvaluator(1), authorization: _auth).HandleAsync(
                new AcceptInviteRequest(created.Value!.Token, Human(invitedUser.Id, false)),
                TestContext.Current.CancellationToken);

        Assert.False(accepted.Success);
        Assert.Equal("entitlement_limit_exceeded", accepted.ErrorCode);
        Assert.False(await _db.OrgMembers.IgnoreQueryFilters().AnyAsync(
            member => member.OrgId == org.Id && member.UserId == invitedUser.Id,
            TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.OrgInvites.IgnoreQueryFilters()
            .SingleAsync(invite => invite.Id == created.Value.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task AcceptProjectInvite_CannotBypassOrganizationMemberCapacity()
    {
        var admin = await SeedAdminAsync();
        var invitedUser = User.Create("project-member", "project-member@seat-limited.test", "hash");
        var org = Org.Create("Project invite full org");
        var project = Project.Create("Project", null, org.Id);
        _db.Users.Add(invitedUser);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateProjectInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateProjectInviteRequest(project.Id, invitedUser.Email, MemberRole.Member, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var accepted = await new AcceptInviteHandler(
            Factory(), entitlements: new MemberLimitEvaluator(1), authorization: _auth).HandleAsync(
                new AcceptInviteRequest(created.Value!.Token, Human(invitedUser.Id, false)),
                TestContext.Current.CancellationToken);

        Assert.False(accepted.Success);
        Assert.Equal("entitlement_limit_exceeded", accepted.ErrorCode);
        Assert.False(await _db.OrgMembers.IgnoreQueryFilters().AnyAsync(
            member => member.OrgId == org.Id && member.UserId == invitedUser.Id,
            TestContext.Current.CancellationToken));
        Assert.False(await _db.ProjectMembers.IgnoreQueryFilters().AnyAsync(
            member => member.ProjectId == project.Id && member.UserId == invitedUser.Id,
            TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.ProjectInvites.IgnoreQueryFilters()
            .SingleAsync(invite => invite.Id == created.Value.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task AcceptProjectInvite_IsRejectedWhenProjectHasEnteredTrash()
    {
        var owner = await SeedAdminAsync();
        var inviteSuffix = Guid.NewGuid().ToString("N");
        var invited = User.Create("trashed-project-invitee-" + inviteSuffix, "trashed-invitee-" + inviteSuffix + "@test.com", "hash");
        var org = Org.Create("Trashed invitation organization");
        var project = Project.Create("Deleted before redemption", null, org.Id);
        var inviteToken = "project-invite-for-deleted-project-" + inviteSuffix;
        var invite = ProjectInvite.Create(
            project.Id,
            invited.Email,
            MemberRole.Member,
            owner.Id,
            OpaqueToken.Hash(inviteToken));
        _db.AddRange(invited, org, project, invite);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
        project.SoftDelete(DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var accepted = await new AcceptInviteHandler(Factory(), authorization: _auth).HandleAsync(
            new AcceptInviteRequest(inviteToken, Human(invited.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.False(accepted.Success);
        Assert.Equal(ErrorCodes.InviteInvalidOrExpired, accepted.ErrorCode);
        Assert.Equal(ErrorKind.Validation, accepted.Kind);
        Assert.False(await _db.ProjectMembers.IgnoreQueryFilters()
            .AnyAsync(member => member.ProjectId == project.Id && member.UserId == invited.Id,
                TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.ProjectInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == invite.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task AcceptProjectInvite_DoesNotConsumeMatchingOrgInvite()
    {
        var admin = await SeedAdminAsync();
        var invitedUser = User.Create("dual-invite", "dual-invite@seat-limited.test", "hash");
        var org = Org.Create("Dual invite org");
        var project = Project.Create("Project", null, org.Id);
        _db.Users.Add(invitedUser);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var orgInvite = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, invitedUser.Email, MemberRole.Member, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);
        Assert.True(orgInvite.Success, orgInvite.Error);

        var projectInvite = await new CreateProjectInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateProjectInviteRequest(project.Id, invitedUser.Email, MemberRole.Member, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);
        Assert.True(projectInvite.Success, projectInvite.Error);

        var accepted = await new AcceptInviteHandler(
            Factory(), entitlements: new MemberLimitEvaluator(2), authorization: _auth).HandleAsync(
                new AcceptInviteRequest(projectInvite.Value!.Token, Human(invitedUser.Id, false)),
                TestContext.Current.CancellationToken);

        Assert.True(accepted.Success, accepted.Error);
        Assert.False(await _db.OrgMembers.IgnoreQueryFilters().AnyAsync(
            member => member.OrgId == org.Id && member.UserId == invitedUser.Id,
            TestContext.Current.CancellationToken));
        Assert.True(await _db.ProjectMembers.IgnoreQueryFilters().AnyAsync(
            member => member.ProjectId == project.Id && member.UserId == invitedUser.Id,
            TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.OrgInvites.IgnoreQueryFilters()
            .SingleAsync(invite => invite.Id == orgInvite.Value!.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task SuspendedOrganizationInvite_CannotBePreviewedOrAccepted()
    {
        var admin = await SeedAdminAsync();
        var org = Org.Create("Suspended invite target");
        var owner = User.Create("invited-owner", "owner@suspended.example", "hash");
        _db.Orgs.Add(org);
        _db.Users.Add(owner);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, owner.Email, MemberRole.Owner, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        org.ChangeLifecycleStatus(OrganizationLifecycleStatus.Suspended, DateTime.UtcNow);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var preview = await new GetInviteHandler(Factory()).HandleAsync(
            created.Value!.Token, TestContext.Current.CancellationToken);
        Assert.False(preview.Success);

        var accepted = await new AcceptInviteHandler(Factory(), authorization: _auth).HandleAsync(
            new AcceptInviteRequest(created.Value.Token, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);
        Assert.False(accepted.Success);
        Assert.False(await _db.OrgMembers.IgnoreQueryFilters().AnyAsync(
            item => item.OrgId == org.Id && item.UserId == owner.Id,
            TestContext.Current.CancellationToken));
        Assert.Equal(InviteStatus.Pending, (await _db.OrgInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == created.Value.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task RevokeOrgInvite_ReleasesPendingMemberReservation()
    {
        var owner = User.Create("owner-revoke", "owner-revoke@example.test", "hash");
        var org = Org.Create("Revoke invite organization");
        _db.Users.Add(owner);
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(
                org.Id, "reserved-seat@example.test", MemberRole.Member, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var revoked = await new RevokeOrgInviteHandler(Factory(), _auth).HandleAsync(
            new RevokeInviteRequest(created.Value!.Id, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.True(revoked.Success, revoked.Error);
        Assert.Equal(InviteStatus.Revoked, (await _db.OrgInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == created.Value.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task RevokeProjectInvite_SerializesWithMembershipAcceptance()
    {
        var owner = User.Create("project-invite-owner", "project-invite-owner@example.test", "hash");
        var org = Org.Create("Project invite revoke organization");
        var project = Project.Create("Project", null, org.Id);
        _db.Users.Add(owner);
        _db.Orgs.Add(org);
        _db.Projects.Add(project);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, owner.Id, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(project.Id, owner.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var created = await new CreateProjectInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateProjectInviteRequest(
                project.Id, "project-reserved@example.test", MemberRole.Member, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);
        Assert.True(created.Success, created.Error);

        var revoked = await new RevokeProjectInviteHandler(Factory(), _auth).HandleAsync(
            new RevokeInviteRequest(created.Value!.Id, Human(owner.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.True(revoked.Success, revoked.Error);
        Assert.Equal(InviteStatus.Revoked, (await _db.ProjectInvites.IgnoreQueryFilters()
            .SingleAsync(item => item.Id == created.Value.Id, TestContext.Current.CancellationToken)).Status);
    }

    [Fact]
    public async Task AcceptInvite_EmailMismatch_ReturnsStableErrorCode()
    {
        var admin = await SeedAdminAsync();
        var bob = User.Create("bob", "bob-other@test.com", "hash");
        _db.Users.Add(bob);
        var org = Org.Create("Acme");
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var invited = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, "bob@test.com", MemberRole.Admin, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);
        Assert.True(invited.Success, invited.Error);

        var accepted = await new AcceptInviteHandler(Factory(), authorization: _auth).HandleAsync(
            new AcceptInviteRequest(invited.Value!.Token, Human(bob.Id, false)),
            TestContext.Current.CancellationToken);

        Assert.False(accepted.Success);
        Assert.Equal(ErrorCodes.InviteEmailMismatch, accepted.ErrorCode);
        Assert.Equal(ErrorKind.Forbidden, accepted.Kind);
    }

    [Fact]
    public async Task AcceptInvite_AlreadyAccepted_ReturnsStableExpiredCode()
    {
        var admin = await SeedAdminAsync();
        var bob = User.Create("bob", "bob@test.com", "hash");
        _db.Users.Add(bob);
        var org = Org.Create("Acme");
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var invited = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, "bob@test.com", MemberRole.Admin, Human(admin.Id, true)),
            TestContext.Current.CancellationToken);
        Assert.True(invited.Success, invited.Error);

        var handler = new AcceptInviteHandler(Factory(), authorization: _auth);
        var request = new AcceptInviteRequest(invited.Value!.Token, Human(bob.Id, false));
        var first = await handler.HandleAsync(request, TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        var second = await handler.HandleAsync(request, TestContext.Current.CancellationToken);
        Assert.False(second.Success);
        Assert.Equal(ErrorCodes.InviteInvalidOrExpired, second.ErrorCode);
    }

    [Fact]
    public async Task DuplicatePendingInvite_Fails()
    {
        var admin = await SeedAdminAsync();
        var org = Org.Create("Acme");
        _db.Orgs.Add(org);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, admin.Id, MemberRole.Owner));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var first = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, "bob@test.com", MemberRole.Member, Human(admin.Id, true)), TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);
        var second = await new CreateOrgInviteHandler(Factory(), _mail, _auth, _open).HandleAsync(
            new CreateOrgInviteRequest(org.Id, "bob@test.com", MemberRole.Member, Human(admin.Id, true)), TestContext.Current.CancellationToken);
        Assert.False(second.Success);
        Assert.Equal("Invite already pending.", second.Error);
    }

    private sealed class MemberLimitEvaluator(long limit) : IEntitlementEvaluator
    {
        public EntitlementRequirement? LastRequirement { get; private set; }

        public Task<Result<EntitlementDecision>> EvaluateAsync(
            Guid orgId,
            EntitlementRequirement requirement,
            CancellationToken ct = default)
        {
            LastRequirement = requirement;
            var allowed = requirement.CurrentUsage <= limit
                && requirement.RequestedUnits <= limit - requirement.CurrentUsage;
            return Task.FromResult(Result.Ok(new EntitlementDecision(
                allowed,
                allowed ? null : "limit_exceeded",
                requirement.CurrentUsage,
                limit)));
        }
    }

}
