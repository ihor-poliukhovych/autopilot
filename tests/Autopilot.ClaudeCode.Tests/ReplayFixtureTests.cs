using System.Text.Json;
using Autopilot.Core;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>
/// The replay harness: a recorded output of Claude Code is stored under <c>Fixtures</c>, listed in
/// <c>Fixtures/replay/replays.json</c> with what the runner must make of it, and replayed through the runner's own
/// parsing path (<see cref="ClaudeResultParser"/>). A new recording is one file and one manifest entry.
/// <para>
/// The <c>result-*.json</c> files are real outputs of Claude Code 2.1.332 (ids and paths anonymised).
/// <c>replay/stream-success.jsonl</c> is hand-written, not recorded: a stream-json style transcript (init, assistant and
/// tool lines, then the result line) that shows the parser takes the result line out of a multi-line output.
/// </para>
/// </summary>
public class ReplayFixtureTests
{
    private sealed record Replay(
        string Name,
        string Stdout,
        int ExitCode,
        bool ExpectStructuredOutput,
        bool Succeeded,
        string? ResultText = null,
        int? Turns = null,
        string? Model = null,
        long? InputTokens = null,
        long? OutputTokens = null,
        string? ErrorContains = null);

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    private static List<Replay> Manifest() =>
        JsonSerializer.Deserialize<List<Replay>>(TestData.Fixture("replay/replays.json"), Json)!;

    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (Replay replay in Manifest())
        {
            data.Add(replay.Name);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Names))]
    public void A_recorded_output_replays_to_the_expected_result(string name)
    {
        Replay replay = Manifest().Single(r => r.Name == name);

        AgentRunResult result = ClaudeResultParser.Parse(
            TestData.Fixture(replay.Stdout), string.Empty, replay.ExitCode, TimeSpan.FromSeconds(1), replay.ExpectStructuredOutput);

        Assert.Equal(replay.Succeeded, result.Succeeded);
        if (replay.ResultText is not null)
        {
            Assert.Equal(replay.ResultText, result.ResultText);
        }

        if (replay.Turns is { } turns)
        {
            Assert.Equal(turns, result.Turns);
        }

        if (replay.Model is not null)
        {
            Assert.Equal(replay.Model, result.Model);
        }

        if (replay.InputTokens is { } input)
        {
            Assert.Equal(input, result.Usage.InputTokens);
        }

        if (replay.OutputTokens is { } output)
        {
            Assert.Equal(output, result.Usage.OutputTokens);
        }

        if (replay.ErrorContains is not null)
        {
            Assert.Contains(replay.ErrorContains, result.Error);
        }
    }

    [Fact]
    public void Every_fixture_listed_exists_and_every_replay_fixture_is_listed()
    {
        var listed = Manifest().Select(r => r.Stdout.Replace('\\', '/')).ToHashSet();
        string folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", "replay");
        var streams = Directory.GetFiles(folder, "*.jsonl").Select(f => "replay/" + Path.GetFileName(f));

        Assert.All(listed, f => Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "Fixtures", f)), f));
        Assert.All(streams, f => Assert.Contains(f, listed));
    }
}
