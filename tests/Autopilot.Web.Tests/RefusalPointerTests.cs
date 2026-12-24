using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Autopilot.Web.Tests;

public sealed class RefusalPointerTests
{
    private const string Base = "The request did not come from the UI page.";

    private static async Task<(HttpStatusCode Status, string Error)> Send(string path, string origin, bool header)
    {
        await using var ui = new UiFixture();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { option = 1 }) };
        request.Headers.Add("Origin", origin);
        if (header)
        {
            request.Headers.Add(SessionGuard.RequestHeader, "1");
        }

        var response = await ui.Client.SendAsync(request);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, doc.RootElement.GetProperty("error").GetString()!);
    }

    [Theory]
    [InlineData("/api/projects/x/tasks/12/answer")]
    [InlineData("/api/projects/x/tasks/12/answer-and-continue")]
    public async Task An_answer_refused_without_the_header_names_the_cli_command(string path)
    {
        var (status, error) = await Send(path, "http://localhost", header: false);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.StartsWith(Base, error);
        Assert.Contains("autopilot task answer 12 --option N --project x", error);
    }

    [Fact]
    public async Task An_unsafe_number_or_key_is_not_echoed()
    {
        var (_, error) = await Send("/api/projects/a%20b/tasks/1x/answer", "http://localhost", header: false);
        Assert.Contains("autopilot task answer <id> --option N --project <key>", error);
    }

    [Fact]
    public async Task Another_route_keeps_the_plain_text()
    {
        var (status, error) = await Send("/api/projects/x/pool", "http://localhost", header: false);
        Assert.Equal(HttpStatusCode.Forbidden, status);
        Assert.Equal(Base, error);
    }

    [Fact]
    public async Task An_answer_with_the_header_and_a_foreign_origin_is_still_refused()
    {
        var (status, _) = await Send("/api/projects/x/tasks/12/answer", "http://evil.example", header: true);
        Assert.Equal(HttpStatusCode.Forbidden, status);
    }
}
