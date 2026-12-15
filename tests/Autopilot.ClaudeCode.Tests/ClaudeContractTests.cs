using System.Globalization;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Evals;

namespace Autopilot.ClaudeCode.Tests;

/// <summary>
/// Contract tests over the outputs of each tested Claude Code version (<c>Fixtures/versions/&lt;version&gt;</c>, listed in its
/// <c>cases.json</c>): what <see cref="ClaudeResultParser"/> and <see cref="UsageLimit"/> read from the CLI's wording. A new
/// Claude Code version that words a limit or a sign-in error differently is added as a new folder; see
/// <see cref="TestedClaudeCode"/>. No test starts the real CLI.
/// </summary>
public class ClaudeContractTests
{
    private static readonly TimeSpan Duration = TimeSpan.FromSeconds(4);

    private static string VersionsFolder => Path.Combine(AppContext.BaseDirectory, "Fixtures", "versions");

    public static TheoryData<string, string> AllCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var folder in Directory.GetDirectories(VersionsFolder).Order(StringComparer.Ordinal))
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "cases.json")));
            foreach (var item in manifest.RootElement.GetProperty("cases").EnumerateArray())
            {
                data.Add(Path.GetFileName(folder), item.GetProperty("file").GetString()!);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(AllCases))]
    public void The_parser_and_the_reset_time_read_each_fixture_as_the_manifest_says(string version, string file)
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(VersionsFolder, version, "cases.json")));
        var root = manifest.RootElement;
        var expected = root.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("file").GetString() == file);
        var json = File.ReadAllText(Path.Combine(VersionsFolder, version, file));

        var result = ClaudeResultParser.Parse(json, "", expected.GetProperty("succeeded").GetBoolean() ? 0 : 1, Duration,
            expectStructuredOutput: expected.TryGetProperty("structured", out var structured) && structured.GetBoolean());

        Assert.Equal(expected.GetProperty("succeeded").GetBoolean(), result.Succeeded);
        if (expected.TryGetProperty("kind", out var kind))
        {
            Assert.Equal(Enum.Parse<AgentFailureKind>(kind.GetString()!), result.Kind);
        }
        else
        {
            Assert.Null(result.Kind);
        }

        var zone = TimeZoneInfo.FindSystemTimeZoneById(root.GetProperty("zone").GetString()!);
        var now = DateTimeOffset.Parse(root.GetProperty("now").GetString()!, CultureInfo.InvariantCulture);
        var reset = result.Error is null ? null : UsageLimit.ResetTimeAt(result.Error, now, zone);
        if (expected.TryGetProperty("resetAt", out var resetAt))
        {
            Assert.Equal(DateTimeOffset.Parse(resetAt.GetString()!, CultureInfo.InvariantCulture), reset);
            Assert.True(UsageLimit.IsUsageLimit(result.Error));
        }
        else
        {
            Assert.Null(reset);
        }
    }

    [Fact]
    public void Every_tested_version_has_fixtures_and_the_range_names_existing_folders()
    {
        var folders = Directory.GetDirectories(VersionsFolder).Select(Path.GetFileName).ToList();

        Assert.Contains(TestedClaudeCode.Oldest, folders);
        Assert.Contains(TestedClaudeCode.Newest, folders);
        foreach (var folder in folders)
        {
            Assert.Equal(TestedClaudeCode.Position.Tested, TestedClaudeCode.Compare(folder));
        }
    }

    [Fact]
    public void Every_fixture_file_is_listed_in_its_manifest()
    {
        foreach (var folder in Directory.GetDirectories(VersionsFolder))
        {
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "cases.json")));
            var listed = manifest.RootElement.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("file").GetString()).ToHashSet();
            var present = Directory.GetFiles(folder, "*.json").Select(Path.GetFileName).Where(n => n != "cases.json").ToHashSet();

            Assert.Equal(present, listed);
        }
    }

    [Theory]
    [InlineData("2.1.332 (Claude Code)", TestedClaudeCode.Position.Tested)]
    [InlineData("2.1.333 (Claude Code)", TestedClaudeCode.Position.Newer)]
    [InlineData("2.2.0", TestedClaudeCode.Position.Newer)]
    [InlineData("3.0.1 (Claude Code)", TestedClaudeCode.Position.Newer)]
    [InlineData("2.1.100 (Claude Code)", TestedClaudeCode.Position.Older)]
    [InlineData("1.9.9", TestedClaudeCode.Position.Older)]
    [InlineData("installed", TestedClaudeCode.Position.Unknown)]
    [InlineData("", TestedClaudeCode.Position.Unknown)]
    [InlineData(null, TestedClaudeCode.Position.Unknown)]
    public void The_installed_version_is_compared_with_the_tested_range(string? text, TestedClaudeCode.Position expected) =>
        Assert.Equal(expected, TestedClaudeCode.Compare(text));
}
