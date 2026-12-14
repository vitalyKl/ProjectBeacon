namespace ProjectBeacon.Application.Tests;

using Application.Context;
using Application.Common;
using Application.Authorization;
using Application.Devices;
using Application.Evals;
using Domain.Entities.Devices;
using Domain.Entities.Identity;
using Domain.Entities.Projects;
using Domain.Entities.Tasks;
using Domain.Enums;
using Infrastructure.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Text.Json.Nodes;

public sealed class EvalPairHandlerTests : IDisposable
{
    private readonly SqliteConnection _connection;
    private readonly BeaconDbContext _db;
    private readonly IDisposable _unscoped;

    public EvalPairHandlerTests()
    {
        (_connection, _db, _unscoped) = HandlerSqlite.Open();
    }

    public void Dispose()
    {
        _db.Dispose();
        _connection.Dispose();
        _unscoped.Dispose();
    }

    private BeaconDbFactory Factory() => HandlerSqlite.Factory(_connection);

    private EvalPairHandler CreateHandler() =>
        new(Factory(), new CompileBriefHandler(Factory()), new RecordEvalRunHandler(Factory()), new EnqueueCommandHandler(Factory()));

    private static ActorContext HumanActor(Guid userId, Guid projectId) => new(
        ActorType.Human,
        userId,
        IsAdmin: false,
        TokenId: null,
        DeviceId: null,
        ProjectId: projectId,
        OrgId: null,
        Capabilities: ApiTokenCapability.None);

    private async Task<(User User, Project Project, TaskItem Task, DaemonDevice Device)> SeedAsync()
    {
        using (TenantScope.EnterUnscoped())
        {
            var user = User.Create("dev", "dev@beacon.local", "hash");
            var org = Org.Create("Org");
            _db.Users.Add(user);
            _db.Orgs.Add(org);
            await _db.SaveChangesAsync();

            var project = Project.Create("BriefProject", null, org.Id);
            _db.Projects.Add(project);
            _db.ProjectMembers.Add(ProjectMember.Create(project.Id, user.Id, MemberRole.Owner));

            var task = TaskItem.Create("Eval task", project.Id);
            _db.Tasks.Add(task);

            var device = DaemonDevice.Create("eval", user.Id, "fp", "hash", "bcd_eval");
            _db.DaemonDevices.Add(device);

            await _db.SaveChangesAsync();
            return (user, project, task, device);
        }
    }

    private async Task MakeOnlineAsync(
        DaemonDevice device,
        Project project,
        User user,
        string workstationJson = "{}",
        string probeJson = "{}",
        ActorContext? actor = null)
    {
        var beat = await new HeartbeatDeviceHandler(Factory()).HandleAsync(
            new HeartbeatDeviceCommand(new HeartbeatDeviceRequest(device.Id, probeJson, workstationJson)));
        Assert.True(beat.Success, beat.Error);

        var attachActor = actor ?? TestActorFactory.MemberFor(project.Id, user.Id);
        var attach = await new AttachRuntimeHandler(Factory()).HandleAsync(
            new AttachRuntimeCommand(new AttachRuntimeRequest(project.Id, device.Id, user.Id, @"A:\work\eval", attachActor)));
        Assert.True(attach.Success, attach.Error);
    }

