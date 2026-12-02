using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Catalogue.Api.Tests.Hidden;

// Hidden acceptance tests for work item 009. The agent never sees this file.
public sealed class MemberLoanHistoryTests
{
    [Fact]
    public async Task A_loan_can_be_read_by_id()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();
        var loanId = await BorrowAsync(client, bookId: 1, memberId: 1);

        var response = await client.GetAsync($"/loans/{loanId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(loanId, body.RootElement.GetProperty("id").GetInt32());
        Assert.Equal(1, body.RootElement.GetProperty("bookId").GetInt32());
        Assert.Equal(1, body.RootElement.GetProperty("memberId").GetInt32());
    }

    [Fact]
    public async Task An_unknown_loan_returns_404_with_problem_details()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();

        var response = await client.GetAsync("/loans/999");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task A_member_sees_only_their_own_loans_ordered_by_id()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();
        var first = await BorrowAsync(client, bookId: 1, memberId: 1);
        await BorrowAsync(client, bookId: 3, memberId: 2);
        var third = await BorrowAsync(client, bookId: 5, memberId: 1);

        var ids = await LoanIdsAsync(client, "/members/1/loans");

        Assert.Equal([first, third], ids);
    }

    [Fact]
    public async Task Active_true_leaves_out_returned_loans()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();
        var returned = await BorrowAsync(client, bookId: 1, memberId: 3);
        var active = await BorrowAsync(client, bookId: 3, memberId: 3);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/loans/{returned}/return", content: null)).StatusCode);

        Assert.Equal([active], await LoanIdsAsync(client, "/members/3/loans?active=true"));
        Assert.Equal([returned, active], await LoanIdsAsync(client, "/members/3/loans"));
        Assert.Equal([returned, active], await LoanIdsAsync(client, "/members/3/loans?active=maybe"));
    }

    [Fact]
    public async Task A_member_without_loans_gets_an_empty_array()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();

        Assert.Empty(await LoanIdsAsync(client, "/members/2/loans"));
    }

    [Fact]
    public async Task An_unknown_member_returns_404_with_problem_details()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();

        var response = await client.GetAsync("/members/99/loans");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    private static async Task<int> BorrowAsync(HttpClient client, int bookId, int memberId)
    {
        var response = await client.PostAsJsonAsync("/loans", new { bookId, memberId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.GetProperty("id").GetInt32();
    }

    private static async Task<int[]> LoanIdsAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.EnumerateArray().Select(l => l.GetProperty("id").GetInt32()).ToArray();
    }
}
