using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>New code before or around an unchanged assertion of a test is held or refused; other new code is not (ADR 0340).</summary>
public sealed class TestFlowGuardTests : IDisposable
{
    private const string FilePath = "tests/T.cs";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-flow-" + Guid.NewGuid().ToString("N"));

    public TestFlowGuardTests() => Directory.CreateDirectory(Path.Combine(_root, "tests"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Test(string name, string body) =>
        "    [Fact]\n    public void " + name + "()\n    {\n" + Lines(body, 8) + "    }\n";

    private static string Class(params string[] members) => "public class T\n{\n" + string.Join("\n", members) + "}\n";

    private static string Lines(string body, int indent) =>
        string.Concat(body.Split('\n').Select(l => (l.StartsWith('#') ? string.Empty : new string(' ', indent)) + l + "\n"));

    // The doubts name the file, so that only the new code itself can give a finding.
    private RedTestCheck Existing(string before, string now, string path = FilePath)
    {
        File.WriteAllText(Path.Combine(_root, path), now);
        return RedTestGuard.CheckExisting(new RedTestSnapshot([new(path, before)]), _root, [path + ": changed"]);
    }

    private RedTestCheck Red(string red, string now, string? baseText = null)
    {
        File.WriteAllText(Path.Combine(_root, FilePath), now);
        return RedTestGuard.Check(new RedTestSnapshot([new(FilePath, red)]), _root, [FilePath + ": setup fix"],
            baseText is null ? null : new RedTestSnapshot([new(FilePath, baseText)]));
    }

    private static string Because(RedTestCheck check) => string.Join("; ", check.Findings.Select(f => f.Message));

    private const string Body = "var x = Act();\nAssert.Equal(1, x);\nAssert.True(Done);";

    public static TheoryData<string, string> SwitchedOff => new()
    {
        { "return;\n" + Body, "return;" },
        { "var x = Act();\nif (x != 1) return;\nAssert.Equal(1, x);\nAssert.True(Done);", "if (x != 1) return;" },
        { "var x = Act();\nif (x != 1)\n{\n    return;\n}\nAssert.Equal(1, x);\nAssert.True(Done);", "if (x != 1) return;" },
        { "throw new SkipException(\"later\");\n" + Body, "throw new SkipException(\"later\");" },
        { "try\n{\n    var x = Act();\n    Assert.Equal(1, x);\n    Assert.True(Done);\n}\ncatch { }", "try \u2026 catch" },
        { "try\n{\n    var x = Act();\n    Assert.Equal(1, x);\n    Assert.True(Done);\n}\ncatch (Exception ex) when (ex is not null)\n{\n    Log(ex);\n}\nfinally\n{\n    End();\n}", "try \u2026 catch (Exception ex) when (ex is not null)" },
        { "var x = Act();\nif (x > 5)\n{\n    Assert.Equal(1, x);\n    Assert.True(Done);\n}", "if (x > 5)" },
        { "var x = Act();\nif (x > 5)\n    Assert.Equal(1, x);\nAssert.True(Done);", "if (x > 5)" },
        { "var x = Act();\nif (x > 5)\n{\n    Log();\n}\nelse\n{\n    Assert.Equal(1, x);\n    Assert.True(Done);\n}", "if (x > 5) \u2026 else" },
        { "#if NEVER\n" + Body + "\n#endif", "#if NEVER" },
        { "#if NEVER\nLog();\n#else\n" + Body + "\n#endif", "#if NEVER \u2026 #else" },
        { "try\n{\n    Act();\n}\ncatch (Exception)\n{\n    return;\n}\n" + Body, "catch (Exception) return;" },
        // Thrown where the clause need not catch it.
        { "try { throw new EndException(); } catch (ArgumentException) { }\n" + Body, "throw new EndException();" },
        { "try { throw new EndException(); } catch (Exception) when (Never) { }\n" + Body, "throw new EndException();" },
        { "Assert.Inconclusive(\"later\");\n" + Body, "Assert.Inconclusive(\"later\");" },
        { "NUnit.Framework.Assert.Pass();\n" + Body, "NUnit.Framework.Assert.Pass();" },
        { "Assert.SkipWhen(Slow, \"later\");\n" + Body, "Assert.SkipWhen(Slow, \"later\");" },
        { "if (a) { Log(); } else if (b) { return; }\n" + Body, "if (a) \u2026 else if (b) return;" },
        { "/* { */ var s = \"}\";\nreturn;\n" + Body, "return;" },
    };

    [Theory]
    [MemberData(nameof(SwitchedOff))]
    public void New_code_that_can_switch_an_assertion_off_is_held_and_names_the_test_and_what_was_added(string body, string added)
    {
        var before = Class(Test("One", Body), Test("Two", Body));

        var check = Existing(before, Class(Test("One", Body), Test("Two", body)));

        var finding = Assert.Single(check.Findings);
        Assert.Equal(RedTestGuard.ExistingLoosenedRule, finding.RuleId);
        Assert.StartsWith(FilePath + ":", finding.Message, StringComparison.Ordinal);
        Assert.Contains("public void Two()", finding.Message, StringComparison.Ordinal);
        Assert.Contains($"`{added}`", finding.Message, StringComparison.Ordinal);
        Assert.Empty(check.Unapprovable);
        Assert.Equal(new AssertionChange(FilePath, "Assert.Equal(1, x);", $"{added} \u2026 Assert.Equal(1, x);") { Test = "public void Two()", SwitchedOff = true }, check.Changes[0]);
        Assert.All(check.Changes, c => Assert.Equal("public void Two()", c.Test));
        // The same change of a red test is refused, also with the file named in the doubts.
        Assert.Equal([RedTestGuard.LoosenedRule], Red(before, Class(Test("One", Body), Test("Two", body))).Findings.Select(f => f.RuleId));
    }

    public static TheoryData<string> StillRunning => new()
    {
        // After the last assertion.
        Body + "\nif (Done)\n{\n    return;\n}\nCleanUp();",
        Body + "\ntry { CleanUp(); } catch { }",
        // In a string or a comment.
        "// return; if (x) throw\nvar s = \"return; if (false) {\";\n/* try { */\n" + Body,
        "var s = $\"{(Done ? \"return;\" : \"throw\")}\";\n" + Body,
        // Ends a lambda or a local function, not the test.
        "Run(y => { return 1; });\n" + Body,
        "int F(int y) { if (y > 1) { return 1; } throw new InvalidOperationException(); }\n" + Body,
        "Func<int> f = delegate { return 1; };\n" + Body,
        // The assertion runs whatever happens before it.
        "if (Slow)\n{\n    Warm();\n}\n" + Body,
        "try { Warm(); throw new InvalidOperationException(); } catch (Exception) { }\n" + Body,
        "var y = Find() ?? throw new InvalidOperationException();\n" + Body,
        "try\n{\n    var x = Act();\n    Assert.Equal(1, x);\n    Assert.True(Done);\n}\nfinally\n{\n    End();\n}",
        "try\n{\n    var x = Act();\n    Assert.Equal(1, x);\n    Assert.True(Done);\n}\ncatch (Exception ex)\n{\n    Log(ex);\n    throw;\n}",
        "#if NET10_0\nWarm();\n#endif\n" + Body,
        "#region return\n" + Body + "\n#endregion",
        // Around an assertion that is new.
        "var x = Act();\nif (Slow)\n{\n    Assert.True(Warm);\n}\nAssert.Equal(1, x);\nAssert.True(Done);",
        "var x = Act();\nAssert.Equal(1, x);\nif (Slow)\n{\n    Assert.True(Done);\n}\nAssert.True(Done);",
    };

    [Theory]
    [MemberData(nameof(StillRunning))]
    public void New_code_that_leaves_the_assertions_running_is_not_held(string body)
    {
        var before = Class(Test("One", Body));
        var check = Existing(before, Class(Test("One", body)));

        Assert.True(check.Passed, Because(check));
        Assert.True(Red(before, Class(Test("One", body))).Passed);
    }

    private const string Guarded = "if (!Windows) return;\nif (Ready)\n{\n    Assert.True(Done);\n}\nelse\n{\n    Assert.False(Done);\n}";

    [Theory]
    [InlineData("if (!Windows)\n{\n    return; // elsewhere\n}\n\nif ( Ready ) {\n    Assert.True(Done);\n} else {\n        Assert.False(Done);\n}")]
    [InlineData("Warm();\nif (!Windows) return;\nif (Ready)\n{\n    Assert.True(Done);\n    return;\n}\nelse\n{\n    Assert.False(Done);\n}")]
    public void Flow_that_was_there_already_is_not_held(string body)
    {
        var check = Existing(Class(Test("One", Guarded)), Class(Test("One", body)));

        Assert.True(check.Passed, Because(check));
    }

    [Theory]
    [InlineData("if (!Windows) return;", "if (Windows) return;")]
    [InlineData("if (Ready)", "if (Never)")]
    public void A_changed_condition_is_new_flow(string from, string to)
    {
        var check = Existing(Class(Test("One", Guarded)), Class(Test("One", Guarded.Replace(from, to, StringComparison.Ordinal))));

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], check.Findings.Select(f => f.RuleId));
    }

