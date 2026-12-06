using Autopilot.Core.Git;
using Autopilot.Core.Pipeline;
using Microsoft.Data.Sqlite;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>
/// The workspace counter that hands out ADR and decision numbers (ADR 0063): each call gives a new number, the counter
/// survives a restart, a number is above everything on the base, integration and task branches, and parallel callers
/// never get the same one. Runs on a real git repository and a real workspace database.
/// </summary>
public sealed class NumberAllocatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-tests", "numalloc-" + Guid.NewGuid().ToString("N")[..8]);

    public NumberAllocatorTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort cleanup of a temp folder.
        }
    }

    private Ws Workspace() => new(Path.Combine(_root, "ws"));

    private NumberAllocator Allocator(string repo, string key = "demo") => new(Workspace(), key, repo, "docs/adr");

    [Fact]
    public async Task Each_call_gives_the_next_number_and_the_counter_survives_a_new_allocator()
    {
        var repo = await RepoAsync(adrs: [46], decisions: [10]);

        Assert.Equal(47, await Allocator(repo).NextAsync(NumberKind.Adr));
        Assert.Equal(48, await Allocator(repo).NextAsync(NumberKind.Adr));
        Assert.Equal(11, await Allocator(repo).NextAsync(NumberKind.Decision));
        Assert.Equal(49, await Allocator(repo).NextAsync(NumberKind.Adr));
        Assert.Equal(12, await Allocator(repo).NextAsync(NumberKind.Decision));
    }

    [Fact]
    public async Task A_counter_is_kept_per_project()
    {
        var repo = await RepoAsync(adrs: [5], decisions: []);

        Assert.Equal(6, await Allocator(repo, "one").NextAsync(NumberKind.Adr));
        Assert.Equal(6, await Allocator(repo, "two").NextAsync(NumberKind.Adr));
        Assert.Equal(7, await Allocator(repo, "one").NextAsync(NumberKind.Adr));
    }

    [Fact]
    public async Task The_number_is_above_every_number_on_the_base_integration_and_task_branches()
    {
        var repo = await RepoAsync(adrs: [46], decisions: [10]);
        await BranchAsync(repo, "integration/20261206", () => { AddAdr(repo, 58); AddDecision(repo, 112); });
        await BranchAsync(repo, "autopilot/task-9", () => { AddAdr(repo, 61); AddDecision(repo, 115); });
        await BranchAsync(repo, "feature/other", () => { AddAdr(repo, 90); AddDecision(repo, 190); });
        await GitAsync(repo, "checkout", "-q", "main");

        // A branch that is not the base, an integration branch or a task branch does not count.
        Assert.Equal(62, await Allocator(repo).NextAsync(NumberKind.Adr));
        Assert.Equal(116, await Allocator(repo).NextAsync(NumberKind.Decision));
    }

    [Fact]
    public async Task A_record_written_in_the_checkout_but_not_committed_is_counted()
    {
        var repo = await RepoAsync(adrs: [46], decisions: [10]);
        AddAdr(repo, 52);
        AddDecision(repo, 20);

        Assert.Equal(53, await Allocator(repo).NextAsync(NumberKind.Adr));
        Assert.Equal(21, await Allocator(repo).NextAsync(NumberKind.Decision));
    }

    [Fact]
    public async Task A_counter_ahead_of_the_files_is_kept()
    {
        var repo = await RepoAsync(adrs: [46], decisions: []);
        var allocator = Allocator(repo);
        Assert.Equal(47, await allocator.NextAsync(NumberKind.Adr));

        // 47 was given out but no file exists yet: it is not given again.
        Assert.Equal(48, await allocator.NextAsync(NumberKind.Adr));
    }

    [Fact]
    public async Task A_project_with_no_record_starts_at_one()
    {
        var repo = await RepoAsync(adrs: [], decisions: []);

        Assert.Equal(1, await Allocator(repo).NextAsync(NumberKind.Adr));
        Assert.Equal(1, await Allocator(repo).NextAsync(NumberKind.Decision));
    }

    [Fact]
    public async Task Parallel_callers_all_get_different_numbers()
    {
        var repo = await RepoAsync(adrs: [46], decisions: [10]);

        // The database is migrated once before callers race, as it is in a running workspace.
        Workspace().Open().Dispose();

        var numbers = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => Allocator(repo).NextAsync(NumberKind.Adr))));

        Assert.Equal(24, numbers.Distinct().Count());
        Assert.Equal(Enumerable.Range(47, 24), numbers.Order());
    }

    [Fact]
    public void Numbers_are_written_with_four_digits_for_an_adr_and_plain_for_a_decision()
    {
        Assert.Equal("0063", NumberAllocator.Format(NumberKind.Adr, 63));
        Assert.Equal("116", NumberAllocator.Format(NumberKind.Decision, 116));
        Assert.True(NumberAllocator.TryParseKind("ADR", out var adr) && adr == NumberKind.Adr);
        Assert.True(NumberAllocator.TryParseKind("decision", out var decision) && decision == NumberKind.Decision);
        Assert.False(NumberAllocator.TryParseKind("other", out _));
    }

    [Fact]
    public void The_implementer_may_run_only_the_number_command_of_its_own_project()
    {
        var cli = new AdrNumberCli("demo", _root, _root);

        Assert.All(cli.Commands, c => Assert.StartsWith("autopilot adr next --project demo", c, StringComparison.Ordinal));
        Assert.Contains("autopilot adr next --project demo --kind decision", cli.PromptNote, StringComparison.Ordinal);
        Assert.Equal(_root, cli.Environment.PathPrefix);
    }

    private async Task<string> RepoAsync(int[] adrs, int[] decisions)
    {
        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        await GitAsync(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "DECISIONS.md"), "# Decisions\n");
        File.WriteAllText(Path.Combine(repo, "README.md"), "x\n");
        foreach (var n in adrs)
        {
            AddAdr(repo, n);
        }

        foreach (var n in decisions)
        {
            AddDecision(repo, n);
        }

        await CommitAsync(repo, "start");
        return repo;
    }

    private static void AddAdr(string repo, int number)
    {
        Directory.CreateDirectory(Path.Combine(repo, "docs", "adr"));
        File.WriteAllText(Path.Combine(repo, "docs", "adr", $"{number:D4}-record-{number}.md"), $"# {number:D4}. Record {number}\n");
    }

    private static void AddDecision(string repo, int number) =>
        File.AppendAllText(Path.Combine(repo, "DECISIONS.md"), $"\n## D-{number:D3} Decision {number} (accepted, 2026-12-06)\n\ntext\n");

    private static async Task BranchAsync(string repo, string branch, Action change)
    {
        await GitAsync(repo, "checkout", "-q", "-b", branch, "main");
        change();
        await CommitAsync(repo, branch);
    }

    private static async Task CommitAsync(string repo, string message)
    {
        await GitAsync(repo, "add", "-A");
        await GitAsync(repo, "-c", "user.name=t", "-c", "user.email=t@example.com", "-c", "commit.gpgsign=false", "commit", "-q", "-m", message);
    }

    private static async Task GitAsync(string repo, params string[] args)
    {
        var result = await GitClient.RunAsync(repo, args);
        Assert.True(result.Succeeded, $"git {string.Join(' ', args)}: {result.Output}");
    }
}
