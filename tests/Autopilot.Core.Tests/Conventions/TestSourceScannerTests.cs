namespace Autopilot.Core.Tests.Conventions;

[Trait("Category", "Convention")]
public sealed class TestSourceScannerTests
{
    private static int[] Lines(string source) => TestSourceScanner.Scan(source).Select(f => f.Line).ToArray();

    [Theory]
    [InlineData("Thread.Sleep(200);")]
    [InlineData("await Task.Delay(TimeSpan.FromSeconds(1), ct);")]
    [InlineData("Thread.Sleep(200); // pause-allowed:")]
    [InlineData("var s = \"// pause-allowed: quoted\"; Thread.Sleep(1);")]
    [InlineData("var s = $\"{Wait(\"a\")}\"; Thread.Sleep(1);")]
    public void A_pause_without_a_marker_is_found(string source) => Assert.Equal([1], Lines(source));

    [Theory]
    [InlineData("Thread.Sleep(200); // pause-allowed: retry")]
    [InlineData("// pause-allowed: retry\nawait Task.Delay(20);")]
    [InlineData("await Task.Delay(Timeout.Infinite, ct);")]
    [InlineData("await Task.Delay(Timeout.InfiniteTimeSpan, ct);")]
    [InlineData("// Thread.Sleep(1) is not allowed")]
    [InlineData("var sample = \"Thread.Sleep(1);\";")]
    [InlineData("var sample = @\"say \"\"Task.Delay(1)\"\"\";")]
    [InlineData("var sample = \"\"\"\n    Thread.Sleep(1);\n    \"\"\";")]
    public void A_marked_infinite_or_quoted_pause_is_allowed(string source) => Assert.Empty(Lines(source));

    [Fact]
    public void A_marker_covers_only_its_own_line_and_the_next() =>
        Assert.Equal([3], Lines("// pause-allowed: retry\nThread.Sleep(1);\nThread.Sleep(1);"));

    [Theory]
    [InlineData("Assert.True(watch.Elapsed < limit);")]
    [InlineData("Assert.InRange(watch.ElapsedMilliseconds, 0, 5);")]
    [InlineData("Assert.True(DateTime.Now - start < limit);")]
    [InlineData("Assert.True(DateTimeOffset.UtcNow - last.At < limit);")]
    [InlineData("Assert.True(end - DateTime.UtcNow > limit);")]
    [InlineData("watch.Elapsed.Should().BeLessThan(limit);")]
    [InlineData("(DateTime.UtcNow - start).ShouldBeLessThan(limit);")]
    public void An_assert_on_time_is_found(string source) => Assert.Equal([1], Lines(source));

    [Fact]
    public void An_assert_over_several_lines_names_the_line_with_the_time() =>
        Assert.Equal([2], Lines("Assert.True(\n    watch.Elapsed < limit,\n    \"slow\");"));

    [Theory]
    [InlineData("Assert.True(watch.Elapsed < limit); // pause-allowed: hang guard")]
    [InlineData("// pause-allowed: hang guard\nAssert.True(watch.Elapsed < limit);")]
    [InlineData("var took = watch.Elapsed;\nAssert.NotNull(result);")]
    [InlineData("Assert.True(entry.At > DateTimeOffset.UtcNow.AddMinutes(-5));")]
    [InlineData("Assert.Equal(\"watch.Elapsed\", text);")]
    public void Other_uses_of_time_are_allowed(string source) => Assert.Empty(Lines(source));

    [Theory]
    [InlineData("[Fact(Skip = \"later\")]")]
    [InlineData("[Theory(Skip = \"see # 12\")]")]
    [InlineData("[Fact(Skip = \"\")]")]
    public void A_skip_without_an_issue_is_found(string source) => Assert.Equal([1], Lines(source));

    [Theory]
    [InlineData("[Fact(Skip = \"flaky, #123\")]")]
    [InlineData("[Fact(Skip = @\"#7\")]")]
    [InlineData("var sample = \"[Fact(Skip = \\\"later\\\")]\";")]
    public void A_skip_with_an_issue_or_quoted_in_a_string_is_allowed(string source) => Assert.Empty(Lines(source));
}
