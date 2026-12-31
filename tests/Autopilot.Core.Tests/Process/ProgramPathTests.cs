using System.ComponentModel;
using System.Diagnostics;
using Autopilot.Core.Config;
using Autopilot.Core.Git;
using Autopilot.Core.Process;
using Autopilot.Core.Tasks;
using Autopilot.Core.Workspace;
using Autopilot.TestSupport;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Process;

/// <summary>ADR 0338: a program given by name is found in the absolute folders of the PATH, not in the current folder.</summary>
[Collection(ProcessStateCollection.Name)]
public sealed class ProgramPathTests
{
    private static async Task<string> RunAsync(string name, string folder) =>
        (await ProcessRunner.RunAsync(name, ["--version"], folder, TimeSpan.FromSeconds(60))).Output.Trim();

    [Theory]
    [InlineData("git")]
    [InlineData("gh")]
    [InlineData("dotnet")]
    public async Task The_program_of_the_path_is_started_when_the_current_folder_has_a_file_of_that_name(string name)
    {
        using var programs = new ProgramsOnPath();
        ProgramsOnPath.Write(programs.Bin, name, "from-path");
        ProgramsOnPath.Write(programs.Here, name, "from-current-folder");

        Assert.Equal("from-path", await RunAsync(name, programs.Here));
        Assert.Equal("from-path", await RunAsync(name, programs.Elsewhere));

        // The same for a start that does not go through the runner.
        using var process = ProcessStarter.Start(new ProcessStartInfo(name) { RedirectStandardOutput = true, UseShellExecute = false })!;
        Assert.Equal("from-path", (await process.StandardOutput.ReadToEndAsync()).Trim());
        await process.WaitForExitAsync();
    }

    [Theory]
    [InlineData("git")]
    [InlineData("gh")]
    [InlineData("dotnet")]
    public async Task A_file_or_folder_of_that_name_that_cannot_be_started_is_passed_over(string name)
    {
        using var programs = new ProgramsOnPath();
        ProgramsOnPath.Write(programs.Here, name, "from-current-folder", executable: false);
        var earlier = Directory.CreateDirectory(Path.Combine(programs.Elsewhere, "earlier")).FullName;
        var folder = Directory.CreateDirectory(Path.Combine(programs.Elsewhere, "folder")).FullName;
        ProgramsOnPath.Write(programs.Bin, name, "from-path");
        if (!OperatingSystem.IsWindows())
        {
            ProgramsOnPath.Write(earlier, name, "not-executable", executable: false);
        }

        Directory.CreateDirectory(Path.Combine(folder, name));
        Environment.SetEnvironmentVariable("PATH", string.Join(Path.PathSeparator, earlier, folder, programs.Bin));

        Assert.Equal("from-path", await RunAsync(name, programs.Here));
    }

    [Fact]
    public async Task The_git_of_the_path_answers_the_git_client_whatever_the_current_folder_holds()
    {
        using var programs = new ProgramsOnPath();
        ProgramsOnPath.Write(programs.Bin, "git", "from-path");
        Assert.Equal("from-path", (await GitClient.RunAsync(programs.Elsewhere, ["--version"], CancellationToken.None)).Output.Trim());

        ProgramsOnPath.Write(programs.Here, "git", "from-current-folder");
        Assert.Equal("from-path", (await GitClient.RunAsync(programs.Elsewhere, ["--version"], CancellationToken.None)).Output.Trim());
    }

    [Fact]
    public async Task A_program_that_is_not_on_the_path_gives_a_message_that_names_it()
    {
        using var programs = new ProgramsOnPath();
        ProgramsOnPath.Write(programs.Here, "gh", "from-current-folder");

        var result = await ProcessRunner.RunAsync("gh", ["--version"], programs.Here);
        Assert.Equal(-1, result.ExitCode);
        Assert.Equal("Could not start 'gh': the program 'gh' was not found in the folders of the PATH.", result.StandardError);

        var error = Assert.Throws<Win32Exception>(() => ProcessStarter.Start(new ProcessStartInfo("gh")));
        Assert.Contains("'gh' was not found", error.Message);
    }

