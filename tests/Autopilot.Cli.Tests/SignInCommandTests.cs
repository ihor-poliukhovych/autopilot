using Autopilot.ClaudeCode;
using Autopilot.Cli.Commands;
using Autopilot.Core.Workspace;

namespace Autopilot.Cli.Tests;

/// <summary><c>autopilot sign-in</c> and the doctor lines per sign-in (ADR 0074).</summary>
public sealed class SignInCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "ap-signin-" + Guid.NewGuid().ToString("N"));

    public SignInCommandTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Ws => Path.Combine(_root, "ws");

    private async Task<(int Exit, string Out)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var context = new CliContext(TextReader.Null, output, output) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", Ws], context);
        return (exit, output.ToString());
    }

    [Fact]
    public async Task With_none_added_the_default_sign_in_is_listed()
    {
        var (exit, text) = await RunAsync("sign-in", "list");

        Assert.Equal(0, exit);
        Assert.Contains("default", text, StringComparison.Ordinal);
        Assert.Contains("No sign-in was added", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_second_sign_in_is_added_survives_a_new_start_and_is_removed()
    {
        var folder = Path.Combine(_root, "claude-work");

        Assert.Equal(0, (await RunAsync("sign-in", "add", "work", "--config-dir", folder)).Exit);

        // Every command opens the workspace anew, as after a restart.
        var (_, listed) = await RunAsync("sign-in", "list");
        Assert.Contains("work", listed, StringComparison.Ordinal);
        Assert.Contains(folder, listed, StringComparison.Ordinal);
        Assert.DoesNotContain("No sign-in was added", listed, StringComparison.Ordinal);

        Assert.Equal(0, (await RunAsync("sign-in", "remove", "work")).Exit);
        var (_, after) = await RunAsync("sign-in", "list");
        Assert.Contains("No sign-in was added", after, StringComparison.Ordinal);
        Assert.NotEqual(0, (await RunAsync("sign-in", "remove", "work")).Exit);
    }

    [Fact]
    public async Task A_duplicate_name_a_duplicate_folder_and_a_relative_folder_are_refused()
    {
        var folder = Path.Combine(_root, "a");
        await RunAsync("sign-in", "add", "one", "--config-dir", folder);

        Assert.NotEqual(0, (await RunAsync("sign-in", "add", "one", "--config-dir", Path.Combine(_root, "b"))).Exit);
        Assert.NotEqual(0, (await RunAsync("sign-in", "add", "two", "--config-dir", folder)).Exit);
        Assert.NotEqual(0, (await RunAsync("sign-in", "add", "three", "--config-dir", "relative")).Exit);
        Assert.NotEqual(0, (await RunAsync("sign-in", "add", "default", "--config-dir", Path.Combine(_root, "c"))).Exit);
        Assert.Single(new ClaudeSignIns(new WorkspaceSettings(new Workspace(Ws))).Configured());
    }

    [Fact]
    public async Task Doctor_prints_one_line_per_sign_in_signed_in_or_not()
    {
        var signIns = new[] { new ClaudeSignIn("a", Path.Combine(_root, "a")), new ClaudeSignIn("b", Path.Combine(_root, "b")) };
        using var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["src/App.cs"] = "class App { }\n" });
        var output = new StringWriter();

        var results = await DoctorCommand.RunChecksAsync(repo.Root,
            new DoctorOptions
            {
                SkipBuild = true,
                CheckTools = false,
                WorktreeRoot = repo.WorktreeRoot,
                SignIns = signIns,
                SignInChecker = (s, _) => Task.FromResult(s.Name == "a"
                    ? new ClaudeAuthStatus(true, "me@example.com", null, null, null)
                    : new ClaudeAuthStatus(false, null, null, null, "Claude Code is not signed in on this computer.")),
            },
            output, CancellationToken.None);

        var lines = results.Where(r => r.Name.StartsWith("claude sign-in", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal(CheckStatus.Ok, lines[0].Status);
        Assert.Contains("signed in", lines[0].Detail, StringComparison.Ordinal);
        Assert.Equal(CheckStatus.Fail, lines[1].Status);
        Assert.Contains("not signed in", lines[1].Detail, StringComparison.Ordinal);
    }

    [Fact]
    public void A_sign_in_check_points_the_claude_process_at_its_own_folder_and_the_default_changes_nothing()
    {
        var env = ClaudeAuth.ConfigFolderEnvironment("/x/work");
        Assert.Equal("/x/work", env!["CLAUDE_CONFIG_DIR"]);
        Assert.Null(env["CLAUDE_SECURESTORAGE_CONFIG_DIR"]);
        Assert.Null(ClaudeAuth.ConfigFolderEnvironment(null));
    }

    [Fact]
    public async Task Doctor_names_the_sign_in_whose_plan_ended_and_does_not_ask_for_a_new_login()
    {
        var problem = Autopilot.Core.Evals.PlanEnded.ErrorText("said so");

        var line = await DoctorCommand.SignInCheckAsync(new ClaudeSignIn("b", Path.Combine(_root, "b")),
            (_, _) => Task.FromResult(new ClaudeAuthStatus(false, null, null, null, problem) { PlanEnded = true }), CancellationToken.None);

        Assert.Equal(CheckStatus.Fail, line.Status);
        Assert.Equal("claude sign-in b", line.Name);
        Assert.Contains("ended or a payment is due", line.Detail, StringComparison.Ordinal);
        Assert.DoesNotContain("not signed in", line.Detail, StringComparison.Ordinal);
        Assert.Contains("Pay or renew", line.Fix, StringComparison.Ordinal);
        Assert.DoesNotContain("auth login", line.Fix, StringComparison.Ordinal);
    }
}
