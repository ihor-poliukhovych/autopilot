using System.Text.Json;

namespace Autopilot.Cli.Tests;

public sealed class PipelinesCommandTests
{
    private static async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliApp.RunAsync(args, new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false });
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task List_prints_id_name_description_and_steps()
    {
        var (exit, output, _) = await RunAsync("pipelines", "list");
        Assert.Equal(0, exit);
        Assert.Contains("simple", output, StringComparison.Ordinal);
        Assert.Contains("full", output, StringComparison.Ordinal);
        Assert.Contains("triage > spec > code > goal-check > review > approve > draft-pr", output, StringComparison.Ordinal);
        Assert.Contains("red-test", output, StringComparison.Ordinal);
        Assert.Contains("not selectable: ", output, StringComparison.Ordinal);
        Assert.Equal(1, output.Split("not selectable").Length - 1);
    }

    [Fact]
    public async Task List_json_is_valid_json_with_both_pipelines()
    {
        var (exit, output, _) = await RunAsync("pipelines", "list", "--json");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal(["simple", "full"], doc.RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetString()));
    }

    [Fact]
    public async Task Show_prints_stages_steps_and_parameters()
    {
        var (exit, output, _) = await RunAsync("pipelines", "show", "full");
        Assert.Equal(0, exit);
        Assert.Contains("Stage build", output, StringComparison.Ordinal);
        Assert.Contains("- green-test", output, StringComparison.Ordinal);
        Assert.Contains("rounds = 2", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Show_json_prints_stages_with_steps_and_parameters()
    {
        var (exit, output, _) = await RunAsync("pipelines", "show", "simple", "--json");
        Assert.Equal(0, exit);
        using var doc = JsonDocument.Parse(output);
        Assert.Equal("simple", doc.RootElement.GetProperty("id").GetString());
        var step = doc.RootElement.GetProperty("stages")[2].GetProperty("steps")[0];
        Assert.Equal("code", step.GetProperty("id").GetString());
        Assert.Equal("1", step.GetProperty("parameters").GetProperty("runs").GetString());
    }

    [Fact]
    public async Task Show_unknown_id_fails_with_a_message()
    {
        var (exit, output, error) = await RunAsync("pipelines", "show", "nope");
        Assert.NotEqual(0, exit);
        Assert.Empty(output);
        Assert.Contains("Unknown pipeline", error, StringComparison.Ordinal);
    }
}
