using Microsoft.Data.Sqlite;

namespace Autopilot.Cli.Tests;

public sealed class KbCommandTests : IDisposable
{
    private readonly TempFolder _temp = new();

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        _temp.Dispose();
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
    public async Task Search_builds_the_index_when_missing_and_index_prints_counts()
    {
        var repo = _temp.Combine("repo");
        Directory.CreateDirectory(Path.Combine(repo, "docs", "knowledge"));
        File.WriteAllText(Path.Combine(repo, "docs", "knowledge", "a.md"), "---\nkind: rule\ntags: [x]\n---\n# Caching\nwidgets are cached");

        var search = await RunAsync("kb", "search", "widgets", "--project", repo);
        Assert.Equal(0, search.Exit);
        Assert.Contains("docs/knowledge/a.md", search.Out);
        Assert.Contains("[widgets]", search.Out);

        Assert.Contains("No matches", (await RunAsync("kb", "search", "widgets", "--kind", "note", "--project", repo)).Out);
        Assert.Contains("docs/knowledge/a.md", (await RunAsync("kb", "search", "widgets", "--tag", "x", "--limit", "1", "--project", repo)).Out);

        var index = await RunAsync("kb", "index", "--project", repo);
        Assert.Equal(0, index.Exit);
        Assert.Contains("Indexed 1, skipped 0, removed 0", index.Out);
    }
}
