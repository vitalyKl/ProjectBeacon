namespace ProjectBeacon.Cli.Tests;

using ProjectBeacon.Cli.Client.ModelSwapping;

/// <summary>
/// Criminal tests for F3: when a user-input form completes the pending task without invoking the
/// registered resume callback, the model swap queue must surface an explicit contract violation
/// instead of hanging on an activation signal that will never fire.
/// </summary>
public sealed class ModelExecutionSchedulerTests
{
    [Fact]
    public async Task WaitForUserAsync_WhenResumeCallbackIsLost_ThrowsInsteadOfHanging()
    {
        var scheduler = new ModelExecutionScheduler();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = scheduler.RunModelTaskAsync(
            residency: ModelResidencyPolicy.Exclusive,
            priority: ModelWorkPriority.Interactive,
            action: lease => lease.WaitForUserAsync(
                pending.Task,
                CancellationToken.None,
                register => registered.TrySetResult(true)), // The "form" registers but never resumes.
            CancellationToken.None);

        // The registration proves the ticket is paused and waiting on the pending task; the
        // check for an already-completed pending task happens strictly before the callback.
        await registered.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        pending.SetResult("form finished");

        var ex = await Record.ExceptionAsync(() => run);
        Assert.IsType<InvalidOperationException>(ex);
        Assert.Contains("without marking the execution ticket ready", ex!.Message);
    }

    [Fact]
    public async Task WaitForUserAsync_WhenResumeCallbackFires_CompletesNormally()
    {
        var scheduler = new ModelExecutionScheduler();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var run = scheduler.RunModelTaskAsync(
            residency: ModelResidencyPolicy.Exclusive,
            priority: ModelWorkPriority.Interactive,
            action: async lease =>
            {
                var result = await lease.WaitForUserAsync(
                    pending.Task,
                    CancellationToken.None,
                    resumeCallback =>
                    {
                        // The documented contract: publish readiness synchronously, then complete
                        // the task. The lost-callback assert must not fire on the normal flow.
                        resumeCallback();
                        pending.TrySetResult("done");
                    });
                Assert.Equal("done", result);
            },
            CancellationToken.None);

        await run.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }
}