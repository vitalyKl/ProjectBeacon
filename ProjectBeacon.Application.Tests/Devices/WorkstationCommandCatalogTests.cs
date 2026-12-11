namespace ProjectBeacon.Application.Tests.Devices;

using ProjectBeacon.Application.Common;
using ProjectBeacon.Application.Devices;
using ProjectBeacon.Domain.Enums;
using Xunit;

public sealed class WorkstationCommandCatalogTests
{
    [Fact]
    public void Catalog_CoversEveryDefinedCommandKind()
    {
        var kinds = Enum.GetValues<WorkstationCommandKind>();

        Assert.Equal(kinds.Length, WorkstationCommandCatalog.All.Count);
        foreach (var kind in kinds)
            Assert.Equal(kind, WorkstationCommandCatalog.Get(kind).Kind);
    }

    [Fact]
    public void Catalog_RequiresProjectRuntimeForProjectCommands()
    {
        var expected = new[]
        {
            WorkstationCommandKind.InitProject,
            WorkstationCommandKind.ChatEnsureSession,
            WorkstationCommandKind.ChatPrompt,
            WorkstationCommandKind.ChatReplyForm,
            WorkstationCommandKind.RunEvalTurn,
            WorkstationCommandKind.ReloadProxy,
            WorkstationCommandKind.UnloadProxy,
            WorkstationCommandKind.RunReviewCheck,
            WorkstationCommandKind.RunPipelineSession,
            WorkstationCommandKind.GitSync,
            WorkstationCommandKind.ApplyProposalPatch,
            WorkstationCommandKind.GitLand,
            WorkstationCommandKind.ReleasePrepare,
            WorkstationCommandKind.PublishRelease
        };

        foreach (var kind in Enum.GetValues<WorkstationCommandKind>())
        {
            var scope = WorkstationCommandCatalog.Get(kind).Scope;
            Assert.Equal(expected.Contains(kind), scope == WorkstationCommandScope.ProjectRuntime);
            Assert.Equal(scope == WorkstationCommandScope.ProjectRuntime, CommandSandbox.IsProjectKind(kind));
        }
    }


    [Fact]
    public void ModelProxyControls_AreProjectRuntimeCommands()
    {
        var reload = WorkstationCommandCatalog.Get(WorkstationCommandKind.ReloadProxy);
        var unload = WorkstationCommandCatalog.Get(WorkstationCommandKind.UnloadProxy);

        Assert.Equal(WorkstationCommandScope.ProjectRuntime, reload.Scope);
        Assert.Equal(WorkstationCommandScope.ProjectRuntime, unload.Scope);
        Assert.True(CommandSandbox.IsProjectKind(WorkstationCommandKind.ReloadProxy));
        Assert.True(CommandSandbox.IsProjectKind(WorkstationCommandKind.UnloadProxy));
    }

    [Fact]
    public void RunPipelineSession_DeclaresRequiredAndOptionalPayloadFields()
    {
        var descriptor = WorkstationCommandCatalog.Get(WorkstationCommandKind.RunPipelineSession);

        Assert.Equal(
            "{projectId:guid,taskId:guid,subtaskId?:guid,sessionId:guid,role:string,title?:string,prompt:string,model:string,contextLimit?:integer,reasoningEffort?:string}",
            descriptor.PayloadContract);
        Assert.Equal(OperationRetrySemantics.AtMostOnce, descriptor.RetrySemantics);
        Assert.Equal(WorkstationCommandScope.ProjectRuntime, descriptor.Scope);
    }

    [Fact]
    public void GitSync_IsAnIdempotentProjectRuntimeCommand()
    {
        var descriptor = WorkstationCommandCatalog.Get(WorkstationCommandKind.GitSync);

        Assert.Equal(OperationRetrySemantics.Idempotent, descriptor.RetrySemantics);
        Assert.Equal(WorkstationCommandScope.ProjectRuntime, descriptor.Scope);
        Assert.Equal("{projectId:guid,mode:Status|PullFastForward}", descriptor.PayloadContract);
        Assert.False(descriptor.ReconcileBacked);
        Assert.Equal(TimeSpan.FromMinutes(CommandLease.Minutes), descriptor.LeaseDuration);
    }

