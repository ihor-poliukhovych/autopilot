using System.Net;

namespace Autopilot.Web.Tests;

/// <summary>GET /logs: only files under out\, no .., no absolute paths, no settings/secret files, size cap, redaction (task 604).</summary>
public sealed class LogEndpointTests
{
    private const string Url = "/api/projects/demo/logs";

    private static string Put(UiFixture ui, string rel, string text)
    {
        var path = Path.Combine(ui.Workspace.ProjectFolder("demo"), "out", rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    [Fact]
    public async Task A_log_under_out_is_returned_as_text()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Put(ui, "runs/7/1-implementer/claude-stderr.txt", "boom: build failed\n");

        var (status, body) = await ui.GetAsync($"{Url}?path=runs/7/1-implementer/claude-stderr.txt");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("boom: build failed\n", body.GetProperty("text").GetString());
        Assert.False(body.GetProperty("hasMore").GetBoolean());
    }

    [Theory]
    [InlineData("../settings.json")]
    [InlineData("runs/../../secrets.txt")]
    [InlineData("runs%2F..%2F..%2Fx.txt")]
    [InlineData("..%5C..%5Cx.txt")]
    [InlineData("/etc/passwd")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("C:%5CWindows%5Cwin.ini")]
    [InlineData("%5C%5Cserver%5Cshare%5Cx.txt")]
    public async Task Traversal_and_absolute_paths_are_refused(string path)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        File.WriteAllText(Path.Combine(ui.Workspace.ProjectFolder("demo"), "settings.json"), "{}");

        var (status, _) = await ui.GetAsync($"{Url}?path={path}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
    }

    [Theory]
    [InlineData("settings.json")]
    [InlineData("runs/1/mcp.json")]
    [InlineData("runs/1/.env")]
    [InlineData("jobs/a/id_rsa")]
    [InlineData("runs/1/server.pem")]
    [InlineData("runs/1/secrets.txt")]
    [InlineData("runs/1/api-token.log")]
    public async Task Settings_and_secret_looking_files_are_refused_even_when_they_exist(string rel)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Put(ui, rel, "password=hunter2hunter2");

        var (status, body) = await ui.GetAsync($"{Url}?path={rel}");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        Assert.DoesNotContain("hunter2", body.ToString());
    }

    [Fact]
    public async Task A_file_outside_out_is_not_served()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        File.WriteAllText(Path.Combine(ui.Workspace.ProjectFolder("demo"), "notes.txt"), "outside");

        var (status, _) = await ui.GetAsync($"{Url}?path=notes.txt");

        Assert.Equal(HttpStatusCode.NotFound, status);
    }

    [Fact]
    public async Task A_big_log_returns_only_the_last_kb_and_before_loads_the_earlier_part()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var text = string.Concat(Enumerable.Range(0, 3000).Select(i => $"line {i:D5}\n")); // 11 bytes each, 33000
        Put(ui, "jobs/j1/log.txt", text);

        var (_, last) = await ui.GetAsync($"{Url}?path=jobs/j1/log.txt&kb=10");
        var lastText = last.GetProperty("text").GetString()!;
        Assert.Equal(10 * 1024, lastText.Length);
        Assert.EndsWith("line 02999\n", lastText);
        Assert.True(last.GetProperty("hasMore").GetBoolean());
        Assert.Equal(33000, last.GetProperty("size").GetInt64());

        var start = last.GetProperty("start").GetInt64();
        var (_, earlier) = await ui.GetAsync($"{Url}?path=jobs/j1/log.txt&kb=10&before={start}");
        var earlierText = earlier.GetProperty("text").GetString()!;
        Assert.Equal(text[..(int)start][^earlierText.Length..], earlierText);
        Assert.Equal(start, earlier.GetProperty("end").GetInt64());
        Assert.True(earlier.GetProperty("hasMore").GetBoolean());

        var all = earlierText + lastText;
        var cursor = earlier;
        while (cursor.GetProperty("hasMore").GetBoolean())
        {
            (_, cursor) = await ui.GetAsync($"{Url}?path=jobs/j1/log.txt&kb=10&before={cursor.GetProperty("start").GetInt64()}");
            all = cursor.GetProperty("text").GetString() + all;
        }

        Assert.Equal(text, all);
    }

    [Fact]
    public async Task Tokens_and_keys_are_replaced_with_the_marker()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        Put(ui, "runs/1/1-implementer/claude-stderr.txt",
            "ANTHROPIC_API_KEY=sk-ant-api03-abcdefghijklmnopqrstuvwx\n" +
            "git push https://x:ghp_abcdefghijklmnopqrstuvwxyz0123456789@github.com\n" +
            "Authorization: Bearer abcdef0123456789abcdef\n" +
            "{\"token\": \"s3cr3tvalue99\"}\n" +
            "-----BEGIN RSA PRIVATE KEY-----\nMIIEabc\n-----END RSA PRIVATE KEY-----\n" +
            "build ok in 3s\n");

        var (_, body) = await ui.GetAsync($"{Url}?path=runs/1/1-implementer/claude-stderr.txt");
        var text = body.GetProperty("text").GetString()!;

        foreach (var secret in new[] { "sk-ant-api03", "ghp_abcdef", "abcdef0123456789abcdef", "s3cr3tvalue99", "MIIEabc" })
        {
            Assert.DoesNotContain(secret, text);
        }

        Assert.Contains(LogFiles.Marker, text);
        Assert.Contains("build ok in 3s", text);
    }
}
