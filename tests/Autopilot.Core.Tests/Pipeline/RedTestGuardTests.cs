using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

public sealed class RedTestGuardTests : IDisposable
{
    private const string TestPath = "tests/CalcTests.cs";

    private static readonly string Red = """
        public class CalcTests
        {
            [Fact]
            public void Add()
            {
                Assert.Equal(5, Calc.Add(2, 3));
                Assert.True(Calc.Add(1, 1) == 2);
            }

            [Fact]
            public void Negative()
            {
                Assert.Equal(0, Calc.Add(-1, 1));
            }
        }
        """.ReplaceLineEndings("\n");

    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-redtest-" + Guid.NewGuid().ToString("N"));

    public RedTestGuardTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private RedTestSnapshot Snapshot()
    {
        Write(TestPath, Red);
        return RedTestSnapshot.Take(_root, [TestPath]);
    }

    private void Write(string relative, string content)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }

    private static string[] Rules(RedTestCheck check) => [.. check.Findings.Select(f => f.RuleId)];

    [Fact]
    public void Unchanged_red_tests_pass()
    {
        var snapshot = Snapshot();

        var check = RedTestGuard.Check(snapshot, _root, []);

        Assert.True(check.Passed);
        Assert.Empty(check.SetupChanges);
    }

    [Fact]
    public void A_red_test_added_to_an_existing_file_protects_only_the_added_method()
    {
        const string baseText = """
            public class LoaderTests
            {
                private const int Expected = 2;

                [Fact]
                public void Old_load_all()
                {
                    mock.Setup(x => x.LoadAll()).Returns(items);
                    Assert.Equal(1, mock.Calls("LoadAll"));
                }
            }
            """;
        var red = baseText.Replace("""
                }
            }
            """, """
                }

                [Fact]
                public void New_list_then_fetch()
                {
                    Assert.Equal(2, loader.Count);
                }
            }
            """, StringComparison.Ordinal);
        Write(TestPath, red);
        var snapshot = RedTestSnapshot.Take(_root, [TestPath]);
        var baseFiles = new RedTestSnapshot([new(TestPath, baseText)]);

        // The implementer updates the older test to the new flow and leaves the red test alone.
        Write(TestPath, red.Replace("LoadAll", "ListThenFetch", StringComparison.Ordinal));
        Assert.True(RedTestGuard.Check(snapshot, _root, [], baseFiles).Passed);
        var existing = RedTestGuard.CheckExisting(baseFiles, _root, [TestPath + ": updated the old test"], snapshot);
        Assert.Equal([RedTestGuard.ExistingLoosenedRule], Rules(existing));

        // Removing the older test is an existing-test finding, not a red one.
        Write(TestPath, red.Replace("Old_load_all", "Other", StringComparison.Ordinal));
        Assert.True(RedTestGuard.Check(snapshot, _root, [], baseFiles).Passed);
        Assert.Contains(RedTestGuard.ExistingRemovedRule, Rules(RedTestGuard.CheckExisting(baseFiles, _root, [], snapshot)));

        // Changing the red method's assertion is still a red finding.
        Write(TestPath, red.Replace("Assert.Equal(2,", "Assert.Equal(3,", StringComparison.Ordinal));
        Assert.Equal([RedTestGuard.LoosenedRule], Rules(RedTestGuard.Check(snapshot, _root, [], baseFiles)));
        Assert.True(RedTestGuard.CheckExisting(baseFiles, _root, [], snapshot).Passed);

        // A change above the first test (a constant, mock setup) is not lost: it needs the doubts line.
        Write(TestPath, red.Replace("Expected = 2", "Expected = 3", StringComparison.Ordinal));
        Assert.True(RedTestGuard.Check(snapshot, _root, [], baseFiles).Passed);
        Assert.Equal([RedTestGuard.ExistingUnreportedRule], Rules(RedTestGuard.CheckExisting(baseFiles, _root, [], snapshot)));
        Assert.True(RedTestGuard.CheckExisting(baseFiles, _root, [TestPath + ": constant"], snapshot).Passed);

        // Removing the red method gives redtest.removed.
        Write(TestPath, baseText);
        Assert.Contains(RedTestGuard.RemovedRule, Rules(RedTestGuard.Check(snapshot, _root, [], baseFiles)));
    }

    [Fact]
    public void Only_line_endings_changed_passes()
    {
        var snapshot = Snapshot();
        Write(TestPath, Red.Replace("\n", "\r\n", StringComparison.Ordinal));

        Assert.True(RedTestGuard.Check(snapshot, _root, []).Passed);
    }

    [Fact]
    public void A_deleted_red_test_file_fails()
    {
        var snapshot = Snapshot();
        File.Delete(Path.Combine(_root, TestPath));

        var check = RedTestGuard.Check(snapshot, _root, []);

        Assert.Equal([RedTestGuard.DeletedRule], Rules(check));
    }

    [Fact]
    public void A_removed_assertion_fails()
    {
        var snapshot = Snapshot();
        Write(TestPath, Red.Replace("Assert.True(Calc.Add(1, 1) == 2);", string.Empty, StringComparison.Ordinal));

        var check = RedTestGuard.Check(snapshot, _root, ["tests/CalcTests.cs: nothing"]);

        Assert.Contains(RedTestGuard.RemovedRule, Rules(check));
    }

    [Fact]
    public void A_removed_test_method_fails()
    {
        var snapshot = Snapshot();
        Write(TestPath, """
            public class CalcTests
            {
                [Fact]
                public void Add()
                {
                    Assert.Equal(5, Calc.Add(2, 3));
                    Assert.True(Calc.Add(1, 1) == 2);
                }
            }
            """.ReplaceLineEndings("\n"));

        var check = RedTestGuard.Check(snapshot, _root, []);

        Assert.Contains(RedTestGuard.RemovedRule, Rules(check));
    }

    [Fact]
    public void An_added_skip_fails()
    {
        var snapshot = Snapshot();
        Write(TestPath, Red.Replace("[Fact]", "[Fact(Skip = \"later\")]", StringComparison.Ordinal));

        var check = RedTestGuard.Check(snapshot, _root, []);

        Assert.Contains(RedTestGuard.SkippedRule, Rules(check));
    }

    [Fact]
    public void An_added_ignore_attribute_fails()
    {
        var snapshot = Snapshot();
        Write(TestPath, Red + "\n[Ignore]\n");

        Assert.Contains(RedTestGuard.SkippedRule, Rules(RedTestGuard.Check(snapshot, _root, [])));
    }

    [Fact]
    public void A_changed_expected_value_fails_as_loosened()
    {
        var snapshot = Snapshot();
        Write(TestPath, Red.Replace("Assert.Equal(5, Calc.Add(2, 3))", "Assert.Equal(6, Calc.Add(2, 3))", StringComparison.Ordinal));

        var check = RedTestGuard.Check(snapshot, _root, [TestPath + ": changed"]);

        Assert.Equal([RedTestGuard.LoosenedRule], Rules(check));
    }

    [Fact]
    public void An_exact_assertion_replaced_by_a_weaker_one_fails_as_loosened()
    {
        var snapshot = Snapshot();
        Write(TestPath, Red.Replace("Assert.Equal(0, Calc.Add(-1, 1))", "Assert.NotNull(Calc.Add(-1, 1))", StringComparison.Ordinal));

        var check = RedTestGuard.Check(snapshot, _root, []);

        Assert.Equal([RedTestGuard.LoosenedRule], Rules(check));
    }

    [Fact]
    public void A_setup_fix_named_in_the_doubts_is_allowed()
    {
        var snapshot = Snapshot();
        Write(TestPath, "using System;\n" + Red);

        var check = RedTestGuard.Check(snapshot, _root, ["tests/CalcTests.cs: added a missing using, a compile error"]);

        Assert.True(check.Passed);
        Assert.Equal([TestPath], check.SetupChanges);
    }

    [Fact]
    public void A_setup_fix_named_only_by_file_name_is_allowed()
    {
        var snapshot = Snapshot();
        Write(TestPath, "using System;\n" + Red);

        Assert.True(RedTestGuard.Check(snapshot, _root, ["CalcTests.cs needed a using"]).Passed);
    }

    [Fact]
    public void A_setup_fix_not_named_in_the_doubts_fails()
    {
        var snapshot = Snapshot();
        Write(TestPath, "using System;\n" + Red);

        var check = RedTestGuard.Check(snapshot, _root, ["something else"]);

        Assert.Equal([RedTestGuard.UnreportedRule], Rules(check));
    }

    [Fact]
    public async Task The_snapshot_round_trips_through_the_run_folder()
    {
        var snapshot = Snapshot();
        var folder = Path.Combine(_root, "run");

        await snapshot.SaveAsync(folder, CancellationToken.None);
        var loaded = await RedTestSnapshot.LoadAsync(folder, CancellationToken.None);

        Assert.NotNull(loaded);
        Assert.Equal(snapshot.HashOf(TestPath), loaded.HashOf(TestPath));
        Assert.Null(await RedTestSnapshot.LoadAsync(Path.Combine(_root, "none"), CancellationToken.None));
    }
}