    [Fact]
    public void GitLand_IsIdempotentAndReconcilesAttemptScopedRefs()
    {
        var descriptor = WorkstationCommandCatalog.Get(WorkstationCommandKind.GitLand);

        Assert.Equal(WorkstationCommandScope.ProjectRuntime, descriptor.Scope);
        Assert.Equal(OperationRetrySemantics.Idempotent, descriptor.RetrySemantics);
        Assert.Equal(TimeSpan.FromMinutes(30), descriptor.LeaseDuration);
        Assert.Contains("landingAttemptId:guid", descriptor.PayloadContract, StringComparison.Ordinal);
        Assert.Contains("targetTreeSha?:sha", descriptor.PayloadContract, StringComparison.Ordinal);
        Assert.False(descriptor.ReconcileBacked);
    }

    [Fact]
    public void ClientUpdateCommands_AreDeviceScopedAndUseSafeRetrySemantics()
    {
        var check = WorkstationCommandCatalog.Get(WorkstationCommandKind.CheckClientUpdate);
        var update = WorkstationCommandCatalog.Get(WorkstationCommandKind.UpdateClient);

        Assert.Equal(WorkstationCommandScope.Device, check.Scope);
        Assert.Equal(OperationRetrySemantics.ReadOnly, check.RetrySemantics);
        Assert.Equal(WorkstationCommandScope.Device, update.Scope);
        Assert.Equal(OperationRetrySemantics.AtMostOnce, update.RetrySemantics);
    }


    [Fact]
    public void Catalog_CentralizesDeliveryLaneAndLeaseMetadata()
    {
        var controlLaneKinds = new[]
        {
            WorkstationCommandKind.ChatAbort,
            WorkstationCommandKind.ChatSwitchAgent,
            WorkstationCommandKind.ChatReplyForm,
            WorkstationCommandKind.CancelRunningCommand
        };
        var controlPollingKinds = new[]
        {
            WorkstationCommandKind.ChatPrompt,
            WorkstationCommandKind.RunPipelineSession
        };

        foreach (var kind in Enum.GetValues<WorkstationCommandKind>())
        {
            var descriptor = WorkstationCommandCatalog.Get(kind);
            Assert.Equal(
                descriptor.RetrySemantics == OperationRetrySemantics.AtMostOnce,
                CommandDelivery.IsAtMostOnce(kind));
            Assert.Equal(
                descriptor.RetrySemantics != OperationRetrySemantics.AtMostOnce,
                CommandDelivery.IsIdempotent(kind));
            Assert.Equal(
                descriptor.ReconcileBacked,
                CommandDelivery.IsReconcileBacked(kind));
            Assert.Equal(descriptor.LeaseDuration, CommandLease.For(kind));
            Assert.Equal(controlLaneKinds.Contains(kind), descriptor.Lane == WorkstationCommandLane.Control);
            Assert.Equal(controlPollingKinds.Contains(kind), descriptor.StartsControlLane);
        }

        Assert.Equal(TimeSpan.FromMinutes(CommandLease.PipelineMinutes),
            WorkstationCommandCatalog.Get(WorkstationCommandKind.RunPipelineSession).LeaseDuration);
    }

    [Fact]
    public void LegacyExternalAgentCommands_AreDisabledAndDeviceScoped()
    {
        foreach (var kind in new[]
        {
            WorkstationCommandKind.RetiredAgentConfigApply,
            WorkstationCommandKind.RetiredProviderSync
        })
        {
            var descriptor = WorkstationCommandCatalog.Get(kind);
            Assert.False(descriptor.Enabled);
            Assert.Equal(WorkstationCommandScope.Device, descriptor.Scope);
            Assert.False(CommandSandbox.IsProjectKind(kind));
        }
    }

    [Fact]
    public void Catalog_RejectsUnknownCommandKinds()
    {
        var exception = Assert.Throws<InvalidOperationException>(
            () => WorkstationCommandCatalog.Get((WorkstationCommandKind)999));

        Assert.Contains("no catalog entry", exception.Message);
    }
}
