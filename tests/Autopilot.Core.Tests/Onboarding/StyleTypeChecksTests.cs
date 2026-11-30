using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class StyleTypeChecksTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "typechecks-" + Guid.NewGuid().ToString("N"));

    public StyleTypeChecksTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private static StyleFact Get(IReadOnlyList<StyleFact> facts, string name) => facts.Single(f => f.Name == name);

    [Fact]
    public void Strict_true()
    {
        File.WriteAllText(Path.Combine(_root, "tsconfig.json"), """{ "compilerOptions": { "strict": true, "noUncheckedIndexedAccess": true } }""");
        var facts = StyleTypeChecks.ReadFacts(_root);
        var strict = Get(facts, "strict");
        Assert.Equal("true", strict.Value);
        Assert.Equal(["tsconfig.json"], strict.ExamplePaths);
        Assert.Equal("true", Get(facts, "noUncheckedIndexedAccess").Value);
        Assert.True(Get(facts, "noImplicitAny").IsUnknown);
        Assert.True(Get(facts, "strictNullChecks").IsUnknown);
    }

    [Fact]
    public void Strict_false()
    {
        File.WriteAllText(Path.Combine(_root, "tsconfig.json"), """{ "compilerOptions": { "strict": false, "noImplicitAny": true, "strictNullChecks": false } }""");
        var facts = StyleTypeChecks.ReadFacts(_root);
        Assert.Equal("false", Get(facts, "strict").Value);
        Assert.Equal("true", Get(facts, "noImplicitAny").Value);
        Assert.Equal("false", Get(facts, "strictNullChecks").Value);
    }

    [Fact]
    public void Tsconfig_with_comments_and_trailing_commas()
    {
        File.WriteAllText(Path.Combine(_root, "tsconfig.json"), """
            // top comment
            {
              /* block */
              "compilerOptions": {
                "strict": true, // inline
                "noImplicitAny": true,
              },
            }
            """);
        var facts = StyleTypeChecks.ReadFacts(_root);
        Assert.Equal("true", Get(facts, "strict").Value);
        Assert.Equal("true", Get(facts, "noImplicitAny").Value);
    }

    [Fact]
    public void No_tsconfig_gives_unknown()
    {
        var facts = StyleTypeChecks.ReadFacts(_root);
        Assert.All(StyleTypeChecks.TsFlags, f => Assert.True(Get(facts, f).IsUnknown));
    }

    [Fact]
    public void Malformed_tsconfig_gives_unknown()
    {
        File.WriteAllText(Path.Combine(_root, "tsconfig.json"), "{ \"compilerOptions\": { strict ");
        var facts = StyleTypeChecks.ReadFacts(_root);
        Assert.All(StyleTypeChecks.TsFlags, f => Assert.True(Get(facts, f).IsUnknown));
    }

    [Fact]
    public void Nullable_enable()
    {
        Directory.CreateDirectory(Path.Combine(_root, "src", "App"));
        var path = Path.Combine(_root, "src", "App", "App.csproj");
        var xml = "<Project><PropertyGroup><Nullable>enable</Nullable></PropertyGroup></Project>";
        File.WriteAllText(path, xml);
        var fact = Get(StyleTypeChecks.ReadFacts(_root), "nullable");
        Assert.Equal("enable", fact.Value);
        Assert.Equal(["src/App/App.csproj"], fact.ExamplePaths);
        Assert.Equal(xml, File.ReadAllText(path));
    }

    [Fact]
    public void Nullable_from_directory_build_props()
    {
        File.WriteAllText(Path.Combine(_root, "Directory.Build.props"), "<Project><PropertyGroup><Nullable>Annotations</Nullable></PropertyGroup></Project>");
        var fact = Get(StyleTypeChecks.ReadFacts(_root), "nullable");
        Assert.Equal("annotations", fact.Value);
        Assert.Equal(["Directory.Build.props"], fact.ExamplePaths);
    }

    [Fact]
    public void Nullable_absent_gives_unknown()
    {
        File.WriteAllText(Path.Combine(_root, "App.csproj"), "<Project><PropertyGroup><LangVersion>latest</LangVersion></PropertyGroup></Project>");
        Assert.True(Get(StyleTypeChecks.ReadFacts(_root), "nullable").IsUnknown);
    }

    [Fact]
    public void Malformed_xml_gives_unknown()
    {
        File.WriteAllText(Path.Combine(_root, "App.csproj"), "<Project><Nullable>enable");
        Assert.True(Get(StyleTypeChecks.ReadFacts(_root), "nullable").IsUnknown);
    }

    [Fact]
    public void No_csproj_gives_unknown()
    {
        var facts = StyleTypeChecks.ReadFacts(_root);
        Assert.Equal(StyleTypeChecks.TsFlags.Count + 1, facts.Count);
        Assert.True(Get(facts, "nullable").IsUnknown);
    }
}
