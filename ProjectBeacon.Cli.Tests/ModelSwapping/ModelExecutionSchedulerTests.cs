namespace ProjectBeacon.Cli.Tests.ModelSwapping;

using ProjectBeacon.Cli.Client.ModelSwapping;

public sealed class ModelExecutionSchedulerTests
{
    [Fact]
    public async Task ExclusiveModels_ShareOneFifoGenerationSlot()
    {
        var scheduler = new ModelExecutionScheduler();
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Exclusive, async () =>
        {
            firstStarted.TrySetResult(true);
            await releaseFirst.Task.WaitAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var second = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Exclusive, () =>
        {
            secondStarted.TrySetResult(true);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.False(secondStarted.Task.IsCompleted);
        releaseFirst.TrySetResult(true);

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.True(secondStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task ConcurrentResidentModel_CanRunBesideExclusiveSwapModel()
    {
        var scheduler = new ModelExecutionScheduler();
        var exclusiveStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var residentStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExclusive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResident = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var exclusive = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Exclusive, async () =>
        {
            exclusiveStarted.TrySetResult(true);
            await releaseExclusive.Task.WaitAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        await exclusiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var resident = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Resident, async () =>
        {
            residentStarted.TrySetResult(true);
            await releaseResident.Task.WaitAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        await residentStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        releaseResident.TrySetResult(true);
        releaseExclusive.TrySetResult(true);

        await Task.WhenAll(exclusive, resident).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task ResumedExclusiveSession_RejoinsAtTailAfterWaitingForUser()
    {
        var scheduler = new ModelExecutionScheduler();
        var order = new List<string>();
        var secondTurnEntered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondTurn = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The first generation finishes and the agent then waits for an answer outside the
        // scheduler. Its model slot is released while the form is pending.
        await scheduler.RunModelRequestAsync(ModelResidencyPolicy.Exclusive, () =>
        {
            order.Add("A:first-generation");
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        // Another exclusive model takes the free slot while A is waiting for the user.
        var secondTurn = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Exclusive, async () =>
        {
            order.Add("B:generation");
            secondTurnEntered.TrySetResult(true);
            await releaseSecondTurn.Task.WaitAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        await secondTurnEntered.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // When the answer arrives, A requests a new generation slot and joins behind B.
        var resumedFirstTurn = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Exclusive, () =>
        {
            order.Add("A:resumed-generation");
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.Equal(new[] { "A:first-generation", "B:generation" }, order);
        releaseSecondTurn.TrySetResult(true);

        await Task.WhenAll(secondTurn, resumedFirstTurn).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.Equal(new[] { "A:first-generation", "B:generation", "A:resumed-generation" }, order);
    }

    [Fact]
    public async Task MaintenanceWaitsForResidentAndSwapModelRequests()
    {
        var scheduler = new ModelExecutionScheduler();
        var requestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRequest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var maintenanceStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var request = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Resident, async () =>
        {
            requestStarted.TrySetResult(true);
            await releaseRequest.Task.WaitAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var maintenance = scheduler.RunMaintenanceAsync(() =>
        {
            maintenanceStarted.TrySetResult(true);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.False(maintenanceStarted.Task.IsCompleted);
        releaseRequest.TrySetResult(true);

        await Task.WhenAll(request, maintenance).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        Assert.True(maintenanceStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task HeartbeatMaintenance_DoesNotWaitForAnActiveModelGeneration()
    {
        var scheduler = new ModelExecutionScheduler();
        var requestStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRequest = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var maintenanceStarted = false;

        var request = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Exclusive, async () =>
        {
            requestStarted.TrySetResult(true);
            await releaseRequest.Task.WaitAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        await requestStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var synced = await scheduler.TryRunMaintenanceAsync(() =>
        {
            maintenanceStarted = true;
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.False(synced);
        Assert.False(maintenanceStarted);

        releaseRequest.TrySetResult(true);
        await request.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        synced = await scheduler.TryRunMaintenanceAsync(() =>
        {
            maintenanceStarted = true;
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        Assert.True(synced);
        Assert.True(maintenanceStarted);
    }

    [Fact]
    public async Task QueuedRequest_RechecksResidencyAfterMaintenanceChangesTheFlag()
    {
        var scheduler = new ModelExecutionScheduler();
        var residency = ModelResidencyPolicy.Exclusive;
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var first = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Exclusive, async () =>
        {
            firstStarted.TrySetResult(true);
            await releaseFirst.Task.WaitAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        var second = scheduler.RunModelRequestAsync(() => residency, async () =>
        {
            secondStarted.TrySetResult(true);
            await releaseSecond.Task.WaitAsync(TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);

        var maintenance = scheduler.RunMaintenanceAsync(() =>
        {
            residency = ModelResidencyPolicy.Resident;
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        releaseFirst.TrySetResult(true);
        await maintenance.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        // The second request was initially exclusive, but maintenance changed it to resident
        // while it waited. Its re-check must drop the swap slot so another exclusive request
        // can proceed concurrently with this resident generation.
        var third = scheduler.RunModelRequestAsync(ModelResidencyPolicy.Exclusive, () =>
        {
            thirdStarted.TrySetResult(true);
            return Task.CompletedTask;
        }, TestContext.Current.CancellationToken);

        await thirdStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);

        releaseSecond.TrySetResult(true);
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(2), TestContext.Current.CancellationToken);
    }
    [Fact]
    public async Task PausedTask_YieldsSlotAndResumesAheadOfTasksQueuedLater()
    {
        var scheduler = new ModelExecutionScheduler();
        var order = new List<string>();
        var firstWaiting = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        // The answer can race the registration of WaitForUserAsync's resume callback.
        // Publish/check both under one lock so the test cannot lose the resume signal.
        var resumeSync = new object();
        Action? markFirstReady = null;
        Action<Action> registerFirstResumeCallback = callback =>
        {
            var alreadyCompleted = false;
            lock (resumeSync)
            {
                if (answer.Task.IsCompleted)
                    alreadyCompleted = true;
                else
                    markFirstReady = callback;
            }
            if (alreadyCompleted)
                callback();
        };
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async lease =>
        {
            order.Add("A:start");
            firstWaiting.TrySetResult(true);
            await lease.WaitForUserAsync(answer.Task, ct, registerFirstResumeCallback);
            order.Add("A:resume");
        }, ct);
        await firstWaiting.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var second = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async _ =>
        {
            order.Add("B:start");
            secondStarted.TrySetResult(true);
            await releaseSecond.Task.WaitAsync(ct);
            order.Add("B:end");
        }, ct);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);

        var third = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, _ =>
        {
            order.Add("C:start");
            thirdStarted.TrySetResult(true);
            return Task.CompletedTask;
        }, ct);

        lock (resumeSync)
        {
            markFirstReady?.Invoke();
            markFirstReady = null;
            answer.TrySetResult("approved");
        }
        Assert.False(first.IsCompleted);
        Assert.False(thirdStarted.Task.IsCompleted);
        releaseSecond.TrySetResult(true);
        await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(10), ct);
        Assert.Equal(new[] { "A:start", "B:start", "B:end", "A:resume", "C:start" }, order);
    }


    [Fact]
    public async Task AnswerArrivingBeforeResumeCallbackRegistration_ImmediatelyResumesPausedTicket()
    {
        var scheduler = new ModelExecutionScheduler();
        var answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        await scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async lease =>
        {
            var result = await lease.WaitForUserAsync(answer.Task, ct, callback =>
            {
                // Simulate the answer racing ahead of callback registration. The real
                // NativePendingFormState invokes the callback immediately in this case.
                answer.TrySetResult("approved");
                if (answer.Task.IsCompleted)
                    callback();
            });
            Assert.Equal("approved", result);
            resumed.TrySetResult(true);
        }, ct);

        await resumed.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
    }

    [Fact]
    public async Task ExclusiveTask_HoldsQueueAcrossNonWaitingWork()
    {
        var scheduler = new ModelExecutionScheduler();
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async _ =>
        {
            firstStarted.TrySetResult(true);
            await releaseFirst.Task.WaitAsync(ct);
        }, ct);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var second = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, _ =>
        {
            secondStarted.TrySetResult(true);
            return Task.CompletedTask;
        }, ct);
        Assert.False(secondStarted.Task.IsCompleted);
        releaseFirst.TrySetResult(true);
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.True(secondStarted.Task.IsCompleted);
    }


    [Fact]
    public async Task ConcurrentResidentTasks_CanRunInParallel()
    {
        var scheduler = new ModelExecutionScheduler();
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Resident, ModelWorkPriority.Interactive, async _ =>
        {
            firstStarted.TrySetResult(true);
            await release.Task.WaitAsync(ct);
        }, ct);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var second = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Resident, ModelWorkPriority.Interactive, _ =>
        {
            secondStarted.TrySetResult(true);
            return Task.CompletedTask;
        }, ct);
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        release.TrySetResult(true);

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2), ct);
    }

    [Fact]
    public async Task OnDemandTask_JoinsFifoQueueLikeExclusive()
    {
        var scheduler = new ModelExecutionScheduler();
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async _ =>
        {
            firstStarted.TrySetResult(true);
            await releaseFirst.Task.WaitAsync(ct);
        }, ct);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var second = scheduler.RunModelTaskAsync(ModelResidencyPolicy.OnDemand, ModelWorkPriority.Interactive, _ =>
        {
            secondStarted.TrySetResult(true);
            return Task.CompletedTask;
        }, ct);
        Assert.False(secondStarted.Task.IsCompleted);
        releaseFirst.TrySetResult(true);

        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.True(secondStarted.Task.IsCompleted);
    }

    [Fact]
    public async Task AttachedTask_RunsDirectlyAlongsideExclusiveTask()
    {
        var scheduler = new ModelExecutionScheduler();
        var exclusiveStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseExclusive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var attachedStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseAttached = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var exclusive = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async _ =>
        {
            exclusiveStarted.TrySetResult(true);
            await releaseExclusive.Task.WaitAsync(ct);
        }, ct);
        await exclusiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var attached = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Attached, ModelWorkPriority.Interactive, async _ =>
        {
            attachedStarted.TrySetResult(true);
            await releaseAttached.Task.WaitAsync(ct);
        }, ct);
        await attachedStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        releaseAttached.TrySetResult(true);
        releaseExclusive.TrySetResult(true);

        await Task.WhenAll(exclusive, attached).WaitAsync(TimeSpan.FromSeconds(2), ct);
    }

    [Fact]
    public async Task InteractiveTask_IsDispatchedAheadOfQueuedPipelineTask()
    {
        var scheduler = new ModelExecutionScheduler();
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pipelineStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releasePipeline = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var interactiveStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseInteractive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Pipeline, async _ =>
        {
            firstStarted.TrySetResult(true);
            await releaseFirst.Task.WaitAsync(ct);
        }, ct);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var pipeline = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Pipeline, async _ =>
        {
            pipelineStarted.TrySetResult(true);
            await releasePipeline.Task.WaitAsync(ct);
        }, ct);

        var interactive = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Interactive, async _ =>
        {
            interactiveStarted.TrySetResult(true);
            await releaseInteractive.Task.WaitAsync(ct);
        }, ct);

        releaseFirst.TrySetResult(true);

        // The later interactive ticket must be dispatched before the queued pipeline ticket.
        await interactiveStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        Assert.False(pipelineStarted.Task.IsCompleted);

        releaseInteractive.TrySetResult(true);
        await interactive.WaitAsync(TimeSpan.FromSeconds(2), ct);
        await pipelineStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        releasePipeline.TrySetResult(true);

        await Task.WhenAll(first, pipeline).WaitAsync(TimeSpan.FromSeconds(2), ct);
    }

    [Fact]
    public async Task CancelledTurn_ReleasesItsTicketForTheNextQueuedTask()
    {
        var scheduler = new ModelExecutionScheduler();
        using var turnCts = new CancellationTokenSource();
        var firstStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var first = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Pipeline, async _ =>
        {
            firstStarted.TrySetResult(true);
            await Task.Delay(Timeout.InfiniteTimeSpan, turnCts.Token);
        }, turnCts.Token);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var second = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Pipeline, async _ =>
        {
            secondStarted.TrySetResult(true);
        }, ct);

        // TZ §10: cancellation cancels the request and releases the admission lease, so the next
        // queued ticket is dispatched instead of waiting for the dead turn.
        turnCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => first.WaitAsync(TimeSpan.FromSeconds(2), ct));
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        await second.WaitAsync(TimeSpan.FromSeconds(2), ct);
    }

    [Fact]
    public async Task CancelledQueuedTask_KeepsTheSchedulerAdmittingWork()
    {
        var scheduler = new ModelExecutionScheduler();
        using var queuedCts = new CancellationTokenSource();
        var activeStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseActive = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;

        var active = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Pipeline, async _ =>
        {
            activeStarted.TrySetResult(true);
            await releaseActive.Task.WaitAsync(ct);
        }, ct);
        await activeStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var queued = scheduler.RunModelTaskAsync(
            ModelResidencyPolicy.Exclusive, ModelWorkPriority.Pipeline, _ => Task.CompletedTask, queuedCts.Token);
        await Task.Yield();
        queuedCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => queued.WaitAsync(TimeSpan.FromSeconds(2), ct));

        releaseActive.TrySetResult(true);
        await active.WaitAsync(TimeSpan.FromSeconds(2), ct);

        var next = scheduler.RunModelTaskAsync(ModelResidencyPolicy.Exclusive, ModelWorkPriority.Pipeline, async _ =>
        {
            nextStarted.TrySetResult(true);
        }, ct);
        await nextStarted.Task.WaitAsync(TimeSpan.FromSeconds(2), ct);
        await next.WaitAsync(TimeSpan.FromSeconds(2), ct);
    }

}
