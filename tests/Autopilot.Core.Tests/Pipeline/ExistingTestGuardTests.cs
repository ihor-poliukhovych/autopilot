using System.Text;
using Autopilot.Core;
using Autopilot.Core.Config;
using Autopilot.Core.Facts;
using Autopilot.Core.Gate;
using Autopilot.Core.Git;
using Autopilot.Core.Local;
using Autopilot.Core.Pipeline;
using Autopilot.Core.Prompts;
using Autopilot.Core.Tests.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>The green step also guards every test file that existed at the base commit, not only the red ones.</summary>
public sealed class ExistingTestGuardTests
{
    private const string OldPath = "tests/OldTests.cs";

    private const string OldText = "public class OldTests\n{\n    [Fact]\n    public void One()\n    {\n        Assert.Equal(1, Old.One());\n    }\n\n    [Fact]\n    public void Two()\n    {\n        Assert.Equal(2, Old.Two());\n    }\n}\n";

    private static string Worktree(string? content)
    {
        var folder = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        Directory.CreateDirectory(Path.Combine(folder, "tests"));
        if (content is not null)
        {
            File.WriteAllText(Path.Combine(folder, OldPath), content);
        }

        return folder;
    }

    private static RedTestCheck Check(string? now, params string[] doubts)
    {
        var folder = Worktree(now);
        try
        {
            return RedTestGuard.CheckExisting(new RedTestSnapshot([new(OldPath, OldText)]), folder, doubts);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void An_unchanged_file_passes()
    {
        Assert.True(Check(OldText).Passed);
    }

    [Fact]
    public void A_file_whose_base_version_has_a_byte_order_mark_passes_when_unchanged()
    {
        var folder = Worktree(null);
        try
        {
            // git returns the mark as the first character; the worktree file is the same bytes, read back without it.
            File.WriteAllText(Path.Combine(folder, OldPath), OldText.Replace("\n", "\r\n", StringComparison.Ordinal), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            var check = RedTestGuard.CheckExisting(new RedTestSnapshot([new(OldPath, "\uFEFF" + OldText)]), folder, []);

            Assert.True(check.Passed, string.Join("; ", check.Findings.Select(f => f.Message)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_file_without_a_final_line_break_passes_when_unchanged()
    {
        var folder = Worktree(null);
        try
        {
            // The file on disk has no line break at its end; git output read line by line always ends with one.
            var onDisk = OldText.TrimEnd('\n');
            File.WriteAllText(Path.Combine(folder, OldPath), onDisk);
            var check = RedTestGuard.CheckExisting(new RedTestSnapshot([new(OldPath, onDisk + "\r\n")]), folder, []);

            Assert.True(check.Passed, string.Join("; ", check.Findings.Select(f => f.Message)));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }

    [Fact]
    public void A_utf16_file_read_through_git_is_not_comparable_text()
    {
        // git output is read as UTF-8: a UTF-16 file comes back with a NUL after every ASCII character.
        var utf16ReadAsUtf8 = Encoding.UTF8.GetString(Encoding.Unicode.GetBytes("[\r\n]"));

        Assert.False(RedTestSnapshot.IsComparableText(utf16ReadAsUtf8));
        Assert.True(RedTestSnapshot.IsComparableText(OldText));
    }

    [Fact]
    public void A_deleted_existing_test_file_fails_and_names_the_file()
    {
        var check = Check(null);

        var finding = Assert.Single(check.Findings);
        Assert.Equal(RedTestGuard.ExistingDeletedRule, finding.RuleId);
        Assert.Contains(OldPath, finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_removed_test_method_fails()
    {
        var text = OldText.Replace("\n    [Fact]\n    public void Two()\n    {\n        Assert.Equal(2, Old.Two());\n    }\n", string.Empty, StringComparison.Ordinal);

        Assert.Contains(Check(text).Findings, f => f.RuleId == RedTestGuard.ExistingRemovedRule && f.Message.Contains("test method", StringComparison.Ordinal));
    }

    [Fact]
    public void A_removed_assertion_fails()
    {
        var text = OldText.Replace("Assert.Equal(2, Old.Two());", string.Empty, StringComparison.Ordinal);

        Assert.Contains(Check(text).Findings, f => f.RuleId == RedTestGuard.ExistingRemovedRule && f.Message.Contains("assertion", StringComparison.Ordinal));
    }

    [Fact]
    public void An_added_skip_marker_fails()
    {
        var text = OldText.Replace("[Fact]\n    public void Two", "[Fact(Skip = \"later\")]\n    public void Two", StringComparison.Ordinal);

        Assert.Contains(Check(text).Findings, f => f.RuleId == RedTestGuard.ExistingSkippedRule);
    }

    [Fact]
    public void A_changed_assertion_fails_as_loosened()
    {
        var text = OldText.Replace("Assert.Equal(2, Old.Two())", "Assert.NotNull(Old.Two())", StringComparison.Ordinal);

        Assert.Contains(Check(text).Findings, f => f.RuleId == RedTestGuard.ExistingLoosenedRule);
    }

    [Fact]
    public void Another_edit_to_an_existing_file_is_unreported_when_not_named_in_the_doubts()
    {
        var text = OldText.TrimEnd().TrimEnd('}') + "\n    [Fact]\n    public void Three()\n    {\n        Assert.Equal(3, Old.Three());\n    }\n}\n";

        var finding = Assert.Single(Check(text).Findings);
        Assert.Equal(RedTestGuard.ExistingUnreportedRule, finding.RuleId);
        Assert.Contains(OldPath, finding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Another_edit_to_an_existing_file_passes_when_the_doubts_name_the_file()
    {
        var text = "using System;\n" + OldText;

        Assert.True(Check(text, "OldTests.cs needed a using for the new code").Passed);
    }

    [Fact]
    public void A_violation_is_not_excused_by_naming_the_file()
    {
        var text = OldText.Replace("Assert.Equal(2, Old.Two())", "Assert.NotNull(Old.Two())", StringComparison.Ordinal);

        Assert.Contains(Check(text, OldPath).Findings, f => f.RuleId == RedTestGuard.ExistingLoosenedRule);
    }

    private const string RedPath = "tests/CalcTests.cs";

    private const string RedText = "public class CalcTests\n{\n    [Fact]\n    public void Add()\n    {\n        Assert.Equal(5, Calc.Add(2, 3));\n    }\n}\n";

    /// <summary>Runs the fix and green-test steps on a repo whose base holds a red test and an older test; the fix changes the worktree with <paramref name="fix"/>.</summary>
    private static async Task<ImplementResult> RunFixAsync(Action<string> fix, bool defaultPipeline = false, string taskText = "", AssertionApprovalStore? approvals = null, bool moveBase = false, int[]? implementerRuns = null, Action? betweenRuns = null, bool[]? keptBranch = null, string? landOnBase = null, List<GateInput>? gateInputs = null, Func<GitClient, string, string, Task>? inspectGated = null)
    {
        using var repo = new GreenTestStepTests.Repo();
        await repo.InitAsync(new Dictionary<string, string>
        {
            [".gitignore"] = ".autopilot/out/\n",
            ["src/Calc.cs"] = "public static class Calc { }\n",
            [RedPath] = RedText,
            [OldPath] = OldText,
        });
        repo.Write(".autopilot/tasks/001-add.md", "# Add numbers\nCalc.Add(a, b) should return a + b.\n" + taskText);
        await RedTestSnapshot.Take(repo.Root, [RedPath]).SaveAsync(ProjectPaths.RunFolder(repo.Root, "001"), CancellationToken.None);

        var config = new AutopilotConfig
        {
            Commands = new CommandsConfig { Build = "fake build", Test = "fake test" },
            WritablePaths = ["src/**", "tests/**"],
        };
        var runner = new GreenTestStepTests.ScriptedAgent(request => request.Role switch
        {
            AgentRole.Triage => GreenTestStepTests.ScriptedAgent.Answer(new { label = "agent-ready", reason = "Clear.", acceptanceCriteria = new[] { "Add(2, 3) returns 5" }, risk = "low" }),
            AgentRole.Implementer => Fix(request.WorkingDirectory),
            _ => GreenTestStepTests.ScriptedAgent.Answer(new { verdict = "approve", findings = Array.Empty<string>() }),
        });
        AgentRunResult Fix(string worktree)
        {
            if (implementerRuns is not null)
            {
                implementerRuns[0]++;
            }

            fix(worktree);
            return GreenTestStepTests.ScriptedAgent.Answer(new { summary = "Done.", testsThatProveIt = new[] { "CalcTests.Add" }, doubts = Array.Empty<string>() });
        }

        var pipeline = new AutopilotPipeline(new AutopilotPipelineOptions
        {
            ProjectRoot = repo.Root,
            Config = config,
            WorkItems = new LocalWorkItemSource(repo.Root),
            Runner = runner,
            Publisher = new LocalPublisher(repo.Root),
            Git = repo.Git,
            Facts = inspectGated is null ? new GreenTestStepTests.PassingFacts() : new InspectingFacts((b, h) => inspectGated(repo.Git, b, h)),
            WorktreeRoot = repo.WorktreeRoot,
            EvaluateGate = (input, _) =>
            {
                gateInputs?.Add(input);
                return new GateDecision(GateOutcome.Passed, []);
            },
            AssertionApprovals = approvals,
            ResolvePipeline = c =>
            {
                var simple = PipelineRegistry.Resolve(c);
                return defaultPipeline ? simple : simple with
                {
                    Stages =
                    [
                        .. simple.Stages.Take(2),
                        new PipelineStage("test-first", "Test first", [new PipelineStep("fix", "Fix"), new PipelineStep("green-test", "Green test")]),
                        .. simple.Stages.Skip(3),
                    ],
                };
            },
            RunSliceCommand = (command, worktree, ct) => Task.FromResult(new SliceCommandResult(true, "ok")),
        });
        await pipeline.TriageAsync("001", CancellationToken.None);
        if (moveBase)
        {
            // A later attempt is built on a newer main: another commit lands on the base before it starts.
            repo.Write("docs/other.md", "unrelated change on main\n");
            await repo.Git.CommitAllAsync(repo.Root, "unrelated change on main");
        }

        var first = await pipeline.ImplementAsync("001", CancellationToken.None);
        if (betweenRuns is null)
        {
            return first;
        }

        // The run again after a person decided about the hold (task 1175).
        betweenRuns();
        if (landOnBase is not null)
        {
            // Another task merged a new test file into the base while this one was held (task 1186).
            repo.Write(landOnBase, "public class NewTests\n{\n    [Fact]\n    public void New()\n    {\n        Assert.Equal(1, 1);\n    }\n}\n");
            await repo.Git.CommitAllAsync(repo.Root, "other task adds a test");
        }

        var second = await pipeline.ImplementAsync("001", CancellationToken.None);
        if (keptBranch is not null)
        {
            keptBranch[0] = await repo.Git.BranchExistsAsync("autopilot/001-attempt-1", CancellationToken.None);
        }

        return second;
    }

    /// <summary>Passing facts that hand the base and head commits the gate is asked about to a callback, while the repository still exists.</summary>
    private sealed class InspectingFacts(Func<string, string, Task> inspect) : IGateFactsCollector
    {
        public async Task<GateInput> CollectAsync(string workItemId, string baseCommit, string headCommit, Evidence evidence, CancellationToken ct)
        {
            await inspect(baseCommit, headCommit);
            return new GateInput([], new TestFacts(true, true, 1, 2, 0, "fake log"), evidence);
        }
    }

    private static void AddCalc(string worktree) =>
        File.WriteAllText(Path.Combine(worktree, "src", "Calc.cs"), "public static class Calc { public static int Add(int a, int b) => a + b; }\n");

    [Fact]
    public async Task The_green_step_rejects_a_deleted_existing_test_that_is_not_red_even_when_green()
    {
        var result = await RunFixAsync(worktree =>
        {
            AddCalc(worktree);
            File.Delete(Path.Combine(worktree, OldPath));
        });

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == RedTestGuard.ExistingDeletedRule && f.Message.Contains(OldPath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_green_step_rejects_a_loosened_existing_test_even_when_green()
    {
        var result = await RunFixAsync(worktree =>
        {
            AddCalc(worktree);
            var path = Path.Combine(worktree, OldPath);
            File.WriteAllText(path, File.ReadAllText(path).Replace("Assert.Equal(2, Old.Two())", "Assert.NotNull(Old.Two())", StringComparison.Ordinal));
        });

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == RedTestGuard.ExistingLoosenedRule);
    }

    [Fact]
    public async Task The_default_pipeline_gate_rejects_a_loosened_existing_test()
    {
        var result = await RunFixAsync(worktree =>
        {
            AddCalc(worktree);
            var path = Path.Combine(worktree, OldPath);
            File.WriteAllText(path, File.ReadAllText(path).Replace("Assert.Equal(2, Old.Two())", "Assert.NotNull(Old.Two())", StringComparison.Ordinal));
        }, defaultPipeline: true);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == RedTestGuard.ExistingLoosenedRule);
    }

    private static void Loosen(string worktree, string from = "Assert.Equal(2, Old.Two())", string to = "Assert.NotNull(Old.Two())")
    {
        AddCalc(worktree);
        var path = Path.Combine(worktree, OldPath);
        var text = File.ReadAllText(path);
        if (text.Contains("\r\n", StringComparison.Ordinal))
        {
            // Git for Windows checks the file out with CRLF.
            (from, to) = (from.ReplaceLineEndings("\r\n"), to.ReplaceLineEndings("\r\n"));
        }

        // A second attempt can start on the changed file; anything else that does not match would test nothing.
        Assert.True(text.Contains(from, StringComparison.Ordinal) || (to.Length > 0 && text.Contains(to, StringComparison.Ordinal)), $"not found in {OldPath}: {from}");
        File.WriteAllText(path, text.Replace(from, to, StringComparison.Ordinal));
    }

    private static AssertionApprovalStore NewStore() => new(Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]));

    private static readonly AssertionChange TwoChanged = new(OldPath, "Assert.Equal(2, Old.Two());", "Assert.NotNull(Old.Two());") { Test = "public void Two()" };

    [Fact]
    public async Task A_changed_assertion_without_approval_is_held_with_the_list_not_just_rejected()
    {
        var store = NewStore();

        var result = await RunFixAsync(w => Loosen(w), defaultPipeline: true, approvals: store);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains($"{OldPath}: `Assert.Equal(2, Old.Two());` -> `Assert.NotNull(Old.Two());`", result.AssertionChangeReason, StringComparison.Ordinal);
        Assert.Equal([TwoChanged], store.Pending("001")!.Changes);
        Assert.Contains("autopilot pool approve-assertions 001", result.Message, StringComparison.Ordinal);
        Assert.Contains("Inbox", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_same_change_approved_in_the_inbox_passes_the_gate()
    {
        var store = NewStore();
        store.Hold("001", "head-one", [TwoChanged], DateTimeOffset.UtcNow);
        Assert.True(store.Approve("001", DateTimeOffset.UtcNow));

        var result = await RunFixAsync(w => Loosen(w), defaultPipeline: true, approvals: store);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task After_the_approval_the_next_run_goes_back_to_the_gate_on_the_same_head_without_the_implementer(bool approve)
    {
        var store = NewStore();
        var runs = new int[1];
        var kept = new bool[1];

        var result = await RunFixAsync(w => Loosen(w), defaultPipeline: true, approvals: store, implementerRuns: runs, keptBranch: kept, betweenRuns: () =>
        {
            Assert.NotNull(store.Pending("001"));
            if (approve)
            {
                Assert.True(store.Approve("001", DateTimeOffset.UtcNow));
            }
        });

        if (approve)
        {
            // The approved head is gated as it is: published, and the implementer ran only once.
            Assert.Equal(ImplementOutcome.Published, result.Outcome);
            Assert.Equal(1, runs[0]);
            Assert.False(kept[0], "the approved branch must not be renamed to -attempt-N");
        }
        else
        {
            // Without the approval nothing is reused: the task is implemented again and held again.
            Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
            Assert.Equal(2, runs[0]);
        }
    }

    [Fact]
    public async Task A_test_file_merged_into_the_base_during_the_hold_is_not_removed_by_the_approved_task()
    {
        var store = NewStore();
        var moved = "";
        var movedInHead = false;
        var checks = new List<(bool HeadHasNewTest, bool BaseHasNewTest, bool BaseInHead)>();

        var result = await RunFixAsync(w => Loosen(w), defaultPipeline: true, approvals: store,
            landOnBase: "tests/NewTests.cs", betweenRuns: () => Assert.True(store.Approve("001", DateTimeOffset.UtcNow)),
            inspectGated: async (git, baseCommit, headCommit) =>
            {
                var head = await git.ListFilesAtAsync(headCommit, "tests");
                var baseFiles = await git.ListFilesAtAsync(baseCommit, "tests");
                moved = await git.GetCommitAsync("main");
                checks.Add((head.Contains("tests/NewTests.cs"), baseFiles.Contains("tests/NewTests.cs"), await git.IsAncestorAsync(baseCommit, headCommit)));
                movedInHead = await git.IsAncestorAsync(moved, headCommit);
            });

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.NotEmpty(moved);
        // The last gate run: the head holds the new test file, and so does the base it compares with, so nothing counts as removed.
        var last = checks[^1];
        Assert.True(last.HeadHasNewTest, "the gated head must contain tests/NewTests.cs");
        Assert.True(movedInHead, "the gated head must contain the moved base head");
        Assert.True(last.BaseInHead,"the base the gate compares with must be contained in the gated head");
    }

    [Theory]
    [InlineData("nothing")]
    [InlineData("method")]
    public async Task A_run_that_ends_without_a_hold_drops_the_earlier_one(string change)
    {
        var store = NewStore();
        store.Hold("001", "head-one", [TwoChanged], DateTimeOffset.UtcNow);

        var result = await RunFixAsync(w =>
        {
            AddCalc(w);
            if (change == "method")
            {
                Loosen(w, SecondMethod, string.Empty);
            }
        }, defaultPipeline: true, approvals: store);

        Assert.Null(result.AssertionChangeReason);
        Assert.Null(store.Pending("001"));
        Assert.False(store.Approve("001", DateTimeOffset.UtcNow));
    }

    // An older approval does not make a held, unapproved checkpoint count as approved: the task is implemented again.
    [Fact]
    public async Task A_rerun_without_approval_implements_again_even_with_an_older_approval()
    {
        var store = NewStore();
        store.Hold("001", "head-one", [new AssertionChange(OldPath, "a", "b")], DateTimeOffset.UtcNow);
        store.Approve("001", DateTimeOffset.UtcNow);
        var runs = new int[1];

        await RunFixAsync(w => Loosen(w), defaultPipeline: true, approvals: store, implementerRuns: runs, betweenRuns: () => Assert.NotNull(store.Pending("001")));

        Assert.Equal(2, runs[0]);
    }

    [Fact]
    public async Task A_new_head_with_further_assertion_changes_needs_a_new_approval()
    {
        var store = NewStore();
        store.Hold("001", "head-one", [TwoChanged], DateTimeOffset.UtcNow);
        store.Approve("001", DateTimeOffset.UtcNow);

        var result = await RunFixAsync(w =>
        {
            Loosen(w);
            Loosen(w, "Assert.Equal(1, Old.One())", "Assert.NotNull(Old.One())");
        }, defaultPipeline: true, approvals: store);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("Assert.Equal(1, Old.One());", result.AssertionChangeReason, StringComparison.Ordinal);
        Assert.DoesNotContain("Assert.Equal(2, Old.Two());", result.AssertionChangeReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_approval_still_covers_the_same_change_in_a_later_attempt_on_a_newer_base()
    {
        var store = NewStore();
        store.Hold("001", "head-one", [TwoChanged], DateTimeOffset.UtcNow);
        store.Approve("001", DateTimeOffset.UtcNow);

        var result = await RunFixAsync(w => Loosen(w), defaultPipeline: true, approvals: store, moveBase: true);

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
        Assert.Null(result.AssertionChangeReason);
        Assert.Null(store.Pending("001"));
        Assert.Equal([TwoChanged], store.ApprovedChanges("001"));
    }

    [Fact]
    public async Task A_later_attempt_with_a_different_change_is_held_and_lists_only_that_change()
    {
        var store = NewStore();
        store.Hold("001", "head-one", [TwoChanged], DateTimeOffset.UtcNow);
        store.Approve("001", DateTimeOffset.UtcNow);

        var result = await RunFixAsync(w =>
        {
            Loosen(w, "Assert.Equal(2, Old.Two())", "Assert.Equal(3, Old.Two())"); // same assertion, another new line
        }, defaultPipeline: true, approvals: store, moveBase: true);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains("`Assert.Equal(3, Old.Two());`", result.AssertionChangeReason, StringComparison.Ordinal);
        Assert.DoesNotContain("Assert.NotNull(Old.Two());", result.AssertionChangeReason, StringComparison.Ordinal);
        Assert.Equal([new AssertionChange(OldPath, "Assert.Equal(2, Old.Two());", "Assert.Equal(3, Old.Two());") { Test = "public void Two()" }], store.Pending("001")!.Changes);
    }

    [Fact]
    public async Task A_file_named_in_the_task_text_passes_and_the_syntax_is_one_line()
    {
        var result = await RunFixAsync(w => Loosen(w), defaultPipeline: true, taskText: $"\nAllowed assertion changes: {OldPath}\n");

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
    }

    [Fact]
    public async Task A_loosened_assertion_in_a_file_the_task_text_does_not_name_is_still_held()
    {
        var result = await RunFixAsync(w => Loosen(w), defaultPipeline: true, taskText: "\nAllowed assertion changes: tests/OtherTests.cs\n");

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.NotNull(result.AssertionChangeReason);
    }

    [Fact]
    public async Task A_changed_assertion_does_not_hold_a_change_the_gate_rejects_for_something_else()
    {
        // A removed test method cannot be approved: it is a rejection, and the message says so (ADR 0285).
        var result = await RunFixAsync(w => Loosen(w, SecondMethod, string.Empty), defaultPipeline: true, approvals: NewStore());

        Assert.True(result.Outcome == ImplementOutcome.Rejected, result.Message);
        Assert.Null(result.AssertionChangeReason);
        Assert.Contains("cannot be approved", result.Message, StringComparison.Ordinal);
    }

    private const string SecondMethod = "\n    [Fact]\n    public void Two()\n    {\n        Assert.Equal(2, Old.Two());\n    }\n";

    private static readonly AssertionChange TwoRemoved = new(OldPath, "Assert.Equal(2, Old.Two());", string.Empty) { Test = "public void Two()" };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removed_assertion_is_held_and_passes_only_after_a_person_approves_it(bool defaultPipeline)
    {
        var store = NewStore();

        var result = await RunFixAsync(w => Loosen(w, "Assert.Equal(2, Old.Two());", string.Empty), defaultPipeline, approvals: store);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains($"{OldPath}: `Assert.Equal(2, Old.Two());` (removed)", result.AssertionChangeReason, StringComparison.Ordinal);
        Assert.Equal([TwoRemoved], store.Pending("001")!.Changes);

        Assert.True(store.Approve("001", DateTimeOffset.UtcNow));
        var approved = await RunFixAsync(w => Loosen(w, "Assert.Equal(2, Old.Two());", string.Empty), defaultPipeline, approvals: store);

        Assert.Equal(ImplementOutcome.Published, approved.Outcome);
    }

    [Theory]
    [InlineData("return;\n        Assert.Equal(2, Old.Two());", "return;")]
    [InlineData("try\n        {\n            Assert.Equal(2, Old.Two());\n        }\n        catch { }", "try \u2026 catch")]
    [InlineData("if (Old.Slow)\n            Assert.Equal(2, Old.Two());", "if (Old.Slow)")]
    [InlineData("\n#if NEVER\n        Assert.Equal(2, Old.Two());\n#endif", "#if NEVER")]
    public async Task Code_that_can_switch_off_an_unchanged_assertion_is_held_and_passes_only_after_a_person_approves_it(string to, string added)
    {
        var store = NewStore();
        void Add(string worktree) => Loosen(worktree, "Assert.Equal(2, Old.Two());", to);

        // The task line does not approve it, as it does not approve a removed assertion.
        var result = await RunFixAsync(Add, defaultPipeline: true, approvals: store, taskText: $"\nAllowed assertion changes: {OldPath}\n");

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains($"{OldPath}: `Assert.Equal(2, Old.Two());` -> `{added} \u2026 Assert.Equal(2, Old.Two());` in `public void Two()`: with the added code the assertion may no longer run or fail",
            result.AssertionChangeReason, StringComparison.Ordinal);

        Assert.True(store.Approve("001", DateTimeOffset.UtcNow));
        Assert.Equal(ImplementOutcome.Published, (await RunFixAsync(Add, defaultPipeline: true, approvals: store)).Outcome);
    }

    [Fact]
    public async Task An_approved_removal_does_not_cover_a_further_removal()
    {
        var store = NewStore();
        store.Hold("001", "head-one", [TwoRemoved], DateTimeOffset.UtcNow);
        store.Approve("001", DateTimeOffset.UtcNow);

        var result = await RunFixAsync(w =>
        {
            Loosen(w, "Assert.Equal(2, Old.Two());", string.Empty);
            Loosen(w, "Assert.Equal(1, Old.One());", string.Empty);
        }, defaultPipeline: true, approvals: store);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Equal(["Assert.Equal(1, Old.One());"], store.Pending("001")!.Changes.Select(c => c.Old));
    }

    [Fact]
    public async Task The_task_line_does_not_approve_a_removed_assertion()
    {
        var result = await RunFixAsync(w => Loosen(w, "Assert.Equal(2, Old.Two());", string.Empty), defaultPipeline: true,
            approvals: NewStore(), taskText: $"\nAllowed assertion changes: {OldPath}\n");

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.NotNull(result.AssertionChangeReason);
    }

    [Theory]
    [InlineData("method")]
    [InlineData("skip")]
    [InlineData("deleted")]
    public async Task A_removed_assertion_next_to_another_finding_is_still_a_plain_rejection(string other)
    {
        var store = NewStore();

        var result = await RunFixAsync(w =>
        {
            Loosen(w, "Assert.Equal(1, Old.One());", string.Empty);
            if (other == "method")
            {
                Loosen(w, SecondMethod, string.Empty);
            }
            else if (other == "skip")
            {
                Loosen(w, "[Fact]\n    public void Two", "[Fact(Skip = \"later\")]\n    public void Two");
            }
            else
            {
                File.Delete(Path.Combine(w, OldPath));
            }
        }, defaultPipeline: true, approvals: store);

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Null(result.AssertionChangeReason);
        Assert.Null(store.Pending("001"));
        Assert.Contains("cannot be approved", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void An_approval_of_one_removal_covers_one_of_two_equal_lines()
    {
        var one = new AssertionChange(OldPath, "Assert.True(x);", string.Empty) { Test = "public void Two()" };
        var store = NewStore();
        store.Hold("001", "head-one", [one], DateTimeOffset.UtcNow);
        store.Approve("001", DateTimeOffset.UtcNow);

        Assert.Empty(AssertionApprovals.Unapproved([one], "001", null, store));
        Assert.Equal([one], AssertionApprovals.Unapproved([one, one], "001", null, store));
        Assert.Equal([one with { Test = "public void One()" }], AssertionApprovals.Unapproved([one with { Test = "public void One()" }], "001", null, store));
    }

    [Theory]
    [InlineData("Allowed assertion changes: a/B.cs", new[] { "a/B.cs" })]
    [InlineData("- allowed assertion changes: `a/B.cs`, c\\D.cs; e/F.cs", new[] { "a/B.cs", "c/D.cs", "e/F.cs" })]
    [InlineData("nothing here", new string[0])]
    public void The_task_line_names_the_files_whose_assertion_changes_are_allowed(string body, string[] expected)
    {
        Assert.Equal(expected, AssertionApprovals.PreApprovedPaths("# Task\n" + body + "\nMore text"));
    }

    [Fact]
    public void The_guard_lists_old_and_new_line_of_each_changed_assertion()
    {
        var check = Check(OldText.Replace("Assert.Equal(2, Old.Two())", "Assert.Equal(3, Old.Two())", StringComparison.Ordinal));

        Assert.Equal([new AssertionChange(OldPath, "Assert.Equal(2, Old.Two());", "Assert.Equal(3, Old.Two());") { Test = "public void Two()" }], check.Changes);
    }

    [Fact]
    public void A_removed_assertion_is_paired_only_with_an_added_one_of_the_same_test_method()
    {
        // One loses its assertion; the added one sits in Two, so the removed one has no new line. Two's extra pairs with nothing.
        var check = Check(OldText
            .Replace("        Assert.Equal(1, Old.One());\n", string.Empty, StringComparison.Ordinal)
            .Replace("Assert.Equal(2, Old.Two());", "Assert.Equal(2, Old.Two());\n        Assert.Equal(9, Old.Nine());", StringComparison.Ordinal));

        Assert.Equal([new AssertionChange(OldPath, "Assert.Equal(1, Old.One());", string.Empty) { Test = "public void One()" }], check.Changes);

        // Two removed and one added in the same method: paired in order, the extra one is empty.
        var same = Check(OldText.Replace("Assert.Equal(2, Old.Two());", "Assert.Equal(3, Old.Two());", StringComparison.Ordinal)
            .Replace("Assert.Equal(1, Old.One());", "Assert.True(Old.One() == 1);", StringComparison.Ordinal));
        Assert.Equal([
            new AssertionChange(OldPath, "Assert.Equal(1, Old.One());", "Assert.True(Old.One() == 1);") { Test = "public void One()" },
            new AssertionChange(OldPath, "Assert.Equal(2, Old.Two());", "Assert.Equal(3, Old.Two());") { Test = "public void Two()" }], same.Changes);
    }

    [Fact]
    public void A_changed_assertion_on_a_badly_indented_closing_line_is_still_held()
    {
        // The line starts with } and is indented less than the method, so the method blocks cut it off; the change must still be listed.
        const string before = "public class T\n{\n    [Fact]\n    public void One()\n    {\n        Run(() =>\n        {\n            x();\n}).Should().Be(1);\n}\n";
        var folder = Worktree(null);
        try
        {
            File.WriteAllText(Path.Combine(folder, OldPath), before.Replace("Be(1)", "Be(2)", StringComparison.Ordinal));
            var check = RedTestGuard.CheckExisting(new RedTestSnapshot([new(OldPath, before)]), folder, []);

            Assert.Equal([new AssertionChange(OldPath, "}).Should().Be(1);", "}).Should().Be(2);") { Test = "public void One()" }], check.Changes);

            var weakened = check.Findings.Where(f => f.RuleId == RedTestGuard.ExistingLoosenedRule).ToList();
            Assert.NotEmpty(weakened);
            var open = RedTestGuard.ApplyApprovals(weakened, check, "001", null, NewStore(), otherwisePassed: true);

            Assert.Equal(check.Changes, open);
            Assert.NotEmpty(weakened);
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }

    [Fact]
    public async Task The_green_step_rejects_an_unreported_edit_to_an_existing_test()
    {
        var result = await RunFixAsync(worktree =>
        {
            AddCalc(worktree);
            var path = Path.Combine(worktree, OldPath);
            File.WriteAllText(path, "using System;\n" + File.ReadAllText(path));
        });

        Assert.Equal(ImplementOutcome.Rejected, result.Outcome);
        Assert.Contains(result.Decision!.Findings, f => f.RuleId == RedTestGuard.ExistingUnreportedRule && f.Message.Contains(OldPath, StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_green_step_accepts_a_new_test_file_next_to_untouched_existing_tests()
    {
        var result = await RunFixAsync(worktree =>
        {
            AddCalc(worktree);
            File.WriteAllText(Path.Combine(worktree, "tests", "ExtraTests.cs"), OldText.Replace("OldTests", "ExtraTests", StringComparison.Ordinal));
        });

        Assert.Equal(ImplementOutcome.Published, result.Outcome);
    }

    [Fact]
    public void The_fix_prompt_carries_the_fix_step_rules()
    {
        var item = new WorkItem("1", "Add", "Body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear.", ["Add returns 5"], RiskLevel.Low);

        var prompt = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig(), redTests: [RedPath]);

        foreach (var phrase in new[]
        {
            "Read the decision records for the area before coding",
            "Build only what the task asks: no flags, fallbacks, migrations or retries added for safety",
            "Do not edit, skip or delete any existing test",
            "do not change an assert",
            "Do not replace the task's check with an easier one",
            "Do not contradict a decision record",
            "stop and name the record in `doubts`",
            "Stored data, existing public contracts, secrets or configuration, paid resources and old integrations",
        })
        {
            Assert.Contains(phrase, prompt, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_fix_prompt_says_a_rewritten_red_assertion_is_a_change_and_what_to_do_instead()
    {
        var item = new WorkItem("1", "Add", "Body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear.", ["Add returns 5"], RiskLevel.Low);

        var prompt = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig(), redTests: [RedPath]);

        Assert.Contains("Do not change a red test file", prompt, StringComparison.Ordinal);
        Assert.Contains("a rewritten assertion", prompt, StringComparison.Ordinal);
        Assert.Contains("If a test cannot pass without a change to it, stop", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void The_fix_prompt_carries_the_rules_without_red_tests()
    {
        var item = new WorkItem("1", "Add", "Body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear.", ["Add returns 5"], RiskLevel.Low);

        var prompt = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig(), fixStep: true);

        Assert.Contains("## Fix step rules", prompt, StringComparison.Ordinal);
        Assert.Contains("Do not replace the task's check with an easier one", prompt, StringComparison.Ordinal);
        Assert.Contains("stop and name the record in `doubts`", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("Red tests are fixed", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void A_prompt_without_red_tests_has_no_fix_step_rules()
    {
        var item = new WorkItem("1", "Add", "Body", []);
        var triage = new TriageResult(TriageLabel.AgentReady, "Clear.", ["Add returns 5"], RiskLevel.Low);

        var prompt = PromptLibrary.ImplementerPrompt(item, triage, ["src/**"], new CommandsConfig());

        Assert.DoesNotContain("Fix step rules", prompt, StringComparison.Ordinal);
    }
}
