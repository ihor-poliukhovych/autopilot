using Autopilot.Core.Config;
using Autopilot.Core.Paths;
using Autopilot.Core.Policy;

namespace Autopilot.Core.Tests.Policy;

/// <summary>
/// The hook reads a shell command as text, but bash runs the words it makes of that text. Every case here is a command
/// whose words, after bash has unescaped, expanded or read them from a file, would carry an option or a path the hook
/// refuses when it is written plainly. The hook must refuse the disguised form too.
/// </summary>
public class ShellEscapeTests
{
    // The default implementer's shell (RoleConfig.ImplementerDefault) and the read-only git commands every shell role gets.
    private static readonly IReadOnlyList<string> Allowed =
        [.. RoleConfig.ImplementerDefault.AllowedCommands, .. ToolPolicyEvaluator.ReadOnlyGitCommands];

    private static PolicyDecision Shell(string command, params string[] configured) =>
        ToolPolicyEvaluator.EvaluateShellCommand(command, Allowed, configured);

    [Theory]
    [InlineData(@"git diff -\-output=.\./.\./x")]
    [InlineData(@"git diff \--output=x")]
    [InlineData(@"git diff --out\put=x")]
    [InlineData(@"git log -\o x")]
    [InlineData(@"dotnet build -\p:OutDir=x")]
    [InlineData(@"dotnet build src\..\..\x")]
    [InlineData(@"dotnet build \server\share")]
    [InlineData(@"dotnet build \x")]
    public void A_backslash_escape_is_refused(string command)
    {
        var decision = Shell(command);

        Assert.False(decision.Allowed, command);
        Assert.Contains("'\\'", decision.Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("dotnet build @build.rsp")]
    [InlineData("dotnet test @src/App/args.rsp")]
    [InlineData("dotnet build src/App @x")]
    public void A_response_file_is_refused(string command)
    {
        Assert.False(Shell(command).Allowed, command);
    }

    [Fact]
    public void A_response_file_after_the_configured_command_is_refused()
    {
        var decision = Shell("dotnet test App.slnx @src/args.rsp", "dotnet test App.slnx");

        Assert.False(decision.Allowed);
    }

    [Theory]
    [InlineData("git diff -{-output=x,-stat}")]
    [InlineData("git diff {--output=x,HEAD}")]
    [InlineData("git diff -*/x")]
    [InlineData("git diff ?-output=x")]
    [InlineData("git diff [-]-output=x")]
    [InlineData("git diff *")]
    [InlineData("git diff src/.*/.*/x")]
    [InlineData("git diff src/App/.?/x")]
    [InlineData("git diff @(x)")]
    [InlineData("git diff +(x)")]
    public void A_brace_or_glob_that_can_expand_to_an_option_or_leave_the_worktree_is_refused(string command)
    {
        Assert.False(Shell(command).Allowed, command);
    }

    [Theory]
    [InlineData("git branch --list feat*")]
    [InlineData("git branch --list feat/*")]
    [InlineData("git diff -- src/*.cs")]
    [InlineData("git ls-files tests/App?.Tests")]
    [InlineData("git log -p")]
    [InlineData("git diff HEAD^")]
    [InlineData("dotnet test --filter Category!=E2E")]
    [InlineData("dotnet test tests/App.Tests --filter FullyQualifiedName=App.Tests.SizeTests")]
    [InlineData("dotnet build -c Release")]
    public void Ordinary_commands_still_pass(string command)
    {
        var decision = Shell(command);

        // -c is refused today for every command (it is git's -c too); that stays as it is.
        Assert.Equal(command != "dotnet build -c Release", decision.Allowed);
    }

    [Theory]
    [InlineData("dotnet build -p OutDir=x")]
    [InlineData("dotnet build -P OutDir=x")]
    [InlineData("dotnet test -property OutDir=x")]
    [InlineData("dotnet test --p OutDir=x")]
    [InlineData("dotnet build -rp OutDir=x")]
    [InlineData("dotnet build -restoreProperty OutDir=x")]
    public void A_dotnet_property_given_as_a_separate_word_is_refused(string command)
    {
        Assert.False(Shell(command).Allowed, command);
    }

    [Theory]
    [InlineData("dotnet test --results-directory=/tmp/x")]
    [InlineData("dotnet test --diag=/tmp/log.txt")]
    [InlineData("dotnet test --environment X=/tmp/x")]
    [InlineData(@"dotnet test --environment X=\\server\share")]
    [InlineData("dotnet test --environment A=1,B=/tmp/x")]
    public void An_absolute_path_after_an_equals_sign_is_refused(string command)
    {
        Assert.False(Shell(command).Allowed, command);
    }

    [Theory]
    [InlineData("git diff --outp=x")]
    [InlineData("git diff --outpu x")]
    [InlineData("git diff --no-ind a b")]
    [InlineData("git diff --ext-d")]
    [InlineData("git diff --work-t=x")]
    public void An_abbreviated_forbidden_long_option_is_refused(string command)
    {
        Assert.False(Shell(command).Allowed, command);
    }

    [Theory]
    [InlineData("git diff #x")]
    [InlineData("dotnet test --filter Name=X #")]
    [InlineData("git diff x\u00A0y")]
    [InlineData("git diff x\vy")]
    [InlineData("git diff x\fy")]
    [InlineData("git diff x\0y")]
    [InlineData("git diff x\u001by")]
    public void A_comment_or_a_word_break_bash_does_not_see_is_refused(string command)
    {
        Assert.False(Shell(command).Allowed, command);
    }

    // Forms that the evaluator of a released version allowed for a role with only the read-only git commands or the
    // default build and test commands: each reaches a path outside the worktree or an option the hook refuses.
    [Theory]
    [InlineData("git diff {/c/Windows/win.ini,/dev/null}")]
    [InlineData("git diff --outp{u,u}t=x.txt")]
    [InlineData(@"git diff --outpu\t=x.txt")]
    [InlineData("git diff .{.,.}/.{.,.}/x")]
    [InlineData("git diff --no-inde a b")]
    [InlineData("dotnet test --results-directory=/c/Users/Public/x")]
    [InlineData("dotnet test --diag=/c/Users/Public/log.txt")]
    [InlineData("dotnet build --artifacts-path=/c/Users/Public/a")]
    [InlineData("dotnet build @src/args.rsp")]
    public void A_form_the_released_hook_allowed_is_refused(string command)
    {
        Assert.False(Shell(command).Allowed, command);
    }

    [Theory]
    [InlineData("autopilot task add --project app --label process-improvement @x.rsp")]
    [InlineData("autopilot task add --project app --label process-improvement area: fix {a,b}")]
    [InlineData(@"autopilot task add --project app --label process-improvement \--label=refactor")]
    public void An_allowed_autopilot_line_cannot_take_a_response_file_or_an_escaped_option(string command)
    {
        var decision = ToolPolicyEvaluator.EvaluateShellCommand(command, ["autopilot task add --project app --label process-improvement"], []);

        Assert.False(decision.Allowed, command);
    }

    [Theory]
    [InlineData("nuget.config")]
    [InlineData("NuGet.Config")]
    [InlineData("src/nuget.config")]
    [InlineData("global.json")]
    [InlineData("tests/App.runsettings")]
    [InlineData("tests/App.Tests/xunit.runner.json")]
    [InlineData("tests/App.Tests/testconfig.json")]
    [InlineData("src/Directory.Build.rsp")]
    [InlineData("src/App/args.rsp")]
    [InlineData("Directory.Build.props")]
    [InlineData("src/Directory.Build.targets")]
    [InlineData(".config/dotnet-tools.json")]
    public void Build_and_test_configuration_files_are_risk_paths(string path)
    {
        Assert.True(GlobMatcher.IsMatch(path, new AutopilotConfig().RiskPaths), path);
    }
}
