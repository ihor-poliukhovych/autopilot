using Autopilot.Cli.Commands;
using Autopilot.Core.Config;

namespace Autopilot.Cli.Tests;

/// <summary>Task 900: doctor suggests removing a prompt schedule that only calls <c>task close-merged</c>; the built-in released check replaced it.</summary>
public sealed class DoctorCloseMergedScheduleTests
{
    private static async Task<IReadOnlyList<CheckResult>> DoctorAsync(IReadOnlyList<string> schedules)
    {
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
            CloseMergedSchedules = schedules,
            ProjectKey = "demo",
        };
        return await DoctorCommand.RunChecksAsync(repo.Root, options, new StringWriter(), CancellationToken.None);
    }

    [Fact]
    public async Task An_existing_close_merged_schedule_gets_a_warning_with_the_remove_command()
    {
        var results = await DoctorAsync(["close-merged"]);

        var warning = Assert.Single(results, r => r.Name == "close-merged schedule");
        Assert.Equal(CheckStatus.Warn, warning.Status);
        Assert.Equal("autopilot schedule remove close-merged --project demo", warning.Fix);
    }

    [Fact]
    public async Task Without_such_a_schedule_doctor_says_nothing_about_it()
    {
        Assert.DoesNotContain(await DoctorAsync([]), r => r.Name == "close-merged schedule");
    }
}