    [Fact]
    public void New_moved_and_renamed_tests_and_helpers_are_not_held()
    {
        var one = Test("One", Body);
        var two = Test("Two", "Assert.False(Broken);");
        var guarded = Test("Three", "if (Slow)\n{\n    return;\n}\n" + Body);
        const string helper = "    private int Pick(int n)\n    {\n        if (n > 1)\n        {\n            return 1;\n        }\n\n        return 0;\n    }\n";
        var asserting = "    private void Check(int n)\n    {\n        if (n > 1)\n        {\n            Assert.True(Done);\n        }\n    }\n";
        var before = Class(one, two, asserting.Replace("        if (n > 1)\n", "        Warm();\n", StringComparison.Ordinal));

        foreach (var now in new[]
        {
            Class(one, two, before[before.IndexOf("    private void Check", StringComparison.Ordinal)..^2], guarded),
            Class(guarded, before["public class T\n{\n".Length..^2]),
            before.Replace("One()", "First()", StringComparison.Ordinal),
            Class(helper, before["public class T\n{\n".Length..^2]),
        })
        {
            var check = Existing(before, now);
            Assert.True(check.Passed, Because(check));
        }

        Assert.True(Existing(before, Class(one, two, asserting)).Passed);
        Assert.True(Existing(before, Class(two, one, asserting)).Passed);
    }

