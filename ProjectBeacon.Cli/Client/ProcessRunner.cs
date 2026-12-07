using System.Diagnostics;

namespace ProjectBeacon.Cli.Client;
/// <summary>
/// Why a process was not started: not started, the start call threw, or draining output failed.
/// </summary>
public enum ProcessLaunchError
{
    None,
    NotStarted,
    StartThrew,
    Drain
}
/// <summary>
/// A started process, or the launch error and exception message. Process is null when start failed.
/// </summary>
public readonly record struct LaunchedProcess(Process? Process, ProcessLaunchError Error, string? ExceptionMessage);
/// <summary>
/// Starts a process without letting a start failure escape. RunAsync captures stdout, stderr, and timeout.
/// </summary>
public static class ProcessRunner
{
    public static LaunchedProcess TryStart(ProcessStartInfo info, Action<string>? onStdoutLine = null, Action<string>? onStderrLine = null, Action<Process>? onExit = null)
    {
        var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                return new LaunchedProcess(null, ProcessLaunchError.NotStarted, null);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            process.Dispose();
            return new LaunchedProcess(null, ProcessLaunchError.StartThrew, ex.Message);
        }

        ProcessJob.TryAssign(process);

        if (!ProcessControl.TryBeginDrain(process, onStdoutLine, onStderrLine, onExit))
        {
            process.Dispose();
            return new LaunchedProcess(null, ProcessLaunchError.Drain, null);
        }

        return new LaunchedProcess(process, ProcessLaunchError.None, null);
    }

    public static async Task<(int ExitCode, string StdOut, string StdErr, bool TimedOut)> RunAsync(
        ProcessStartInfo info,
        TimeSpan? timeout = null,
        CancellationToken ct = default,
        TimeSpan? outputDrainTimeout = null,
        TimeSpan? killWait = null,
        int timeoutExitCode = 124)
    {
        var drainMs = outputDrainTimeout is { } drain ? (int)drain.TotalMilliseconds : 10_000;
        var afterKill = killWait ?? TimeSpan.FromSeconds(5);

        using var process = new Process { StartInfo = info };
        try
        {
            if (!process.Start())
                return (1, "", "failed to start", false);

            // ProcessRunner.RunAsync is for non-interactive commands. Close redirected stdin
            // immediately so tools such as git that read until EOF cannot wait for user input.
            if (info.RedirectStandardInput)
                process.StandardInput.Close();

            var stdoutTask = Task.Run(() => process.StandardOutput.ReadToEnd(), CancellationToken.None);
            var stderrTask = Task.Run(() => process.StandardError.ReadToEnd(), CancellationToken.None);

            bool timedOut = false;
            if (timeout is not null)
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(timeout.Value);
                try
                {
                    await process.WaitForExitAsync(cts.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    timedOut = true;
                    try { process.Kill(entireProcessTree: true); } catch { }
                    await WaitForExitBounded(process, afterKill);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    // A cancelled check must not outlive the isolated worktree it is using.
                    // Kill the entire child tree and wait for the direct process plus output
                    // drains before allowing the caller to clean up that worktree.
                    try { process.Kill(entireProcessTree: true); } catch { }
                    try { await process.WaitForExitAsync(CancellationToken.None); } catch { }
                    try { await Task.WhenAll(stdoutTask, stderrTask); }
                    catch
                    {
                        Observe(stdoutTask);
                        Observe(stderrTask);
                    }
                    throw;
                }
            }
            else
            {
                await process.WaitForExitAsync(ct);
            }

            var stdout = await SafeRead(stdoutTask, drainMs);
            var stderr = await SafeRead(stderrTask, drainMs);
            int exitCode = 0;
            if (!timedOut)
            {
                try { exitCode = process.ExitCode; } catch { }
            }
            else
            {
                exitCode = timeoutExitCode;
            }
            return (exitCode, stdout, stderr, timedOut);
        }
        finally
        {
            try
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
            catch { }
        }
    }

    private static async Task WaitForExitBounded(Process process, TimeSpan budget)
    {
        if (budget <= TimeSpan.Zero)
            return;

        try
        {
            using var cts = new CancellationTokenSource(budget);
            await process.WaitForExitAsync(cts.Token);
        }
        catch
        {
        }
    }

    private static async Task<string> SafeRead(Task<string> task, int drainMs)
    {
        try
        {
            var completed = await Task.WhenAny(task, Task.Delay(drainMs));
            if (completed == task && task.IsCompletedSuccessfully)
                return task.Result;
        }
        catch { }
        Observe(task);
        return "";
    }

    private static void Observe(Task task)
    {
        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }
}
