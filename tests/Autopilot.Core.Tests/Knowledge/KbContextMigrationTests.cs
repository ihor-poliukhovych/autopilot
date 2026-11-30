using System.Text.Json.Nodes;
using Autopilot.Core.Knowledge;
using Autopilot.Core.Settings;

namespace Autopilot.Core.Tests.Knowledge;

public sealed class KbContextMigrationTests : IDisposable
{
    private const string RulesText = "# Agent rules\r\n\r\nUse tabs.\n---\nkind: not front matter\nété — keep every byte.\n";
    private const string NestedText = "Nested folder file.\n";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "kbmig-" + Guid.NewGuid().ToString("N"));
    private readonly string _data;

    public KbContextMigrationTests()
    {
        _data = Path.Combine(_root, "data");
        Directory.CreateDirectory(_data);
        Write("docs/agent-rules.md", RulesText);
        Write("docs/more/nested.txt", NestedText);
        File.WriteAllText(SettingsPath, """{ "futureKey": { "a": 1 }, "context": ["docs/agent-rules.md", "docs/more"] }""");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch (IOException) { }
    }

    private string SettingsPath => Path.Combine(_data, "autopilot.json");

    private void Write(string rel, string text)
    {
        var path = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private IReadOnlyList<string> ContextSetting() => new ProjectSettingsService(_root, _data).Read().Config.Context;

    private KbEntry Migrated(string origin) =>
        Assert.Single(KnowledgeScanner.Scan(_root).Entries, e => e.Origin == origin);

    [Fact]
    public void Every_context_file_becomes_an_always_context_entry_with_its_full_text_and_origin()
    {
        var result = KbContextMigration.Run(_root, _data, dryRun: false);

        Assert.True(result.Succeeded, string.Join("; ", result.Problems));
        Assert.True(result.SettingRemoved);
        Assert.Equal(["docs/agent-rules.md", "docs/more/nested.txt"], result.Steps.Select(s => s.Origin));

        var rules = Migrated("docs/agent-rules.md");
        Assert.Equal("context", rules.Kind);
        Assert.True(rules.Always);
        Assert.Equal("docs/knowledge/context/docs-agent-rules.md", rules.Path);
        var written = File.ReadAllText(Path.Combine(_root, rules.Path));
        Assert.EndsWith(RulesText, written, StringComparison.Ordinal);
        Assert.Contains("origin: \"docs/agent-rules.md\"", written);

        var nested = Migrated("docs/more/nested.txt");
        Assert.EndsWith(NestedText, File.ReadAllText(Path.Combine(_root, nested.Path)), StringComparison.Ordinal);
    }

    [Fact]
    public void The_setting_is_removed_but_other_keys_and_the_original_files_stay()
    {
        KbContextMigration.Run(_root, _data, dryRun: false);

        Assert.Empty(ContextSetting());
        var raw = JsonNode.Parse(File.ReadAllText(SettingsPath))!.AsObject();
        Assert.False(raw.ContainsKey("context"));
        Assert.Equal(1, raw["futureKey"]!["a"]!.GetValue<int>());
        Assert.Equal(RulesText, File.ReadAllText(Path.Combine(_root, "docs", "agent-rules.md")));
        Assert.Equal(NestedText, File.ReadAllText(Path.Combine(_root, "docs", "more", "nested.txt")));
    }

    [Fact]
    public void A_dry_run_writes_nothing_and_keeps_the_setting()
    {
        var before = File.ReadAllText(SettingsPath);

        var result = KbContextMigration.Run(_root, _data, dryRun: true);

        Assert.True(result.Succeeded);
        Assert.True(result.DryRun);
        Assert.False(result.SettingRemoved);
        Assert.Equal(2, result.Steps.Count);
        Assert.False(Directory.Exists(Path.Combine(_root, "docs", "knowledge")));
        Assert.Equal(before, File.ReadAllText(SettingsPath));
    }

    [Fact]
    public void A_failed_write_leaves_the_setting_in_place()
    {
        var before = File.ReadAllText(SettingsPath);
        var calls = 0;

        var result = KbContextMigration.Run(_root, _data, dryRun: false, (path, text) =>
        {
            if (++calls == 2) throw new IOException("disk full");
            File.WriteAllText(path, text);
        });

        Assert.False(result.Succeeded);
        Assert.False(result.SettingRemoved);
        Assert.Contains(result.Problems, p => p.Contains("disk full", StringComparison.Ordinal));
        Assert.Equal(before, File.ReadAllText(SettingsPath));
        Assert.Equal(["docs/agent-rules.md", "docs/more"], ContextSetting());
        Assert.Equal(RulesText, File.ReadAllText(Path.Combine(_root, "docs", "agent-rules.md")));

        // Running it again finishes the job: the entry already written is kept, the missing one is written.
        var again = KbContextMigration.Run(_root, _data, dryRun: false);
        Assert.True(again.Succeeded, string.Join("; ", again.Problems));
        Assert.True(again.SettingRemoved);
        Assert.Contains(again.Steps, s => s.Origin == "docs/agent-rules.md" && s.AlreadyMigrated);
        Assert.Contains(again.Steps, s => s.Origin == "docs/more/nested.txt" && !s.AlreadyMigrated);
    }

    [Fact]
    public void A_missing_context_path_stops_the_migration_before_anything_is_written()
    {
        File.WriteAllText(SettingsPath, """{ "context": ["docs/agent-rules.md", "docs/gone.md"] }""");

        var result = KbContextMigration.Run(_root, _data, dryRun: false);

        Assert.False(result.Succeeded);
        Assert.False(Directory.Exists(Path.Combine(_root, "docs", "knowledge")));
        Assert.Equal(["docs/agent-rules.md", "docs/gone.md"], ContextSetting());
    }

    [Fact]
    public void Running_it_twice_is_safe()
    {
        var first = KbContextMigration.Run(_root, _data, dryRun: false);
        var files = Directory.GetFiles(Path.Combine(_root, "docs", "knowledge"), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(f => f + "|" + File.ReadAllText(f)).ToArray();

        var second = KbContextMigration.Run(_root, _data, dryRun: false);

        Assert.True(first.Succeeded);
        Assert.True(second.Succeeded);
        Assert.Empty(second.Steps);
        Assert.False(second.SettingRemoved);
        Assert.Equal(files, Directory.GetFiles(Path.Combine(_root, "docs", "knowledge"), "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).Select(f => f + "|" + File.ReadAllText(f)).ToArray());
    }

    [Fact]
    public void Running_it_again_with_the_setting_put_back_skips_migrated_files_and_overwrites_nothing()
    {
        KbContextMigration.Run(_root, _data, dryRun: false);
        var entry = Path.Combine(_root, "docs", "knowledge", "context", "docs-agent-rules.md");
        var written = File.ReadAllText(entry);
        File.WriteAllText(SettingsPath, """{ "context": ["docs/agent-rules.md", "docs/more"] }""");

        var again = KbContextMigration.Run(_root, _data, dryRun: false);

        Assert.True(again.Succeeded, string.Join("; ", again.Problems));
        Assert.All(again.Steps, s => Assert.True(s.AlreadyMigrated));
        Assert.Equal(written, File.ReadAllText(entry));
        Assert.Single(KnowledgeScanner.Scan(_root).Entries, e => e.Origin == "docs/agent-rules.md");
    }

    [Fact]
    public void An_existing_unrelated_entry_file_is_never_overwritten()
    {
        Write("docs/knowledge/context/docs-agent-rules.md", "---\ntitle: Mine\nkind: note\n---\nMINE\n");

        var result = KbContextMigration.Run(_root, _data, dryRun: false);

        Assert.False(result.Succeeded);
        Assert.False(result.SettingRemoved);
        Assert.Contains("MINE", File.ReadAllText(Path.Combine(_root, "docs", "knowledge", "context", "docs-agent-rules.md")));
        Assert.Equal(["docs/agent-rules.md", "docs/more"], ContextSetting());
    }
}