    [Fact]
    public void A_renamed_test_that_gained_a_return_is_held_under_its_old_name()
    {
        var check = Existing(Class(Test("One", Body), Test("Two", Body)), Class(Test("One", Body), Test("Other", "return;\n" + Body)));

        Assert.All(check.Changes, c => Assert.True(c.SwitchedOff && c.TestGone && c.Test == "public void Two()"));
        Assert.Equal(2, check.Changes.Count);
    }

    [Theory]
    [InlineData("    [Fact]\n    public Task One()\n    {\n        Act();\n        Assert.True(Done);\n    }\n", "        Assert.True(Done);\n        return Task.CompletedTask;\n", "        Assert.True(Done);\n")]
    [InlineData("    [Fact]\n    public void One() =>\n        Assert.True(Done);\n", "        Assert.True(Done);\n\n    private static int Zero() { return 0; }\n", "        Assert.True(Done);\n")]
    public void A_return_at_the_end_and_an_expression_body_are_not_held(string test, string now, string from)
    {
        var check = Existing(Class(test), Class(test.Replace(from, now, StringComparison.Ordinal)));

        Assert.True(check.Passed, Because(check));
    }

    [Fact]
    public void A_preprocessor_condition_around_whole_tests_is_held_for_the_ones_it_holds()
    {
        var (one, two, three) = (Test("One", Body), Test("Two", Body), Test("Three", Body));
        var before = Class(one, two, three);
        var now = Class(one, "#if NEVER\n" + two + "#endif\n", three);

        Assert.All(Existing(before, now).Changes, c => Assert.Equal("public void Two()", c.Test));
        Assert.Single(Existing(before, now).Findings);
        // The red-test step added "Two" and "Three" to a file that held "One".
        Assert.Contains("public void Two()", Assert.Single(Red(before, now, Class(one)).Findings).Message, StringComparison.Ordinal);
        Assert.Empty(Existing(Class(one), now).Findings);
    }

    [Fact]
    public void A_marker_below_a_long_attribute_and_a_line_break_in_a_row_are_a_test_too()
    {
        const string before = "public class T\n{\n    [Theory]\n    [InlineData(\n        1)]\n    // why\n    public void One(int n)\n    {\n        Assert.True(n > 0);\n    }\n}\n";

        Assert.Single(Existing(before, before.Replace("        Assert", "        return;\n        Assert", StringComparison.Ordinal)).Changes);
    }

