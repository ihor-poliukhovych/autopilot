using System.Globalization;
using Autopilot.Core.Facts;
using Autopilot.Core.Process;

namespace Autopilot.Core.Tests.Process;

/// <summary>
/// A command run through <see cref="ShellRunner"/> ends what it started and left behind, also when it is stopped or times
/// out, and never touches a process outside it (ADR 0333). The process tests need the process group of macOS and Linux
/// (the Windows Job Object is checked on a Windows machine); the text tests run everywhere.
/// </summary>
public sealed class CommandContainmentTests
{
    private static bool CanContain => !OperatingSystem.IsWindows() && File.Exists("/usr/bin/perl") && Directory.Exists("/proc");

    private static bool IsAlive(int pid)
    {
        try
        {
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            return !stat[(stat.LastIndexOf(')') + 2)..].StartsWith('Z');
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static async Task<bool> EndsAsync(int pid)
    {
        for (var i = 0; i < 50; i++)
        {
            if (!IsAlive(pid))
            {
                return true;
            }

            await Task.Delay(100); // pause-allowed: polls for a killed process to leave the system, up to 5 s
        }

        return false;
    }

    private static int PidOf(ProcessResult result) =>
        int.Parse(result.StandardOutput.Split('\n', StringSplitOptions.RemoveEmptyEntries)[0].Trim(), CultureInfo.InvariantCulture);

    [Fact]
    public async Task A_command_that_ends_normally_ends_the_long_running_process_it_left_behind()
    {
        if (!CanContain)
        {
            return;
        }

        // A fake "testhost": it outlives the command, as a test host of a cut-off dotnet test does.
        var result = await ShellRunner.RunAsync("sleep 300 > /dev/null 2>&1 & echo $!", Path.GetTempPath(), TimeSpan.FromSeconds(30));

        Assert.Equal(0, result.ExitCode);
        Assert.True(await EndsAsync(PidOf(result)), "the process the command left behind is still alive");
    }

    [Fact]
    public async Task A_command_that_times_out_leaves_no_child_alive()
    {
        if (!CanContain)
        {
            return;
        }

        var result = await ShellRunner.RunAsync("sleep 300 > /dev/null 2>&1 & echo $!; wait", Path.GetTempPath(), TimeSpan.FromSeconds(2));

        Assert.True(result.TimedOut);
        Assert.True(await EndsAsync(PidOf(result)), "the child of the timed-out command is still alive");
    }

    [Fact]
    public async Task A_stopped_command_leaves_no_child_alive()
    {
        if (!CanContain)
        {
            return;
        }

        // A cancelled run returns no output, so the command writes the child's pid to a file.
        var pidFile = Path.Combine(Path.GetTempPath(), "autopilot-stop-" + Guid.NewGuid().ToString("N") + ".pid");
        try
        {
            using var stop = new CancellationTokenSource();
            var run = ShellRunner.RunAsync($"sleep 300 > /dev/null 2>&1 & echo $! > {pidFile}; wait", Path.GetTempPath(), TimeSpan.FromSeconds(60), null, stop.Token);
            for (var i = 0; i < 50 && !(File.Exists(pidFile) && File.ReadAllText(pidFile).EndsWith('\n')); i++)
            {
                await Task.Delay(100); // pause-allowed: waits for the command to write its child's pid
            }

            var pid = int.Parse(File.ReadAllText(pidFile).Trim(), CultureInfo.InvariantCulture);
            Assert.True(IsAlive(pid));

            await stop.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);

            Assert.True(await EndsAsync(pid), "the child of the stopped command is still alive");
        }
        finally
        {
            File.Delete(pidFile);
        }
    }

    [Fact]
    public async Task A_process_outside_the_command_survives_it()
    {
        if (!CanContain)
        {
            return;
        }

        using var outside = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("sleep", "300") { UseShellExecute = false })!;
        try
        {
            var result = await ShellRunner.RunAsync("sleep 300 > /dev/null 2>&1 & echo $!", Path.GetTempPath(), TimeSpan.FromSeconds(30));

            Assert.True(await EndsAsync(PidOf(result)));
            Assert.True(IsAlive(outside.Id), "a process outside the command was ended");
        }
        finally
        {
            outside.Kill();
        }
    }

