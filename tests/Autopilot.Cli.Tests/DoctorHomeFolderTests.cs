using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>Task 923: doctor warns when the workspace home folder (ADR 0129) exists but cannot be read.</summary>
public sealed class DoctorHomeFolderTests : IDisposable
{
    private readonly string _temp = Path.Combine(Path.GetTempPath(), "autopilot-doctor-home-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        var home = Path.Combine(_temp, "home");
        if (Directory.Exists(home) && (File.GetAttributes(home) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(home, false); // the link itself, never what it points to
        }

        if (Directory.Exists(_temp)) Directory.Delete(_temp, true);
    }

    // A link instead of a folder is something Load refuses to read.
    private string LinkedHome()
    {
        var target = Path.Combine(_temp, "elsewhere");
        Directory.CreateDirectory(target);
        var home = Path.Combine(_temp, "home");
        try
        {
            if (OperatingSystem.IsWindows())
            {
                // A junction needs no special right, unlike a symbolic link.
                using var mk = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{home}\" \"{target}\"") { CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
                mk.WaitForExit();
                return Directory.Exists(home) ? home : string.Empty;
            }

            Directory.CreateSymbolicLink(home, target);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            return string.Empty;
        }

        return home;
    }

    [Fact]
    public void A_missing_folder_and_a_readable_one_give_no_check()
    {
        Assert.Null(DoctorCommand.HomeFolderCheck(null, Path.Combine(_temp, "none")));
        var home = Path.Combine(_temp, "home");
        Directory.CreateDirectory(Path.Combine(home, "knowledge"));
        File.WriteAllText(Path.Combine(home, "AGENTS.md"), "Short sentences.\n");
        Assert.Null(DoctorCommand.HomeFolderCheck(null, home));
    }

    [Fact]
    public void A_home_folder_that_is_a_link_is_a_warning_with_a_fix()
    {
        var home = LinkedHome();
        if (home.Length == 0)
        {
            return; // no right to create links on this machine
        }

        var check = DoctorCommand.HomeFolderCheck(null, home);

        Assert.NotNull(check);
        Assert.Equal(CheckStatus.Warn, check.Status);
        Assert.Equal("home folder", check.Name);
        Assert.Contains("link", check.Detail, StringComparison.Ordinal);
        Assert.False(string.IsNullOrWhiteSpace(check.Fix));
    }

    [Fact]
    public void Doctor_warns_about_a_stay_human_list_wider_than_secrets_and_paid_only_in_Autopilot_mode()
    {
        var unset = ConfigLoader.Parse("{}");
        var wide = ConfigLoader.Parse("""{ "pool": { "master": { "stayHuman": ["secrets", "rules"] } } }""");
        var narrow = ConfigLoader.Parse("""{ "pool": { "master": { "stayHuman": ["paid"] } } }""");

        Assert.Null(DoctorCommand.StayHumanCheck(unset, true));
        Assert.Null(DoctorCommand.StayHumanCheck(narrow, true));
        Assert.Null(DoctorCommand.StayHumanCheck(wide, false));
        Assert.Null(DoctorCommand.StayHumanCheck(unset, false));
        var warn = DoctorCommand.StayHumanCheck(wide, true);
        Assert.Equal(CheckStatus.Warn, warn!.Status);
        Assert.Contains("rules", warn.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void Doctor_warns_that_the_usage_stop_is_not_active_when_stopAtUsagePercent_is_set()
    {
        Assert.Null(DoctorCommand.UsageStopCheck(null));
        foreach (var json in new[] { "{}", """{ "pool": { "budget": { "stopAtUsagePercent": 80 } } }""" })
        {
            var byDefault = DoctorCommand.UsageStopCheck(ConfigLoader.Parse(json));
            Assert.Equal(CheckStatus.Warn, byDefault!.Status);
            Assert.Contains("not active", byDefault.Detail, StringComparison.Ordinal);
        }

        var warn = DoctorCommand.UsageStopCheck(ConfigLoader.Parse("""{ "pool": { "budget": { "stopAtUsagePercent": 60 } } }"""));
        Assert.Equal(CheckStatus.Warn, warn!.Status);
        Assert.Equal("pool.budget.stopAtUsagePercent", warn.Name);
        Assert.Contains("not active", warn.Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_project_with_home_false_is_not_warned()
    {
        var home = LinkedHome();
        if (home.Length == 0)
        {
            return;
        }

        Assert.Null(DoctorCommand.HomeFolderCheck(new AutopilotConfig { Home = false }, home));
    }

    [Fact]
    public async Task Doctor_prints_the_warning_and_does_not_fail()
    {
        var home = LinkedHome();
        if (home.Length == 0)
        {
            return;
        }

        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/App.cs"] = "class App { }\n" });
        Assert.Equal(0, await CliApp.RunAsync(["init", "--project", repo.Root], new CliContext(TextReader.Null, new StringWriter(), new StringWriter())));
        ConfigLoader.Save(ConfigLoader.Load(repo.Root) with { Commands = new CommandsConfig { Build = "echo built", Test = "echo tested" } }, repo.Root);
        var options = new DoctorOptions
        {
            SkipBuild = true,
            CheckTools = false,
            WorktreeRoot = repo.WorktreeRoot,
            AppContainerDetector = () => false,
            GitConfigReader = (_, _, _) => Task.FromResult<string?>("true"),
            HomeFolder = home,
        };

        var output = new StringWriter();
        var results = await DoctorCommand.RunChecksAsync(repo.Root, options, output, CancellationToken.None);

        var warning = Assert.Single(results, r => r.Name == "home folder");
        Assert.Equal(CheckStatus.Warn, warning.Status);
        Assert.Contains("WARN", output.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(results, r => r.Status == CheckStatus.Fail && r.Name == "home folder");
    }
}
