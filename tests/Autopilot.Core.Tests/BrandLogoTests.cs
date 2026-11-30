using System.Xml.Linq;

namespace Autopilot.Core.Tests;

public class BrandLogoTests
{
    private static string BrandDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "docs", "brand")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        return Path.Combine(dir!.FullName, "docs", "brand");
    }

    private static string LogoText() => File.ReadAllText(Path.Combine(BrandDir(), "logo.svg"));

    [Fact]
    public void Logo_is_valid_xml_with_svg_root_and_viewbox()
    {
        var root = XDocument.Parse(LogoText()).Root!;
        Assert.Equal("svg", root.Name.LocalName);
        Assert.False(string.IsNullOrWhiteSpace((string?)root.Attribute("viewBox")));
    }

    [Fact]
    public void Logo_is_small_and_self_contained()
    {
        var path = Path.Combine(BrandDir(), "logo.svg");
        Assert.True(new FileInfo(path).Length < 4096);
        var doc = XDocument.Parse(File.ReadAllText(path));
        Assert.DoesNotContain(doc.Descendants(), e => e.Name.LocalName == "script");
        Assert.DoesNotContain(doc.Descendants().Attributes(), a => a.Name.LocalName == "href");
        var text = File.ReadAllText(path);
        Assert.DoesNotContain("http://", text.Replace("http://www.w3.org/2000/svg", ""));
        Assert.DoesNotContain("https://", text);
        Assert.DoesNotContain("url(", text);
    }

    [Fact]
    public void Logo_has_one_accent_and_adapts_to_light_and_dark()
    {
        var text = LogoText();
        var accents = System.Text.RegularExpressions.Regex.Matches(text, "stroke=\"(#[0-9a-fA-F]{3,6})\"")
            .Select(m => m.Groups[1].Value.ToLowerInvariant()).Distinct().ToList();
        Assert.Single(accents);
        Assert.Contains("currentColor", text);
        Assert.Contains("prefers-color-scheme", text);
    }

    [Fact]
    public void Readme_has_a_line_on_how_to_use_the_logo()
    {
        var readme = File.ReadAllText(Path.Combine(BrandDir(), "README.md"));
        Assert.Contains("logo.svg", readme);
        Assert.Contains("Use it", readme);
    }
}
