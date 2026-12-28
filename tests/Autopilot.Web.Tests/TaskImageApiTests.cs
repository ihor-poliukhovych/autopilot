using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Autopilot.Core.Config;
using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>Uploading and serving the images of task descriptions, behind the same guard as every other request.</summary>
public sealed class TaskImageApiTests
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3];
    private const string Attachments = "/api/projects/demo/attachments";

    private static HttpRequestMessage Upload(UiFixture ui, byte[] content, string path = Attachments, string type = "image/png")
    {
        var request = ui.Request(HttpMethod.Post, path);
        request.Content = new ByteArrayContent(content);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return request;
    }

    private static async Task<JsonElement> UploadedAsync(UiFixture ui, byte[] content)
    {
        using var response = await ui.Client.SendAsync(Upload(ui, content));
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string StoreFolder(UiFixture ui) => TaskAttachments.For(ui.Workspace, "demo").Folder;

    [Fact]
    public async Task An_uploaded_image_is_stored_with_the_project_and_served_back()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        var stored = await UploadedAsync(ui, Png);

        var name = stored.GetProperty("name").GetString()!;
        Assert.Equal($"attachment:{name}", stored.GetProperty("reference").GetString());
        Assert.Equal($"{Attachments}/{name}", stored.GetProperty("url").GetString());
        Assert.True(File.Exists(Path.Combine(StoreFolder(ui), name)));

        using var served = await ui.Client.GetAsync($"{Attachments}/{name}");
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/png", served.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync());
        Assert.Equal("nosniff", served.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("same-origin", served.Headers.GetValues("Cross-Origin-Resource-Policy").Single());
        Assert.Contains("default-src 'none'; sandbox", served.Headers.GetValues("Content-Security-Policy").Single(), StringComparison.Ordinal);
        Assert.True(served.Headers.CacheControl!.Private);
    }

    [Fact]
    public async Task The_page_policy_still_loads_nothing_from_elsewhere()
    {
        await using var ui = new UiFixture();

        using var page = await ui.Client.GetAsync("/");

        Assert.Equal("default-src 'self'; frame-ancestors 'none'; base-uri 'none'; form-action 'self'", page.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task The_type_comes_from_the_bytes_so_a_script_or_an_svg_is_refused()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        foreach (var text in new[] { "<svg onload=\"alert(1)\"/>", "<script>alert(1)</script>", "" })
        {
            using var response = await ui.Client.SendAsync(Upload(ui, System.Text.Encoding.UTF8.GetBytes(text)));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Contains("PNG, JPEG, GIF or WebP", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.False(Directory.Exists(StoreFolder(ui)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_too_large_image_is_refused_with_or_without_a_length_header(bool withLength)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var content = new byte[TaskAttachments.MaxBytes + 1];
        Png.CopyTo(content, 0);
        var request = Upload(ui, content);
        if (!withLength)
        {
            request.Content = new StreamContent(new UnknownLengthStream(content));
        }

        using var response = await ui.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Contains("larger than 5 MB", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.False(Directory.Exists(StoreFolder(ui)));
    }

    private sealed class UnknownLengthStream(byte[] content) : MemoryStream(content)
    {
        public override bool CanSeek => false;
    }

    [Fact]
    public async Task An_upload_needs_the_page_header_and_a_matching_origin()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();

        using var plain = await ui.Client.PostAsync(Attachments, new ByteArrayContent(Png));
        var foreign = Upload(ui, Png);
        foreign.Headers.Remove("Origin");
        foreign.Headers.Add("Origin", "http://evil.example");
        using var refused = await ui.Client.SendAsync(foreign);

        Assert.Equal(HttpStatusCode.Forbidden, plain.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.False(Directory.Exists(StoreFolder(ui)));
    }

    [Fact]
    public async Task With_a_key_the_image_needs_the_session()
    {
        await using var ui = new UiFixture(requireKey: true);
        await ui.CreateProjectAsync();
        var url = (await UploadedAsync(ui, Png)).GetProperty("url").GetString();
        Assert.Equal(HttpStatusCode.OK, (await ui.Client.GetAsync(url)).StatusCode);

        using var anonymous = ui.Server.CreateClient();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(url)).StatusCode);
    }

    [Theory]
    [InlineData("..%2F..%2F..%2Fautopilot.db")]
    [InlineData("..%5C..%5C..%5Cautopilot.db")]
    [InlineData("0123456789abcdef0123456789abcdef.png")]
    [InlineData("settings.json")]
    public async Task No_name_reaches_another_file(string name)
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await UploadedAsync(ui, Png);

        using var response = await ui.Client.GetAsync($"{Attachments}/{name}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_project_mcp_icon_is_served_only_for_a_listed_server_with_an_existing_file()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var data = ui.Workspace.ProjectFolder("demo");
        Directory.CreateDirectory(Path.Combine(data, "icons"));
        File.WriteAllText(Path.Combine(data, "icons", "logs.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        ConfigLoader.Save(ConfigLoader.Load(ui.RepoFolder, data) with
        {
            Mcp =
            [
                new McpServerAccess { Server = "logs", Icon = "icons/logs.svg" },
                new McpServerAccess { Server = "plain" },
                new McpServerAccess { Server = "gone", Icon = "icons/gone.png" },
            ],
        }, ui.RepoFolder, data);

        using var served = await ui.Client.GetAsync("/api/projects/demo/mcp-icons/logs");
        Assert.Equal(HttpStatusCode.OK, served.StatusCode);
        Assert.Equal("image/svg+xml", served.Content.Headers.ContentType!.MediaType);
        foreach (var name in new[] { "unknown", "plain", "gone", "..%2Fautopilot.json", "icons%2Flogs.svg" })
        {
            using var refused = await ui.Client.GetAsync($"/api/projects/demo/mcp-icons/{name}");
            Assert.Equal(HttpStatusCode.NotFound, refused.StatusCode);
        }
    }

    [Fact]
    public async Task An_unknown_project_and_a_tracker_project_take_no_images()
    {
        await using var ui = new UiFixture();
        using var unknown = await ui.Client.SendAsync(Upload(ui, Png, "/api/projects/nope/attachments"));
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);

        var (status, body) = await ui.PostAsync("/api/projects", ui.Draft("tracked", "azure-devops", new { organizationUrl = "https://dev.azure.com/org", project = "p", repository = "r" }));
        Assert.True(status == HttpStatusCode.Created, body.ToString());
        using var tracker = await ui.Client.SendAsync(Upload(ui, Png, "/api/projects/tracked/attachments"));
        Assert.Equal(HttpStatusCode.Conflict, tracker.StatusCode);
    }

    [Fact]
    public async Task The_description_with_the_reference_is_saved_and_read_back_unchanged()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var reference = (await UploadedAsync(ui, Png)).GetProperty("reference").GetString();
        var text = $"Like this:\n![shot]({reference})";

        await ui.PostAsync("/api/projects/demo/tasks", new { title = "T", body = text });
        var (_, detail) = await ui.GetAsync("/api/projects/demo/tasks/1");

        Assert.Equal(text, detail.GetProperty("task").GetProperty("body").GetString());
    }
}
