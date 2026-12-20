namespace Autopilot.ClaudeCode.Tests;

/// <summary>Fixtures are real outputs of Claude Code 2.1.332, with ids and local paths anonymised.</summary>
public class ClaudeResultParserTests
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(4);

    [Fact]
    public void Success_fixture()
    {
        var result = ClaudeResultParser.Parse(TestData.Fixture("result-success.json"), "", 0, Duration, expectStructuredOutput: false);

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(result.Error);
        Assert.Equal("OK", result.ResultText);
        Assert.Equal(1, result.Turns);
        Assert.Equal(new Autopilot.Core.TokenUsage(2, 4, 30062, 8926), result.Usage);
        Assert.Equal("claude-haiku-5-5", result.Model);
        Assert.Equal(Duration, result.Duration);
        Assert.Null(result.StructuredOutput);
        Assert.Equal(0.00208802m, result.CostUsd);
    }

    [Fact]
    public void The_context_size_is_read_only_when_the_output_names_it_and_a_result_without_usage_is_not_reported()
    {
        var fixture = ClaudeResultParser.Parse(TestData.Fixture("result-success.json"), "", 0, Duration, expectStructuredOutput: false);
        Assert.Null(fixture.ContextTokens); // the fixture names no context size; the window of the model is not it
        Assert.True(fixture.UsageReported);

        var named = ClaudeResultParser.Parse(
            """{"type":"result","subtype":"success","is_error":false,"result":"x","num_turns":1,"usage":{"input_tokens":5,"output_tokens":6,"context_tokens":1234}}""",
            "", 0, Duration, expectStructuredOutput: false);
        Assert.Equal(1234, named.ContextTokens);
        Assert.True(named.UsageReported);

        var none = ClaudeResultParser.Parse("""{"type":"result","subtype":"success","is_error":false,"result":"x","num_turns":1}""", "", 0, Duration, expectStructuredOutput: false);
        Assert.Null(none.ContextTokens);
        Assert.False(none.UsageReported);
    }

    private static string ErrorJson(string text) =>
        System.Text.Json.JsonSerializer.Serialize(new { type = "result", subtype = "error_during_execution", is_error = true, result = text, num_turns = 1 });

    [Fact]
    public void A_success_has_no_kind()
    {
        var result = ClaudeResultParser.Parse(TestData.Fixture("result-success.json"), "", 0, Duration, expectStructuredOutput: false);

        Assert.Null(result.Kind);
    }

    [Fact]
    public void Usage_limit_error_has_kind_UsageLimit()
    {
        var result = ClaudeResultParser.Parse(ErrorJson("You've hit your 5-hour limit"), "", 1, Duration, expectStructuredOutput: false);

        Assert.Equal(Autopilot.Core.AgentFailureKind.UsageLimit, result.Kind);
    }

    [Fact]
    public void Sign_in_error_has_kind_Auth()
    {
        var result = ClaudeResultParser.Parse(ErrorJson("Not logged in - Please run /login"), "", 1, Duration, expectStructuredOutput: false);

        Assert.Equal(Autopilot.Core.AgentFailureKind.Auth, result.Kind);
    }

    [Fact]
    public void Other_error_has_kind_Other()
    {
        var result = ClaudeResultParser.Parse(ErrorJson("something broke"), "", 1, Duration, expectStructuredOutput: false);

        Assert.Equal(Autopilot.Core.AgentFailureKind.Other, result.Kind);
    }

    [Fact]
    public void Output_that_is_not_json_has_kind_Protocol_and_missing_structured_output_too()
    {
        var garbage = ClaudeResultParser.Parse("garbage", "", 0, Duration, expectStructuredOutput: false);
        var missing = ClaudeResultParser.Parse(TestData.Fixture("result-success.json"), "", 0, Duration, expectStructuredOutput: true);

        Assert.Equal(Autopilot.Core.AgentFailureKind.Protocol, garbage.Kind);
        Assert.Equal(Autopilot.Core.AgentFailureKind.Protocol, missing.Kind);
    }

    [Theory]
    [InlineData("API Error: overloaded_error")]
    [InlineData("429 rate limit exceeded")]
    [InlineData("spawn failed: could not start claude")]
    public void Output_that_is_not_json_but_has_an_infrastructure_text_stays_an_infrastructure_error(string text)
    {
        var result = ClaudeResultParser.Parse(text, "", 1, Duration, expectStructuredOutput: false);

        Assert.NotEqual(Autopilot.Core.AgentFailureKind.Protocol, result.Kind);
        Assert.NotNull(Autopilot.Core.Evals.InfrastructureErrors.ClassifyRun(result));
    }

    [Fact]
    public void Output_that_is_not_json_but_says_usage_limit_has_kind_UsageLimit()
    {
        var result = ClaudeResultParser.Parse("", "You've hit your weekly limit", 1, Duration, expectStructuredOutput: false);

        Assert.Equal(Autopilot.Core.AgentFailureKind.UsageLimit, result.Kind);
    }

    [Fact]
    public void A_run_on_an_api_runner_records_the_cost_the_result_reports()
    {
        var result = ClaudeResultParser.Parse(TestData.Fixture("result-success.json"), "", 0, Duration, expectStructuredOutput: false);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(0.00208802m, result.CostUsd);
        Assert.True(result.UsageReported);
    }

    [Fact]
    public void Cost_is_null_when_the_cli_reports_none()
    {
        var json = TestData.Fixture("result-success.json").Replace("\"total_cost_usd\":0.00208802", "\"total_cost_usd\":null", StringComparison.Ordinal);

        var result = ClaudeResultParser.Parse(json, "", 0, Duration, expectStructuredOutput: false);

        Assert.True(result.Succeeded, result.Error);
        Assert.Null(result.CostUsd);
    }

    [Fact]
    public void Structured_output_fixture()
    {
        var result = ClaudeResultParser.Parse(TestData.Fixture("result-structured.json"), "", 0, Duration, expectStructuredOutput: true);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal(2, result.Turns);
        Assert.NotNull(result.StructuredOutput);
        Assert.Equal("agent-ready", result.StructuredOutput!.Value.GetProperty("label").GetString());
        Assert.Equal("tiny", result.StructuredOutput!.Value.GetProperty("reason").GetString());
    }

    [Fact]
    public void Error_fixture_is_not_a_success_even_though_subtype_is_success()
    {
        var result = ClaudeResultParser.Parse(TestData.Fixture("result-error-model.json"), "", 1, Duration, expectStructuredOutput: false);

        Assert.False(result.Succeeded);
        Assert.Contains("api_error", result.Error);
        Assert.Contains("claude-no-such-model-1", result.Error);
        Assert.Null(result.Model);
        Assert.Equal(Autopilot.Core.TokenUsage.Zero, result.Usage);
    }

    [Fact]
    public void Hook_denied_fixture_still_succeeds_as_a_run()
    {
        var result = ClaudeResultParser.Parse(TestData.Fixture("result-hook-denied.json"), "", 0, Duration, expectStructuredOutput: false);

        Assert.True(result.Succeeded, result.Error);
        Assert.StartsWith("DENIED", result.ResultText);
    }

    [Fact]
    public void Missing_structured_output_fails_when_a_schema_was_given()
    {
        var result = ClaudeResultParser.Parse(TestData.Fixture("result-success.json"), "", 0, Duration, expectStructuredOutput: true);

        Assert.False(result.Succeeded);
        Assert.Contains("structured_output", result.Error);
    }

    [Fact]
    public void Non_success_subtype_fails()
    {
        const string json = """{"type":"result","subtype":"error_max_turns","is_error":false,"num_turns":5,"result":""}""";
        var result = ClaudeResultParser.Parse(json, "", 0, Duration, false);

        Assert.False(result.Succeeded);
        Assert.Contains("error_max_turns", result.Error);
        Assert.Equal(5, result.Turns);
    }

    [Fact]
    public void Non_zero_exit_with_success_json_fails()
    {
        var result = ClaudeResultParser.Parse(TestData.Fixture("result-success.json"), "boom", 3, Duration, false);

        Assert.False(result.Succeeded);
        Assert.Contains("code 3", result.Error);
    }

    [Fact]
    public void Unparsable_output_fails_with_the_first_2000_characters()
    {
        string garbage = "not json " + new string('x', 5000);
        var result = ClaudeResultParser.Parse(garbage, "", 1, Duration, false);

        Assert.False(result.Succeeded);
        Assert.Contains("not a Claude Code JSON result", result.Error);
        Assert.Contains(garbage[..2000], result.Error);
        Assert.DoesNotContain(garbage[..2001], result.Error);
    }

    [Fact]
    public void Empty_output_reports_stderr()
    {
        var result = ClaudeResultParser.Parse("", "error: unknown option '--x'", 1, Duration, false);

        Assert.False(result.Succeeded);
        Assert.Contains("no output", result.Error);
        Assert.Contains("unknown option", result.Error);
    }

    [Fact]
    public void Stray_lines_around_the_result_are_tolerated()
    {
        string stdout = "Warning: something\n" + TestData.Fixture("result-success.json");
        var result = ClaudeResultParser.Parse(stdout, "", 0, Duration, false);

        Assert.True(result.Succeeded, result.Error);
        Assert.Equal("OK", result.ResultText);
    }

    [Fact]
    public void Top_level_model_wins_over_model_usage()
    {
        const string json = """{"type":"result","subtype":"success","is_error":false,"num_turns":1,"result":"x","model":"m1","modelUsage":{"m2":{"outputTokens":9}}}""";
        Assert.Equal("m1", ClaudeResultParser.Parse(json, "", 0, Duration, false).Model);
    }

    [Fact]
    public void Model_with_most_output_tokens_is_reported()
    {
        const string json = """{"type":"result","subtype":"success","is_error":false,"num_turns":1,"result":"x","modelUsage":{"small":{"outputTokens":3},"main":{"outputTokens":90}}}""";
        Assert.Equal("main", ClaudeResultParser.Parse(json, "", 0, Duration, false).Model);
    }
}
