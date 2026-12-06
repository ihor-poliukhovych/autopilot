using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Gate;

public class ChangedTestsTests
{
    private static FileChange C(string path, FileChangeKind kind, string? old = null) => new(path, kind, 1, 0, old);

    private static IReadOnlyList<ChangedTestFile> Run(IReadOnlyList<FileChange> changes, string content = "public class FooTests { }")
        => ChangedTests.Find(changes, _ => content);

    [Fact]
    public void Added_and_modified_files_are_returned()
    {
        var r = Run([C("tests/A.Tests/ATests.cs", FileChangeKind.Added), C("tests/A.Tests/BTests.cs", FileChangeKind.Modified)]);
        Assert.Equal(["tests/A.Tests/ATests.cs", "tests/A.Tests/BTests.cs"], r.Select(f => f.Path));
        Assert.Equal(["FooTests"], r[0].ClassNames);
    }

    [Fact]
    public void Deleted_files_are_never_returned()
    {
        Assert.Empty(Run([C("tests/A.Tests/ATests.cs", FileChangeKind.Deleted)]));
    }

    [Fact]
    public void Renamed_file_is_returned_under_its_new_path()
    {
        var r = Run([C("tests/New.Tests/NewTests.cs", FileChangeKind.Renamed, "tests/Old.Tests/OldTests.cs")]);
        Assert.Equal("tests/New.Tests/NewTests.cs", Assert.Single(r).Path);
    }

    [Theory]
    [InlineData("tests/Foo/BarTests.cs", true)]
    [InlineData("tests\\Foo\\BarTests.cs", true)]
    [InlineData("src/Autopilot.Core.Tests/Gate/XTests.cs", true)]
    [InlineData("src\\Autopilot.Core.Tests\\XTests.cs", true)]
    [InlineData("src/Autopilot.Core/Gate/X.cs", false)]
    [InlineData("tests/Foo/data.json", false)]
    [InlineData("src/Autopilot.Core.Tests/readme.md", false)]
    [InlineData("src/MyTests/X.cs", false)]
    public void Test_file_detection(string path, bool expected)
    {
        Assert.Equal(expected, ChangedTests.IsTestFile(path));
        Assert.Equal(expected ? 1 : 0, Run([C(path, FileChangeKind.Added)]).Count);
    }

    [Fact]
    public void Several_classes_with_modifiers_are_all_returned()
    {
        const string src = """
            public class A { }
            internal sealed class B { }
            public static class C { }
            public sealed partial class D { }
            """;
        var r = Run([C("tests/X/T.cs", FileChangeKind.Added)], src);
        Assert.Equal(["A", "B", "C", "D"], Assert.Single(r).ClassNames);
    }

    [Fact]
    public void File_without_a_class_is_left_out()
    {
        Assert.Empty(Run([C("tests/X/T.cs", FileChangeKind.Added)], "namespace X; public record R();"));
    }

    [Fact]
    public void Unreadable_file_is_left_out()
    {
        Assert.Empty(ChangedTests.Find([C("tests/X/T.cs", FileChangeKind.Added)], _ => null));
    }
}
