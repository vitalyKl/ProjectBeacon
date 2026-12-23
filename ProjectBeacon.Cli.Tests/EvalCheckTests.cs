using ProjectBeacon.Cli.Client;

namespace ProjectBeacon.Cli.Tests;

public sealed class EvalCheckTests
{
    [Fact]
    public void Execute_ZeroExit_IsSuccess()
    {
        var result = EvalCheck.Execute(Path.GetTempPath(), "exit 0", TestContext.Current.CancellationToken);
        Assert.Equal(0, result.ExitCode);
    }


    [Fact]
    public async Task Execute_CancellationKillsAndWaitsForLongRunningCheck()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(250));
        var command = OperatingSystem.IsWindows()
            ? "ping -n 30 127.0.0.1 > nul"
            : "sleep 30";

        var running = Task.Run(() => EvalCheck.Execute(Path.GetTempPath(), command, cts.Token));
        var started = System.Diagnostics.Stopwatch.StartNew();

        // The wait below is deliberately not tied to the test's cancellation token: this
        // test asserts that the OperationCanceledException comes from the production kill
        // path (ProcessRunner kills the child process tree when cts fires, then rethrows).
        // Passing the framework token here would let an externally cancelled run satisfy
        // the assertion without the code under test ever having stopped the check. The
        // 10s timeout stays the only backstop; the test's own cts fires after 250ms
        // independently of the run's lifetime.
#pragma warning disable xUnit1051 // The OCE under test must come only from the production kill path (see comment above).
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await running.WaitAsync(TimeSpan.FromSeconds(10)));
#pragma warning restore xUnit1051

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10),
            $"The review check did not stop promptly after cancellation ({started.Elapsed}).");
    }

    [Fact]
    public void Execute_NonZeroExit_IsFailure()
    {
        var result = EvalCheck.Execute(Path.GetTempPath(), "exit 3", TestContext.Current.CancellationToken);
        Assert.Equal(3, result.ExitCode);
    }
}
