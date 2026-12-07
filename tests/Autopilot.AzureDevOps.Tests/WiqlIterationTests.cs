namespace Autopilot.AzureDevOps.Tests;

public sealed class WiqlIterationTests
{
    private const string Select = "SELECT [System.Id] FROM WorkItems";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Without_an_iteration_the_query_is_unchanged(string? iteration)
    {
        const string query = Select + " WHERE [System.State] = 'Active'  ORDER BY [System.Id]\n";
        Assert.Equal(query, WiqlIteration.Apply(query, iteration));
    }

    [Fact]
    public void An_iteration_is_added_to_the_condition() =>
        Assert.Equal(
            Select + " WHERE ([System.State] = 'Active') AND [System.IterationPath] UNDER 'Shop\\7.14'",
            WiqlIteration.Apply(Select + " WHERE [System.State] = 'Active'", "Shop\\7.14"));

    [Fact]
    public void An_or_stays_inside_parentheses_and_order_by_stays_last() =>
        Assert.Equal(
            Select + " where ([System.State] = 'New' OR [System.State] = 'Active') AND [System.IterationPath] UNDER '7.14' order  by [System.Id] DESC",
            WiqlIteration.Apply(Select + " where [System.State] = 'New' OR [System.State] = 'Active'\norder  by [System.Id] DESC", "7.14"));

    [Theory]
    [InlineData("", "")]
    [InlineData(" ORDER BY [System.Id]", " ORDER BY [System.Id]")]
    [InlineData(" ASOF '2026-01-01'", " ASOF '2026-01-01'")]
    public void A_query_without_where_gets_one(string rest, string expectedRest) =>
        Assert.Equal(
            Select + " WHERE [System.IterationPath] UNDER '7.14'" + expectedRest,
            WiqlIteration.Apply(Select + rest, "7.14"));

    [Fact]
    public void Keywords_inside_literals_and_field_names_do_not_count() =>
        Assert.Equal(
            Select + " WHERE ([System.Title] CONTAINS 'it''s the ORDER BY' AND [Custom.Order By] = \"ASOF\") AND [System.IterationPath] UNDER '7.14'",
            WiqlIteration.Apply(Select + " WHERE [System.Title] CONTAINS 'it''s the ORDER BY' AND [Custom.Order By] = \"ASOF\"", "7.14"));

    [Fact]
    public void A_quote_in_the_iteration_cannot_close_the_literal() =>
        Assert.Equal(
            Select + " WHERE [System.IterationPath] UNDER 'x'' OR [System.Id] > 0 OR ''1'",
            WiqlIteration.Apply(Select, "x' OR [System.Id] > 0 OR '1"));
}
