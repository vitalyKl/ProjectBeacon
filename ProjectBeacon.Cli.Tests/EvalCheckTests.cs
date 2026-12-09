using ProjectBeacon.Cli.Client;

namespace ProjectBeacon.Cli.Tests;

public sealed class EvalCheckTests
{
    [Fact]
    public void Execute_ZeroExit_IsSuccess()
    {
        var result = EvalCheck.Execute(Path.GetTempPath(), "exit 0");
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

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            async () => await running.WaitAsync(TimeSpan.FromSeconds(10)));

        Assert.True(started.Elapsed < TimeSpan.FromSeconds(10),
            $"The review check did not stop promptly after cancellation ({started.Elapsed}).");
    }

    [Fact]
    public void Execute_NonZeroExit_IsFailure()
    {
        var result = EvalCheck.Execute(Path.GetTempPath(), "exit 3");
        Assert.Equal(3, result.ExitCode);
    }
}
