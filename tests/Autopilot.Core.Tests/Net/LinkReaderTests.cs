using System.Net;
using System.Text;
using Autopilot.Core.Net;
using Ws = Autopilot.Core.Workspace.Workspace;

namespace Autopilot.Core.Tests.Net;

/// <summary>ADR 0275: what Autopilot's own code refuses to open, what it reads, and how the trusted list matches hosts.</summary>
public sealed class LinkReaderTests
{
    private static readonly IPAddress PublicAddress = IPAddress.Parse("93.184.216.34");

    private sealed class Stub(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    private static HttpResponseMessage Text(string body, string type = "text/plain", HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, type) };

    private static HttpResponseMessage Redirect(string to) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(to, UriKind.RelativeOrAbsolute) } };

    private static LinkReader Reader(Stub stub, IPAddress? address = null, int maxBytes = 1000) =>
        new(stub, (_, _) => Task.FromResult(new[] { address ?? PublicAddress }), maxBytes, TimeSpan.FromSeconds(5));

    private static Task<LinkRead> ReadAsync(LinkReader reader, string url, params string[] trusted) =>
        reader.ReadAsync(new Uri(url), host => trusted.Contains(host, StringComparer.Ordinal), CancellationToken.None);

    [Fact]
    public void Links_are_found_once_in_order_without_trailing_punctuation()
    {
        var links = LinkReader.Extract("See (https://a.example/x). Then http://b.example/y, and https://a.example/x again; ftp://c.example/z");

        Assert.Equal(["https://a.example/x", "http://b.example/y"], links.Select(l => l.AbsoluteUri));
        Assert.Empty(LinkReader.Extract("no links here"));
    }

    [Fact]
    public async Task A_trusted_page_is_read_as_text_without_scripts_and_tags()
    {
        var stub = new Stub(_ => Text("<html><script>x()</script><body><h1>Title</h1><p>Body &amp; more</p></body></html>", "text/html"));

        var read = await ReadAsync(Reader(stub), "https://example.com/p", "example.com");

        Assert.Equal("Title Body & more", read.Content);
    }

    [Theory]
    [InlineData("http://example.com/p", "only https")]
    [InlineData("https://user:secret@example.com/p", "credentials")]
    public async Task A_non_https_address_or_one_with_credentials_is_refused_before_any_request(string url, string reason)
    {
        var stub = new Stub(_ => Text("x"));

        var read = await ReadAsync(Reader(stub), url, "example.com");

        Assert.Contains(reason, read.Problem, StringComparison.Ordinal);
        Assert.Equal(0, stub.Calls);
    }

    [Theory]
    [InlineData("127.0.0.1")]
    [InlineData("10.1.2.3")]
    [InlineData("192.168.0.9")]
    [InlineData("172.20.0.1")]
    [InlineData("169.254.169.254")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("fd00::1")]
    public async Task A_host_that_resolves_to_a_private_loopback_or_link_local_address_is_refused(string address)
    {
        var stub = new Stub(_ => Text("x"));

        var read = await ReadAsync(Reader(stub, IPAddress.Parse(address)), "https://example.com/p", "example.com");

        Assert.Contains("private, loopback or link-local", read.Problem, StringComparison.Ordinal);
        Assert.Equal(0, stub.Calls);
    }

    [Fact]
    public async Task A_redirect_to_a_host_that_is_not_trusted_is_not_followed_and_one_to_a_trusted_host_is()
    {
        var stub = new Stub(request => request.RequestUri!.Host switch
        {
            "example.com" => Redirect(request.RequestUri.AbsolutePath == "/off" ? "https://other.example/p" : "https://cdn.example.com/p"),
            "cdn.example.com" => Text("moved here"),
            _ => throw new InvalidOperationException("an untrusted host was asked"),
        });

        var off = await ReadAsync(Reader(stub), "https://example.com/off", "example.com");
        var calls = stub.Calls;
        var on = await ReadAsync(Reader(stub), "https://example.com/on", "example.com", "cdn.example.com");

        Assert.Contains("other.example, which is not a trusted site", off.Problem, StringComparison.Ordinal);
        Assert.Equal(1, calls);
        Assert.Equal("moved here", on.Content);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "sign-in")]
    [InlineData(HttpStatusCode.NotFound, "not found")]
    [InlineData(HttpStatusCode.InternalServerError, "status 500")]
    public async Task A_page_that_needs_sign_in_is_missing_or_fails_is_reported_not_read(HttpStatusCode status, string reason)
    {
        var read = await ReadAsync(Reader(new Stub(_ => Text("no", status: status))), "https://example.com/p", "example.com");

        Assert.False(read.Read);
        Assert.Contains(reason, read.Problem, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_page_over_the_size_limit_and_a_slow_page_are_reported()
    {
        var large = await ReadAsync(Reader(new Stub(_ => Text(new string('a', 2000))), maxBytes: 1000), "https://example.com/p", "example.com");
        var slow = new LinkReader(new SlowHandler(), (_, _) => Task.FromResult(new[] { PublicAddress }), 1000, TimeSpan.FromMilliseconds(50));
        var timedOut = await ReadAsync(slow, "https://example.com/p", "example.com");

        Assert.Contains("too large", large.Problem, StringComparison.Ordinal);
        Assert.Contains("timeout", timedOut.Problem, StringComparison.Ordinal);
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken); // pause-allowed: a page that never answers, ended by the reader's own timeout
            return Text("late");
        }
    }

    [Fact]
    public void The_trusted_list_matches_the_exact_host_per_project_and_a_removed_site_is_no_longer_trusted()
    {
        var path = Path.Combine(Path.GetTempPath(), "autopilot-tests", Guid.NewGuid().ToString("N")[..12]);
        var workspace = new Ws(path);
        var shop = new TrustedSiteStore(workspace, "shop");

        Assert.True(shop.Add("Example.COM."));
        Assert.False(shop.Add("https://example.com/path"));

        Assert.True(shop.IsTrusted("example.com"));
        Assert.False(shop.IsTrusted("docs.example.com"));
        Assert.False(new TrustedSiteStore(workspace, "other").IsTrusted("example.com"));
        shop.Remove("example.com");
        Assert.False(shop.IsTrusted("example.com"));
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        Directory.Delete(path, recursive: true);
    }
}
