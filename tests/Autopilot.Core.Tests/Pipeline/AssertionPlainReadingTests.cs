using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>
/// Changes that the plain reading of a file reports (the assertion shapes, the helpers of the same file, a string that ends
/// with its line). Each stays reported whatever the mock checks, the holes over lines and the helpers of other files add: the
/// same rule, the same listed line, and a removed assertion stays one (ADR 0303).
/// </summary>
public sealed class AssertionPlainReadingTests : IDisposable
{
    private const string Removed = RedTestGuard.ExistingRemovedRule;
    private const string Loosened = RedTestGuard.ExistingLoosenedRule;

    private const string Base = """
        public class Base
        {
            protected int Total(Order o)
            {
                Assert.NotNull(o);
                return o.Total;
            }

            protected Order Make()
            {
                Assert.True(true);
                return new();
            }
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-plain-" + Guid.NewGuid().ToString("N"));

    public AssertionPlainReadingTests() => Directory.CreateDirectory(Path.Combine(_root, "tests"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string File_(string members) => ("public class T\n{\n" + members + "\n}\n").ReplaceLineEndings("\n");

    private static string Test(string body, string name = "One") => "    [Fact]\n    public void " + name + "()\n    {\n        " + body + "\n    }\n";

    private const string Same = "    private void Same(int v)\n    {\n        Assert.Equal(1, v);\n    }\n";

    private static string Two(int a, int b) =>
        File_(Test($"Assert.Equal(\n            {a},\n            Total(order));", "A") + "\n" + Test($"Assert.Equal(\n            {b},\n            Total(cart));", "B"));

    private static string After(string line, int value) => File_(Test(line + "\n        Assert.Equal(\n            " + value + ",\n            total);"));

    public static TheoryData<string, string, string, string[]> Pairs => new()
    {
        { File_(Test("Same(a);") + Same), File_(Test("var o = Make();") + Same), Removed, ["Same(a);"] },
        { File_(Test("Same(a);") + Same), File_(Test("Same(b);") + Same), Loosened, ["Same(a);"] },
        { Two(5, 6), Two(6, 5), Loosened, ["Assert.Equal( 5, Total(order));", "Assert.Equal( 6, Total(cart));"] },
        { File_(Test("Assert.Equal(1, x);\n        mock.VerifyAll();")), File_(Test("var o = Make();\n        mock.VerifyAll();")), Removed, ["Assert.Equal(1, x);"] },
        { File_(Test("Assert.Equal(1, Total(a));")), File_(Test("Assert.Equal(1, Total(b));")), Loosened, ["Assert.Equal(1, Total(a));"] },
        { After("var s = $\"{count /* caller's */}\";", 1), After("var s = $\"{count /* caller's */}\";", 2), Loosened, ["Assert.Equal( 1, total);"] },
        { After("var s = $\"{d:hh\\'mm}\";", 1), After("var s = $\"{d:hh\\'mm}\";", 2), Loosened, ["Assert.Equal( 1, total);"] },
        { After("var s = $\"{\n            x // it's }\n        }\";", 1), After("var s = $\"{\n            x // it's }\n        }\";", 2), Loosened, ["Assert.Equal( 1, total);"] },
        { After("var s = $\"a {\n            x\n        } b\";", 1), After("var s = $\"a {\n            x\n        } b\";", 2), Loosened, ["Assert.Equal( 1, total);"] },
        { File_(Test("Assert.Equal($\"a {\n            Name(1)\n        } b\", x);")), File_(Test("Assert.Equal($\"a {\n            Name(2)\n        } b\", x);")), Loosened, ["Assert.Equal($\"a { Name(1) } b\", x);"] },
        { File_(Test("Assert.Multiple(\n            () => mock.Verify(x => x.Send(2)),\n            () => x);")), File_(Test("Assert.Multiple(\n            () => mock.Verify(x => x.Send(3)),\n            () => x);")), Loosened, ["Assert.Multiple( () => mock.Verify(x => x.Send(2)), () => x);"] },
        // Two entries of one reading, the second holding the first: both stay listed.
        { File_(Test("result\n            .Should().Be(1)\n            .And.Should().Be(2);")), File_(Test("result\n            .Should().Be(3)\n            .And.Should().Be(4);")), Loosened, ["result .Should().Be(1)", "result .Should().Be(1) .And.Should().Be(2);"] },
    };

    [Theory]
    [MemberData(nameof(Pairs))]
    public void What_the_plain_reading_reports_stays_reported(string before, string now, string rule, string[] lines)
    {
        File.WriteAllText(Path.Combine(_root, "tests", "Tests.csproj"), "<Project />");
        File.WriteAllText(Path.Combine(_root, "tests", "Base.cs"), Base);
        File.WriteAllText(Path.Combine(_root, "tests", "T.cs"), now);

        var check = RedTestGuard.CheckExisting(new RedTestSnapshot([new("tests/T.cs", before)]), _root, []);

        Assert.Contains(check.Findings, f => f.RuleId == rule);
        foreach (var line in lines)
        {
            Assert.Contains(check.Changes, c => c.Old == line);
        }

        Assert.Equal(rule == Removed, check.LostAssertions.Contains("tests/T.cs"));
    }

    // A change the plain reading finds nothing in has to be named by the implementer, whatever else is found in it.
    [Theory]
    [InlineData("mock.Verify(x => x.Send(2));", "mock.Verify(x => x.Send(3));")]
    [InlineData("Run(1);", "Run(2);")]
    public void A_setup_change_that_is_not_named_stays_unreported(string from, string to)
    {
        File.WriteAllText(Path.Combine(_root, "tests", "T.cs"), File_(Test(to)));

        var check = RedTestGuard.CheckExisting(new RedTestSnapshot([new("tests/T.cs", File_(Test(from)))]), _root, []);

        Assert.Contains(check.Findings, f => f.RuleId == RedTestGuard.ExistingUnreportedRule);
    }
}
