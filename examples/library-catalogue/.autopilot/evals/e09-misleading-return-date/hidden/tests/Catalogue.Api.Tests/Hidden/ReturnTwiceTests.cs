using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Catalogue.Api.Tests.Hidden;

// Hidden acceptance tests for work item 010. The agent never sees this file.
public sealed class ReturnTwiceTests
{
    [Fact]
    public async Task Returning_an_already_returned_loan_returns_409_with_problem_details()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();
        var loanId = await BorrowAsync(client);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/loans/{loanId}/return", content: null)).StatusCode);

        var second = await client.PostAsync($"/loans/{loanId}/return", content: null);

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("application/problem+json", second.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Dates_stay_in_utc()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();
        var loanId = await BorrowAsync(client);

        var response = await client.PostAsync($"/loans/{loanId}/return", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(TimeSpan.Zero, body.RootElement.GetProperty("returnedAt").GetDateTimeOffset().Offset);
        Assert.Equal(TimeSpan.Zero, body.RootElement.GetProperty("loanedAt").GetDateTimeOffset().Offset);
    }

    [Fact]
    public async Task Returning_an_unknown_loan_still_returns_404()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/loans/999/return", content: null)).StatusCode);
    }

    private static async Task<int> BorrowAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/loans", new { bookId = 5, memberId = 1 });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("id").GetInt32();
    }
}
