using System.CommandLine;
using Autopilot.Cli.Commands;
using Autopilot.Core.Models;

namespace Autopilot.Cli.Tests;

/// <summary>The <c>--model</c> and <c>--effort</c> flags: which commands have them, parsing, rejection, and the unchanged <c>models</c> output.</summary>
public sealed class ModelFlagsTests
{
    private static async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync(args, context);
        return (exit, output.ToString(), error.ToString());
    }

    private static (ModelFlags Flags, ParseResult Parse) Parse(params string[] args)
    {
        var flags = new ModelFlags();
        var command = new Command("x");
        flags.AddTo(command);
        return (flags, command.Parse(args));
    }

    [Fact]
    public void Valid_flags_are_read()
    {
        var (flags, parse) = Parse("--model", "opus", "--effort", "HIGH");
        Assert.Equal(new CliModelSelection("opus", "high"), flags.Read(parse));
    }

    [Fact]
    public void No_flags_gives_an_empty_selection()
    {
        var (flags, parse) = Parse();
        Assert.True(flags.Read(parse).IsEmpty);
    }

    [Fact]
    public void Invalid_model_is_a_usage_error_that_lists_the_valid_models()
    {
        var (flags, parse) = Parse("--model", "nope");
        var ex = Assert.Throws<UsageException>(() => flags.Read(parse));
        foreach (var id in KnownModels.Default.Ids)
        {
            Assert.Contains(id, ex.Message);
        }
    }

    [Fact]
    public void Invalid_effort_is_a_usage_error_that_lists_the_valid_levels()
    {
        var (flags, parse) = Parse("--effort", "max");
        var ex = Assert.Throws<UsageException>(() => flags.Read(parse));
        foreach (var level in EffortLevels.All)
        {
            Assert.Contains(level, ex.Message);
        }
    }

    [Theory]
    [InlineData("triage")]
    [InlineData("implement", "1")]
    [InlineData("run")]
    public async Task Agent_commands_reject_an_invalid_value_with_exit_2(params string[] command)
    {
        var (exit, _, err) = await RunAsync([.. command, "--model", "nope"]);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains(KnownModels.Default.Ids[0], err);

        (exit, _, err) = await RunAsync([.. command, "--effort", "max"]);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("low, medium, high", err);
    }

    [Theory]
    [InlineData("triage")]
    [InlineData("implement", "1")]
    [InlineData("run")]
    [InlineData("eval", "--help")]
    public async Task Agent_commands_list_the_flags_in_help(params string[] command)
    {
        var (_, output, _) = await RunAsync([.. command.Where(c => c != "--help"), "--help"]);
        Assert.Contains("--model", output);
        Assert.Contains("--effort", output);
    }

    [Theory]
    [InlineData("models", "show")]
    [InlineData("doctor")]
    [InlineData("task", "list")]
    [InlineData("kb", "list")]
    public async Task Commands_that_run_no_agent_do_not_accept_the_flags(params string[] command)
    {
        var (exit, _, err) = await RunAsync([.. command, "--model", "opus"]);
        Assert.Equal(ExitCodes.Usage, exit);
        Assert.Contains("--model", err);
    }

    [Fact]
    public void Models_show_output_is_unchanged()
    {
        var roles = new[]
        {
            new ResolvedRole(ModelRole.Triage, "m1", SettingSource.Task, "low", SettingSource.Pool, []),
            new ResolvedRole(ModelRole.Implementer, "m2", SettingSource.Project, "high", SettingSource.Default, ["a problem"]),
        };

        var expected =
            $"{"triage",-12} model: m1 (task)  effort: low (pool){Environment.NewLine}" +
            $"{"implementer",-12} model: m2 (project)  effort: high (default){Environment.NewLine}" +
            "WARN  a problem";
        Assert.Equal(expected, ModelsCommand.Render(roles));
    }

    [Fact]
    public void Models_resolve_without_a_flag_never_reports_the_cli_source()
    {
        var roles = ModelResolver.ResolveAll(new Autopilot.Core.Config.AutopilotConfig(), ["model:opus"]);
        Assert.DoesNotContain("(cli)", ModelsCommand.Render(roles));
    }
}
