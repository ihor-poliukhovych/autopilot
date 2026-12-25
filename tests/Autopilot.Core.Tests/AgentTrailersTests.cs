using Autopilot.Core.Config;
using Autopilot.Core.Git;

namespace Autopilot.Core.Tests;

public sealed class AgentTrailersTests
{
    [Fact]
    public void Removes_co_authored_by_and_generated_with_lines_and_keeps_the_rest()
    {
        var message = "feat: add x\n\nRefs: #5\n\n🤖 Generated with [Tool](https://x)\n\nCo-Authored-By: Bot <bot@x.com>\n";
        Assert.Equal("feat: add x\n\nRefs: #5", AgentTrailers.Strip(message));
    }

    [Fact]
    public void A_message_without_trailers_is_returned_unchanged()
    {
        var message = "fix: a\n\nRefs: #1\n";
        Assert.Equal(message, AgentTrailers.Strip(message));
    }

    [Fact]
    public void The_first_line_is_never_removed() => Assert.Equal("Generated with care", AgentTrailers.Strip("Generated with care"));

    [Fact]
    public void The_setting_is_off_by_default() => Assert.False(new AutopilotConfig().StripAgentTrailers);

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task The_git_client_strips_only_when_the_setting_is_on(bool strip, bool expectTrailer)
    {
        var dir = Path.Combine(Path.GetTempPath(), "trailers-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Run(dir, "init", "-q");
            File.WriteAllText(Path.Combine(dir, "a.txt"), "a");
            var git = new GitClient(dir) { StripAgentTrailers = strip };
            await git.CommitAllAsync(dir, "feat: a\n\nCo-Authored-By: Bot <b@x.com>");
            var log = Run(dir, "log", "-1", "--format=%B");
            Assert.Equal(expectTrailer, log.Contains("Co-Authored-By", StringComparison.Ordinal));
        }
        finally
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)) { File.SetAttributes(f, FileAttributes.Normal); }
            Directory.Delete(dir, true);
        }
    }

    private static string Run(string dir, params string[] args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("git") { WorkingDirectory = dir, RedirectStandardOutput = true };
        foreach (var a in args) { psi.ArgumentList.Add(a); }
        using var p = Autopilot.Core.Process.GitExecutable.Start(psi)!;
        var o = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return o;
    }
}
