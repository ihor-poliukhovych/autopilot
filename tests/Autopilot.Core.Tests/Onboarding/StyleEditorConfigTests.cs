using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class StyleEditorConfigTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "style-" + Guid.NewGuid().ToString("N"));

    public StyleEditorConfigTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private static StyleFact Get(IReadOnlyList<StyleFact> facts, string name) => facts.Single(f => f.Name == name);

    [Fact]
    public void Valid_file_gives_facts()
    {
        File.WriteAllText(Path.Combine(_root, ".editorconfig"), """
            # top
            root = true

            [*]
            indent_style = space
            indent_size = 4
            end_of_line = LF
            charset = utf-8
            ; comment
            trim_trailing_whitespace = true
            insert_final_newline = true

            [*.{yml,yaml}]
            indent_size = 2
            """);
        var facts = StyleEditorConfig.ReadFacts(_root);
        Assert.Equal("space", Get(facts, "indent_style").Value);
        Assert.Equal("lf", Get(facts, "end_of_line").Value);
        Assert.Equal("utf-8", Get(facts, "charset").Value);
        Assert.Equal("true", Get(facts, "trim_trailing_whitespace").Value);
        Assert.Equal("true", Get(facts, "insert_final_newline").Value);
        var size = Get(facts, "indent_size");
        Assert.Equal("2", size.Value);
        Assert.Equal(["*", "*.{yml,yaml}"], size.ExamplePaths);
    }

    [Fact]
    public void Missing_file_gives_unknown_facts()
    {
        var facts = StyleEditorConfig.ReadFacts(_root);
        Assert.Equal(StyleEditorConfig.KnownKeys.Count, facts.Count);
        Assert.All(facts, f => { Assert.Equal("unknown", f.Value); Assert.Equal(0, f.Share); });
    }

    [Fact]
    public void Empty_file_gives_unknown_facts()
    {
        File.WriteAllText(Path.Combine(_root, ".editorconfig"), "");
        Assert.All(StyleEditorConfig.ReadFacts(_root), f => Assert.True(f.IsUnknown));
    }

    [Fact]
    public void Malformed_lines_are_skipped()
    {
        File.WriteAllText(Path.Combine(_root, ".editorconfig"), "[*\nindent_style\n=tab\n[*.cs]\nindent_style = tab\nindent_size =\n???\n");
        var facts = StyleEditorConfig.ReadFacts(_root);
        Assert.Equal("tab", Get(facts, "indent_style").Value);
        Assert.True(Get(facts, "indent_size").IsUnknown);
    }

    [Fact]
    public void Fact_limits_examples_and_clamps_share()
    {
        var f = new StyleFact("x", "  ", 7, ["a", "b", "c", "d"]);
        Assert.Equal("unknown", f.Value);
        Assert.Equal(1, f.Share);
        Assert.Equal(3, f.ExamplePaths.Count);
    }

    [Fact]
    public void Document_round_trips_through_json()
    {
        var doc = new StyleFactsDocument([new StyleFact("indent_style", "space", 0.75, ["a.cs", "b.cs"]), StyleFact.UnknownFact("charset")]);
        var back = StyleFactsDocument.FromJson(doc.ToJson());
        Assert.Equal(2, back.Facts.Count);
        Assert.Equal("space", back.Facts[0].Value);
        Assert.Equal(0.75, back.Facts[0].Share);
        Assert.Equal(["a.cs", "b.cs"], back.Facts[0].ExamplePaths);
        Assert.True(back.Facts[1].IsUnknown);
    }
}
