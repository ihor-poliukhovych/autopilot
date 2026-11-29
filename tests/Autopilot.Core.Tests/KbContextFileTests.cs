using Autopilot.Core.Knowledge;
using Xunit;

namespace Autopilot.Core.Tests;

public class KbContextFileTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "kbctx-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private static KbContextItem Item(string path, int tokens, bool always) =>
        new(new KbEntry { Path = path, Title = path, Kind = "note" }, tokens, always);

    [Fact]
    public void Write_then_read_returns_same_paths_order_and_tokens()
    {
        var dir = Path.Combine(_root, "run", "1");
        var ctx = new KbContextResult([Item("b.md", 10, true), Item("a.md", 25, false)]);

        KbContextFile.Write(dir, ctx);
        var read = KbContextFile.Read(dir);

        Assert.NotNull(read);
        Assert.Equal(["b.md", "a.md"], read!.Entries.Select(e => e.Path));
        Assert.Equal([10, 25], read.Entries.Select(e => e.Tokens));
        Assert.Equal([true, false], read.Entries.Select(e => e.Always));
        Assert.Equal(35, read.TotalTokens);
    }

    [Fact]
    public void Write_overwrites_existing_file()
    {
        KbContextFile.Write(_root, new KbContextResult([Item("a.md", 1, false)]));
        KbContextFile.Write(_root, new KbContextResult([Item("c.md", 2, true)]));

        Assert.Equal(["c.md"], KbContextFile.Read(_root)!.Entries.Select(e => e.Path));
    }

    [Fact]
    public void Empty_context_round_trips()
    {
        KbContextFile.Write(_root, new KbContextResult([]));
        var read = KbContextFile.Read(_root);

        Assert.NotNull(read);
        Assert.Empty(read!.Entries);
        Assert.Equal(0, read.TotalTokens);
    }

    [Fact]
    public void Missing_file_returns_null()
    {
        Assert.Null(KbContextFile.Read(Path.Combine(_root, "none")));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{\"entries\":[null]}")]
    public void Corrupt_file_returns_null(string content)
    {
        Directory.CreateDirectory(_root);
        File.WriteAllText(Path.Combine(_root, KbContextFile.FileName), content);

        Assert.Null(KbContextFile.Read(_root));
    }
}
