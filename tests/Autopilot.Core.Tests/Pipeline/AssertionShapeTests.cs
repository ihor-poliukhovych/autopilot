using System.Runtime.InteropServices;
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

    private static readonly string Table = Class("""
            [Theory]
            [InlineData(1, 2, 3)]
            [InlineData(2, 3, 5)]
            public void Adds(int a, int b, int sum)
            {
                Assert.Equal(sum, a + b);
            }
        """);

    [Fact]
    public void A_changed_row_of_a_table_test_is_held_with_the_test_and_both_rows()
    {
        var check = Check(Table, "[InlineData(2, 3, 5)]", "[InlineData(2, 3, 6)]");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal([new AssertionChange("tests/T.cs", "[InlineData(2, 3, 5)]", "[InlineData(2, 3, 6)]") { Test = "public void Adds(int a, int b, int sum)" }], check.Changes);
        Assert.Equal(check.Findings, check.Approvable);
    }

    [Fact]
    public void A_removed_row_of_a_table_test_is_a_removed_assertion()
    {
        var check = Check(Table, "    [InlineData(2, 3, 5)]\n", string.Empty);

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(check));
        Assert.Equal([new AssertionChange("tests/T.cs", "[InlineData(2, 3, 5)]", string.Empty) { Test = "public void Adds(int a, int b, int sum)" }], check.Changes);
        Assert.Equal(check.Findings, check.Approvable);
        Assert.Contains("tests/T.cs", check.LostAssertions);
    }

    [Theory]
    [InlineData("    [InlineData(2, 3, 5)]\n", "    [InlineData(2, 3, 5)]\n    [InlineData(5, 5, 10)]\n")]
    [InlineData("    [InlineData(1, 2, 3)]\n    [InlineData(2, 3, 5)]\n", "    [InlineData(2, 3, 5)]\n    [InlineData(1, 2, 3)]\n")]
    [InlineData("[InlineData(2, 3, 5)]", "[InlineData(\n        2,\n        3,   5 // five\n    )]")]
    public void An_added_row_and_rows_that_only_moved_or_changed_layout_are_not_held(string from, string to)
    {
        var check = Check(Table, from, to);

        Assert.Empty(check.Findings);
        Assert.Empty(check.Changes);
    }

    [Fact]
    public void A_row_in_a_string_is_not_a_row_and_other_row_attributes_are_read_like_inline_data()
    {
        var data = Class("""
                [Test, DataRow("[InlineData(1)]", 2)]
                public void Rows(string s, int n)
                {
                    Assert.AreEqual(n, s.Length);
                }
            """);
        var check = Check(data, "2)]", "3)]");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal("[DataRow(\"[InlineData(1)]\", 2)]", check.Changes.Single().Old);

        var cases = Class("    [TestCase(1, 2)]\n    [TestCase(2, 3)]\n    public void Cases(int a, int b)\n    {\n        Assert.AreEqual(a + 1, b);\n    }");
        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(Check(cases, "(2, 3)", "(2, 4)")));
    }

    [Fact]
    public void A_removed_test_case_row_stays_a_test_method_removed_that_nobody_approves()
    {
        var cases = Class("    [TestCase(1, 2)]\n    [TestCase(2, 3)]\n    public void Cases(int a, int b)\n    {\n        Assert.AreEqual(a + 1, b);\n    }");
        var check = Check(cases, "    [TestCase(2, 3)]\n", string.Empty);

        Assert.Contains(check.Findings, f => f.RuleId == RedTestGuard.ExistingRemovedRule && f.Message.Contains("test method(s) were removed", StringComparison.Ordinal));
        Assert.Contains(check.Findings, f => !check.Approvable.Contains(f));
        Assert.Null(RedTestGuard.ApplyApprovals([.. check.Findings], check, "1", null, null, otherwisePassed: true));
    }

    [Fact]
    public void The_rows_of_test_each_are_read_like_inline_data()
    {
        var before = "describe('add', () => {\n  test.each([\n    [1, 2, 3],\n    [2, 3, 5],\n  ])('adds %i', (a, b, sum) => {\n    expect(a + b).toBe(sum);\n  });\n});\n";

        var changed = Check(before, "[2, 3, 5]", "[2, 3, 6]", "web/add.test.js");
        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(changed));
        Assert.Equal("[2, 3, 5]", changed.Changes.Single().Old);
        Assert.Equal("[2, 3, 6]", changed.Changes.Single().New);

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(Check(before, "    [2, 3, 5],\n", string.Empty, "web/add.test.js")));
        Assert.Empty(Check(before, "    [2, 3, 5],\n", "    [2, 3, 5],\n    [3, 3, 6],\n", "web/add.test.js").Findings);
        Assert.Empty(Check(before, "[1, 2, 3],\n    [2, 3, 5],", "[2, 3, 5], [1,2,3],", "web/add.test.js").Findings);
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

    private static readonly string Mocks = Class("""
            [Fact]
            public void Sends()
            {
                var service = new Service(mock.Object);
                var ok = service.Verify(token);
                mock.Verify(x => x.Send(2), Times.Once);
                mock.VerifyAll();
                mock.VerifySet(x => x.Name = "a");
                sub.Received(1).Send(2);
                sub.DidNotReceive().Send(3);
                mock.VerifyNoOtherCalls();
                Assert.True(ok);
            }
        """);

    // Moq and NSubstitute checks are assertions: a changed or removed one is held (ADR 0303).
    [Theory]
    [InlineData("mock.Verify(x => x.Send(2), Times.Once);", "mock.Verify(x => x.Send(3), Times.Once);")]
    [InlineData("mock.VerifyAll();", "other.VerifyAll();")]
    [InlineData("mock.VerifySet(x => x.Name = \"a\");", "mock.VerifySet(x => x.Name = \"b\");")]
    [InlineData("sub.Received(1).Send(2);", "sub.Received(1).Send(5);")]
    [InlineData("sub.DidNotReceive().Send(3);", "sub.DidNotReceive().Send(4);")]
    [InlineData("mock.VerifyNoOtherCalls();", "mock.VerifyAll();")]
    public void A_changed_moq_or_nsubstitute_check_is_held(string from, string to)
    {
        var check = Check(Mocks, from, to);

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal(check.Findings, check.Approvable);
        var change = Assert.Single(check.Changes);
        Assert.Equal(from, change.Old);
        Assert.Equal(to, change.New);
    }

    [Theory]
    [InlineData("mock.VerifyNoOtherCalls();")]
    [InlineData("mock.Verify(x => x.Send(2), Times.Once);")]
    [InlineData("mock.VerifyAll();")]
    [InlineData("mock.VerifySet(x => x.Name = \"a\");")]
    [InlineData("sub.Received(1).Send(2);")]
    [InlineData("sub.DidNotReceive().Send(3);")]
    public void A_removed_moq_or_nsubstitute_check_is_held(string line)
    {
        var check = Check(Mocks, "        " + line + "\n", string.Empty);

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(check));
        Assert.Equal(check.Findings, check.Approvable);
        var change = Assert.Single(check.Changes);
        Assert.Equal(line, change.Old);
        Assert.Equal(string.Empty, change.New);
    }

    [Fact]
    public void A_production_verify_that_is_an_action_is_not_an_assertion()
    {
        var before = Class("""
                [Fact]
                public void Checks()
                {
                    var ok = service.Verify("token");
                    Assert.True(ok);
                }
            """);
        var now = before.Replace("service.Verify(\"token\")", "service.Verify(\"other\")", StringComparison.Ordinal)
            .Replace("\n}\n", "\n\n    [Fact]\n    public void Rejects()\n    {\n        Assert.False(service.Verify(\"x\"));\n    }\n}\n", StringComparison.Ordinal);
        var full = Path.Combine(_root, "tests/T.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, now);

        var check = RedTestGuard.CheckExisting(new RedTestSnapshot([new("tests/T.cs", before)]), _root, ["tests/T.cs: changed"]);

        Assert.True(check.Passed, string.Join("; ", check.Findings.Select(f => f.Message)));
        Assert.Empty(check.Changes);
    }

    // A helper of a base class in another file of the same test project (ADR 0303).
    [Theory]
    [InlineData("AssertSent(2);", "AssertSent(3);", RedTestGuard.ExistingLoosenedRule)]
    [InlineData("AssertSent(2);\n", "", RedTestGuard.ExistingRemovedRule)]
    public void A_changed_call_of_an_assertion_helper_of_a_base_class_is_held(string from, string to, string rule)
    {
        var project = Path.Combine(_root, "tests");
        Directory.CreateDirectory(Path.Combine(project, "support"));
        File.WriteAllText(Path.Combine(project, "Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(project, "support", "Base.cs"),
            "public abstract class Base\n{\n    protected void AssertSent(int n) => Assert.Equal(n, Sent);\n    protected void Other(int n) => Log(n);\n}\n");
        var before = Class("    [Fact]\n    public void One()\n    {\n        Run();\n        AssertSent(2);\n        Other(1);\n    }");

        var check = Check(before, from, to);

        Assert.Equal([rule], Rules(check));
        Assert.Equal(check.Findings, check.Approvable);
        Assert.Single(check.Changes);

        Assert.True(Check(before, "Other(1);", "Other(2);").Passed);
    }

    [Fact]
    public void A_helper_of_another_file_is_not_followed_outside_the_test_project()
    {
        Directory.CreateDirectory(Path.Combine(_root, "tests", "a"));
        Directory.CreateDirectory(Path.Combine(_root, "tests", "b"));
        File.WriteAllText(Path.Combine(_root, "tests", "a", "A.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(_root, "tests", "b", "B.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(_root, "tests", "b", "Base.cs"), "public class Base\n{\n    protected void AssertSent(int n) => Assert.Equal(n, 1);\n}\n");
        var before = Class("    [Fact]\n    public void One()\n    {\n        AssertSent(2);\n    }");

        Assert.True(Check(before, "AssertSent(2);", "AssertSent(3);", "tests/a/T.cs").Passed);
    }

    // A hole that spans lines belongs to the string; the statement ends where the call ends.
    [Fact]
    public void A_hole_that_spans_lines_in_a_plain_interpolated_string_hides_nothing()
    {
        var before = Class("""
                [Fact]
                public void One()
                {
                    Assert.Equal($"a {
                        Name(1)
                    } b",
                        x);
                    Assert.True(first);
                    var limit = 5;
                    Assert.Equal(1, limit);
                }
            """);

        var changed = Check(before, "Name(1)", "Name(2)");
        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(changed));
        Assert.Equal("Assert.Equal($\"a { Name(2) } b\", x);", Assert.Single(changed.Changes).New);

        // The value after the end of the hole is part of the same statement.
        var after = Check(before, "    x);", "    y);");
        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(after));
        Assert.Equal("Assert.Equal($\"a { Name(1) } b\", y);", Assert.Single(after.Changes).New);

        var later = Check(before, "Assert.True(first);", "Assert.True(second);");
        var change = Assert.Single(later.Changes);
        Assert.Equal("Assert.True(first);", change.Old);
    }

    [Fact]
    public void A_literal_brace_in_a_one_line_raw_string_with_two_dollar_signs_is_not_a_hole()
    {
        var before = Class(""""
                [Fact]
                public void One()
                {
                    Assert.Equal($$"""{ open""", Run());
                    var limit = 5;
                    Assert.Equal(1, 1);
                }
            """");

        var arrangement = Check(before, "var limit = 5;", "var limit = 6;");
        Assert.True(arrangement.Passed, string.Join("; ", arrangement.Findings.Select(f => f.Message)));
        Assert.Empty(arrangement.Changes);

        // Two braces are a hole: what is inside is part of the statement.
        var hole = Check(before.Replace("{ open", "{{Name(1)}} open", StringComparison.Ordinal), "Name(1)", "Name(2)");
        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(hole));
    }

    // A comment, a quote and a nested string in a hole of a raw string end where C# ends them, so a later change is seen.
    [Theory]
    [InlineData("var s = $$\"\"\"{'\"\"\" + $\"\"\"{x/*'*/}\"\"\";")]
    [InlineData("var s = $\"\"\"{x/*'*/}\"\"\";")]
    [InlineData("var s = $\"\"\"{x // } \"\"\"\n        }\"\"\";")]
    [InlineData("var s = $\"\"\"{x /* it's \" */ + \"}\" + 1}\"\"\";")]
    [InlineData("var s = $\"\"\"{Name(\"\"\"a\"b\"\"\")}\"\"\";")]
    [InlineData("var s = $$\"\"\"{{x /* }} \"\"\" */}}\"\"\";")]
    public void A_comment_or_a_string_in_a_hole_of_a_raw_string_hides_nothing(string line)
    {
        var before = Class("    [Fact]\n    public void One()\n    {\n        " + line + "\n        Assert.Equal(\n            \"old\", s);\n    }");

        var check = Check(before, "\"old\"", "\"new\"");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal("Assert.Equal( \"old\", s);", Assert.Single(check.Changes).Old);
    }

    // Valid C# that only the reading which ends a string with its line, or with its quotes, gets right: it stays held.
    [Theory]
    [InlineData("var s = $\"\"\"{Json(@\"{\"\"name\"\":\"\"\"\"}\")}\"\"\";")]
    [InlineData("var s = $\"\"\"{x.Replace(@\"\"\"\", @\"\"\"\"\"\")}\"\"\";")]
    [InlineData("var s = $@\"{Json(@\"{\"\"name\"\":\"\"\"\"}\")}\";")]
    [InlineData("var s = $\"\"\"{x:hh\"\"mm}{Json(@\"{\"\"name\"\":\"\"\"\"}\")}\"\"\";")]
    [InlineData("var s = $@\"a \"\" {Json(@\"{\"\"name\"\":\"\"\"\"}\")}\";")]
    public void A_verbatim_string_with_doubled_quotes_in_a_hole_hides_nothing(string line)
    {
        var before = Class("    [Fact]\n    public void One()\n    {\n        " + line + "\n        Assert.Equal(\n            \"old\", s);\n    }");

        var check = Check(before, "\"old\"", "\"new\"");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
    }

    // The reading of holes on its own, without the other readings that would cover for it: the statement after the line is
    // read whole.
    [Theory]
    [InlineData("var s = $\"\"\"{x:hh//mm}\"\"\";")]
    [InlineData("var s = $\"\"\"{x:hh/*mm}\"\"\";")]
    [InlineData("var s = $\"\"\"{x + @\"\"\"\"}\"\"\";")]
    [InlineData("var s = $\"\"\"{Json(@\"{\"\"name\"\":\"\"\"\"}\")}\"\"\";")]
    [InlineData("var s = $@\"{Json(@\"{\"\"name\"\":\"\"\"\"}\")}\";")]
    [InlineData("var s = $@\"a \"\" {Name(\"}\")}\";")]
    [InlineData("var s = @\"\"\"\";")]
    [InlineData("var s = $$\"\"\"{{Name(\"\"\"a\"b\"\"\")}}\"\"\";")]
    public void The_reading_of_holes_ends_a_string_where_the_compiler_does(string line)
    {
        var content = Class("    [Fact]\n    public void One()\n    {\n        " + line + "\n        Assert.Equal(\n            \"old\", s);\n    }");
        var reading = new AssertionStatements.Reading(RedTestGuard.AssertionsWithMocks(moq: false), Extended: true, Holes: true);

        var found = AssertionStatements.Of(content, "tests/T.cs", reading, new HashSet<string>());

        Assert.Equal("Assert.Equal( \"old\", s);", Assert.Single(found).Assertion.Text);
    }

    private string Project(string helperPath = "tests/Support.cs")
    {
        File.WriteAllText(Path.Combine(_root, "tests", "P.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(_root, helperPath), "public static class Support\n{\n    public static void Check(int a)\n    {\n        Assert.Equal(1, a);\n    }\n}\n");
        return "public class T\n{\n    public void One()\n    {\n        Support.Check(1);\n    }\n}\n";
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int mkfifo(string path, uint mode);

    // A pipe called *.cs is never opened: opening it waits for a writer for ever.
    [Fact]
    public async Task A_named_pipe_with_a_cs_name_in_the_project_is_skipped()
    {
        if (!OperatingSystem.IsLinux())
        {
            return;
        }

        Directory.CreateDirectory(Path.Combine(_root, "tests"));
        var text = Project();
        Assert.Equal(0, mkfifo(Path.Combine(_root, "tests", "Pipe.cs"), Convert.ToUInt32("600", 8)));

        var scan = Task.Run(() => new ProjectHelpers().For(_root, "tests/T.cs", text, text));

        // A scan that waits for the pipe never ends: the wait times out and fails the test.
        Assert.NotNull((await scan.WaitAsync(TimeSpan.FromSeconds(10))).Foreign);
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
    public void A_line_added_inside_a_fetch_stub_outside_any_test_holds_nothing_but_a_lost_expect_is_held()
    {
        const string path = "web/a.test.ts";
        var before = "import { expect, test, vi } from 'vitest'\n\n"
            + "const json = (body: unknown, status = 200): Response => new Response(JSON.stringify(body), { status })\n"
            + "const server = vi.fn(async (path: string, options?: RequestInit): Promise<Response> => {\n"
            + "  if (path === '/api/v1/a') return world.a === null ? json({}, 503) : json({ items: world.a })\n"
            + "  if (path === '/api/v1/b') return world.b === null ? json({}, 503) : json({ items: world.b })\n"
            + "  return json({}, 404)\n})\n  .mockResolvedValueOnce(json({}, 503))\n\n"
            + "test('one', async () => {\n  const r = await load()\n  expect(r).toBe(1)\n  expect(r).not.toBeNull()\n})\n";
        var added = "  if (path === '/api/v1/new') return world.check === null ? json({}, 503) : json(world.check)\n";

        // Without semicolons the body of an arrow helper ends with its statement, not with the file: json asserts nothing. Else the
        // chained call is an assertion, its statement takes in the whole stub, and the added line changes it.
        Assert.Empty(AssertionStatements.Helpers(before, path, new AssertionStatements.Reading(new System.Text.RegularExpressions.Regex(@"\bexpect\s*\("))));

        var grown = Check(before, "  if (path === '/api/v1/b')", added + "  if (path === '/api/v1/b')", path);
        Assert.Empty(grown.Findings);
        Assert.True(grown.Passed);

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(Check(before, "  expect(r).not.toBeNull()\n", "", path)));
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
