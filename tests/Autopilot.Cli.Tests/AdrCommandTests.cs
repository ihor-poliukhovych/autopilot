namespace Autopilot.Cli.Tests;

/// <summary><c>autopilot adr next</c> prints the next ADR or decision number of a registered project (ADR 0063).</summary>
public sealed class AdrCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();
    private readonly List<TestRepo> _repos = [];

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _temp.Dispose();
        foreach (var repo in _repos)
        {
            repo.Dispose();
        }
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var context = new CliContext(TextReader.Null, output, error) { DoctorChecksTools = false };
        var exit = await CliApp.RunAsync([.. args, "--workspace", _temp.Combine("ws")], context);
        return (exit, output.ToString(), error.ToString());
    }

    [Fact]
    public async Task Next_prints_four_digits_for_an_adr_and_a_plain_number_for_a_decision()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string>
        {
            ["docs/adr/0046-old.md"] = "# 0046. Old\n",
            ["DECISIONS.md"] = "# Decisions\n\n## D-010 Old (accepted, 2026-12-06)\n",
        });
        _repos.Add(repo);
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);

        var first = await RunAsync("adr", "next", "--project", "demo");
        var second = await RunAsync("adr", "next", "--project", "demo", "--kind", "adr");
        var decision = await RunAsync("adr", "next", "--project", "demo", "--kind", "decision");

        Assert.Equal((0, "0047"), (first.Exit, first.Out.Trim()));
        Assert.Equal("0048", second.Out.Trim());
        Assert.Equal((0, "11"), (decision.Exit, decision.Out.Trim()));
    }

    [Fact]
    public async Task Next_refuses_an_unknown_kind()
    {
        var repo = await TestRepo.CreateAsync(new Dictionary<string, string> { ["README.md"] = "x\n" });
        _repos.Add(repo);
        Assert.Equal(0, (await RunAsync("project", "add", "demo", "--repo", repo.Root)).Exit);

        var result = await RunAsync("adr", "next", "--project", "demo", "--kind", "other");

        Assert.NotEqual(0, result.Exit);
        Assert.Contains("--kind", result.Err + result.Out, StringComparison.Ordinal);
    }
}
