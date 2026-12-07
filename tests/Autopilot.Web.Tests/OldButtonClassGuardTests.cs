using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>
/// The site-wide action convention (docs/knowledge/ui/actions.md): new code uses only the `.bt` family of buttons.js.
/// This guard fails when a script outside the allowlist creates a button or an anchor with one of the old classes, and
/// when a file on the allowlist no longer does, so the list can only shrink.
/// </summary>
public sealed class OldButtonClassGuardTests
{
    private static readonly string[] OldClasses = ["link", "lnk", "outline", "primary", "btn"];

    /// <summary>Files under wwwroot/js that still use old classes. Remove a file when it is migrated; never add one.</summary>
    private static readonly string[] Allowlist =
    [
        "claudeaccount.js", "connect.js", "decisions.js", "dom.js", "feedback.js", "home.js", "importpanel.js",
        "intakepanel.js", "logviewer.js", "naming.js", "notifypanel.js", "pausebanner.js", "pooleditor.js",
        "poolintegration.js", "poolrun.js", "poolunattended.js", "projectchecklist.js", "projects.js",
        "releasessettings.js", "settings.js", "settingsautopilot.js", "setupform.js", "taskcomments.js",
        "taskedit-header.js", "taskedit-pool.js", "taskedit-spec.js", "taskedit-tabs.js", "taskedit-triage.js",
        "update.js", "wizard.js",
    ];

    private static readonly Regex Created = new(
        @"h\(\s*['""](?:button|a)['""]\s*,\s*\{[^{}]*?\bclass\s*:\s*(?<v>[^,}\n]*)|\{[^{}]*?\btype\s*:\s*['""]button['""][^{}]*?\bclass\s*:\s*(?<v>[^,}\n]*)|\{[^{}]*?\bclass\s*:\s*(?<v>[^,}\n]*)[^{}]*?\btype\s*:\s*['""]button['""]|<(?:button|a)\b[^>]*?\bclass=""(?<v>[^""]*)""|\bsignInButton\(\s*['""](?<v>[^'""]*)['""]",
        RegexOptions.Compiled);

    internal static IReadOnlyCollection<string> OldClassesUsed(string js)
    {
        var found = new SortedSet<string>(StringComparer.Ordinal);
        foreach (Match m in Created.Matches(js))
            foreach (var token in Regex.Split(m.Groups["v"].Value, @"[^\w-]+"))
                if (Array.IndexOf(OldClasses, token) >= 0) found.Add(token);
        return found;
    }

    private static Dictionary<string, IReadOnlyCollection<string>> Scan()
    {
        var anchor = WwwrootFiles.FullPath(Path.Combine("js", "app.js"));
        var dir = Path.GetDirectoryName(anchor)!;
        return Directory.EnumerateFiles(dir, "*.js", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(dir, f).Replace('\\', '/'), f => OldClassesUsed(File.ReadAllText(f)))
            .Where(p => p.Value.Count > 0)
            .ToDictionary(p => p.Key, p => p.Value);
    }

    [Fact]
    public void No_file_outside_the_allowlist_creates_a_button_or_anchor_with_an_old_class()
    {
        var offenders = Scan().Where(p => !Allowlist.Contains(p.Key)).Select(p => p.Key + " (" + string.Join(", ", p.Value) + ")").Order().ToList();
        Assert.True(offenders.Count == 0,
            "Use the .bt family from buttons.js (docs/knowledge/ui/actions.md) instead of link, lnk, outline, primary or btn in: "
            + string.Join("; ", offenders));
    }

    [Fact]
    public void A_file_on_the_allowlist_must_still_use_an_old_class_so_the_list_only_shrinks()
    {
        var used = Scan();
        var stale = Allowlist.Where(f => !used.ContainsKey(f)).ToList();
        Assert.True(stale.Count == 0, "Remove from the allowlist, it no longer uses an old class: " + string.Join(", ", stale));
    }

    /// <summary>The files of the task panel and the group panel (D-087, #854): not even the old size class `sm`.</summary>
    private static readonly string[] PanelFiles =
        ["tasks.js", "pipeline.js", "taskquestions.js", "needs.js", "linecomments.js", "acceptance.js", "modelpanel.js", "nextbar.js"];

    [Fact]
    public void The_task_and_group_panel_files_use_only_the_bt_family()
    {
        var bad = new List<string>();
        foreach (var file in PanelFiles)
        {
            var js = WwwrootFiles.Read("js/" + file);
            foreach (Match m in Created.Matches(js))
                foreach (var token in Regex.Split(m.Groups["v"].Value, @"[^\w-]+"))
                    if (token == "sm" || Array.IndexOf(OldClasses, token) >= 0) bad.Add(file + ": " + token);
        }
        Assert.True(bad.Count == 0, "Use .bt, .bt.p, .bt.dz, .bt.g or .bt.i in the panel files: " + string.Join("; ", bad));
    }

    [Fact]
    public void The_scan_finds_old_classes_on_buttons_and_anchors_only()
    {
        Assert.Equal(["primary"], OldClassesUsed("h('button', { type: 'button', class: 'primary sm', onclick: f }, 'Go')"));
        Assert.Equal(["link", "outline"], OldClassesUsed("h('a', { href: x, class: ok ? 'link' : 'outline sm' }, 'Open')"));
        Assert.Equal(["btn"], OldClassesUsed("el.innerHTML = '<button class=\"btn x\">Go</button>';"));
        Assert.Equal(["lnk"], OldClassesUsed("h('button', {\n  class: 'lnk',\n  onclick: f }, 'Go')"));
        Assert.Equal(["primary"], OldClassesUsed("return { attrs: { type: 'button', class: 'primary', disabled: x } };"));
        Assert.Equal(["outline"], OldClassesUsed("const a = { class: 'outline', type: 'button' };"));
        Assert.Empty(OldClassesUsed("return { attrs: { type: 'button', class: 'bt p' } };"));
        Assert.Empty(OldClassesUsed("h('button', { class: 'bt p' }, 'Go')"));
        Assert.Equal(["primary"], OldClassesUsed("const b = signInButton('sm primary', 'Sign in');"));
        Assert.Empty(OldClassesUsed("const b = signInButton('sm bt p', 'Sign in');"));
        Assert.Empty(OldClassesUsed("h('div', { class: 'primary' })"));
        Assert.Empty(OldClassesUsed("h('button', { class: 'bt tb-btn' }, 'Go')"));
    }
}