    /// <summary>A containment backend that writes what it is asked into a log shared with the run's backend, so the order can be read.</summary>
    private sealed class LoggingBackend(List<string> log, string name) : IContainmentBackend
    {
        public void Prepare(System.Diagnostics.ProcessStartInfo info) => Add("prepare");

        public long? Attach(System.Diagnostics.Process process)
        {
            Add("attach");
            return null;
        }

        public void KillAll(IReadOnlyCollection<long> groups) => Add("killall");

        public bool KillGroup(long group) => false;

        public void Close() => Add("close");

        private void Add(string call)
        {
            lock (log)
            {
                log.Add(name + " " + call);
            }
        }
    }

    private static string SleepCommand => OperatingSystem.IsWindows() ? "ping -n 60 127.0.0.1 > NUL" : "sleep 60";

    [Fact]
    public async Task The_job_of_a_command_is_made_assigned_inside_the_job_of_the_run_and_closed_after_the_command_ends_times_out_or_is_stopped()
    {
        var log = new List<string>();
        using var run = new ProcessContainment(new LoggingBackend(log, "run"));
        ProcessContainment.Use(run);
        ProcessContainment.UseCommandBackend(new LoggingBackend(log, "cmd"));
        try
        {
            // Ends by itself: the run's job gets the process first, then the command's own job; both are used after the end.
            var ended = await ShellRunner.RunAsync("exit 0", Path.GetTempPath(), TimeSpan.FromSeconds(30));
            Assert.Equal(0, ended.ExitCode);
            Assert.Equal(["run prepare", "run attach", "cmd attach", "cmd killall", "cmd close"], log);

            log.Clear();
            var timedOut = await ShellRunner.RunAsync(SleepCommand, Path.GetTempPath(), TimeSpan.FromSeconds(1));
            Assert.True(timedOut.TimedOut);
            Assert.Equal(["run prepare", "run attach", "cmd attach", "cmd killall", "cmd close"], log);

            log.Clear();
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ShellRunner.RunAsync(SleepCommand, Path.GetTempPath(), TimeSpan.FromSeconds(60), null, stop.Token));
            Assert.Equal(["run prepare", "run attach", "cmd attach", "cmd killall", "cmd close"], log);

            // Without a run's containment the command's own one is prepared and attached alone.
            log.Clear();
            ProcessContainment.Use(null);
            await ShellRunner.RunAsync("exit 0", Path.GetTempPath(), TimeSpan.FromSeconds(30));
            Assert.Equal(["cmd prepare", "cmd attach", "cmd killall", "cmd close"], log);
        }
        finally
        {
            ProcessContainment.Use(null);
            ProcessContainment.UseCommandBackend(null);
        }
    }

    [Fact]
    public async Task On_Windows_the_job_of_a_command_ends_what_it_left_behind_and_never_a_process_outside_it()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        using var outside = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ping", "-n 300 127.0.0.1") { UseShellExecute = false, CreateNoWindow = true })!;
        try
        {
            // powershell starts a ping that outlives the command, as a test host outlives a cut-off dotnet test.
            var result = await ShellRunner.RunAsync(
                "powershell -NoProfile -NonInteractive -Command \"(Start-Process ping -ArgumentList '-n','300','127.0.0.1' -WindowStyle Hidden -PassThru).Id\"",
                Path.GetTempPath(), TimeSpan.FromSeconds(60), null, default, null, null, isolateProfile: false, cleanEnvironment: false);
            var left = PidOf(result);

            var ended = false;
            for (var i = 0; i < 50 && !ended; i++)
            {
                try
                {
                    using var p = System.Diagnostics.Process.GetProcessById(left);
                    ended = p.HasExited;
                }
                catch (ArgumentException)
                {
                    ended = true;
                }

                if (!ended)
                {
                    await Task.Delay(100); // pause-allowed: polls for the ended job's process to leave the system, up to 5 s
                }
            }

            Assert.True(ended, "the process the command left behind is still alive");
            Assert.False(outside.HasExited, "a process outside the command was ended");
        }
        finally
        {
            outside.Kill();
        }
    }

    [Fact]
    public void A_foreign_process_is_named_with_a_short_command_line_and_its_parent_and_no_secret_argument()
    {
        var msbuild = new ListedProcess("dotnet", 23536, "/usr/share/dotnet/sdk/9.0/MSBuild.dll /nodemode:1 /nodeReuse:true", 24036, null, null, false);
        var compiler = new ListedProcess("dotnet", 12564, "\"C:\\Program Files\\dotnet\\dotnet.exe\" \"C:\\Program Files\\dotnet\\sdk\\9.0\\Roslyn\\bincore\\VBCSCompiler.dll\"", null, null);
        var live = Directory.CreateTempSubdirectory("worktrees-live");
        var host = new ListedProcess("testhost", 9188, null, 5932, live.FullName, null, false);
        var long1 = new ListedProcess("dotnet", 1, "dotnet " + new string('x', 300), null, null);
        var secret = new ListedProcess("dotnet", 2, "dotnet build /p:Password=hunter2 --token abc123 \"C:\\src\\Autopilot.slnx\" -p:Key=C:\\x\\y.dll", null, null);

        Assert.Equal("MSBuild.dll /nodemode:1", DotnetProcesses.ShortCommand(msbuild));
        Assert.Equal("VBCSCompiler.dll", DotnetProcesses.ShortCommand(compiler));
        Assert.Equal(DotnetProcesses.CommandLineLimit + 3, DotnetProcesses.ShortCommand(long1).Length);
        Assert.Equal("build Autopilot.slnx", DotnetProcesses.ShortCommand(secret));

        var line = MachineSnapshot.DescribeProcesses([msbuild, compiler, host]);
        Assert.Equal(
            "dotnet 23536 (worktree unknown; MSBuild.dll /nodemode:1; parent 24036), "
            + "dotnet 12564 (worktree unknown; VBCSCompiler.dll), " + $"testhost 9188 ({live.FullName}; testhost; parent 5932)",
            line);
        Assert.Equal("none", MachineSnapshot.DescribeProcesses([]));
        live.Delete();
    }

    [Fact]
    public void A_worktree_path_with_spaces_stays_whole()
    {
        Assert.Equal(
            "C:\\Users\\John Doe\\AppData\\autopilot\\worktrees\\demo\\1264",
            DotnetProcesses.WorktreeOf("\"C:\\Users\\John Doe\\AppData\\autopilot\\worktrees\\demo\\1264\\obj\\a.dll\" /nodemode:1"));
        Assert.Equal("/home/me/autopilot/worktrees/demo/7", DotnetProcesses.WorktreeOf("dotnet /home/me/autopilot/worktrees/demo/7/bin/a.dll"));
        Assert.Null(DotnetProcesses.WorktreeOf("dotnet build Autopilot.slnx"));
    }

    [Fact]
    public void A_process_with_a_live_owner_is_never_an_orphan_and_a_real_leftover_is()
    {
        var root = Directory.CreateTempSubdirectory("orphans");
        try
        {
            var tree = Directory.CreateDirectory(Path.Combine(root.FullName, "worktrees", "demo", "1264")).FullName;
            var gone = Path.Combine(root.FullName, "worktrees", "demo", "1188");

            // A worker node under the build of a running gate: its parent is alive.
            var worker = new ListedProcess("dotnet", 2, "/sdk/MSBuild.dll /nodemode:1", 1, null, null, true);
            // `dotnet build Autopilot.slnx` with a relative path: no worktree in its command line, but its folder is one, and its parent is gone.
            var relative = new ListedProcess("dotnet", 3, "dotnet build Autopilot.slnx", 9, null, Path.Combine(tree, "src"), false);
            // Nothing can be read about the owner.
            var unknown = new ListedProcess("dotnet", 4, null, null, null, null, null);
            // A removed worktree whose owner is alive still has an owner.
            var aliveRemoved = new ListedProcess("dotnet", 5, null, 9, gone, null, true);
            // Real leftovers: the parent is gone, and the worktree is gone or never named.
            var leftover = new ListedProcess("dotnet", 6, "/sdk/MSBuild.dll /nodemode:1", 1, null, null, false);
            var removed = new ListedProcess("testhost", 7, null, 1, gone, null, false);

            Assert.Equal([leftover, removed], DotnetProcesses.Orphans([worker, relative, unknown, aliveRemoved, leftover, removed]));
        }
        finally
        {
            root.Delete(true);
        }
    }
}