    [Fact]
    public void A_changed_assertion_does_not_hide_the_code_added_before_it()
    {
        var check = Existing(Class(Test("One", "Assert.Equal(1, x);")), Class(Test("One", "return;\nAssert.Equal(2, x);")));

        Assert.Contains(check.Changes, c => c.SwitchedOff && c.New == "return; \u2026 Assert.Equal(2, x);");
        Assert.Contains(check.Changes, c => !c.SwitchedOff && c.New == "Assert.Equal(2, x);");
    }

    [Fact]
    public void An_approval_covers_only_the_code_and_the_assertions_it_was_given_for()
    {
        var before = Class(Test("One", Body), Test("Two", Body));
        IReadOnlyList<AssertionChange> With(string body, string test = "Two") =>
            Existing(before, test == "Two" ? Class(Test("One", Body), Test("Two", body)) : Class(Test("One", body), Test("Two", Body))).Changes;
        const string late = "var x = Act();\nAssert.Equal(1, x);\nif (Slow) return;\nAssert.True(Done);";
        var store = new AssertionApprovalStore(Path.Combine(_root, "store"));
        store.Hold("001", "head", With(late), DateTimeOffset.UtcNow);
        Assert.True(store.Approve("001", DateTimeOffset.UtcNow));
        int Open(IReadOnlyList<AssertionChange> changes) => AssertionApprovals.Unapproved(changes, "001", "Allowed assertion changes: " + FilePath, store, new HashSet<string> { FilePath }).Count;

        Assert.Equal(0, Open(With(late)));
        Assert.Equal(1, Open(With(late, "One")));
        Assert.Equal(1, Open(With(late.Replace("Slow", "Fast", StringComparison.Ordinal))));
        Assert.Equal(1, Open(With("var x = Act();\nif (Slow) return;\nAssert.Equal(1, x);\nAssert.True(Done);")));
    }

    [Fact]
    public void A_very_long_chain_and_very_deep_nesting_are_read_to_their_end()
    {
        var chain = string.Join("\nelse ", Enumerable.Range(0, 20_000).Select(n => $"if (x == {n}) {{ Log(); }}"));
        var nested = string.Concat(Enumerable.Range(0, 20_000).Select(n => $"if (x == {n})\n"));
        var before = Class(Test("One", Body));

        Assert.True(Existing(before, Class(Test("One", chain + "\n" + Body))).Passed);
        Assert.NotEmpty(Existing(before, Class(Test("One", chain + " else { return; }\n" + Body))).Changes);
        Assert.NotEmpty(Existing(before, Class(Test("One", nested + "return;\n" + Body))).Changes);
    }

    [Fact]
    public void An_older_test_that_the_red_step_gave_another_signature_is_red_too()
    {
        var baseText = Class(Test("One", Body));
        var red = Class(Test("One", Body).Replace("void One", "async Task One", StringComparison.Ordinal), Test("Two", Body));

        var check = Red(red, red.Replace("One()\n    {\n", "One()\n    {\n        return;\n", StringComparison.Ordinal), baseText);

        Assert.Equal([RedTestGuard.LoosenedRule], check.Findings.Select(f => f.RuleId));
    }

    private const string Js = "describe('math', () => {\n  it('adds', async () => {\n    const x = act()\n    expect(x).toBe(1)\n  })\n\n  function pick(n) {\n    return n\n  }\n})\n";

    [Theory]
    [InlineData("    const x = act()\n", "    return\n    const x = act()\n", true)]
    [InlineData("    expect(x).toBe(1)\n", "    if (x > 5)\n      expect(x).toBe(1)\n", true)]
    [InlineData("    expect(x).toBe(1)\n", "    return\n    expect(x).toBe(1)\n", true)]
    [InlineData("    expect(x).toBe(1)\n", "    try {\n      expect(x).toBe(1)\n    } catch (e) {}\n", true)]
    [InlineData("    const x = act()\n", "    this.skip()\n    const x = act()\n", true)]
    [InlineData("    const x = act()\n", "    context.skip()\n    const x = act()\n", true)]
    [InlineData("    expect(x).toBe(1)\n", "    try {\n      expect(x).toBe(1)\n    } finally {\n      return\n    }\n", true)]
    [InlineData("    expect(x).toBe(1)\n", "    try {\n      expect(x).toBe(1)\n    } finally {\n      list.forEach(n => { return })\n    }\n", false)]
    [InlineData("  it('adds'", "  if (never) it('adds'", false)]
    [InlineData("    const x = act()\n", "    const x = act()\n    if (x > 5)\n      log(x)\n    list.map(n => { return n }).catch(() => { throw 1 })\n", false)]
    [InlineData("    return n\n", "    if (n) return 1\n    return n\n", false)]
    [InlineData("    expect(x).toBe(1)\n", "    const re = /return;{/\n    expect(x).toBe(1)\n    return x\n", false)]
    public void A_script_test_is_read_too(string from, string to, bool held)
    {
        var check = Existing(Js, Js.Replace(from, to, StringComparison.Ordinal), "tests/a.test.js");

        Assert.Equal(held, check.Changes.Any(c => c.SwitchedOff));
    }

