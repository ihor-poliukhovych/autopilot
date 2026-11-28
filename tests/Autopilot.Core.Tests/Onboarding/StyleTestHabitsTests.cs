using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class StyleTestHabitsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "testhabits-" + Guid.NewGuid().ToString("N"));

    public StyleTestHabitsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private void Write(string rel, string text = "")
    {
        var full = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static StyleFact Get(IReadOnlyList<StyleFact> facts, string name) => facts.Single(f => f.Name == name);

    [Fact]
    public void Empty_repo_gives_unknown_for_every_name()
    {
        var facts = StyleTestHabits.ReadFacts(_root);
        Assert.Equal(5, facts.Count);
        Assert.All(facts, f => Assert.True(f.IsUnknown));
    }

    [Fact]
    public void Missing_root_does_not_throw()
    {
        var facts = StyleTestHabits.ReadFacts(Path.Combine(_root, "nope"));
        Assert.All(facts, f => Assert.True(f.IsUnknown));
    }

    [Fact]
    public void Repo_without_tests_is_unknown()
    {
        Write("src/App.cs", "class App { void M() { try { } catch { } } }");
        Assert.All(StyleTestHabits.ReadFacts(_root), f => Assert.True(f.IsUnknown));
    }

    [Fact]
    public void Separate_tests_folder_location()
    {
        Write("src/A.cs");
        Write("tests/ATests.cs");
        Write("tests/BTests.cs");
        Write("tests/CTests.cs");
        Write("tests/DTests.cs");
        var f = Get(StyleTestHabits.ReadFacts(_root), StyleTestHabits.TestLocationFactName);
        Assert.Equal("separate tests folder", f.Value);
        Assert.Equal(1, f.Share);
        Assert.Equal(3, f.ExamplePaths.Count);
    }

    [Fact]
    public void Tests_next_to_sources_location()
    {
        Write("src/a.ts");
        Write("src/a.test.ts");
        Write("src/b.test.ts");
        var f = Get(StyleTestHabits.ReadFacts(_root), StyleTestHabits.TestLocationFactName);
        Assert.Equal("next to sources", f.Value);
    }

    [Theory]
    [InlineData("tests/FooTests.cs", "*Tests.cs")]
    [InlineData("src/foo.test.ts", "*.test.ts")]
    [InlineData("src/foo.spec.ts", "*.spec.ts")]
    [InlineData("tests/test_foo.py", "test_*.py")]
    public void Test_file_naming(string path, string expected)
    {
        Write(path);
        Assert.Equal(expected, Get(StyleTestHabits.ReadFacts(_root), StyleTestHabits.TestNamingFactName).Value);
    }

    [Fact]
    public void Describe_it_style()
    {
        Write("src/a.spec.ts", "describe('a', () => { it('works', () => {}); });");
        Assert.Equal("describe/it", Get(StyleTestHabits.ReadFacts(_root), StyleTestHabits.TestStyleFactName).Value);
    }

    [Fact]
    public void Arrange_act_assert_style()
    {
        Write("tests/ATests.cs", "[Fact] public void M() {\n // Arrange\n // Act\n // Assert\n}");
        Assert.Equal("arrange-act-assert", Get(StyleTestHabits.ReadFacts(_root), StyleTestHabits.TestStyleFactName).Value);
    }

    [Fact]
    public void Plain_method_names_style()
    {
        Write("tests/ATests.cs", "[Fact] public void Does_the_thing() { Assert.True(true); }");
        Assert.Equal("plain test method names", Get(StyleTestHabits.ReadFacts(_root), StyleTestHabits.TestStyleFactName).Value);
    }

    [Fact]
    public void Error_handling_and_logging_detected()
    {
        Write("tests/ATests.cs");
        Write("src/A.cs", "class A { ILogger _l; void M() { try { } catch (Exception) { } } }");
        Write("src/B.cs", "class B { ILogger<B> _l; void M() { try { } catch (Exception) { } } }");
        var facts = StyleTestHabits.ReadFacts(_root);
        Assert.Equal("try/catch", Get(facts, StyleTestHabits.ErrorHandlingFactName).Value);
        Assert.Equal("ILogger", Get(facts, StyleTestHabits.LoggingFactName).Value);
    }

    [Fact]
    public void Result_types_console_and_python_logging()
    {
        Write("tests/ATests.cs");
        Write("src/a.ts", "function f(): Result<number> { console.log('x'); }");
        Assert.Equal("result-type", Get(StyleTestHabits.ReadFacts(_root), StyleTestHabits.ErrorHandlingFactName).Value);
        Assert.Equal("console.log", Get(StyleTestHabits.ReadFacts(_root), StyleTestHabits.LoggingFactName).Value);
        Write("src/b.py", "log = logging.getLogger(__name__)\nraise ValueError('x')\n");
        Write("src/c.py", "log = logging.getLogger(__name__)\nraise ValueError('x')\n");
        var facts = StyleTestHabits.ReadFacts(_root);
        Assert.Equal("logging.getLogger", Get(facts, StyleTestHabits.LoggingFactName).Value);
        Assert.Equal("exceptions", Get(facts, StyleTestHabits.ErrorHandlingFactName).Value);
    }

    [Fact]
    public void Skipped_directories_are_ignored()
    {
        foreach (var d in new[] { "bin", "obj", "node_modules", ".git", ".autopilot" })
            Write($"{d}/XTests.cs");
        Assert.All(StyleTestHabits.ReadFacts(_root), f => Assert.True(f.IsUnknown));
    }

    [Fact]
    public void Depth_cap_and_size_cap()
    {
        Write("a/b/c/d/e/f/g/h/i/j/DeepTests.cs");
        Assert.All(StyleTestHabits.ReadFacts(_root), f => Assert.True(f.IsUnknown));

        Write("tests/BigTests.cs", "describe('x'" + new string(' ', 300 * 1024));
        var f = Get(StyleTestHabits.ReadFacts(_root), StyleTestHabits.TestStyleFactName);
        Assert.True(f.IsUnknown);
    }

    [Fact]
    public void Does_not_write_to_repo()
    {
        Write("tests/ATests.cs");
        var before = Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Length;
        StyleTestHabits.ReadFacts(_root);
        Assert.Equal(before, Directory.GetFileSystemEntries(_root, "*", SearchOption.AllDirectories).Length);
    }
}
