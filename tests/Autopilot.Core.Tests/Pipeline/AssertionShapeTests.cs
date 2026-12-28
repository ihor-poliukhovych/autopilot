using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>Assertions the guard cannot see on one line: a call of a local helper that asserts, and a statement over several lines (issue 989).</summary>
public sealed class AssertionShapeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-shapes-" + Guid.NewGuid().ToString("N"));

    public AssertionShapeTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private RedTestCheck Check(string before, string from, string to, string path = "tests/T.cs")
    {
        Assert.Contains(from, before, StringComparison.Ordinal);
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, before.Replace(from, to, StringComparison.Ordinal));
        return RedTestGuard.CheckExisting(new RedTestSnapshot([new(path, before)]), _root, [path + ": changed"]);
    }

    private static string[] Rules(RedTestCheck check) => [.. check.Findings.Select(f => f.RuleId)];

    private static string Class(string members) => ("public class T\n{\n" + members + "\n}\n").ReplaceLineEndings("\n");

    private static readonly string WithHelper = Class("""
            [Fact]
            public async Task Missing()
            {
                var id = Seed("first");
                Check(await logic.DoAsync(id), Status.NotFound, "There is no such item.");
            }

            private static void Check(Result result, Status status, string text)
            {
                Assert.Equal(status, result.Status);
                Assert.Equal(text, result.Message);
            }

            private static int Seed(string name) => name.Length;
        """);

    [Fact]
    public void A_changed_argument_of_a_local_helper_that_asserts_is_held()
    {
        var check = Check(WithHelper, "There is no such item.", "Not found.");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal([new AssertionChange("tests/T.cs",
            "Check(await logic.DoAsync(id), Status.NotFound, \"There is no such item.\");",
            "Check(await logic.DoAsync(id), Status.NotFound, \"Not found.\");") { Test = "public async Task Missing()" }], check.Changes);
    }

    [Fact]
    public void A_removed_call_of_a_helper_that_asserts_is_a_removed_assertion()
    {
        var check = Check(WithHelper, "        Check(await logic.DoAsync(id), Status.NotFound, \"There is no such item.\");\n", string.Empty);

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(check));
    }

    [Fact]
    public void A_change_of_the_arrangement_only_is_not_held()
    {
        var check = Check(WithHelper, "Seed(\"first\")", "Seed(\"second\")");

        Assert.True(check.Passed, string.Join("; ", check.Findings.Select(f => f.Message)));
    }

    [Fact]
    public void A_helper_that_asserts_through_another_helper_counts()
    {
        var before = Class("""
                [Fact]
                public void One() => Outer(1);

                [Fact]
                public void Two()
                {
                    Outer(2);
                }

                private void Outer(int n) => Inner(n);

                private void Inner(int n)
                {
                    Assert.True(n > 0);
                }
            """);

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(Check(before, "Outer(2);", "Outer(3);")));
    }

    [Theory]
    [InlineData("tests/T.cs", "Assert.Equal($\"{Url(\"http://a\")}/old\",\n            x);")]
    [InlineData("tests/T.cs", "Assert.Equal(\n            $\"{Url(\"http://a\")}/old\",\n            x);")]
    [InlineData("tests/T.cs", "Assert.Equal($\"{Url(\"/*\")}\",\n            \"/old\");")]
    [InlineData("tests/T.cs", "Assert.Equal(\n            $@\"{Url(\"//\")}/old\",\n            x);")]
    [InlineData("tests/a.test.ts", "expect(x).toBe(\n            `${url(`http://a`)}/old`);")]
    [InlineData("tests/test_a.py", "assert x == (\n            f\"{url(\"#a\")}/old\")")]
    public void A_comment_mark_inside_an_interpolation_hole_hides_nothing(string path, string statement)
    {
        var before = path.EndsWith(".cs", StringComparison.Ordinal)
            ? Class("    [Fact]\n    public void One()\n    {\n        " + statement + "\n    }")
            : (path.EndsWith(".py", StringComparison.Ordinal) ? "def test_one():\n    " : "it(\"one\", () => {\n  ") + statement + "\n" + (path.EndsWith(".py", StringComparison.Ordinal) ? "" : "})\n");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(Check(before, "/old", "/new", path)));
    }

    // What the line by line comparison held before is still held.
    [Fact]
    public void A_line_break_inside_a_string_that_becomes_a_space_is_held()
    {
        var before = Class("    [Fact]\n    public void One()\n    {\n        Assert.Equal(@\"a\nb\", x);\n    }");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(Check(before, "a\nb", "a b")));
    }

    [Theory]
    [InlineData("\"old text\",", "\"new text\",")]
    [InlineData("result.Message);", "result.Title);")]
    public void A_changed_value_on_a_continuation_line_is_held(string from, string to)
    {
        var before = Class("""
                [Fact]
                public void One()
                {
                    var result = Run("a");
                    Assert.Equal(
                        "old text",
                        result.Message);
                }
            """);

        var check = Check(before, from, to);

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        var change = Assert.Single(check.Changes);
        Assert.Equal("Assert.Equal( \"old text\", result.Message);", change.Old);
        Assert.Contains(to, change.New, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("result.Should()\n            .Be(1);", ".Be(1)", ".Be(2)")]
    [InlineData("(await Get(\n            \"a\"))\n            .Should().Be(1);", "\"a\"", "\"b\"")]
    [InlineData("Assert.Contains(\"\"\"\n            old ( line\n            \"\"\", text);", "old ( line", "new ( line")]
    [InlineData("Assert.True(value == ')' &&\n            other == 1);", "other == 1", "other == 2")]
    [InlineData("Assert.Equal(\"\"\"a\\\"\"\",\n            old);", "old", "other")]
    [InlineData("Assert.Contains(items, i =>\n            i.Count == 1);", "i.Count == 1", "i.Count > 0")]
    public void A_changed_value_in_a_statement_over_several_lines_is_held(string statement, string from, string to)
    {
        var before = Class("    [Fact]\n    public async Task One()\n    {\n        var x = 1;\n        " + statement + "\n        Done(x);\n    }");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(Check(before, from, to)));
        Assert.True(Check(before, "var x = 1;", "var x = 2;").Passed);
        Assert.True(Check(before, "Done(x);", "Done(x + 1);").Passed);
    }

    [Theory]
    [InlineData("tests/a.test.ts", "function check(value: number) {\n  expect(value).toBe(1);\n}\n\nit(\"one\", () => {\n  const x = 1\n  check(x)\n})\n", "check(x)", "check(x + 1)", "const x = 1", "const x = 2")]
    [InlineData("tests/b.test.ts", "const check = async (value) => {\n  expect(value).toBe(1);\n};\n\nit(\"one\", async () => {\n  const x = 1;\n  await check(x);\n});\n", "check(x);", "check(2);", "const x = 1", "const x = 2")]
    [InlineData("tests/c.test.js", "it(\"one\", () => {\n  const x = 1\n  expect(x)\n    .toEqual({\n      name: \"old\",\n    })\n})\n", "\"old\"", "\"new\"", "const x = 1", "const x = 2")]
    [InlineData("tests/test_d.py", "def check(value):\n    assert value == 1\n\ndef test_one():\n    x = 1  # (\n    check(x)\n", "check(x)", "check(2)", "x = 1", "x = 3")]
    [InlineData("tests/test_e.py", "def test_one():\n    x = 1\n    assert x == {\n        \"name\": \"old\",\n    }\n", "\"old\"", "\"new\"", "x = 1", "x = 2")]
    public void Other_languages_are_read_the_same_way(string path, string before, string from, string to, string arrangement, string changed)
    {
        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(Check(before, from, to, path)));
        Assert.True(Check(before, arrangement, changed, path).Passed);
    }

    [Fact]
    public void A_removed_assertion_inside_a_wrapping_assertion_is_still_removed()
    {
        var before = Class("""
                [Fact]
                public void One()
                {
                    Assert.Multiple(
                        () => Assert.Equal(1, a),
                        () => Assert.Equal(2, b));
                }
            """);

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(Check(before, "() => Assert.Equal(1, a),\n", "\n")));
    }
}
