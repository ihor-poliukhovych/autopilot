using Autopilot.Core.Gate;

namespace Autopilot.Core.Tests.Gate;

public class ChangedTestsTests
{
    private static FileChange C(string path, FileChangeKind kind, string? old = null) => new(path, kind, 1, 0, old);

    private static IReadOnlyList<ChangedTestFile> Run(IReadOnlyList<FileChange> changes, string content = "public class FooTests { [Fact] public void T() { } }")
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
    public void Several_test_classes_with_modifiers_are_all_returned()
    {
        const string src = """
            public class A { [Fact] public void T() { } }
            internal sealed class B { [Theory] public void T() { } }
            public static class C { [Test] public void T() { } }
            public sealed partial class D { [TestMethod] public void T() { } }
            """;
        var r = Run([C("tests/X/T.cs", FileChangeKind.Added)], src);
        Assert.Equal(["A", "B", "C", "D"], Assert.Single(r).ClassNames);
    }

    [Fact]
    public void Helper_class_without_test_methods_is_excluded()
    {
        const string src = """
            namespace My.Tests;
            public class A { public void Helper() { } }
            public class RealTests { [Fact] public void T() { } }
            """;
        var f = Assert.Single(Run([C("tests/X/T.cs", FileChangeKind.Added)], src));
        Assert.Equal(["RealTests"], f.ClassNames);
        Assert.Equal(["My.Tests.RealTests"], f.QualifiedClassNames);
    }

    [Fact]
    public void Nested_types_are_excluded()
    {
        const string src = """
            namespace My.Tests;
            public class OuterTests
            {
                [Fact] public void T() { }
                private class A { [Fact] public void Odd() { } }
                private sealed record R(int X);
            }
            """;
        var f = Assert.Single(Run([C("tests/X/T.cs", FileChangeKind.Added)], src));
        Assert.Equal(["OuterTests"], f.ClassNames);
    }

    [Fact]
    public void File_with_only_helper_classes_is_left_out()
    {
        Assert.Empty(Run([C("tests/X/T.cs", FileChangeKind.Added)], "namespace N; class A { } class B { }"));
    }

    [Fact]
    public void File_scoped_namespace_qualifies_the_class()
    {
        var f = Assert.Single(Run([C("tests/X/T.cs", FileChangeKind.Added)], "namespace Foo.Bar; public class XTests { [Fact] public void T() { } }"));
        Assert.Equal(["Foo.Bar.XTests"], f.QualifiedClassNames);
    }

    [Fact]
    public void Block_namespaces_qualify_each_class_by_its_own_namespace()
    {
        const string src = """
            namespace One
            {
                public class ATests { [Fact] public void T() { } }
                namespace Inner { public class BTests { [Fact] public void T() { } } }
            }
            namespace Two
            {
                public class CTests { [Fact] public void T() { } }
            }
            """;
        var f = Assert.Single(Run([C("tests/X/T.cs", FileChangeKind.Added)], src));
        Assert.Equal(["One.ATests", "One.Inner.BTests", "Two.CTests"], f.QualifiedClassNames);
    }

    [Fact]
    public void Class_without_namespace_and_test_words_in_comments_and_strings()
    {
        const string src = """
            // [Fact] class Fake { }
            public class Helper { string s = "[Fact] {"; }
            public class RealTests { [Trait("a", "b"), Fact] public void T() { } }
            """;
        var f = Assert.Single(Run([C("tests/X/T.cs", FileChangeKind.Added)], src));
        Assert.Equal(["RealTests"], f.QualifiedClassNames);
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