    [Fact]
    public async Task A_change_of_the_path_or_of_the_installed_program_counts_at_the_next_start()
    {
        using var programs = new ProgramsOnPath();
        var first = ProgramsOnPath.Write(programs.Bin, "gh", "first");
        Assert.Equal("first", await RunAsync("gh", programs.Here));

        File.Delete(first);
        ProgramsOnPath.Write(programs.Elsewhere, "gh", "second");
        Environment.SetEnvironmentVariable("PATH", programs.Bin + Path.PathSeparator + programs.Elsewhere);
        Assert.Equal("second", await RunAsync("gh", programs.Here));
    }

    [Fact]
    public async Task A_path_a_person_wrote_is_started_as_it_is()
    {
        using var programs = new ProgramsOnPath();
        ProgramsOnPath.Write(programs.Bin, "gh", "from-path");
        var own = ProgramsOnPath.Write(programs.Elsewhere, "gh", "own");

        Assert.Equal("own", await RunAsync(own, programs.Here));
        var info = new ProcessStartInfo(own);
        ProgramPath.Apply(info);
        Assert.Equal(own, info.FileName);

        info.FileName = "./tools/gh";
        ProgramPath.Apply(info);
        Assert.Equal("./tools/gh", info.FileName);
    }

    [Fact]
    public async Task The_check_command_of_a_project_comes_from_the_path_or_from_the_project_folder_it_names()
    {
        using var programs = new ProgramsOnPath();
        var workspace = new Ws(Path.Combine(programs.Elsewhere, "ws"));
        var repo = Path.Combine(programs.Elsewhere, "repo");
        Directory.CreateDirectory(Path.Combine(repo, ".git"));
        new ProjectRegistry(workspace).Add(new NewProject("shop", repo));
        var tasks = new LocalTaskService(workspace, "shop");
        var number = tasks.Add("Ship it", "", ["deployed:dev"]).Number;
        ProgramsOnPath.Write(programs.Bin, "smoke", "from-path");
        ProgramsOnPath.Write(programs.Here, "smoke", "from-current-folder & exit 3");
        ProgramsOnPath.Write(repo, "smoke", "from-repository & exit 3");
        var inProject = Path.GetFileName(ProgramsOnPath.Write(repo, "own", "own"));

        async Task<bool> Passes(string program) =>
            (await new VerifyCheckRunner(tasks, new VerifyConfig
            {
                Environments = ["dev"],
                CheckCommand = new Dictionary<string, VerifyCheckCommand> { ["dev"] = new() { Args = [program, "dev"], TimeoutSeconds = 60 } },
            }, repo).RunAsync(number, "dev", CancellationToken.None)).Passed;

        Assert.True(await Passes("smoke"));
        // A relative path is a file of the project, also when Autopilot itself runs in another folder.
        Assert.True(await Passes("./" + inProject));
        Assert.False(await Passes("missing-program"));
        Assert.Contains("'missing-program' was not found", VerifyCheckRunner.FailureText(tasks, number, "dev"));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    [Theory]
    [InlineData("python")]
    [InlineData("uv")]
    public async Task The_version_of_a_tool_comes_from_the_path_and_not_from_the_project_folder(string tool)
    {
        using var programs = new ProgramsOnPath();
        Task<ProcessResult> Ask() => ToolVersion.RunAsync(tool + " --version", programs.Here, TimeSpan.FromSeconds(60), CancellationToken.None);
        ProgramsOnPath.Write(programs.Here, tool, "from-project");
        Assert.False((await Ask()).Succeeded);

        ProgramsOnPath.Write(programs.Bin, tool, "from-path");
        Assert.Equal("from-path", (await Ask()).Output.Trim());
    }

    [Fact]
    public async Task A_command_line_of_a_project_still_runs_a_script_of_its_own_folder()
    {
        using var programs = new ProgramsOnPath();
        var script = Path.GetFileName(ProgramsOnPath.Write(programs.Elsewhere, "build", "built"));

        var result = await ShellRunner.RunAsync(OperatingSystem.IsWindows() ? script : "./" + script, programs.Elsewhere, TimeSpan.FromSeconds(60));

        Assert.Equal("built", result.Output.Trim());
    }

    // The rules of both systems, on any system.
    private static string? Find(bool windows, string name, string path, params string[] files) =>
        ProgramPath.Find(name, path, ".COM;.EXE;.BAT;.CMD;.JS", windows, f => files.Contains(f, StringComparer.OrdinalIgnoreCase), windows ? [@"C:\Windows\System32"] : []);

    [Fact]
    public void Unix_searches_the_absolute_folders_in_their_order()
    {
        Assert.Equal("/b/git", Find(false, "git", ":.:rel/bin:/a:/b/:/c", "./git", "git", "rel/bin/git", "/b/git", "/c/git"));
        Assert.Null(Find(false, "git", ":.:rel", "./git", "git", "rel/git", "/git"));
        Assert.Null(Find(false, "./git", "/a", "/a/./git"));
    }

    [Fact]
    public void Windows_searches_its_own_folder_then_the_absolute_folders_and_prefers_an_exe()
    {
        Assert.Equal(@"D:\b\gh.exe", Find(true, "gh", @".;;C:rel;\rooted;D:\a;""D:\b""", @".\gh.exe", @"C:rel\gh.exe", @"\rooted\gh.exe", @"D:\a\gh.cmd", @"D:\b\gh.exe"));
        Assert.Equal(@"D:\a\npm.CMD", Find(true, "npm", @"D:\a", @"D:\a\npm", @"D:\a\npm.js", @"D:\a\npm.cmd"));
        Assert.Equal(@"D:\a\npm.cmd", Find(true, "npm.cmd", @"D:\a", @"D:\a\npm.cmd"));
        Assert.Equal(@"C:\Windows\System32\cmd.exe", Find(true, "cmd.exe", @"D:\a", @"D:\a\cmd.exe", @"C:\Windows\System32\cmd.exe"));
        Assert.Null(Find(true, "npm", @"D:\a", @"D:\a\npm", @"D:\a\npm.js"));
        Assert.Null(Find(true, "C:git", @"D:\a", @"D:\a\C:git.exe"));
    }

    [Fact]
    public void The_version_check_takes_the_program_a_windows_shell_would()
    {
        const string path = @".;D:\shims;D:\WindowsApps";
        string[] files = [@".\python.exe", @"D:\shims\python.bat", @"D:\WindowsApps\python.exe"];
        string? Ask(bool asShell) => ProgramPath.Find("python", path, ".COM;.EXE;.BAT;.CMD", true, f => files.Contains(f, StringComparer.OrdinalIgnoreCase), [@"C:\Windows\System32"], asShell);

        Assert.Equal(@"D:\shims\python.bat", Ask(asShell: true), ignoreCase: true);
        Assert.Equal(@"D:\WindowsApps\python.exe", Ask(asShell: false));
    }

    [Theory]
    [InlineData(true, false, @"D:\a\npm.cmd", true)]
    [InlineData(true, false, @"D:\a\python.BAT", true)]
    [InlineData(true, false, @"D:\a\gh.exe", false)]
    [InlineData(true, true, @"D:\a\npm.cmd", false)]
    [InlineData(false, false, "/a/npm.cmd", false)]
    public void Only_a_batch_file_that_windows_starts_directly_gets_the_setting(bool windows, bool useShellExecute, string path, bool expected) =>
        Assert.Equal(expected, ProgramPath.HidesCurrentFolder(windows, useShellExecute, path));

    [Fact]
    public void A_relative_path_that_is_not_in_the_project_is_not_looked_up_elsewhere()
    {
        using var programs = new ProgramsOnPath();
        Directory.CreateDirectory(Path.Combine(programs.Here, "scripts"));
        ProgramsOnPath.Write(Path.Combine(programs.Here, "scripts"), "smoke", "from-current-folder");

        Assert.Equal(Path.Combine(Path.GetFullPath(programs.Elsewhere), "scripts", "smoke"), ProgramPath.InFolder("scripts/smoke", programs.Elsewhere));
        Assert.Equal("smoke", ProgramPath.InFolder("smoke", programs.Elsewhere));
    }

    [Theory]
    [InlineData("npm", @"D:\a\npm.cmd", "run build", false)]
    [InlineData("npm", @"D:\a\npm.cmd", "a&b", true)]
    [InlineData("npm", @"D:\a\npm.cmd", "%PATH%", true)]
    [InlineData("npm.cmd", @"D:\a\npm.cmd", "%PATH%", false)]
    [InlineData("gh", @"D:\a\gh.exe", "a&b", false)]
    public void A_batch_file_found_for_a_plain_name_takes_only_plain_arguments(string name, string path, string argument, bool refused) =>
        Assert.Equal(refused, ProgramPath.IsUnsafeForBatch(name, path, [argument]));
}
