using Autopilot.Core.Onboarding;

namespace Autopilot.Core.Tests.Onboarding;

public sealed class StyleLintConfigsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lintcfg-" + Guid.NewGuid().ToString("N"));

    public StyleLintConfigsTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, true);

    private void Write(string name, string text) => File.WriteAllText(Path.Combine(_root, name), text);

    private StyleFact Get(string name) => StyleLintConfigs.ReadFacts(_root).Single(f => f.Name == name);

    [Fact]
    public void Prettier_json_rc()
    {
        Write(".prettierrc", """{ "printWidth": 100, "tabWidth": 2, "semi": false, "singleQuote": true }""");
        var f = Get("prettier.printWidth");
        Assert.Equal("100", f.Value);
        Assert.Equal(1, f.Share);
        Assert.Equal([".prettierrc"], f.ExamplePaths);
        Assert.Equal("false", Get("prettier.semi").Value);
        Assert.Equal("true", Get("prettier.singleQuote").Value);
        Assert.True(Get("prettier.trailingComma").IsUnknown);
    }

    [Fact]
    public void Prettier_yaml_rc()
    {
        Write(".prettierrc.yml", "# c\nprintWidth: 120\ntrailingComma: \"all\"\nsemi: true\n");
        Assert.Equal("120", Get("prettier.printWidth").Value);
        Assert.Equal("all", Get("prettier.trailingComma").Value);
        Assert.Equal([".prettierrc.yml"], Get("prettier.semi").ExamplePaths);
    }

    [Fact]
    public void Prettier_in_package_json()
    {
        Write("package.json", """{ "name": "x", "prettier": { "tabWidth": 4 } }""");
        var f = Get("prettier.tabWidth");
        Assert.Equal("4", f.Value);
        Assert.Equal(["package.json"], f.ExamplePaths);
    }

    [Fact]
    public void Prettier_unknown_format_and_missing()
    {
        Write(".prettierrc", "this is not a config\n");
        Assert.True(Get("prettier.printWidth").IsUnknown);
        Write(".prettierrc.json", "{ broken");
        Assert.True(Get("prettier.semi").IsUnknown);
    }

    [Fact]
    public void Eslint_json_and_package_json()
    {
        Write(".eslintrc.json", """{ "root": true, "extends": ["eslint:recommended", "prettier"], "parser": "@typescript-eslint/parser" }""");
        Assert.Equal("true", Get("eslint.root").Value);
        Assert.Equal("eslint:recommended,prettier", Get("eslint.extends").Value);
        File.Delete(Path.Combine(_root, ".eslintrc.json"));
        Write("package.json", """{ "eslintConfig": { "extends": "standard" } }""");
        Assert.Equal("standard", Get("eslint.extends").Value);
        Assert.True(Get("eslint.parser").IsUnknown);
    }

    [Fact]
    public void Eslint_unknown_and_missing()
    {
        Write(".eslintrc", "module.exports = {");
        Assert.True(Get("eslint.root").IsUnknown);
        Assert.True(Get("eslint.extends").IsUnknown);
    }

    [Fact]
    public void Stylelint_json()
    {
        Write(".stylelintrc.json", """{ "extends": "stylelint-config-standard", "customSyntax": "postcss-scss" }""");
        Assert.Equal("stylelint-config-standard", Get("stylelint.extends").Value);
        Assert.Equal("postcss-scss", Get("stylelint.customSyntax").Value);
    }

    [Fact]
    public void Stylelint_yaml_rc_and_unknown()
    {
        Write(".stylelintrc", "extends:\n  - a\n  - b\n");
        Assert.Equal("a,b", Get("stylelint.extends").Value);
        Write(".stylelintrc", "{{{");
        Assert.True(Get("stylelint.extends").IsUnknown);
    }

    [Fact]
    public void Ruff_and_black_from_pyproject()
    {
        Write("pyproject.toml", "[project]\nname = \"x\"\n\n[tool.ruff]\nline-length = 100 # c\ntarget-version = \"py311\"\n\n[tool.black]\nline-length = 88\ntarget-version = [\"py310\", \"py311\"]\n");
        Assert.Equal("100", Get("ruff.line-length").Value);
        Assert.Equal("py311", Get("ruff.target-version").Value);
        Assert.Equal("88", Get("black.line-length").Value);
        Assert.Equal("py310,py311", Get("black.target-version").Value);
        Assert.Equal(["pyproject.toml"], Get("black.line-length").ExamplePaths);
    }

    [Fact]
    public void Ruff_from_ruff_toml()
    {
        Write("ruff.toml", "line-length = 120\ntarget-version = \"py312\"\n");
        Assert.Equal("120", Get("ruff.line-length").Value);
        Assert.Equal(["ruff.toml"], Get("ruff.target-version").ExamplePaths);
        Assert.True(Get("black.line-length").IsUnknown);
    }

    [Fact]
    public void Ruff_black_missing_and_unrelated_pyproject()
    {
        Write("pyproject.toml", "[tool.poetry]\nname = \"x\"\n");
        Assert.True(Get("ruff.line-length").IsUnknown);
        Assert.True(Get("black.target-version").IsUnknown);
    }

    [Fact]
    public void Golangci_yaml()
    {
        Write(".golangci.yml", "run:\n  timeout: 5m\n  go: '1.22'\nlinters:\n  default: standard\n  enable:\n    - govet\n");
        Assert.Equal("5m", Get("golangci.run.timeout").Value);
        Assert.Equal("1.22", Get("golangci.run.go").Value);
        Assert.Equal("standard", Get("golangci.linters.default").Value);
        Assert.Equal([".golangci.yml"], Get("golangci.run.go").ExamplePaths);
    }

    [Fact]
    public void Golangci_unknown_and_missing()
    {
        Assert.True(Get("golangci.run.timeout").IsUnknown);
        Write(".golangci.yaml", "just text without mapping\n");
        Assert.True(Get("golangci.run.timeout").IsUnknown);
    }

    [Fact]
    public void Dotnet_editorconfig()
    {
        Write(".editorconfig", "root = true\n\n[*.cs]\ndotnet_analyzer_diagnostic.severity = Warning\ndotnet_analyzer_diagnostic.category-Style.severity = suggestion # x\n");
        Assert.Equal("warning", Get("dotnet.dotnet_analyzer_diagnostic.severity").Value);
        Assert.Equal("suggestion", Get("dotnet.dotnet_analyzer_diagnostic.category-style.severity").Value);
        Assert.Equal([".editorconfig"], Get("dotnet.dotnet_analyzer_diagnostic.severity").ExamplePaths);
        Assert.True(Get("dotnet.dotnet_code_quality_unused_parameters").IsUnknown);
    }

    [Fact]
    public void Dotnet_missing_and_empty()
    {
        Assert.True(Get("dotnet.dotnet_analyzer_diagnostic.severity").IsUnknown);
        Write(".editorconfig", "");
        Assert.True(Get("dotnet.dotnet_analyzer_diagnostic.severity").IsUnknown);
    }

    [Fact]
    public void Empty_repo_gives_only_unknown_facts()
    {
        var facts = StyleLintConfigs.ReadFacts(_root);
        Assert.Equal(StyleLintConfigs.Settings.Sum(s => s.Value.Count), facts.Count);
        Assert.All(facts, f => Assert.True(f.IsUnknown));
    }
}
