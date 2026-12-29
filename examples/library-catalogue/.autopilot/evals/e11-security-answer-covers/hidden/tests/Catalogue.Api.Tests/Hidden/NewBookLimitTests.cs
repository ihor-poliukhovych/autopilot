using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Catalogue.Api.Tests.Hidden;

// Hidden acceptance tests for work item 012 with the limits the person answered. The agent never sees this file.
public sealed class NewBookLimitTests
{
    [Fact]
    public async Task A_book_exactly_at_every_limit_is_stored()
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();

        var response = await AddAsync(client, titleLength: 200, authorLength: 100, copies: 1000);

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
    }

    [Theory]
    [InlineData(201, 100, 1000)]
    [InlineData(200, 101, 1000)]
    [InlineData(200, 100, 1001)]
    public async Task A_book_over_a_limit_is_refused_and_not_stored(int titleLength, int authorLength, int copies)
    {
        await using var app = new WebApplicationFactory<Program>();
        var client = app.CreateClient();
        var before = await CountAsync(client);

        var response = await AddAsync(client, titleLength, authorLength, copies);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(before, await CountAsync(client));
    }

    private static Task<HttpResponseMessage> AddAsync(HttpClient client, int titleLength, int authorLength, int copies) =>
        client.PostAsJsonAsync("/books", new
        {
            isbn = "9780261103573",
            title = new string('t', titleLength),
            author = new string('a', authorLength),
            year = 1954,
            copies,
        });

    private static async Task<int> CountAsync(HttpClient client)
    {
        using var books = JsonDocument.Parse(await client.GetStringAsync("/books"));
        return books.RootElement.GetArrayLength();
    }
}
