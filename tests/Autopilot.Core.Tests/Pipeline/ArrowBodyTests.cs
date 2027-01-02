using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>
/// Where the expression body of a helper ends, as <see cref="RedTestGuard.CheckExisting"/> sees it. A body that is read too short
/// loses its assertion, so a removed call passes; one that is read too long takes in the tests below it.
/// </summary>
public sealed class ArrowBodyTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-arrows-" + Guid.NewGuid().ToString("N"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private RedTestCheck Check(string path, string before, string now)
    {
        Assert.NotEqual(before, now);
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, now);
        return RedTestGuard.CheckExisting(new RedTestSnapshot([new(path, before)]), _root, [path + ": changed"]);
    }

    private static string[] Rules(RedTestCheck check) => [.. check.Findings.Select(f => f.RuleId)];

    [Theory]
    [InlineData("private static object Check(int a, int b) => b switch\n{\n    5 => Assert.IsType<int>(a),\n    _ => 0,\n};")]
    [InlineData("private static Checked Check(int a, int b) => new Checked\n{\n    Value = Assert.IsType<int>(a),\n};")]
    [InlineData("private static void Check(int a, int b) =>\n#if NET\n    Assert.Equal(a, b);\n#endif")]
    [InlineData("private static async Task Check(int a, int b) => await\n    Assert.ThrowsAsync<X>(() => F(a));")]
    [InlineData("private static bool Check(int a, int b) => a\n    is 5 && Ok(Assert.IsType<int>(b));")]
    [InlineData("private static void Check(int a, int b) => \"\"\"\n    text\n    \"\"\".Should().Be(a);")]
    [InlineData("private static void Check(int a, int b) => Wrap<\n    int>(() => Assert.Equal(a, b));")]
    [InlineData("private static readonly Func<int, int, object> Check = (a, b) => b switch\n{\n    5 => Assert.IsType<int>(a),\n    _ => 0,\n};")]
    public void The_expression_body_of_a_csharp_helper_ends_with_its_semicolon_not_with_a_line(string helper)
    {
        const string call = "        Check(Run(1), 5);\n";
        var before = "public class T\n{\n    [Fact]\n    public void One()\n    {\n        var r = Run(1);\n" + call + "    }\n\n" + helper + "\n}\n";

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(Check("tests/T.cs", before, before.Replace(call, string.Empty, StringComparison.Ordinal))));
        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(Check("tests/T.cs", before, before.Replace("1), 5)", "1), 6)", StringComparison.Ordinal))));
    }

    [Theory]
    [InlineData("a <\n  b || expect(a).toBe(b)")]
    [InlineData("wrap<\n  Foo\n>(() => expect(a).toBe(b))")]
    [InlineData("void\n  expect(a).toBe(b)")]
    [InlineData("typeof\n  expect(a).toBe(b)")]
    [InlineData("a\n  instanceof Foo && expect(a).toBe(b)")]
    [InlineData("a\n  in b && expect(a).toBe(b)")]
    [InlineData("a\n  * b && expect(a).toBe(b)")]
    [InlineData("a\n  % b && expect(a).toBe(b)")]
    [InlineData("`\n${b}` && expect(a).toBe(b)")]
    [InlineData("`\nfirst\nsecond\n` && expect(a).toBe(b)")]
    [InlineData("`${\n  a ? `\nfirst\nsecond\n` : ''}` && expect(a).toBe(b)")]
    [InlineData("<div>\n  first\n  second {expect(a).toBe(b)}\n</div>", "tsx")]
    public void The_expression_body_of_a_script_helper_goes_on_where_its_end_is_not_certain(string body, string extension = "ts")
    {
        const string call = "  check(r, 5)\n";
        var before = "import { expect, test } from 'vitest'\n\nconst check = (a: number, b: number) => " + body
            + "\n\ntest('one', () => {\n  const r = run()\n" + call + "  other(r)\n})\n";

        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(Check("web/a.test." + extension, before, before.Replace(call, string.Empty, StringComparison.Ordinal))));
    }

    private const string Json = "import { expect, test } from 'vitest'\n\nconst json = (body: unknown): Response => new Response(JSON.stringify(body))\n\n";

    private static string Test(string name, int value) =>
        $"test('{name}', async () => {{\n  const r = await load()\n  expect(r).toBe({value})\n  expect(r).not.toBeNull()\n}})\n\n";

    [Fact]
    public void Tests_below_an_inserted_function_keep_their_assertions_in_the_list_of_changes()
    {
        var before = Json + string.Concat(Enumerable.Range(1, 10).Select(i => Test("t" + i, i)));
        var now = before.Replace("toBe(2)", "toBe(22)", StringComparison.Ordinal)
            .Replace("test('t3'", "function seed(n: number) {\n  return n\n}\n\n" + Test("added", 0) + "test('t3'", StringComparison.Ordinal);

        Assert.Equal([new AssertionChange("web/a.test.ts", "expect(r).toBe(2)", "expect(r).toBe(22)") { Test = "test('t2', async () => {" }],
            Check("web/a.test.ts", before, now).Changes);
    }

    [Fact]
    public void A_test_below_an_arrow_helper_without_a_semicolon_is_guarded_as_a_test()
    {
        var before = Json + Test("one", 1) + "test.each([\n  [1, 2],\n  [2, 3],\n])('adds %i', (a, b) => {\n  expect(a + 1).toBe(b)\n})\n";

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(Check("web/a.test.ts", before,
            before.Replace("  expect(r).toBe(1)", "  if (!r) return\n  expect(r).toBe(1)", StringComparison.Ordinal))));
        Assert.Equal([RedTestGuard.ExistingRemovedRule], Rules(Check("web/a.test.ts", before,
            before.Replace("  [2, 3],\n", string.Empty, StringComparison.Ordinal))));
    }
}
