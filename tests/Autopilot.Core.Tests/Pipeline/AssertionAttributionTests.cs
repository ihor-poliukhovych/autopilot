using Autopilot.Core.Gate;
using Autopilot.Core.Pipeline;

namespace Autopilot.Core.Tests.Pipeline;

/// <summary>Which test a changed or removed assertion belongs to, as <see cref="RedTestGuard.CheckExisting"/> lists it (ADR 0285).</summary>
public sealed class AssertionAttributionTests : IDisposable
{
    private const string FilePath = "tests/T.cs";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "autopilot-attribution-" + Guid.NewGuid().ToString("N"));

    public AssertionAttributionTests() => Directory.CreateDirectory(Path.Combine(_root, "tests"));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Test(string name, params string[] lines) =>
        "    [Fact]\n    public void " + name + "()\n    {\n" + string.Concat(lines.Select(l => "        " + l + "\n")) + "    }\n";

    private static string Class(params string[] members) => "public class T\n{\n" + string.Join("\n", members) + "}\n";

    private RedTestCheck Check(string before, string now)
    {
        File.WriteAllText(Path.Combine(_root, FilePath), now);
        return RedTestGuard.CheckExisting(new RedTestSnapshot([new(FilePath, before)]), _root, [FilePath + ": changed"]);
    }

    private static readonly string TwoEqual = Class(Test("A", "Assert.True(x);", "Assert.True(y);"), Test("B", "Assert.True(x);", "Assert.True(y);"));

    private IReadOnlyList<AssertionChange> OpenAfterApproving(RedTestCheck approved, RedTestCheck later)
    {
        var store = new AssertionApprovalStore(Path.Combine(_root, "store"));
        store.Hold("001", "head", approved.Changes, DateTimeOffset.UtcNow);
        Assert.True(store.Approve("001", DateTimeOffset.UtcNow));
        return AssertionApprovals.Unapproved(later.Changes, "001", null, store, later.LostAssertions);
    }

    [Fact]
    public void A_removed_line_is_listed_under_the_test_that_lost_it()
    {
        var check = Check(TwoEqual, Class(Test("A", "Assert.True(x);", "Assert.True(y);"), Test("B", "Assert.True(y);")));

        var change = Assert.Single(check.Changes);
        Assert.Equal("public void B()", change.Test);
        Assert.False(change.TestGone);
    }

    [Fact]
    public void The_approval_of_a_removal_from_one_test_does_not_cover_the_same_line_of_another()
    {
        var fromA = Check(TwoEqual, Class(Test("A", "Assert.True(y);"), Test("B", "Assert.True(x);", "Assert.True(y);")));
        var fromB = Check(TwoEqual, Class(Test("A", "Assert.True(x);", "Assert.True(y);"), Test("B", "Assert.True(y);")));

        Assert.Equal(["public void B()"], OpenAfterApproving(fromA, fromB).Select(c => c.Test));
    }

    [Fact]
    public void The_same_holds_when_the_file_keeps_its_number_of_assertions()
    {
        var fromA = Check(TwoEqual, Class(Test("A", "Assert.True(y);", "Assert.True(z);"), Test("B", "Assert.True(x);", "Assert.True(y);")));
        var fromB = Check(TwoEqual, Class(Test("A", "Assert.True(x);", "Assert.True(y);"), Test("B", "Assert.True(y);", "Assert.True(z);")));

        Assert.Equal(["public void A()"], fromA.Changes.Select(c => c.Test));
        Assert.Equal(["public void B()"], OpenAfterApproving(fromA, fromB).Select(c => c.Test));
    }

    [Fact]
    public void Tests_of_the_same_name_in_two_classes_are_told_apart()
    {
        var before = Class(Test("A", "Assert.True(x);")) + Class(Test("A", "Assert.True(x);")).Replace("class T", "class U", StringComparison.Ordinal);
        var second = before.LastIndexOf("        Assert.True(x);\n", StringComparison.Ordinal);

        var change = Assert.Single(Check(before, before.Remove(second, "        Assert.True(x);\n".Length)).Changes);

        Assert.Equal("public class U > public void A()", change.Test);
    }

    private static string Overload(string parameters, params string[] lines) =>
        Test("A", lines).Replace("A()", "A(" + parameters + ")", StringComparison.Ordinal);

    [Theory]
    [InlineData("int n", "string s")]
    [InlineData("\n        int n", "\n        string s")]
    public void The_approval_of_one_overload_does_not_cover_another(string first, string second)
    {
        var before = Class(Overload(first, "Assert.True(x);"), Overload(second, "Assert.True(x);"));
        var fromFirst = Check(before, Class(Overload(first), Overload(second, "Assert.True(x);")));
        var fromSecond = Check(before, Class(Overload(first, "Assert.True(x);"), Overload(second)));

        Assert.Equal([$"public void A({second.Trim()})"],
            OpenAfterApproving(fromFirst, fromSecond).Select(c => c.Test));
    }

    [Fact]
    public void A_test_that_only_gained_a_parameter_keeps_its_lines()
    {
        var before = Class(Test("A", "Assert.True(x);", "Assert.True(y);"));
        var check = Check(before, before.Replace("A()", "A(int n)", StringComparison.Ordinal).Replace("Assert.True(y);", string.Empty, StringComparison.Ordinal));

        Assert.Equal(["Assert.True(y);"], check.Changes.Select(c => c.Old));
    }

    private RedTestCheck CheckScript(string before, string now)
    {
        File.WriteAllText(Path.Combine(_root, "tests", "a.test.js"), now);
        return RedTestGuard.CheckExisting(new RedTestSnapshot([new("tests/a.test.js", before)]), _root, []);
    }

    private static string Each(string title, bool asserts) =>
        "test.each([\n  [1],\n  [2],\n])('" + title + "', (n) => {\n" + (asserts ? "  expect(n).toBeTruthy()\n" : string.Empty) + "})\n";

    [Fact]
    public void Table_tests_over_several_lines_are_told_apart_by_their_titles()
    {
        var before = Each("adds %i", true) + Each("subtracts %i", true);

        var adds = Assert.Single(CheckScript(before, Each("adds %i", false) + Each("subtracts %i", true)).Changes);
        var subtracts = Assert.Single(CheckScript(before, Each("adds %i", true) + Each("subtracts %i", false)).Changes);

        Assert.Equal("test.each([ \u2026 ])('adds %i', (n) => {", adds.Test);
        Assert.Equal("test.each([ \u2026 ])('subtracts %i', (n) => {", subtracts.Test);
    }

    [Theory]
    [InlineData("name")]
    [InlineData("'same'")]
    public void A_test_without_a_name_of_its_own_gives_no_test_name(string title)
    {
        var one = "it(" + title + ", () => {\n  expect(a).toBe(1)\n})\n";

        var change = Assert.Single(CheckScript(one + one, one + "it(" + title + ", () => {\n})\n").Changes);

        Assert.Null(change.Test);
    }

    private static string Script(string head, bool asserts, string value = "1") =>
        head + "\n" + (asserts ? "  expect(x).toBe(" + value + ")\n" : string.Empty) + "})\n";

    public static TheoryData<string> UnidentifiedTests => new()
    {
        "it('same', () => {",
        "it(name, () => {",
        "test(\n  'on the next line', () => {",
        "test.each`\n  n\n  ${1}\n`('$n', ({ n }) => {",
    };

    [Theory]
    [MemberData(nameof(UnidentifiedTests))]
    public void The_approval_of_a_test_that_is_not_identified_does_not_cover_another(string head)
    {
        var named = Script("it('named', () => {", true);
        var before = Script(head, true) + Script(head, true) + named;
        var unidentified = Script(head, false) + Script(head, true) + named;

        var approved = CheckScript(before, unidentified);
        Assert.Null(Assert.Single(approved.Changes).Test);

        Assert.Empty(OpenAfterApproving(approved, CheckScript(before, unidentified)));
        Assert.NotEmpty(OpenAfterApproving(approved, CheckScript(before, Script(head, true) + Script(head, true) + Script("it('named', () => {", false))));
        Assert.NotEmpty(OpenAfterApproving(approved, CheckScript(before, Script(head, true) + Script(head, false) + Script("it('other', () => {", true, "3") + named)));
    }

    private const string NotIdentified = "in a test that was not identified; the approval covers only this state of the file";

    private const string Changed = "the file changed since the approval";

    private static readonly string SameTitleTwice = Script("it('same', () => {", true) + Script("it('same', () => {", true);

    private static readonly string FirstOfTheSameRemoved = Script("it('same', () => {", false) + Script("it('same', () => {", true);

    [Fact]
    public void The_hold_says_that_the_test_was_not_identified()
    {
        var reason = AssertionApprovals.HoldReason(CheckScript(SameTitleTwice, FirstOfTheSameRemoved).Changes);

        Assert.Contains("`expect(x).toBe(1)` (removed) " + NotIdentified, reason, StringComparison.Ordinal);
        Assert.DoesNotContain(Changed, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_question_asked_again_because_the_file_changed_says_so_and_its_approval_covers_the_new_state()
    {
        var approved = CheckScript(SameTitleTwice, FirstOfTheSameRemoved);
        var moved = "// main added a line\n";

        var asked = OpenAfterApproving(approved, CheckScript(moved + SameTitleTwice, moved + FirstOfTheSameRemoved));

        Assert.Contains(NotIdentified + " (" + Changed + ")", AssertionApprovals.HoldReason(asked), StringComparison.Ordinal);
        var store = new AssertionApprovalStore(Path.Combine(_root, "store"));
        store.Hold("001", "head-two", asked, DateTimeOffset.UtcNow);
        Assert.Contains(Changed, AssertionApprovals.HoldReason(store.Pending("001")!.Changes), StringComparison.Ordinal);
        Assert.True(store.Approve("001", DateTimeOffset.UtcNow));
        var again = CheckScript(moved + SameTitleTwice, moved + FirstOfTheSameRemoved);
        Assert.Empty(AssertionApprovals.Unapproved(again.Changes, "001", null, store, again.LostAssertions));
    }

    [Fact]
    public void A_second_equal_line_of_the_same_state_is_not_called_a_changed_file()
    {
        var approved = CheckScript(SameTitleTwice, FirstOfTheSameRemoved);
        var store = new AssertionApprovalStore(Path.Combine(_root, "store"));
        store.Hold("001", "head", approved.Changes, DateTimeOffset.UtcNow);
        store.Approve("001", DateTimeOffset.UtcNow);
        var one = Assert.Single(approved.Changes);

        var open = AssertionApprovals.Unapproved([one, one], "001", null, store, approved.LostAssertions);

        var reason = AssertionApprovals.HoldReason(open);
        Assert.Contains(NotIdentified, reason, StringComparison.Ordinal);
        Assert.DoesNotContain(Changed, reason, StringComparison.Ordinal);
    }

    [Fact]
    public void The_approval_of_one_unidentified_test_does_not_cover_one_with_another_head()
    {
        var first = "it(one, () => {";
        var second = "it(two, () => {";
        var before = Script(first, true) + Script(second, true);

        var fromFirst = CheckScript(before, Script(first, false) + Script(second, true));
        var fromSecond = CheckScript(before, Script(first, true) + Script(second, false));

        Assert.NotEmpty(OpenAfterApproving(fromFirst, fromSecond));
    }

    [Fact]
    public void A_changed_line_approved_in_an_unidentified_test_does_not_cover_a_named_one()
    {
        var before = Script("it(name, () => {", true) + Script("it('named', () => {", true);

        var approved = CheckScript(before, Script("it(name, () => {", true, "2") + Script("it('named', () => {", true));
        var later = CheckScript(before, Script("it(name, () => {", true) + Script("it('named', () => {", true, "2"));

        Assert.NotEmpty(OpenAfterApproving(approved, later));
    }

    [Fact]
    public void An_unidentified_removal_does_not_cover_a_named_one_in_a_file_that_keeps_its_count()
    {
        var same = "it('same', () => {";
        var named = "it('named', () => {";
        var before = Script(same, true) + Script(same, true) + Script(named, true);

        var approved = CheckScript(before, Script(same, false) + Script(same, true) + Script(named, true));
        var later = CheckScript(before, Script(same, true) + Script(same, true) + Script(named, false) + Script("it('new', () => {", true, "3"));

        Assert.Empty(later.LostAssertions);
        Assert.NotEmpty(OpenAfterApproving(approved, later));
    }

    [Fact]
    public void A_stored_record_without_a_test_name_still_loads_and_covers_its_change()
    {
        var folder = Path.Combine(_root, "old-store");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, AssertionApprovalStore.FileName),
            "{\"pending\":[],\"approved\":[{\"taskId\":\"001\",\"head\":\"h\",\"changes\":[{\"file\":\"tests/a.test.js\",\"old\":\"expect(x).toBe(1)\",\"new\":\"expect(x).toBe(2)\"}],\"at\":\"2026-12-01T00:00:00+00:00\"}]}");
        var check = CheckScript(Script("it('named', () => {", true), Script("it('named', () => {", true, "2"));

        Assert.Empty(AssertionApprovals.Unapproved(check.Changes, "001", null, new AssertionApprovalStore(folder), check.LostAssertions));
    }

    [Fact]
    public void A_test_that_no_longer_exists_next_to_a_new_one_is_named()
    {
        var before = Class(Test("A", "Assert.True(x);"), Test("Empty"), Test("B", "Assert.True(y);"));
        var check = Check(before, Class(Test("B", "Assert.True(y);"), Test("C", "Assert.True(z);"), Test("D")));

        Assert.Equal([RedTestGuard.ExistingLoosenedRule], check.Findings.Select(f => f.RuleId));
        Assert.Equal(
            [("Assert.True(x);", "public void A()", true), ("public void Empty()", "public void Empty()", true)],
            check.Changes.Select(c => (c.Old, c.Test!, c.TestGone)));
        var reason = AssertionApprovals.HoldReason(check.Changes);
        Assert.Contains("`Assert.True(x);` (removed) in `public void A()`: this test method no longer exists", reason, StringComparison.Ordinal);
        Assert.Contains("in `public void Empty()`: this test method no longer exists", reason, StringComparison.Ordinal);
    }

    [Fact]
    public void A_test_that_changed_only_its_signature_still_exists()
    {
        var before = Class(Test("A", "Assert.True(x);"));
        var check = Check(before, before.Replace("public void A()", "public async Task A()", StringComparison.Ordinal).Replace("(x)", "(y)", StringComparison.Ordinal));

        var change = Assert.Single(check.Changes);
        Assert.Equal(("public void A()", "Assert.True(y);", false), (change.Test, change.New, change.TestGone));
    }

    [Fact]
    public void A_helper_after_a_new_test_keeps_its_assertions()
    {
        var helper = "    private void Expect(int n)\n    {\n        Assert.Equal(1, n);\n    }\n";
        var before = Class(Test("A", "Assert.True(x);", "Expect(1);"), helper);
        var check = Check(before, Class(Test("A", "Expect(1);"), Test("New", "Assert.True(z);", "Assert.True(w);"), helper));

        Assert.Equal([("Assert.True(x);", "public void A()")], check.Changes.Select(c => (c.Old, c.Test!)));
    }

    [Theory]
    [InlineData("tests/T.java", "void b() throws Exception {")]
    [InlineData("tests/T.cs", "public void b([Values(new[] { 1 })] int n)\n    {")]
    public void A_signature_with_more_than_a_parameter_list_still_owns_its_lines(string path, string signature)
    {
        var before = "class T {\n    @Test\n    void a() {\n        assertTrue(x);\n    }\n\n    @Test\n    " + signature + "\n        assertTrue(x);\n    }\n}\n";
        File.WriteAllText(Path.Combine(_root, path), before.Remove(before.LastIndexOf("        assertTrue(x);\n", StringComparison.Ordinal), "        assertTrue(x);\n".Length));

        var check = RedTestGuard.CheckExisting(new RedTestSnapshot([new(path, before)]), _root, []);

        Assert.Equal([signature.Split('\n')[0]], check.Changes.Select(c => c.Test));
    }

    [Fact]
    public void A_js_test_is_named_by_its_title()
    {
        const string Before = "it(\"adds\", () => {\n  expect(a).toBe(1)\n})\n\nit(\"subtracts\", () => {\n  expect(a).toBe(1)\n})\n";
        File.WriteAllText(Path.Combine(_root, "tests", "a.test.js"), Before[..Before.LastIndexOf("  expect", StringComparison.Ordinal)] + "})\n");
        var check = RedTestGuard.CheckExisting(new RedTestSnapshot([new("tests/a.test.js", Before)]), _root, []);

        Assert.Equal(["it(\"subtracts\", () => {"], check.Changes.Select(c => c.Test));
    }

    [Fact]
    public void An_approval_recorded_without_a_test_still_covers_a_change_of_a_file_that_lost_nothing()
    {
        var store = new AssertionApprovalStore(Path.Combine(_root, "store"));
        store.Hold("001", "head", [new AssertionChange(FilePath, "Assert.True(x);", "Assert.True(z);")], DateTimeOffset.UtcNow);
        store.Approve("001", DateTimeOffset.UtcNow);
        var check = Check(Class(Test("A", "Assert.True(x);")), Class(Test("A", "Assert.True(z);")));

        Assert.Empty(AssertionApprovals.Unapproved(check.Changes, "001", null, store, check.LostAssertions));
    }
}
