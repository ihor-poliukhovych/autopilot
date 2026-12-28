namespace Autopilot.ClaudeCode.Tests;

public class ClaudeSessionCleanupTests : IDisposable
{
    private readonly string _config = Path.Combine(Path.GetTempPath(), "autopilot-session-cleanup-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_config))
        {
            Directory.Delete(_config, true);
        }
    }

    private string Make(string slug, string id)
    {
        string slugFolder = Path.Combine(_config, "projects", slug);
        Directory.CreateDirectory(Path.Combine(slugFolder, id, "tool-results"));
        File.WriteAllText(Path.Combine(slugFolder, id + ".jsonl"), "{}");
        File.WriteAllText(Path.Combine(slugFolder, id, "tool-results", "a.txt"), "x");
        return slugFolder;
    }

    [Fact]
    public void Deletes_the_transcript_and_folder_of_that_session_only()
    {
        string mine = Guid.NewGuid().ToString();
        string other = Guid.NewGuid().ToString();
        string slug = Make("slug", mine);
        Make("slug", other);
        Make("elsewhere", other);

        ClaudeSessionCleanup.Delete(_config, mine);

        Assert.False(File.Exists(Path.Combine(slug, mine + ".jsonl")));
        Assert.False(Directory.Exists(Path.Combine(slug, mine)));
        Assert.True(File.Exists(Path.Combine(slug, other + ".jsonl")));
        Assert.True(Directory.Exists(Path.Combine(slug, other, "tool-results")));
        Assert.True(Directory.Exists(Path.Combine(_config, "projects", "elsewhere", other)));
    }

    [Fact]
    public void A_session_id_that_is_not_a_guid_deletes_nothing_and_a_missing_folder_is_fine()
    {
        string id = Guid.NewGuid().ToString();
        string slug = Make("slug", id);

        ClaudeSessionCleanup.Delete(_config, "..");
        ClaudeSessionCleanup.Delete(_config, "slug");
        ClaudeSessionCleanup.Delete(Path.Combine(_config, "missing"), id);

        Assert.True(File.Exists(Path.Combine(slug, id + ".jsonl")));
    }

    [Fact]
    public void A_deletion_that_fails_is_tried_again()
    {
        string id = Guid.NewGuid().ToString();
        string slug = Make("slug", id);
        string transcript = Path.Combine(slug, id + ".jsonl");
        File.Delete(transcript);
        Directory.CreateDirectory(transcript);
        var log = new List<string>();

        bool deleted = ClaudeSessionCleanup.Delete(_config, id, log.Add, _ =>
        {
            if (Directory.Exists(transcript))
            {
                Directory.Delete(transcript);
                File.WriteAllText(transcript, "{}");
            }
        });

        Assert.True(deleted);
        Assert.False(File.Exists(transcript));
        Assert.Empty(log);
    }

    [Fact]
    public void A_deletion_that_keeps_failing_is_given_up_after_a_few_tries_with_one_log_line()
    {
        string id = Guid.NewGuid().ToString();
        string slug = Make("slug", id);
        File.Delete(Path.Combine(slug, id + ".jsonl"));
        Directory.CreateDirectory(Path.Combine(slug, id + ".jsonl"));
        var log = new List<string>();
        int pauses = 0;

        bool deleted = ClaudeSessionCleanup.Delete(_config, id, log.Add, _ => pauses++);

        Assert.False(deleted);
        Assert.Equal(2, pauses);
        Assert.Contains(id, Assert.Single(log), StringComparison.Ordinal);
    }

    [Fact]
    public void A_caller_session_is_kept_and_a_run_without_one_gets_a_new_id()
    {
        var withSession = TestData.Request() with { SessionId = "0f8fad5b-d9cb-469f-a165-70867728950e" };
        var args = ClaudeArgumentBuilder.Build(withSession, ClaudeRunFiles.For(Path.Combine(_config, "run")), TestData.Options());
        Assert.Equal(withSession.SessionId, args[args.ToList().IndexOf("--session-id") + 1]);

        var without = ClaudeArgumentBuilder.Build(withSession with { SessionId = null }, ClaudeRunFiles.For(Path.Combine(_config, "run")), TestData.Options());
        string made = without[without.ToList().IndexOf("--session-id") + 1];
        Assert.True(Guid.TryParse(made, out _));
        Assert.NotEqual(withSession.SessionId, made);
    }
}
