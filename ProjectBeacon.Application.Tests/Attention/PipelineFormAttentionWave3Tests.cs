namespace ProjectBeacon.Application.Tests.Attention;

using Application.Attention;
using Application.Authorization;
using Application.Common;
using Application.Devices;
using Application.Persistence;
using System.Text.Json;
using Domain.Common;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using ProjectBeacon.Application.Tests;

/// <summary>
/// Family 2 of the customer attention feed (notifications contract 2026-12-16 §10.1): a
/// pipeline session waiting for a human form answer stages a pointer for exactly the
/// form-pinned workstation responder, the feed hides it once the form is answered or the
/// responder loses the binding, and the unread count mirrors the list. The staging unit of
/// work itself is exercised through the stager because the workstation progress lane owns the
/// transaction; the transition guard is pinned by driving the progress handler end to end.
/// </summary>
public sealed class PipelineFormAttentionWave3Tests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;
    private readonly Guid _orgId;
    private readonly Guid _projectId;
    private readonly Guid _ownerId;
    private readonly Guid _memberId;
    private readonly Guid _deviceId;
    private readonly Guid _sessionId;

    public PipelineFormAttentionWave3Tests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();

        var org = Org.Create("Family Two Org");
        _db.Orgs.Add(org);
        _db.SaveChanges();
        _orgId = org.Id;

        var project = Project.Create("Family Two Project", "Original description", org.Id);
        _db.Projects.Add(project);
        _db.SaveChanges();
        _projectId = project.Id;

        _ownerId = SeedUser("family-two-owner");
        _memberId = SeedUser("family-two-member");
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, _ownerId, MemberRole.Owner));
        _db.ProjectMembers.Add(ProjectMember.Create(_projectId, _memberId, MemberRole.Member));

        var device = DaemonDevice.Create("family-two-device", _memberId, "fp", "th", "tp");
        _db.DaemonDevices.Add(device);
        _db.SaveChanges();
        _deviceId = device.Id;

        _db.ProjectRuntimes.Add(ProjectRuntime.Create(_projectId, _deviceId, "C:\\roots\\family-two"));

        var task = TaskItem.Create("Family two task", _projectId);
        _db.Tasks.Add(task);
        _db.SaveChanges();
        var session = PipelineSession.Create(
            task.Id, _projectId, PipelineRole.Actor, "Family two prompt");
        session.Launch();
        _db.PipelineSessions.Add(session);
        _db.SaveChanges();
        _sessionId = session.Id;
    }

    public void Dispose()
    {
        _unscoped.Dispose();
        _db.Dispose();
        _connection.Dispose();
    }

    [Fact]
    public async Task Stage_WaitingForm_StagesPointerToFormDeviceOwner()
    {
        var activity = WaitingActivity(forms: 1);
        await CustomerAttentionStager.StagePipelineFormAwaitingAnswerAsync(
            _db, Session(), activity, _orgId, DateTime.UtcNow, TestContext.Current.CancellationToken);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var pointer = Assert.Single(await _db.CustomerAttentionItems
            .ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(AttentionSourceKind.PipelineSession, pointer.SourceKind);
        Assert.Equal(AttentionEventKind.PipelineFormAwaitingAnswer, pointer.EventKind);
        Assert.Equal(_sessionId, pointer.SourceId);
        Assert.Equal(1, pointer.SourceRevision);
        Assert.Equal(_memberId, pointer.RecipientUserId);
    }

    [Fact]
    public async Task ProgressReport_NewWaitingTransition_StagesPointerOnce_RePollDoesNotRestage()
    {
        var factory = HandlerSqlite.Factory(_connection);
        var task = await _db.Tasks.FirstAsync(TestContext.Current.CancellationToken);
        var reviewSession = PipelineSession.Create(
            task.Id, _projectId, PipelineRole.Review, "Guard prompt");
        reviewSession.Launch();
        _db.PipelineSessions.Add(reviewSession);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var device = await _db.DaemonDevices.AsNoTracking().SingleAsync(
            row => row.Id == _deviceId, TestContext.Current.CancellationToken);
        var command = WorkstationCommand.Create(
            device.Id, WorkstationCommandKind.RunPipelineSession,
            JsonSerializer.Serialize(new { sessionId = reviewSession.Id }), _projectId, _memberId);
        command.Claim(TimeSpan.FromMinutes(5), "daemon-instance");
        _db.WorkstationCommands.Add(command);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        const string progressJson =
            """{"externalSessionId":"ws-guard","forms":[{"id":"form-1","title":"Approve?"}]}""";
        var first = await new ReportCommandProgressHandler(factory).HandleAsync(
            new ReportCommandProgressCommand(new ReportCommandProgressRequest(
                command.Id, device.Id, 1, progressJson)),
            TestContext.Current.CancellationToken);
        Assert.True(first.Success, first.Error);

        var pointer = Assert.Single(await _db.CustomerAttentionItems.AsNoTracking()
            .Where(item => item.SourceId == reviewSession.Id)
            .ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, pointer.SourceRevision);
        Assert.Equal(_memberId, pointer.RecipientUserId);

        // A re-poll of the already waiting session must not stage a second pointer.
        var attempts = (await _db.WorkstationCommands.AsNoTracking().SingleAsync(
            row => row.Id == command.Id, TestContext.Current.CancellationToken)).Attempts;
        var rePoll = await new ReportCommandProgressHandler(factory).HandleAsync(
            new ReportCommandProgressCommand(new ReportCommandProgressRequest(
                command.Id, device.Id, attempts + 1, progressJson)),
            TestContext.Current.CancellationToken);
        Assert.True(rePoll.Success, rePoll.Error);

        Assert.Single(await _db.CustomerAttentionItems.AsNoTracking()
            .Where(item => item.SourceId == reviewSession.Id)
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Stage_FormCountShrinks_StagesNewRevisionInsteadOfColliding()
    {
        // A waiting cycle whose snapshot loses an unanswered form (the durable transcript only
        // preserves answered forms) must still stage: the revision is a per-session counter, not
        // the snapshot's form count.
        await CustomerAttentionStager.StagePipelineFormAwaitingAnswerAsync(
            _db, Session(), WaitingActivity(forms: 2), _orgId, DateTime.UtcNow,
            TestContext.Current.CancellationToken);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var shrunk = WaitingActivity(forms: 1);
        await CustomerAttentionStager.StagePipelineFormAwaitingAnswerAsync(
            _db, Session(), shrunk, _orgId, DateTime.UtcNow,
            TestContext.Current.CancellationToken);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var revisions = (await _db.CustomerAttentionItems.AsNoTracking()
            .Select(item => item.SourceRevision)
            .ToListAsync(TestContext.Current.CancellationToken)).OrderBy(rev => rev).ToArray();
        Assert.Equal([1, 2], revisions);
    }

    [Fact]
    public async Task Stage_SecondWaitingCycle_StagesNewRevision()
    {
        var first = WaitingActivity(forms: 1);
        await CustomerAttentionStager.StagePipelineFormAwaitingAnswerAsync(
            _db, Session(), first, _orgId, DateTime.UtcNow, TestContext.Current.CancellationToken);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The durable transcript preserves answered forms, so the next waiting cycle carries a
        // higher form count and is a new event row for the same recipient.
        var second = WaitingActivity(forms: 2);
        await CustomerAttentionStager.StagePipelineFormAwaitingAnswerAsync(
            _db, Session(), second, _orgId, DateTime.UtcNow, TestContext.Current.CancellationToken);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var pointers = await _db.CustomerAttentionItems
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, pointers.Count);
        Assert.Equal([1, 2], pointers.Select(pointer => pointer.SourceRevision).OrderBy(rev => rev).ToArray());
    }

    [Theory]
    [InlineData(true)]  // device revoked
    [InlineData(false)] // device not attached to this project's runtime
    public async Task Stage_InvalidResponder_StagesNothing(bool revoked)
    {
        if (revoked)
        {
            var device = await _db.DaemonDevices.SingleAsync(
                row => row.Id == _deviceId, TestContext.Current.CancellationToken);
            device.Revoke();
        }
        else
        {
            var runtime = await _db.ProjectRuntimes.SingleAsync(
                row => row.ProjectId == _projectId && row.DeviceId == _deviceId,
                TestContext.Current.CancellationToken);
            _db.ProjectRuntimes.Remove(runtime);
        }

        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        await CustomerAttentionStager.StagePipelineFormAwaitingAnswerAsync(
            _db, Session(), WaitingActivity(forms: 1), _orgId, DateTime.UtcNow,
            TestContext.Current.CancellationToken);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        Assert.Empty(await _db.CustomerAttentionItems
            .ToListAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task List_And_Count_MirrorTheResponderRule()
    {
        var factory = HandlerSqlite.Factory(_connection);
        await CustomerAttentionStager.StagePipelineFormAwaitingAnswerAsync(
            _db, Session(), WaitingActivity(forms: 1), _orgId, DateTime.UtcNow,
            TestContext.Current.CancellationToken);
        // The feed only discloses a waiting-form pointer while the session actually waits.
        Session().UpdateActivity(WaitingActivity(forms: 1).ToJson(), waitingForUser: true);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var ownerList = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_ownerId), _projectId, null, 50),
            TestContext.Current.CancellationToken);
        Assert.Empty(ownerList.Items);

        var ownerCount = await new GetCustomerAttentionUnreadCountHandler(factory).HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_ownerId), null),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, ownerCount);

        var memberList = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 50),
            TestContext.Current.CancellationToken);
        Assert.Single(memberList.Items);
        var memberCount = await new GetCustomerAttentionUnreadCountHandler(factory).HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_memberId), null),
            TestContext.Current.CancellationToken);
        Assert.Equal(1, memberCount);
    }

    [Fact]
    public async Task List_PipelinePointer_CarriesTheSessionTaskIdForNavigation()
    {
        var factory = HandlerSqlite.Factory(_connection);
        await CustomerAttentionStager.StagePipelineFormAwaitingAnswerAsync(
            _db, Session(), WaitingActivity(forms: 1), _orgId, DateTime.UtcNow,
            TestContext.Current.CancellationToken);
        Session().UpdateActivity(WaitingActivity(forms: 1).ToJson(), waitingForUser: true);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var task = await _db.Tasks.AsNoTracking().FirstAsync(
            TestContext.Current.CancellationToken);
        var list = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 50),
            TestContext.Current.CancellationToken);

        // The attention route links pipeline pointers into the task detail page, so the
        // list carries the session's task id (notifications contract §5 link rule).
        var item = Assert.Single(list.Items);
        Assert.Equal(task.Id, item.TaskId);
    }

    [Fact]
    public async Task List_HidesPointerOnceFormIsAnswered()
    {
        var factory = HandlerSqlite.Factory(_connection);
        await CustomerAttentionStager.StagePipelineFormAwaitingAnswerAsync(
            _db, Session(), WaitingActivity(forms: 1), _orgId, DateTime.UtcNow,
            TestContext.Current.CancellationToken);
        Session().UpdateActivity(WaitingActivity(forms: 1).ToJson(), waitingForUser: true);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var session = Session();
        session.UpdateActivity(AnsweredActivity(forms: 1).ToJson(), waitingForUser: false);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var list = await new ListCustomerAttentionItemsHandler(factory).HandleAsync(
            new ListCustomerAttentionItemsQuery(Actor(_memberId), _projectId, null, 50),
            TestContext.Current.CancellationToken);
        Assert.Empty(list.Items);
        Assert.NotNull((await _db.CustomerAttentionItems.AsNoTracking().SingleAsync(
            TestContext.Current.CancellationToken)).HiddenAt);

        var count = await new GetCustomerAttentionUnreadCountHandler(factory).HandleAsync(
            new GetCustomerAttentionUnreadCountQuery(Actor(_memberId), null),
            TestContext.Current.CancellationToken);
        Assert.Equal(0, count);
    }

    private PipelineSession Session() => _db.PipelineSessions.Single(row => row.Id == _sessionId);

    private PipelineActivityV1 WaitingActivity(int forms)
    {
        var list = new List<PipelineActivityFormV1>();
        for (var index = 0; index < forms; index++)
            list.Add(new PipelineActivityFormV1 { Id = $"form-{index + 1}", Title = "Approve?" });
        return new PipelineActivityV1
        {
            DeviceId = _deviceId.ToString("D"),
            ExternalSessionId = "ws-family-two",
            Forms = list,
        };
    }

    private PipelineActivityV1 AnsweredActivity(int forms)
    {
        var list = new List<PipelineActivityFormV1>();
        for (var index = 0; index < forms; index++)
        {
            list.Add(new PipelineActivityFormV1
            {
                Id = $"form-{index + 1}",
                Title = "Approve?",
                Answer = System.Text.Json.JsonDocument.Parse("{\"ok\":true}").RootElement.Clone(),
            });
        }

        return new PipelineActivityV1
        {
            DeviceId = _deviceId.ToString("D"),
            ExternalSessionId = "ws-family-two",
            Forms = list,
        };
    }

    private Guid SeedUser(string login)
    {
        var user = User.Create(login, $"{login}@beacon.local", "hash");
        _db.Users.Add(user);
        _db.SaveChanges();
        return user.Id;
    }

    private static ActorContext Actor(Guid userId) =>
        new(ActorType.Human, userId, false, null, null, null, null, ApiTokenCapability.None);
}