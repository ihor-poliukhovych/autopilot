using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class StyleNamingTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "naming-" + Guid.NewGuid().ToString("N"));

    public StyleNamingTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private void Write(string rel, string text = "")
    {
        var full = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static StyleFact Get(IReadOnlyList<StyleFact> facts, string name) => facts.Single(f => f.Name == name);

    [Fact]
    public void Kebab_case_repo()
    {
        Write("src/user-service.ts", "import { b } from 'b';\nimport { a } from 'a';\nlet someValue = 1;\nlet otherValue = 2;\n");
        Write("src/order-list.ts", "let anotherValue = 1;\n");
        Write("src/api-client.ts");
        Write("src/Odd.ts");
        var facts = StyleNaming.ReadFacts(_root);
        Assert.Equal(4, facts.Count);
        var f = Get(facts, StyleNaming.FileNamingFactName);
        Assert.Equal("kebab-case", f.Value);
        Assert.Equal(0.75, f.Share, 3);
        Assert.Equal(3, f.ExamplePaths.Count);
        Assert.All(f.ExamplePaths, p => Assert.Contains('-', p));
        Assert.Equal("camelCase", Get(facts, StyleNaming.IdentifierCasingFactName).Value);
    }

    [Fact]
    public void Pascal_case_repo()
    {
        Write("Services/UserService.cs");
        Write("Services/OrderList.cs");
        var facts = StyleNaming.ReadFacts(_root);
        var f = Get(facts, StyleNaming.FileNamingFactName);
        Assert.Equal("PascalCase", f.Value);
        Assert.Equal(1, f.Share);
        Assert.Equal("PascalCase", Get(facts, StyleNaming.FolderNamingFactName).Value);
    }

    [Fact]
    public void Mixed_styles_give_dominant_with_share_below_one()
    {
        Write("a_b.py");
        Write("c_d.py");
        Write("EfGh.py");
        var f = Get(StyleNaming.ReadFacts(_root), StyleNaming.FileNamingFactName);
        Assert.Equal("snake_case", f.Value);
        Assert.InRange(f.Share, 0.01, 0.99);
        Assert.True(f.ExamplePaths.Count <= 3);
    }

    [Fact]
    public void Snake_case_identifiers()
    {
        Write("m.py", "def load_data():\n    my_value = 1\n");
        Write("n.py", "def save_data():\n    pass\n");
        Assert.Equal("snake_case", Get(StyleNaming.ReadFacts(_root), StyleNaming.IdentifierCasingFactName).Value);
    }

    [Fact]
    public void Imports_sorted_grouped_unsorted()
    {
        Write("sorted.ts", "import a from 'a';\nimport b from 'b';\n");
        Assert.Equal("sorted", Get(StyleNaming.ReadFacts(_root), StyleNaming.ImportOrderingFactName).Value);
        File.Delete(Path.Combine(_root, "sorted.ts"));

        Write("grouped.cs", "using System.Text;\nusing System.Xml;\n\nusing Acme.Core;\nusing Acme.Util;\n");
        Assert.Equal("grouped", Get(StyleNaming.ReadFacts(_root), StyleNaming.ImportOrderingFactName).Value);
        File.Delete(Path.Combine(_root, "grouped.cs"));

        Write("grouped2.cs", "using System.Xml;\nusing System.Text;\n");
        Assert.Equal("unsorted", Get(StyleNaming.ReadFacts(_root), StyleNaming.ImportOrderingFactName).Value);
        File.Delete(Path.Combine(_root, "grouped2.cs"));

        Write("g.cs", "using Zed.A;\nusing Zed.B;\n\nusing Acme.A;\nusing Acme.B;\n");
        Assert.Equal("grouped", Get(StyleNaming.ReadFacts(_root), StyleNaming.ImportOrderingFactName).Value);
    }

    [Fact]
    public void Empty_repo_gives_unknown_facts()
    {
        var facts = StyleNaming.ReadFacts(_root);
        Assert.Equal(4, facts.Count);
        Assert.All(facts, f => Assert.True(f.IsUnknown));
        Assert.All(StyleNaming.ReadFacts(Path.Combine(_root, "missing")), f => Assert.True(f.IsUnknown));
    }

    [Fact]
    public void Skipped_directories_are_not_sampled()
    {
        foreach (var d in new[] { "bin", "obj", "node_modules", ".git", ".autopilot" })
            Write($"{d}/some_file.py");
        Assert.All(StyleNaming.ReadFacts(_root), f => Assert.True(f.IsUnknown));

        Write("real-file.ts");
        var f = Get(StyleNaming.ReadFacts(_root), StyleNaming.FileNamingFactName);
        Assert.Equal("kebab-case", f.Value);
        Assert.Equal(["real-file.ts"], f.ExamplePaths);
    }
}
