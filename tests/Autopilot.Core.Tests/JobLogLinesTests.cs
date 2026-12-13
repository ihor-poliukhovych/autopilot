using Autopilot.Core.Jobs;

namespace Autopilot.Core.Tests;

public sealed class JobLogLinesTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void The_sign_in_line_is_not_a_progress_line()
    {
        Assert.Null(JobLogWriter.StepOf(JobLogLines.SignIn("77", "triage", "work")));
        Assert.Equal("implementer", JobLogWriter.StepOf("77: implementer"));
    }

    [Fact]
    public void The_step_after_an_agent_run_is_still_the_progress_step()
    {
        var steps = new List<string>();
        using (var log = new JobLogWriter(Path.Combine(_folder, "log.txt"), steps.Add))
        {
            log.WriteLine("77: triage");
            log.WriteLine(JobLogLines.SignIn("77", "triage", "work"));
        }

        Assert.Equal(["triage"], steps);
        Assert.Contains("Claude sign-in \"work\"", File.ReadAllText(Path.Combine(_folder, "log.txt")), StringComparison.Ordinal);
    }
}
