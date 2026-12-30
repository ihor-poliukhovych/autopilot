using Autopilot.Cli.Commands;
using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

/// <summary>Task 1326: <c>autopilot doctor</c> and the installed systemd unit of the UI (KillMode=process keeps the pool and jobs on a restart).</summary>
public sealed class DoctorUiUnitTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
    }

    private string UnitFile => Path.Combine(_temp.Combine("home"), ".config", "systemd", "user", "autopilot-ui.service");

    private void WriteUnit(string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(UnitFile)!);
        File.WriteAllText(UnitFile, content);
    }

    private async Task<(int Exit, string[] Lines)> DoctorAsync(AutostartSystem system, TestRepo repo, bool withProject = true)
    {
        var output = new StringWriter();
        var context = new CliContext(TextReader.Null, output, new StringWriter())
        {
            DoctorChecksTools = false,
            AutostartSystem = system,
            UserFolders = (_temp.Combine("home"), _temp.Combine("appdata")),
        };
        string[] args = withProject
            ? ["doctor", "--project", "demo", "--skip-build", "--workspace", _temp.Combine("ws")]
            : ["doctor", "--skip-build", "--workspace", _temp.Combine("ws")];
        var exit = await CliApp.RunAsync(args, context);
        return (exit, output.ToString().ReplaceLineEndings("\n").Split('\n'));
    }

    [Fact]
    public async Task Doctor_warns_about_a_unit_without_KillMode_process_with_the_repair_and_keeps_the_exit_code()
    {
        using var repo = await TestRepo.CreateAsync();
        Assert.Equal(0, await CliApp.RunAsync(["project", "add", "demo", "--repo", repo.Root, "--workspace", _temp.Combine("ws")], new CliContext(TextReader.Null, new StringWriter(), new StringWriter()) { DoctorChecksTools = false }));
        // No unit installed: no line.
        var (baseline, none) = await DoctorAsync(AutostartSystem.SystemdUser, repo);
        Assert.DoesNotContain(none, l => l.Contains("ui unit", StringComparison.Ordinal));

        // An old unit: a warning that names the file and repairs it with the workspace the unit serves.
        WriteUnit("[Unit]\nDescription=Autopilot web UI\n\n[Service]\nExecStart=/bin/autopilot ui --no-open --workspace \"/data/my ws\"\nRestart=on-failure\n");
        var warned = await DoctorAsync(AutostartSystem.SystemdUser, repo);
        var warning = Assert.Single(warned.Lines, l => l.Contains("ui unit", StringComparison.Ordinal));
        Assert.StartsWith("WARN", warning, StringComparison.Ordinal);
        Assert.Contains(UnitFile, warning, StringComparison.Ordinal);
        Assert.Contains("KillMode=process", warning, StringComparison.Ordinal);
        Assert.Contains(warned.Lines, l => l.Trim() == "Fix: autopilot ui install --workspace '/data/my ws'");

        // The repair is shell-safe: &, ; and $ stay inside single quotes.
        WriteUnit("[Service]\nExecStart=/bin/autopilot ui --no-open --workspace /data/a&b\n");
        Assert.Contains((await DoctorAsync(AutostartSystem.SystemdUser, repo)).Lines, l => l.Trim() == "Fix: autopilot ui install --workspace '/data/a&b'");

        // doctor without --project still names the old unit.
        WriteUnit("[Service]\nExecStart=/bin/autopilot ui --no-open\n");
        var plain = await DoctorAsync(AutostartSystem.SystemdUser, repo, withProject: false);
        Assert.Contains(plain.Lines, l => l.StartsWith("WARN", StringComparison.Ordinal) && l.Contains("ui unit", StringComparison.Ordinal));
        Assert.Contains(plain.Lines, l => l.Trim() == "Fix: autopilot ui install");

        // A drop-in that sets another KillMode is named, not the unit file.
        WriteUnit("[Service]\nExecStart=/bin/autopilot ui\nKillMode=process\n");
        Directory.CreateDirectory(UnitFile + ".d");
        File.WriteAllText(Path.Combine(UnitFile + ".d", "x.conf"), "[Service]\nKillMode=control-group\n");
        var dropIn = Assert.Single((await DoctorAsync(AutostartSystem.SystemdUser, repo)).Lines, l => l.Contains("ui unit", StringComparison.Ordinal));
        Assert.Contains("drop-in", dropIn, StringComparison.Ordinal);
        File.Delete(Path.Combine(UnitFile + ".d", "x.conf"));
        Assert.Equal(baseline, warned.Exit);

        // Without --workspace in ExecStart the repair is the plain command.
        WriteUnit("[Service]\nExecStart=/bin/autopilot ui --no-open\n");
        Assert.Contains((await DoctorAsync(AutostartSystem.SystemdUser, repo)).Lines, l => l.Trim() == "Fix: autopilot ui install");

        // KillMode=process in the unit: OK.
        WriteUnit("[Service]\nExecStart=/bin/autopilot ui\nKillMode=process\n");
        var ok = await DoctorAsync(AutostartSystem.SystemdUser, repo);
        Assert.Contains(ok.Lines, l => l.StartsWith("OK", StringComparison.Ordinal) && l.Contains("ui unit", StringComparison.Ordinal) && l.Contains(UnitFile, StringComparison.Ordinal));
        Assert.Equal(baseline, ok.Exit);

        // A drop-in of autopilot-ui.service.d is read too.
        WriteUnit("[Service]\nExecStart=/bin/autopilot ui\n");
        Directory.CreateDirectory(UnitFile + ".d");
        File.WriteAllText(Path.Combine(UnitFile + ".d", "override.conf"), "[Service]\nKillMode=process\n");
        Assert.Contains((await DoctorAsync(AutostartSystem.SystemdUser, repo)).Lines, l => l.StartsWith("OK", StringComparison.Ordinal) && l.Contains("ui unit", StringComparison.Ordinal));

        // Windows and macOS: no line, with the unit file there or not.
        foreach (var system in new[] { AutostartSystem.WindowsStartup, AutostartSystem.Launchd })
        {
            Assert.DoesNotContain((await DoctorAsync(system, repo)).Lines, l => l.Contains("ui unit", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task Doctor_warns_and_goes_on_when_the_unit_cannot_be_read()
    {
        using var repo = await TestRepo.CreateAsync();
        Assert.Equal(0, await CliApp.RunAsync(["project", "add", "demo", "--repo", repo.Root, "--workspace", _temp.Combine("ws")], new CliContext(TextReader.Null, new StringWriter(), new StringWriter()) { DoctorChecksTools = false }));
        WriteUnit("[Service]\nExecStart=/bin/autopilot ui\n");
        Directory.CreateDirectory(UnitFile + ".d");
        try
        {
            // A drop-in that is a link to nothing: listed, but it cannot be read.
            File.CreateSymbolicLink(Path.Combine(UnitFile + ".d", "gone.conf"), Path.Combine(_temp.Combine("home"), "missing"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return; // no right to create links on this machine
        }

        var (_, lines) = await DoctorAsync(AutostartSystem.SystemdUser, repo);

        var warning = Assert.Single(lines, l => l.Contains("ui unit", StringComparison.Ordinal));
        Assert.StartsWith("WARN", warning, StringComparison.Ordinal);
        Assert.Contains("cannot be read", warning, StringComparison.Ordinal);
        Assert.Contains(lines, l => l.Contains("check(s) failed", StringComparison.Ordinal) || l.Contains("All checks passed", StringComparison.Ordinal));
    }
}
