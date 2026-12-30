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

    [Fact]
    public void A_foreign_process_is_named_with_a_short_command_line_and_its_parent()
    {
        var msbuild = new ListedProcess("dotnet", 23536, "/usr/share/dotnet/sdk/9.0/MSBuild.dll /nodemode:1 /nodeReuse:true", 24036, null);
        var compiler = new ListedProcess("dotnet", 12564, "\"C:\\Program Files\\dotnet\\dotnet.exe\" \"C:\\Program Files\\dotnet\\sdk\\9.0\\Roslyn\\bincore\\VBCSCompiler.dll\"", null, null);
        var live = Directory.CreateTempSubdirectory("worktrees-live");
        var host = new ListedProcess("testhost", 9188, null, 5932, live.FullName);
        var gone = new ListedProcess("testhost", 9189, null, null, Path.Combine(live.FullName, "removed", "1188"));
        var long1 = new ListedProcess("dotnet", 1, "dotnet " + new string('x', 300), null, null);

        Assert.Equal("MSBuild.dll /nodemode:1 /nodeReuse:true", DotnetProcesses.ShortCommand(msbuild));
        Assert.Equal("VBCSCompiler.dll", DotnetProcesses.ShortCommand(compiler));
        Assert.Equal(DotnetProcesses.CommandLineLimit + 3, DotnetProcesses.ShortCommand(long1).Length);

        var line = MachineSnapshot.DescribeProcesses([msbuild, compiler, host]);
        Assert.Equal(
            "dotnet 23536 (worktree unknown; MSBuild.dll /nodemode:1 /nodeReuse:true; parent 24036), "
            + "dotnet 12564 (worktree unknown; VBCSCompiler.dll), " + $"testhost 9188 ({live.FullName}; testhost; parent 5932)",
            line);
        Assert.Equal("none", MachineSnapshot.DescribeProcesses([]));
        // A process whose worktree folder no longer exists is an orphan too.
        Assert.Equal([msbuild, compiler, gone], DotnetProcesses.Orphans([msbuild, compiler, host, gone]));
        live.Delete();
    }
}
