using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>What the additions of ADR 0303 must not lose or hide, and the mock checks and helpers they add.</summary>
public sealed class AssertionReadingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-readings-" + Guid.NewGuid().ToString("N"));

    public AssertionReadingTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    // The first file is the test file that changes from "before" to "now"; the others are the rest of its test project.
    private RedTestCheck Check(string before, string now, string name = "tests/T.cs", params (string Name, string Text)[] project)
    {
        Write("tests/Tests.csproj", "<Project />");
        foreach (var (file, text) in project)
        {
            Write("tests/" + file, text);
        }

        Write(name, now);
        return RedTestGuard.CheckExisting(new RedTestSnapshot([new(name, before)]), _root, [name + ": changed"]);
    }

    private void Write(string name, string text)
    {
        var full = Path.Combine(_root, name);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static string[] Rules(RedTestCheck check) => [.. check.Findings.Select(f => f.RuleId)];

    private static string Class(string members) => ("public class T\n{\n" + members + "\n}\n").ReplaceLineEndings("\n");

    private static string Test(string body, string name = "One") => "    [Fact]\n    public void " + name + "()\n    {\n" + body + "\n    }\n";

    [Theory]
    [InlineData("var s = $\"{count /* caller's */}\";")]
    [InlineData("var s = $\"{d:hh\\'mm}\";")]
    [InlineData("var s = $\"{Path(@\"a\\\")}\";")]
    [InlineData("var s = $\"{count // caller's\n}\";")]
    public void A_hole_that_cannot_be_read_hides_no_later_change_and_keeps_the_test_names(string line)
    {
        var before = Class(Test("        " + line) + "\n" + Test("        Assert.Equal(\n            1,\n            total);", "Two"));

        var check = Check(before, before.Replace("1,", "2,", StringComparison.Ordinal));

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        var change = Assert.Single(check.Changes);
        Assert.Equal("public void Two()", change.Test);
        Assert.Equal("Assert.Equal( 1, total);", change.Old);
    }

    [Fact]
    public void A_javascript_regex_literal_in_a_template_hole_hides_no_later_change()
    {
        const string before = "const q = `${s.replace(/'/g, '')}`;\n\nit('a', () => {\n  expect(total).toEqual(\n    1);\n});\n";

        var check = Check(before, before.Replace("    1);", "    2);", StringComparison.Ordinal), "tests/a.test.js");

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal("it('a', () => {", Assert.Single(check.Changes).Test);
    }

    [Fact]
    public void A_changed_value_after_the_end_of_a_hole_that_spans_lines_is_held()
    {
        var before = Class(Test("        Assert.Equal($\"a {\n            name\n        } b\",\n            x);"));

        var check = Check(before, before.Replace("x);", "y);", StringComparison.Ordinal));

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal("Assert.Equal($\"a { name } b\", y);", Assert.Single(check.Changes).New);
    }

    // In a raw string with two "$" signs "{{" opens a hole: what such a hole holds must not keep the string open.
    [Theory]
    [InlineData("var s = $$\"\"\"{{x /* it's */}}\"\"\";")]
    [InlineData("var s = $$\"\"\"\n            {{x /* it's */}}\"\"\";")]
    [InlineData("var s = $$\"\"\"{{x /*\n            it's */}} {{y // '\n            }}\"\"\";")]
    [InlineData("var s = $$\"\"\"a {{Name(\"}\", '{' /* ' */)}}\"\"\";")]
    public void A_hole_of_a_raw_string_with_two_dollar_signs_hides_no_later_change(string line)
    {
        var before = Class(Test("        " + line + "\n        Assert.Equal(1,\n            y);"));

        var check = Check(before, before.Replace("y);", "z);", StringComparison.Ordinal));

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal("Assert.Equal(1, z);", Assert.Single(check.Changes).New);
    }

    // The literal brace of issue 1016, also when quotes and a brace further on the line would seem to close it.
    [Theory]
    [InlineData("Run()")]
    [InlineData("Run(\"a\", \"b}\")")]
    [InlineData("new[] { 1 }")]
    public void A_literal_brace_of_a_raw_string_with_two_dollar_signs_causes_no_finding(string rest)
    {
        var before = Class(Test("        Assert.Equal($$\"\"\"{ open\"\"\", " + rest + ");\n        var limit = 5;\n        Assert.Equal(1, 1);"));

        var check = Check(before, before.Replace("limit = 5", "limit = 6", StringComparison.Ordinal));

        Assert.True(check.Passed, string.Join("; ", check.Findings.Select(f => f.Message)));
    }

    private const string Total = "public class Base\n{\n    protected int Total(Order o)\n    {\n        Assert.NotNull(o);\n        return o.Total;\n    }\n}\n";

    [Fact]
    public void Expected_values_swapped_between_tests_are_held_when_a_helper_of_another_file_is_nested()
    {
        static string Two(int a, int b) => Class(
            Test($"        Assert.Equal(\n            {a},\n            Total(order));", "A") + "\n"
            + Test($"        Assert.Equal(\n            {b},\n            Total(cart));", "B"));

        var check = Check(Two(5, 6), Two(6, 5), project: ("Base.cs", Total));

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal(["public void A()", "public void B()"], check.Changes.Select(c => c.Test));
    }

    private const string Make = "public class Base\n{\n    protected Order Make()\n    {\n        Assert.True(true);\n        return new();\n    }\n}\n";

    [Theory]
    [InlineData("Same(a);")]
    [InlineData("mock.VerifyAll();")]
    public void A_removed_assertion_next_to_an_added_call_of_a_foreign_helper_stays_removed(string line)
    {
        var own = "\n    private void Same(int v)\n    {\n        Assert.Equal(1, v);\n    }";
        var before = Class(Test("        " + line) + own);

        var check = Check(before, before.Replace("        " + line, "        var o = Make();", StringComparison.Ordinal), project: ("Base.cs", Make));

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(check));
        Assert.Equal(check.Findings, check.Approvable);
        Assert.Contains("tests/T.cs", check.LostAssertions);
        Assert.Equal(line, Assert.Single(check.Changes).Old);
    }

    private const string Support = "public static class Support\n{\n    public static void Check(int v)\n    {\n        Assert.Equal(1, v);\n    }\n}\n";

    [Theory]
    [InlineData("Support.Check")]
    [InlineData("base.Check")]
    [InlineData("Support.Check<int>")]
    public void A_dotted_call_of_the_declaring_class_or_of_base_is_followed(string call)
    {
        var before = Class(Test("        " + call + "(a);"));

        var check = Check(before, before.Replace("(a);", "(b);", StringComparison.Ordinal), project: ("Support.cs", Support));

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
        Assert.Equal(call + "(a);", Assert.Single(check.Changes).Old);
    }

    [Theory]
    [InlineData("other.Check")]
    [InlineData("Other.Check")]
    public void A_dotted_call_of_something_else_with_the_same_name_is_not_followed(string call)
    {
        var before = Class(Test("        " + call + "(a);"));

        Assert.True(Check(before, before.Replace("(a);", "(b);", StringComparison.Ordinal), project: ("Support.cs", Support)).Passed);
    }

    [Fact]
    public void A_helper_that_asserts_through_a_helper_of_a_third_file_counts()
    {
        var outer = "public class Outer\n{\n    protected void Sent(int v) => Check(v);\n}\n";
        var before = Class(Test("        Sent(1);"));

        var check = Check(before, before.Replace("Sent(1)", "Sent(2)", StringComparison.Ordinal), project: [("Outer.cs", outer), ("Support.cs", Support)]);

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(check));
    }

    public static TheoryData<string> MoqChecks => new()
    {
        "mock.Verify();",
        "mock.Protected().Verify(\"Send\", Times.Once());",
        "mock.Verify(static x => x.Send(2), Times.Once);",
        "mock.Verify((ISender x) => x.Send(2), Times.Once);",
        "mock.Verify(expected, Times.Once);",
        "repository.Verify();",
        "Mock.Verify(a, b);",
    };

    [Theory]
    [MemberData(nameof(MoqChecks))]
    public void A_removed_moq_check_is_held(string line)
    {
        var before = "using Moq;\n\n" + Class(Test("        sut.Go();\n        " + line));

        var check = Check(before, before.Replace("\n        " + line, string.Empty, StringComparison.Ordinal));

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(check));
        Assert.Equal(line, Assert.Single(check.Changes).Old);
    }

    [Theory]
    [InlineData("GlobalUsings.cs", "global using Moq;\n")]
    [InlineData("Tests.csproj", "<Project><ItemGroup><Using Include=\"Moq\" /></ItemGroup></Project>")]
    public void A_global_using_of_moq_counts(string file, string text)
    {
        var before = Class(Test("        sut.Go();\n        mock.Verify();"));

        var check = Check(before, before.Replace("\n        mock.Verify();", string.Empty, StringComparison.Ordinal), project: (file, text));

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(check));
    }

    [Theory]
    [InlineData("using Moq;\n\n", "var ok = service.Verify(token);", "var ok = service.Verify(other);")]
    [InlineData("", "service.Verify();", "service.Start();")]
    public void A_production_verify_that_is_an_action_stops_nothing(string usings, string from, string to)
    {
        var before = usings + Class(Test("        " + from + "\n        Assert.True(ok);"));

        Assert.True(Check(before, before.Replace(from, to, StringComparison.Ordinal)).Passed);
    }
}
