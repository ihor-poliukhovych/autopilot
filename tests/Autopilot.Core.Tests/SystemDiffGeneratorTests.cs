using System.Text.Json;
using System.Text.RegularExpressions;
using Autopilot.Core.Config;
using Autopilot.Core.Diff;

namespace Autopilot.Core.Tests;

public sealed class SystemDiffGeneratorTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "autopilot-sd-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class FakeExplainer(string json, bool succeed = true) : IAgentRunner
    {
        public List<AgentRunRequest> Requests { get; } = [];

        public Task<AgentRunResult> RunAsync(AgentRunRequest request, CancellationToken ct)
        {
            Requests.Add(request);
            var structured = JsonDocument.Parse(json).RootElement.Clone();
            return Task.FromResult(new AgentRunResult(succeed, "", structured, 1, TokenUsage.Zero, TimeSpan.Zero, null, succeed ? null : "boom"));
        }
    }

    private const string Hostile = """
        {"summary":"Adds <b>caching</b> see https://evil.example/x.js",
         "areas":[{"name":"Cache","description":"A new cache. @import url(http://evil.example/a.css)","hunks":["+ var url = \"http://evil.example\";\n+ <script src=\"https://evil.example/a.js\"></script>"]},
                  {"name":"Web","description":"Endpoint","hunks":[]}],
         "checkByHand":["Open the page"],"risks":["Cache is not covered by tests"]}
        """;

    [Fact]
    public async Task The_page_is_written_into_the_run_folder_with_every_section()
    {
        var runFolder = Path.Combine(_folder, "out", "runs", "7");
        var explainer = new FakeExplainer(Hostile);
        var path = await new SystemDiffGenerator(explainer).GenerateAsync(runFolder, "Task 7", "diff --git a b", new RoleConfig(), _folder, default);

        Assert.Equal(Path.Combine(runFolder, "system-diff.html"), path);
        var html = await File.ReadAllTextAsync(path);
        foreach (var id in new[] { "summary", "areas", "check", "risks", "details" })
        {
            Assert.Contains($"id=\"{id}\"", html, StringComparison.Ordinal);
        }

        Assert.Equal(2, Regex.Matches(html, "<details>").Count);
        Assert.Contains("--bg:", html, StringComparison.Ordinal);
        Assert.Contains("prefers-color-scheme:dark", html, StringComparison.Ordinal);
        Assert.Contains("diff --git a b", Assert.Single(explainer.Requests).Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_page_has_no_external_reference_even_when_the_agent_writes_urls_and_tags()
    {
        var path = await new SystemDiffGenerator(new FakeExplainer(Hostile)).GenerateAsync(_folder, "t", "d", new RoleConfig(), _folder, default);
        var html = await File.ReadAllTextAsync(path);

        Assert.DoesNotContain("http://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("https://", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("@import", html, StringComparison.OrdinalIgnoreCase);
        // The page's own fixed script is the only script; nothing the agent wrote becomes one.
        var ownScript = "<script>" + SystemDiffGenerator.Script + "</script>";
        Assert.Contains(ownScript, html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script", html.Replace(ownScript, string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<b>", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"(?i)<[^>]*\b(src|href)\s*=", html);
    }

    [Fact]
    public async Task Generating_again_overwrites_the_page_and_a_failed_agent_keeps_the_old_one()
    {
        var generator = (string json, bool ok) => new SystemDiffGenerator(new FakeExplainer(json, ok));
        const string first = """{"summary":"first","areas":[],"checkByHand":[],"risks":[]}""";
        const string second = """{"summary":"second","areas":[],"checkByHand":[],"risks":[]}""";
        var path = await generator(first, true).GenerateAsync(_folder, "t", "d", new RoleConfig(), _folder, default);
        await generator(second, true).GenerateAsync(_folder, "t", "d", new RoleConfig(), _folder, default);
        Assert.Contains("second", await File.ReadAllTextAsync(path), StringComparison.Ordinal);

        await Assert.ThrowsAsync<InvalidOperationException>(() => generator(first, false).GenerateAsync(_folder, "t", "d", new RoleConfig(), _folder, default));
        Assert.Contains("second", await File.ReadAllTextAsync(path), StringComparison.Ordinal);
    }
}
