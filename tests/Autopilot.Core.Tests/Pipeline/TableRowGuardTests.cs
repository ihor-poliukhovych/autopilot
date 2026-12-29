using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>The rows of table tests beside other changes, under renamed tests and in spellings that are harder to read (ADR 0313).</summary>
public sealed class TableRowGuardTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-rows-" + Guid.NewGuid().ToString("N"));

    public TableRowGuardTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private RedTestCheck Compare(string before, string now, string path, bool named = false)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, now);
        return RedTestGuard.CheckExisting(new RedTestSnapshot([new(path, before)]), _root, named ? [path + ": changed"] : []);
    }

    private static string Changed(string text, params (string From, string To)[] edits)
    {
        foreach (var (from, to) in edits)
        {
            Assert.Contains(from, text, StringComparison.Ordinal);
            text = text.Replace(from, to, StringComparison.Ordinal);
        }

        return text;
    }

    private static string[] Rules(RedTestCheck check) => [.. check.Findings.Select(f => f.RuleId)];

    private static string Lf(string text) => text.ReplaceLineEndings("\n");

    private static readonly string Cs = Lf("""
        public class T
        {
            private const int Limit = 5;

            [Theory]
            [InlineData(1, 2, 3)]
            [InlineData(2, 3, 5)]
            public void Adds(int a, int b, int sum)
            {
                Assert.Equal(sum, a + b);
            }
        }
        """);

    private static readonly string Js = Lf("""
        const limit = 5;

        describe('math', () => {
          test.each([
            [1, 2, 3],
            [2, 3, 5],
          ])('adds %i', (a, b, sum) => {
            expect(a + b).toBe(sum);
          });
        });
        """);

    [Theory]
    [InlineData("tests/T.cs", "(2, 3, 5)", "(2, 3, 6)", "        Assert.Equal(sum, a + b);", "        // prepare the data\n        Seed();\n        Assert.Equal(sum, a + b);")]
    [InlineData("tests/a.test.js", "[2, 3, 5]", "[2, 3, 6]", "    expect(a + b)", "    // prepare the data\n    seed();\n    expect(a + b)")]
    public void A_line_that_moves_into_a_comment_or_out_of_it_beside_a_changed_row_keeps_the_warning(string path, string row, string changed, string at, string seeded)
    {
        var apart = Changed(path.EndsWith(".cs", StringComparison.Ordinal) ? Cs : Js, (at, seeded));
        var joined = Changed(apart, ("the data\n", "the data "));

        Assert.Equal([RedTestGuard.ExistingLoosenedRule, RedTestGuard.ExistingUnreportedRule], Rules(Compare(apart, Changed(joined, (row, changed)), path)));
        Assert.Equal([RedTestGuard.ExistingLoosenedRule, RedTestGuard.ExistingUnreportedRule], Rules(Compare(joined, Changed(apart, (row, changed)), path)));
    }

    [Theory]
    [InlineData("s.length > 7;", "s.length > 700;")]
    [InlineData("s.length > 7;", "s.length > 7; // longer")]
    public void Text_after_two_slashes_beside_a_changed_row_keeps_the_warning(string other, string otherChanged)
    {
        var before = Js + "\nconst long = (s) => /^https?:\\/\\//.test(s) && s.length > 7;\n";

        var both = Compare(before, Changed(before, ("[2, 3, 5]", "[2, 3, 6]"), (other, otherChanged)), "tests/a.test.js");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule, RedTestGuard.ExistingUnreportedRule], Rules(both));
    }

    [Theory]
    [InlineData("tests/T.cs", "(2, 3, 5)", "(2, 3, 6)", "Limit = 5", "Limit = 500")]
    [InlineData("tests/a.test.js", "[2, 3, 5]", "[2, 3, 6]", "limit = 5", "limit = 500")]
    public void A_changed_row_does_not_hide_another_change_of_the_file(string path, string row, string changed, string other, string otherChanged)
    {
        var before = path.EndsWith(".cs", StringComparison.Ordinal) ? Cs : Js;

        var both = Compare(before, Changed(before, (row, changed), (other, otherChanged)), path);
        Assert.Equal([RedTestGuard.ExistingLoosenedRule, RedTestGuard.ExistingUnreportedRule], Rules(both));
        Assert.Single(both.Changes);

        // Rows and layout only: the row finding names the whole change. A comment outside a row is one more change.
        var rows = Compare(before, Changed(before, (row, changed), ("b, ", "b,\n      ")), path);
        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(rows));
        var comment = Compare(before, "// sums\n" + Changed(before, (row, changed)), path);
        Assert.Equal([RedTestGuard.ExistingLoosenedRule, RedTestGuard.ExistingUnreportedRule], Rules(comment));

        // A preprocessor line around the code is a change.
        if (path.EndsWith(".cs", StringComparison.Ordinal))
        {
            var disabled = Compare(before, Changed(before, (row, changed), ("    [Theory]", "#if NEVER\n    [Theory]"), ("\n    }\n}", "\n    }\n#endif\n}")), path);
            Assert.Contains(RedTestGuard.ExistingUnreportedRule, Rules(disabled));
        }
    }

    [Fact]
    public void A_red_file_with_a_row_and_another_change_is_rejected_and_names_both()
    {
        var full = Path.Combine(_root, "T.cs");
        File.WriteAllText(full, Changed(Cs, ("(2, 3, 5)", "(2, 3, 6)"), ("Limit = 5", "Limit = 500")));

        var check = RedTestGuard.Check(new RedTestSnapshot([new("T.cs", Cs)]), _root, []);

        Assert.Equal([RedTestGuard.LoosenedRule, RedTestGuard.UnreportedRule], Rules(check));
    }

    [Theory]
    [InlineData("tests/T.cs", "void Adds(", "void Sums(", "    [InlineData(2, 3, 5)]\n", "", RedTestGuard.ExistingRemovedRule)]
    [InlineData("tests/T.cs", "class T", "class Renamed", "(2, 3, 5)", "(2, 3, 6)", RedTestGuard.ExistingLoosenedRule)]
    [InlineData("tests/a.test.js", "'adds %i'", "'sums %i'", "[2, 3, 5]", "[2, 3, 6]", RedTestGuard.ExistingLoosenedRule)]
    [InlineData("tests/a.test.js", "describe('math'", "describe('sums'", "    [2, 3, 5],\n", "", RedTestGuard.ExistingRemovedRule)]
    public void A_renamed_test_does_not_drop_or_change_a_row_unseen(string path, string name, string renamed, string row, string changed, string rule)
    {
        var before = path.EndsWith(".cs", StringComparison.Ordinal) ? Cs : Js;

        var check = Compare(before, Changed(before, (name, renamed), (row, changed)), path, named: true);
        Assert.Contains(check.Findings, f => f.RuleId == rule && f.Message.Contains("table-test row(s)", StringComparison.Ordinal));
        Assert.Contains(check.Changes, c => c.Old.Contains("2, 3, 5", StringComparison.Ordinal));

        var pure = Compare(before, Changed(before, (name, renamed)), path, named: true);
        Assert.DoesNotContain(pure.Findings, f => f.Message.Contains("table-test row(s)", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("/]/, 1", "/]/, 2")]
    [InlineData("/\\(/, 1", "/\\(/, 2")]
    [InlineData("/\"/, 1", "/\"/, 2")]
    public void A_regular_expression_in_a_script_table_does_not_end_the_reading(string row, string changed)
    {
        var before = Lf($$"""
            test.each([
              [{{row}}],
              [/b/, 3],
            ])('matches %s', (re, n) => {
              expect(re).toBeDefined();
            });
            """);

        foreach (var (from, to) in new[] { (row, changed), ("/b/, 3", "/b/, 4") })
        {
            var check = Compare(before, Changed(before, (from, to)), "tests/a.test.js");
            Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
            Assert.Equal($"[{from}]", check.Changes.Single().Old);
        }
    }

    [Theory]
    [InlineData("test.each<[number, number]>([")]
    [InlineData("it.each<{ a: Array<() => void> }>([")]
    public void A_table_with_a_type_argument_is_read(string call)
    {
        var before = call + "\n  [1, 2],\n])('adds', (a, b) => {\n  expect(a).toBe(b);\n});\n";

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(Compare(before, Changed(before, ("[1, 2]", "[1, 3]")), "tests/a.test.ts")));
    }

    [Theory]
    [InlineData("[InlineData($\"{Url(\"/*\")}\", 1)]")]
    [InlineData("[InlineData($\"{Url(\"//\")}\", 1)]")]
    [InlineData("[TestCase<int>(2, 1)]")]
    [InlineData("[TestCase<int, string>(2, 1)]")]
    [InlineData("[InlineData(']', 1)]")]
    public void A_row_that_is_harder_to_read_is_read(string row)
    {
        var before = Lf($$"""
            public class T
            {
                {{row}}
                [InlineData("last", 3)]
                public void One(object a, int b)
                {
                    Assert.Equal(1, b);
                }
            }
            """);

        foreach (var (from, to) in new[] { (", 1)]", ", 2)]"), ("\"last\", 3", "\"last\", 4") })
        {
            var check = Compare(before, Changed(before, (from, to)), "tests/T.cs");
            Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        }
    }

    [Fact]
    public void An_unclosed_bracket_does_not_end_the_reading_of_the_file()
    {
        var before = "public class T\n{\n    [Broken(\n    public void Zero() { }\n\n" + Cs[Cs.IndexOf("    [Theory]", StringComparison.Ordinal)..];

        var check = Compare(before, Changed(before, ("(2, 3, 5)", "(2, 3, 6)")), "tests/T.cs");

        Assert.Contains(RedTestGuard.ExistingLoosenedRule, Rules(check));
    }

    [Theory]
    [InlineData("tests/T.cs", "[InlineData(2, 3, 5)]", "[Xunit.InlineData(2, 3, 5)]")]
    [InlineData("tests/T.cs", "[InlineData(2, 3, 5)]", "[InlineDataAttribute(2, 3, 5)]")]
    [InlineData("tests/a.test.js", "[2, 3, 5],", "[\n      2,\n      3,\n      5,\n    ],")]
    public void Another_spelling_of_the_same_row_is_not_held(string path, string from, string to)
    {
        var before = path.EndsWith(".cs", StringComparison.Ordinal) ? Cs : Js;

        Assert.Empty(Compare(before, Changed(before, (from, to)), path, named: true).Findings);
    }

    [Fact]
    public void A_new_expression_inside_brackets_of_a_body_is_not_a_row()
    {
        var before = Lf("""
            public class T
            {
                [Fact]
                public void One()
                {
                    int[] counts = [Count(new TestCase(2))];
                    Assert.Single(counts);
                }

                [Fact]
                public void Two() => Assert.True(true);
            }
            """);

        Assert.Empty(Compare(before, Changed(before, ("TestCase(2)", "TestCase(3)")), "tests/T.cs", named: true).Findings);
    }
}
