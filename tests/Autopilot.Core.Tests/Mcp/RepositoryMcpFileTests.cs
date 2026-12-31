using Autopilot.Core.Mcp;

namespace Autopilot.Core.Tests.Mcp;

public sealed class RepositoryMcpFileTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);

    public RepositoryMcpFileTests() => Directory.CreateDirectory(_repo);

    public void Dispose() => Directory.Delete(_repo, recursive: true);

    private string Mcp => Path.Combine(_repo, ".mcp.json");

    private string Keep => Path.Combine(_repo, "run");

    private string Kept => Path.Combine(Keep, RepositoryMcpFile.KeptName);

    [Theory]
    [InlineData(null)]
    [InlineData("before")]
    public void A_file_that_did_not_change_is_left_alone(string? content)
    {
        if (content is not null)
        {
            File.WriteAllText(Mcp, content);
        }

        Assert.Null(RepositoryMcpFile.Take(_repo).PutBack(Keep));
        Assert.Equal(content is not null, File.Exists(Mcp));
        Assert.False(Directory.Exists(Keep));
    }

    [Fact]
    public void A_changed_file_is_put_back_and_kept()
    {
        File.WriteAllText(Mcp, "before");
        var file = RepositoryMcpFile.Take(_repo);
        File.WriteAllText(Mcp, "after");

        Assert.Contains(Kept, file.PutBack(Keep), StringComparison.Ordinal);
        Assert.Equal("before", File.ReadAllText(Mcp));
        Assert.Equal("after", File.ReadAllText(Kept));
    }

    [Fact]
    public void A_new_file_is_taken_away_and_a_removed_one_comes_back()
    {
        var none = RepositoryMcpFile.Take(_repo);
        File.WriteAllText(Mcp, "new");
        Assert.NotNull(none.PutBack(Keep));
        Assert.False(File.Exists(Mcp));

        File.WriteAllText(Mcp, "before");
        var some = RepositoryMcpFile.Take(_repo);
        File.Delete(Mcp);
        Assert.NotNull(some.PutBack(Keep));
        Assert.Equal("before", File.ReadAllText(Mcp));
    }

    [Fact]
    public void A_folder_or_a_link_in_its_place_is_taken_away_and_what_the_link_leads_to_stays()
    {
        File.WriteAllText(Mcp, "before");
        var file = RepositoryMcpFile.Take(_repo);
        File.Delete(Mcp);
        Directory.CreateDirectory(Mcp);
        Assert.NotNull(file.PutBack(Keep));
        Assert.Equal("before", File.ReadAllText(Mcp));

        if (OperatingSystem.IsWindows())
        {
            return; // Creating a link needs a right that a test run may not have.
        }

        var other = Path.Combine(_repo, "other.json");
        File.WriteAllText(other, "before");
        File.Delete(Mcp);
        File.CreateSymbolicLink(Mcp, other);
        Assert.NotNull(file.PutBack(Path.Combine(_repo, "run2")));
        Assert.Null(new FileInfo(Mcp).LinkTarget);
        Assert.Equal("before", File.ReadAllText(Mcp));
        Assert.True(File.Exists(other));
    }
}
