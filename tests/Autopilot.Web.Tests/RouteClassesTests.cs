using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Autopilot.Web.Tests;

/// <summary>Endpoints.cs only lists the route classes; the split lost no route, doubled none and kept every file short.</summary>
public sealed class RouteClassesTests
{
    // One known route of each class: Endpoints (pool) and every *Routes class.
    private static readonly string[] Known =
    [
        "GET /api/projects/{key}/pool/status", "GET /api/state", "POST /api/wizard/analyze", "GET /api/projects/{key}/setup",
        "GET /api/projects/{key}/tasks/{id}/steps", "GET /api/projects/{key}/inbox", "GET /api/projects/{key}/kb/tree",
        "GET /api/projects/{key}/decisions/record", "GET /api/projects/{key}/schedules/{id}",
        "GET /api/projects/{key}/runs/{id:long}", "GET /api/projects/{key}/settings/trusted-sites",
    ];

    [Fact]
    public async Task Every_route_is_mapped_once_and_each_route_class_has_its_known_route()
    {
        await using var ui = new UiFixture();
        await using var app = WebUi.Build(ui.Options, b => b.WebHost.UseTestServer());
        await app.StartAsync();
        var routes = app.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
                .Select(m => $"{m} /{e.RoutePattern.RawText?.TrimStart('/')}"))
            .ToList();

        Assert.Equal(routes.Count, routes.Distinct(StringComparer.Ordinal).Count());
        foreach (var known in Known)
        {
            Assert.Contains(known, routes.Select(r => r.TrimEnd('/')));
        }
    }

    [Fact]
    public void Endpoints_and_each_route_class_have_at_most_400_lines()
    {
        var folder = Path.Combine(RepositoryRoot(), "src", "Autopilot.Web");
        var files = Directory.GetFiles(folder, "*Routes.cs").Append(Path.Combine(folder, "Endpoints.cs")).ToList();

        Assert.True(files.Count >= 11);
        foreach (var file in files)
        {
            Assert.True(File.ReadAllLines(file).Length <= 400, $"{Path.GetFileName(file)} has more than 400 lines.");
        }
    }

    private static string RepositoryRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Autopilot.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
    }
}
