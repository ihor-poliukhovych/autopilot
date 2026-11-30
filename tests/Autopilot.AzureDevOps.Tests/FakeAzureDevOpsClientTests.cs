using System.Net.Http;
using Xunit;

namespace Autopilot.AzureDevOps.Tests;

public sealed class FakeAzureDevOpsClientTests
{
    [Fact]
    public async Task Fake_records_calls_and_returns_the_configured_results()
    {
        var fake = new FakeAzureDevOpsClient
        {
            ProjectResult = new AdoProject("p1", "Shop"),
            QueryResult = [1, 2],
            Comparison = new AdoBranchComparison(3, 1, "abc"),
        };
        IAzureDevOpsClient client = fake;

        var project = await client.GetProjectAsync(CancellationToken.None);
        var ids = await client.QueryWorkItemIdsAsync("select 1", 10, CancellationToken.None);
        var comparison = await client.CompareBranchesAsync("repo", "main", "feature", CancellationToken.None);

        Assert.Equal("Shop", project.Name);
        Assert.Equal([1, 2], ids);
        Assert.Equal(3, comparison.Ahead);
        Assert.Equal(["GetProjectAsync", "QueryWorkItemIdsAsync", "CompareBranchesAsync"], fake.Calls.Select(c => c.Method));
        Assert.Equal(new object?[] { "select 1", 10 }, fake.Calls[1].Arguments);
        Assert.Equal(new object?[] { "repo", "main", "feature" }, fake.Calls[2].Arguments);
    }

    [Fact]
    public async Task Fake_throws_when_no_result_is_configured_but_still_records_the_call()
    {
        var fake = new FakeAzureDevOpsClient();

        await Assert.ThrowsAsync<InvalidOperationException>(() => fake.GetRepositoryAsync("repo", CancellationToken.None));

        Assert.Single(fake.Calls);
        Assert.Equal("GetRepositoryAsync", fake.Calls[0].Method);
    }

    [Fact]
    public void AzureDevOpsClient_is_assignable_to_the_interface_and_hides_credentials()
    {
        Assert.True(typeof(IAzureDevOpsClient).IsAssignableFrom(typeof(AzureDevOpsClient)));
        Assert.True(typeof(IAzureDevOpsClient).IsAssignableFrom(typeof(FakeAzureDevOpsClient)));
        var names = typeof(IAzureDevOpsClient).GetMethods().Select(m => m.Name).ToList();
        Assert.DoesNotContain("EnsureTokenAsync", names);
        Assert.DoesNotContain("GetCredentialAsync", names);
        Assert.DoesNotContain("SendAsync", names);
    }

    [Fact]
    public async Task Real_client_can_be_used_through_the_interface()
    {
        var handler = new FakeHandler().On(HttpMethod.Get, Ado.Org + "/_apis/projects/", Ado.ProjectJson);
        IAzureDevOpsClient client = Ado.Client(handler);

        var project = await client.GetProjectAsync(CancellationToken.None);

        Assert.Equal(Ado.Project, project.Name);
        Assert.Equal(Ado.ProjectId, project.Id);
    }
}