    [Fact]
    public async Task Pair_CreatesTwoRunsAndTwoCommands()
    {
        var (user, project, task, device) = await SeedAsync();
        await MakeOnlineAsync(device, project, user);

        var handler = CreateHandler();
        var result = await handler.HandleAsync(new EvalPairCommand(Pinned(project.Id, task.Id, device.Id, "Do the work"), HumanActor(user.Id, project.Id)), TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var value = result.Value!;
        Assert.Equal(32, value.PairId.Length);
        Assert.NotEqual(value.WithBriefRunId, value.WithoutBriefRunId);
        Assert.NotEqual(value.WithBriefCommandId, value.WithoutBriefCommandId);

        var list = await new ListEvalRunsHandler(Factory()).HandleAsync(new ListEvalRunsRequest(project.Id, task.Id), TestContext.Current.CancellationToken);
        Assert.True(list.Success, list.Error);
        Assert.Equal(2, list.Value!.Count);

        var withBriefRun = list.Value!.FirstOrDefault(r => r.Id == value.WithBriefRunId);
        Assert.NotNull(withBriefRun);
        Assert.Equal(EvalCondition.WithBrief.ToString(), withBriefRun!.Condition);
        Assert.Equal(value.PairId, withBriefRun.PairId);

        var withoutBriefRun = list.Value!.FirstOrDefault(r => r.Id == value.WithoutBriefRunId);
        Assert.NotNull(withoutBriefRun);
        Assert.Equal(EvalCondition.WithoutBrief.ToString(), withoutBriefRun!.Condition);
        Assert.Equal(value.PairId, withoutBriefRun.PairId);

        var withCmd = await new GetCommandHandler(Factory()).HandleAsync(
            new GetCommandCommand(new GetCommandRequest(value.WithBriefCommandId, user.Id)), TestContext.Current.CancellationToken);
        Assert.True(withCmd.Success, withCmd.Error);
        Assert.Equal(WorkstationCommandKind.RunEvalTurn, withCmd.Value!.Kind);

        var withPayload = JsonNode.Parse(withCmd.Value!.PayloadJson)!.AsObject();
        Assert.Equal(value.WithBriefRunId.ToString("D"), withPayload["evalRunId"]!.GetValue<string>());
        Assert.Equal("native", withPayload["runtime"]!.GetValue<string>());
        Assert.False(withPayload.ContainsKey("root"));
        Assert.Equal(@"A:\work\eval", withCmd.Value.LocalRoot);
        var withPrompt = withPayload["prompt"]!.GetValue<string>();
        Assert.Contains("BriefProject", withPrompt);
        Assert.Contains("Do the work", withPrompt);

        var withoutCmd = await new GetCommandHandler(Factory()).HandleAsync(
            new GetCommandCommand(new GetCommandRequest(value.WithoutBriefCommandId, user.Id)), TestContext.Current.CancellationToken);
        Assert.True(withoutCmd.Success, withoutCmd.Error);

        var withoutPayload = JsonNode.Parse(withoutCmd.Value!.PayloadJson)!.AsObject();
        Assert.Equal(value.WithoutBriefRunId.ToString("D"), withoutPayload["evalRunId"]!.GetValue<string>());
        var withoutPrompt = withoutPayload["prompt"]!.GetValue<string>();
        Assert.Equal("Do the work", withoutPrompt);
        Assert.DoesNotContain("BriefProject", withoutPrompt);

        Assert.Equal(withPayload["controls"]!.ToJsonString(), withoutPayload["controls"]!.ToJsonString());
        Assert.Equal(8192, withPayload["contextLimit"]!.GetValue<int>());
        Assert.Equal(8192, withoutPayload["contextLimit"]!.GetValue<int>());
        var controls = withPayload["controls"]!.AsObject();
        Assert.Equal(180, controls["timeoutSeconds"]!.GetValue<int>());
        Assert.Equal("provider/test", controls["model"]!.GetValue<string>());
        Assert.Equal("dotnet test", controls["checkCommand"]!.GetValue<string>());
        Assert.Equal(0.2, controls["temperature"]!.GetValue<double>());

        var stored = await _db.EvalRuns.SingleAsync(r => r.Id == value.WithBriefRunId, TestContext.Current.CancellationToken);
        Assert.Equal("provider/test", stored.Model);
        Assert.Equal("native", stored.Runtime);
        Assert.Equal(0.2, stored.Temperature);
        Assert.Equal("abc123", stored.RepoRevision);
        Assert.Equal("dotnet test", stored.CheckCommand);
    }

    [Theory]
    [InlineData("""{"agentRuntime":"opencode"}""")]
    [InlineData("""{"agentRuntime":"native","AgentRuntime":"native"}""")]
    public async Task Pair_InvalidWorkstationRuntime_IsRejectedBeforeCreatingRunsOrCommands(string workstationJson)
    {
        var (user, project, task, device) = await SeedAsync();
        await MakeOnlineAsync(device, project, user, workstationJson);

        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(
                Pinned(project.Id, task.Id, device.Id, "Do the work"),
                HumanActor(user.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("configured and active workstation runtimes", result.Error, StringComparison.OrdinalIgnoreCase);

        var runs = await new ListEvalRunsHandler(Factory()).HandleAsync(
            new ListEvalRunsRequest(project.Id, task.Id),
            TestContext.Current.CancellationToken);
        Assert.True(runs.Success, runs.Error);
        Assert.Empty(runs.Value!);
        Assert.Equal(0, await _db.WorkstationCommands.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pair_MafConfiguredButActiveNative_IsRejectedBeforeCreatingRunsOrCommands()
    {
        var (user, project, task, device) = await SeedAsync();
        await MakeOnlineAsync(
            device,
            project,
            user,
            """{"agentRuntime":"maf"}""",
            """{"agentRuntime":{"runtime":"native","available":true,"healthy":true}}""");

        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(
                Pinned(project.Id, task.Id, device.Id, "Do the work"),
                HumanActor(user.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Configured: 'maf'; active: 'native'", result.Error, StringComparison.Ordinal);

        var runs = await new ListEvalRunsHandler(Factory()).HandleAsync(
            new ListEvalRunsRequest(project.Id, task.Id),
            TestContext.Current.CancellationToken);
        Assert.True(runs.Success, runs.Error);
        Assert.Empty(runs.Value!);
        Assert.Equal(0, await _db.WorkstationCommands.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pair_MafConfiguredAndActiveButUnhealthy_IsRejectedBeforeCreatingRunsOrCommands()
    {
        var (user, project, task, device) = await SeedAsync();
        await MakeOnlineAsync(
            device,
            project,
            user,
            """{"agentRuntime":"maf"}""",
            """{"agentRuntime":{"runtime":"maf","available":false,"healthy":false,"error":"MAF runtime is not ready"}}""");

        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(
                Pinned(project.Id, task.Id, device.Id, "Do the work"),
                HumanActor(user.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Conflict, result.Kind);
        Assert.Contains("reports that it is unavailable or unhealthy", result.Error, StringComparison.Ordinal);

        var runs = await new ListEvalRunsHandler(Factory()).HandleAsync(
            new ListEvalRunsRequest(project.Id, task.Id),
            TestContext.Current.CancellationToken);
        Assert.True(runs.Success, runs.Error);
        Assert.Empty(runs.Value!);
        Assert.Equal(0, await _db.WorkstationCommands.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pair_MafWorkstationPinsBothRunsAndCommandsToMaf()
    {
        var (user, project, task, device) = await SeedAsync();
        await MakeOnlineAsync(
            device,
            project,
            user,
            """{"agentRuntime":"maf"}""",
            """{"agentRuntime":{"runtime":"maf","available":true,"healthy":true}}""");

        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(
                Pinned(project.Id, task.Id, device.Id, "Do the work"),
                HumanActor(user.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        var pair = result.Value!;
        var withCommand = await new GetCommandHandler(Factory()).HandleAsync(
            new GetCommandCommand(new GetCommandRequest(pair.WithBriefCommandId, user.Id)),
            TestContext.Current.CancellationToken);
        var withoutCommand = await new GetCommandHandler(Factory()).HandleAsync(
            new GetCommandCommand(new GetCommandRequest(pair.WithoutBriefCommandId, user.Id)),
            TestContext.Current.CancellationToken);

        Assert.True(withCommand.Success, withCommand.Error);
        Assert.True(withoutCommand.Success, withoutCommand.Error);
        Assert.Equal("maf", JsonNode.Parse(withCommand.Value!.PayloadJson)!["runtime"]!.GetValue<string>());
        Assert.Equal("maf", JsonNode.Parse(withoutCommand.Value!.PayloadJson)!["runtime"]!.GetValue<string>());

        var storedRuns = await _db.EvalRuns
            .Where(run => run.PairId == pair.PairId)
            .ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, storedRuns.Count);
        Assert.All(storedRuns, run => Assert.Equal("maf", run.Runtime));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task Pair_InvalidContextLimit_IsRejectedBeforeCreatingRunsOrCommands(int contextLimit)
    {
        var (user, project, task, device) = await SeedAsync();
        await MakeOnlineAsync(device, project, user);

        var request = Pinned(project.Id, task.Id, device.Id, "Do the work") with
        {
            ContextLimit = contextLimit
        };
        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(request, HumanActor(user.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Context limit must be a positive integer when supplied.", result.Error);

        var runs = await new ListEvalRunsHandler(Factory()).HandleAsync(
            new ListEvalRunsRequest(project.Id, task.Id),
            TestContext.Current.CancellationToken);
        Assert.True(runs.Success, runs.Error);
        Assert.Empty(runs.Value!);
        Assert.Equal(0, await _db.WorkstationCommands.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pair_MissingControls_Fails()
    {
        var (user, project, task, device) = await SeedAsync();
        await MakeOnlineAsync(device, project, user);

        var result = await CreateHandler().HandleAsync(new EvalPairCommand(new EvalPairRequest(
            project.Id, task.Id, device.Id, "Do the work"), HumanActor(user.Id, project.Id)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("Eval controls", result.Error);
    }

    private static EvalPairRequest Pinned(Guid projectId, Guid taskId, Guid deviceId, string prompt) =>
        new(projectId, taskId, deviceId, prompt,
            Model: "provider/test",
            Temperature: 0.2,
            ReasoningEffort: "low",
            ToolPermissions: "read",
            TimeoutSeconds: 180,
            RepoRevision: "abc123",
            CheckCommand: "dotnet test",
            ContextLimit: 8192);

    [Fact]
    public async Task Pair_OfflineDevice_Fails()
    {
        var (user, project, task, device) = await SeedAsync();

        var handler = CreateHandler();
        var result = await handler.HandleAsync(new EvalPairCommand(Pinned(project.Id, task.Id, device.Id, "Do the work"), HumanActor(user.Id, project.Id)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Device is not connected.", result.Error);

        var list = await new ListEvalRunsHandler(Factory()).HandleAsync(new ListEvalRunsRequest(project.Id), TestContext.Current.CancellationToken);
        Assert.True(list.Success);
        Assert.Empty(list.Value!);
    }

    [Fact]
    public async Task Pair_MissingTask_Fails()
    {
        var (user, project, _, device) = await SeedAsync();
        await MakeOnlineAsync(device, project, user);

        var handler = CreateHandler();
        var result = await handler.HandleAsync(new EvalPairCommand(Pinned(project.Id, Guid.NewGuid(), device.Id, "Do the work"), HumanActor(user.Id, project.Id)), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal("Task not found.", result.Error);
    }

    [Fact]
    public async Task Pair_OrganizationAdminWithoutDirectProjectMemberCanStartEvaluation()
    {
        var (_, project, task, _) = await SeedAsync();
        var org = await _db.Orgs.SingleAsync(TestContext.Current.CancellationToken);
        var orgAdmin = User.Create("org-admin", "org-admin@beacon.local", "hash");
        var device = DaemonDevice.Create("eval-org-admin", orgAdmin.Id, "fp-org-admin", "hash-org-admin", "bcd_eval_admin");
        _db.Users.Add(orgAdmin);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, orgAdmin.Id, MemberRole.Admin));
        _db.DaemonDevices.Add(device);
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var actor = HumanActor(orgAdmin.Id, project.Id);
        await MakeOnlineAsync(device, project, orgAdmin, actor: actor);

        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(Pinned(project.Id, task.Id, device.Id, "Run under inherited org admin"), actor),
            TestContext.Current.CancellationToken);

        Assert.True(result.Success, result.Error);
        Assert.Equal(2, await _db.EvalRuns.CountAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, await _db.WorkstationCommands.CountAsync(TestContext.Current.CancellationToken));
        Assert.False(await _db.ProjectMembers.AnyAsync(
            member => member.ProjectId == project.Id && member.UserId == orgAdmin.Id,
            TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pair_OrganizationMemberWithoutProjectMemberIsForbidden()
    {
        var (_, project, task, device) = await SeedAsync();
        var org = await _db.Orgs.SingleAsync(TestContext.Current.CancellationToken);
        var orgMember = User.Create("org-member", "org-member@beacon.local", "hash");
        _db.Users.Add(orgMember);
        _db.OrgMembers.Add(OrgMember.Create(org.Id, orgMember.Id, MemberRole.Member));
        await _db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(
                Pinned(project.Id, task.Id, device.Id, "Org membership alone is not project access"),
                HumanActor(orgMember.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Empty(await _db.EvalRuns.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await _db.WorkstationCommands.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pair_HumanActorWithoutUserIdIsForbiddenBeforeCreatingRunsOrCommands()
    {
        var (_, project, task, device) = await SeedAsync();

        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(Pinned(project.Id, task.Id, device.Id, "Do the work"), default),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Empty(await _db.EvalRuns.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await _db.WorkstationCommands.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pair_ApiTokenIsRejectedEvenWhenItCarriesCreatorUserId()
    {
        var (user, project, task, device) = await SeedAsync();
        var tokenActor = new ActorContext(
            ActorType.ApiToken,
            user.Id,
            IsAdmin: false,
            TokenId: Guid.NewGuid(),
            DeviceId: null,
            ProjectId: project.Id,
            OrgId: null,
            Capabilities: ApiTokenCapability.Admin);

        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(
                Pinned(project.Id, task.Id, device.Id, "Do the work"),
                tokenActor),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);
        Assert.Empty(await _db.EvalRuns.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await _db.WorkstationCommands.CountAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Pair_NotProjectMember_FailsBeforeUsingAnotherOwnersDevice()
    {
        var (user, project, task, device) = await SeedAsync();
        await MakeOnlineAsync(device, project, user);

        var otherUser = User.Create("other", "other@beacon.local", "hash");
        using (TenantScope.EnterUnscoped())
        {
            _db.Users.Add(otherUser);
            await _db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var result = await CreateHandler().HandleAsync(
            new EvalPairCommand(
                Pinned(project.Id, task.Id, device.Id, "Do the work"),
                HumanActor(otherUser.Id, project.Id)),
            TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Equal(ErrorKind.Forbidden, result.Kind);

        // A non-member receives the same response for an existing and a missing task id.
        var missingTask = await CreateHandler().HandleAsync(
            new EvalPairCommand(
                Pinned(project.Id, Guid.NewGuid(), device.Id, "Do the work"),
                HumanActor(otherUser.Id, project.Id)),
            TestContext.Current.CancellationToken);
        Assert.False(missingTask.Success);
        Assert.Equal(result.Error, missingTask.Error);

        Assert.Empty(await _db.EvalRuns.ToListAsync(TestContext.Current.CancellationToken));
        Assert.Equal(0, await _db.WorkstationCommands.CountAsync(TestContext.Current.CancellationToken));
    }

}
