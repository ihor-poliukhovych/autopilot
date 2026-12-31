using System.Diagnostics;
using System.Text;

namespace Autopilot.Core.Process;

/// <summary>Runs an executable directly, with arguments passed one by one (no shell).</summary>
public static class ProcessRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    /// <summary>
    /// After a kill, how long to wait for the output readers. A grandchild that escaped the kill can
    /// hold the pipes open forever; after this the runner returns what it has.
    /// </summary>
    public static readonly TimeSpan ReaderGracePeriod = TimeSpan.FromSeconds(10);

    public static Task<ProcessResult> RunAsync(
        string fileName,
        IEnumerable<string> arguments,
        string workingDirectory,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken ct = default)
    {
        var startInfo = new ProcessStartInfo(fileName) { WorkingDirectory = workingDirectory };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return RunAsync(startInfo, timeout, environment, ct);
    }

    /// <summary>
    /// Runs a prepared start info. Output is redirected and read as UTF-8. With
    /// <paramref name="cleanEnvironment"/> the child starts from <see cref="ChildEnvironment"/>'s
    /// allow-list plus <paramref name="passEnvironment"/>; <paramref name="environment"/> is applied after that.
    /// With <paramref name="isolateProfile"/> the profile variables point into a per-run fake folder (<see cref="ChildProfile"/>)
    /// that is deleted when the child ends.
    /// </summary>
    public static async Task<ProcessResult> RunAsync(
        ProcessStartInfo startInfo,
        TimeSpan? timeout = null,
        IReadOnlyDictionary<string, string?>? environment = null,
        CancellationToken ct = default,
        bool cleanEnvironment = false,
        IReadOnlyList<string>? passEnvironment = null,
        string? standardInput = null,
        bool isolateProfile = false,
        bool containCommand = false)
    {
        startInfo.UseShellExecute = false;
        startInfo.RedirectStandardOutput = true;
        startInfo.RedirectStandardError = true;
        startInfo.RedirectStandardInput = true;
        startInfo.CreateNoWindow = true;
        startInfo.StandardOutputEncoding = Encoding.UTF8;
        startInfo.StandardErrorEncoding = Encoding.UTF8;
        if (cleanEnvironment)
        {
            ChildEnvironment.Apply(startInfo.Environment, passEnvironment);
        }

        using var profile = isolateProfile ? ChildProfile.Apply(startInfo.Environment, workingDirectory: startInfo.WorkingDirectory) : null;

        if (environment is not null)
        {
            foreach (var (key, value) in environment)
            {
                if (value is null)
                {
                    startInfo.Environment.Remove(key);
                }
                else
                {
                    startInfo.Environment[key] = value;
                }
            }
        }

        GitExecutable.Apply(startInfo);

        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var combined = new StringBuilder();
        var gate = new object();
        var stopwatch = Stopwatch.StartNew();

        using var process = new System.Diagnostics.Process { StartInfo = startInfo };
        process.OutputDataReceived += (_, e) => Append(e.Data, stdout);
        process.ErrorDataReceived += (_, e) => Append(e.Data, stderr);

        var containment = ProcessContainment.Current;
        // A command of its own scope (ADR 0333): on Windows a job of its own inside the run's job; on macOS and Linux the
        // process group the run's containment already gives, or its own when no run is current. Disposed when the command
        // is over, it ends what the command started and left behind. It never reaches a process outside the command.
        var commandBackend = containCommand ? ProcessContainment.CommandBackend : null;
        using var commandScope = containCommand ? new ProcessContainment(commandBackend) : null;
        var extra = containCommand && (commandBackend is not null || OperatingSystem.IsWindows() || containment is null) ? commandScope : null;
        try
        {
            ProgramPath.Apply(startInfo);
            containment?.Prepare(startInfo);
            if (containment is null)
            {
                extra?.Prepare(startInfo);
            }

            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            var message = $"Could not start '{startInfo.FileName}': {ex.Message}";
            return new ProcessResult(-1, string.Empty, message, message, false, stopwatch.Elapsed);
        }

        using var lease = containment?.Attach(process);
        using var commandLease = extra?.Attach(process);

        using var registered = ChildProcesses.Register(process);
        await WriteInputAsync(process, standardInput).ConfigureAwait(false);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout ?? DefaultTimeout);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            timedOut = !ct.IsCancellationRequested;
            Kill(process);
            await WaitAtMostAsync(process.WaitForExitAsync(CancellationToken.None), ReaderGracePeriod).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }

        // WaitForExitAsync returns after the output streams reach end of file; after a kill that
        // wait is capped, so the text below may be cut.
        lock (gate)
        {
            return new ProcessResult(
                timedOut ? -1 : process.ExitCode,
                stdout.ToString(),
                stderr.ToString(),
                combined.ToString(),
                timedOut,
                stopwatch.Elapsed);
        }

        void Append(string? line, StringBuilder target)
        {
            if (line is null)
            {
                return;
            }

            lock (gate)
            {
                target.AppendLine(line);
                combined.AppendLine(line);
            }
        }
    }

    private static async Task WriteInputAsync(System.Diagnostics.Process process, string? text)
    {
        try
        {
            if (!string.IsNullOrEmpty(text))
            {
                var bytes = new UTF8Encoding(false).GetBytes(text);
                await process.StandardInput.BaseStream.WriteAsync(bytes).ConfigureAwait(false);
                await process.StandardInput.BaseStream.FlushAsync().ConfigureAwait(false);
            }
        }
        catch (IOException)
        {
            // The child ended or closed its input before it read everything.
        }
        finally
        {
            try
            {
                process.StandardInput.Close();
            }
            catch (IOException)
            {
                // The pipe is already gone.
            }
        }
    }

    /// <summary>Waits for a task for at most <paramref name="limit"/>. True when it finished in time.</summary>
    public static async Task<bool> WaitAtMostAsync(Task task, TimeSpan limit)
    {
        ArgumentNullException.ThrowIfNull(task);
        var finished = await Task.WhenAny(task, Task.Delay(limit)).ConfigureAwait(false);
        if (finished != task)
        {
            // Observe a later failure so it is not reported as unobserved.
            _ = task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            return false;
        }

        try
        {
            await task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The reader ended badly; what was captured is still returned.
        }

        return true;
    }

    /// <summary>Kills the process tree. Never throws: a failed kill leaves the capped waits to end the run.</summary>
    public static void Kill(System.Diagnostics.Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Already exited.
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // Access denied or already gone.
        }
        catch (AggregateException)
        {
            // Some processes of the tree could not be killed.
        }
        catch (NotSupportedException)
        {
            // Remote process; not ours.
        }
    }
}

/// <summary>
/// The child processes this process started through <see cref="ProcessRunner"/> and that have not ended. The pool's heartbeat
/// asks it whether a silent step still has a live process behind it.
/// </summary>
public static class ChildProcesses
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, System.Diagnostics.Process> Running = new();

    internal static IDisposable Register(System.Diagnostics.Process process)
    {
        var id = process.Id;
        Running[id] = process;
        return new Entry(id);
    }

    /// <summary>True when a registered child process has not exited.</summary>
    public static bool AnyAlive()
    {
        foreach (var process in Running.Values)
        {
            try
            {
                if (!process.HasExited)
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // The process is gone or cannot be asked: it is no evidence of life.
            }
        }

        return false;
    }

    private sealed class Entry(int id) : IDisposable
    {
        public void Dispose() => Running.TryRemove(id, out _);
    }
}