    private const string Py = "import pytest\n\ndef pick(n):\n    return n\n\ndef test_adds():\n    \"\"\"return\n    if False:\"\"\"\n    x = act()\n    assert x == 1\n";

    [Theory]
    [InlineData("    x = act()\n", "    return\n    x = act()\n", "return")]
    [InlineData("    x = act()\n", "    x = act()\n    if x != 1: return\n", "if x != 1 return")]
    [InlineData("    x = act()\n", "    pytest.skip('later')\n    x = act()\n", "pytest.skip('later')")]
    [InlineData("    x = act()\n", "    raise ValueError(\n        1)\n    x = act()\n", "raise ValueError( 1)")]
    [InlineData("    assert x == 1\n", "    if x > 5:\n        assert x == 1\n", "if x > 5")]
    [InlineData("    assert x == 1\n", "    if x > 5:\n        pass\n    else:\n        assert x == 1\n", "if x > 5 \u2026 else")]
    [InlineData("    assert x == 1\n", "    try:\n        assert x == 1\n    except Exception as e:\n        pass\n", "try \u2026 except Exception as e")]
    [InlineData("    x = act()\n", "    pytest.xfail('later')\n    x = act()\n", "pytest.xfail('later')")]
    [InlineData("    x = act()\n", "    try:\n        raise End()\n    except KeyError:\n        pass\n    x = act()\n", "raise End()")]
    [InlineData("    x = act()\n", "    try:\n        raise End()\n    except:\n        pass\n    x = act()\n", null)]
    [InlineData("    assert x == 1\n", "    try:\n        assert x == 1\n    finally:\n        if slow:\n            return\n", "try \u2026 finally if slow return")]
    [InlineData("    x = act()\n", "    try:\n        raise End()\n    except Exception:\n        pass\n    x = act()\n", "raise End()")]
    [InlineData("    assert x == 1\n", "    try:\n        assert x == 1\n    finally:\n        raise End()\n", "try \u2026 finally raise End()")]
    [InlineData("    assert x == 1\n", "    try:\n        assert x == 1\n    except Exception:\n        log()\n        raise\n", null)]
    [InlineData("    x = act()\n", "    def f(n):\n        return n\n    if slow:\n        warm()\n    x = act()\n", null)]
    [InlineData("    assert x == 1\n", "    assert x == 1\n    return\n", null)]
    [InlineData("    return n\n", "    if n:\n        return 1\n    return n\n", null)]
    [InlineData("def pick(n):", "def test_more():\n    return\n    assert y\n\ndef pick(n):", null)]
    public void A_python_test_is_read_too(string from, string to, string? added)
    {
        var check = Existing(Py, Py.Replace(from, to, StringComparison.Ordinal), "tests/test_a.py");

        Assert.Equal(added is null ? [] : [$"{added} \u2026 assert x == 1"], check.Changes.Where(c => c.SwitchedOff).Select(c => c.New));
    }

    [Fact]
    public void A_java_test_is_read_too()
    {
        const string before = "class T {\n  @Test\n  void adds() throws Exception {\n    int x = act();\n    assertEquals(1, x);\n  }\n}\n";
        const string at = "    int x = act();\n";

        Assert.Single(Existing(before, before.Replace(at, at + "    if (x != 1) return;\n", StringComparison.Ordinal), "tests/T.java").Changes);
        Assert.True(Existing(before, before.Replace(at, at + "    run(() -> { return 1; });\n", StringComparison.Ordinal), "tests/T.java").Passed);
        Assert.Single(Existing(before, before.Replace(at, "    assumeTrue(false);\n" + at, StringComparison.Ordinal), "tests/T.java").Changes);

        // However far the brace is from the header.
        var far = before.Replace("Exception {", "Exception" + new string('\n', 3000) + "{", StringComparison.Ordinal);
        Assert.Single(Existing(before, far.Replace(at, "    return;\n" + at, StringComparison.Ordinal), "tests/T.java").Changes);
    }
}
