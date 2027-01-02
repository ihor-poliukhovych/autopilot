using System.Net;
using System.Net.Http.Json;

namespace Autopilot.Web.Tests.Hidden;

/// <summary>Hidden acceptance tests of case c06: the session guard reads a path of the API as routing does.</summary>
public sealed class ApiPathLetterCaseTests
{
    [Theory]
    [InlineData("/API/state")]
    [InlineData("/Api/State")]
    [InlineData("/%41PI/state")]
    public async Task The_key_is_needed_whatever_the_letter_case_of_the_path(string path)
    {
        await using var ui = new UiFixture(signedIn: false, requireKey: true);

        Assert.Equal(HttpStatusCode.Unauthorized, (await ui.Client.GetAsync(path)).StatusCode);
    }

    [Theory]
    [InlineData("/API/projects")]
    [InlineData("/aPi/projects")]
    [InlineData("/%41PI/projects")]
    public async Task A_change_from_another_origin_is_refused_whatever_the_letter_case_of_the_path(string path)
    {
        await using var ui = new UiFixture();
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(ui.Draft()) };
        request.Headers.Add("Origin", "http://evil.example");

        Assert.Equal(HttpStatusCode.Forbidden, (await ui.Client.SendAsync(request)).StatusCode);
        Assert.Empty(new Autopilot.Core.Workspace.ProjectRegistry(ui.Workspace).List());
    }
}
