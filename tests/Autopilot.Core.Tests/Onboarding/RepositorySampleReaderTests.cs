using Autopilot.Core.Onboarding.Prompts;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class RepositorySampleReaderTests : IDisposable
{
    private readonly string _repo = Directory.CreateDirectory(
        Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12])).FullName;

    public void Dispose()
    {
        if (Directory.Exists(_repo)) Directory.Delete(_repo, recursive: true);
    }

    private void Write(string rel, string text)
    {
        var path = Path.Combine(_repo, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    [Fact]
    public void Default_limits_come_from_one_place()
    {
        var d = RepositorySampleLimits.Default;
        Assert.Equal(RepositorySampleLimits.DefaultMaxFiles, d.MaxFiles);
        Assert.Equal(RepositorySampleLimits.DefaultMaxBytesPerFile, d.MaxBytesPerFile);
        Assert.Equal(RepositorySampleLimits.DefaultMaxTotalBytes, d.MaxTotalBytes);
        Assert.True(d.MaxFiles > 0 && d.MaxBytesPerFile > 0 && d.MaxTotalBytes >= d.MaxBytesPerFile);
    }

    [Fact]
    public void File_count_limit_is_enforced_and_shallow_files_come_first()
    {
        Write("README.md", "readme");
        Write("src/a/deep.cs", "deep");
        Write("src/b.cs", "b");
        Write("src/c.cs", "c");

        var sample = RepositorySampleReader.Read(_repo, new RepositorySampleLimits(2, 1000, 10_000));

        Assert.Equal(["README.md", "src/b.cs"], sample.Files.Select(f => f.RelativePath));
        Assert.Equal(2, sample.LeftOut);
    }

    [Fact]
    public void Per_file_size_limit_cuts_the_file()
    {
        Write("big.txt", new string('x', 500));

        var file = Assert.Single(RepositorySampleReader.Read(_repo, new RepositorySampleLimits(10, 100, 10_000)).Files);

        Assert.True(file.Truncated);
        Assert.Equal(100, file.Content.Length);
        Assert.Equal(100, file.Bytes);
    }

    [Fact]
    public void Total_size_limit_is_enforced()
    {
        for (var i = 0; i < 5; i++) Write($"f{i}.txt", new string('y', 60));

        var sample = RepositorySampleReader.Read(_repo, new RepositorySampleLimits(10, 100, 150));

        Assert.True(sample.TotalBytes <= 150);
        Assert.Equal([60, 60, 30], sample.Files.Select(f => f.Bytes));
        Assert.True(sample.Files[2].Truncated);
        Assert.Equal(2, sample.LeftOut);
    }

    [Fact]
    public void Default_limits_bound_a_large_repository()
    {
        var limits = RepositorySampleLimits.Default;
        for (var i = 0; i < limits.MaxFiles + 10; i++) Write($"src/f{i:000}.cs", new string('z', limits.MaxBytesPerFile * 2));

        var sample = RepositorySampleReader.Read(_repo);

        Assert.True(sample.Files.Count <= limits.MaxFiles);
        Assert.True(sample.TotalBytes <= limits.MaxTotalBytes);
        Assert.All(sample.Files, f => Assert.True(f.Bytes <= limits.MaxBytesPerFile));
        Assert.True(sample.LeftOut > 0);
    }

    [Fact]
    public void Binary_files_and_skipped_folders_are_not_sampled()
    {
        Write("a.txt", "text");
        Write("node_modules/x.js", "x");
        Write(".git/config", "x");
        Write("bin/Debug/app.txt", "x");
        File.WriteAllBytes(Path.Combine(_repo, "img.png"), [0x89, 0x50, 0x00, 0x01]);

        var sample = RepositorySampleReader.Read(_repo);

        Assert.Equal(["a.txt"], sample.Files.Select(f => f.RelativePath));
    }

    [Fact]
    public void Missing_root_gives_an_empty_sample()
    {
        var sample = RepositorySampleReader.Read(Path.Combine(_repo, "missing"));
        Assert.Empty(sample.Files);
    }
}
