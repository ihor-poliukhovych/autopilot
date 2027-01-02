using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// Tasks 644 and 645: the URL detection and the clone wait of step 1 (js/wizard-source.js) and the choice 'Add without a
/// passing build and test' (js/wizard-nobuild.js), run in Node. When Node is not installed each test returns without asserting.
/// </summary>
public sealed class WizardSourceJsTests
{
    private static JsonElement? Run(string body)
    {
        var source = new Uri(WwwrootFiles.FullPath("js/wizard-source.js")).AbsoluteUri;
        var nobuild = new Uri(WwwrootFiles.FullPath("js/wizard-nobuild.js")).AbsoluteUri;
        var script = $"const S = await import('{source}'); const N = await import('{nobuild}');\n{body}";
        ProcessStartInfo info = new("node") { RedirectStandardOutput = true, StandardOutputEncoding = System.Text.Encoding.UTF8, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add("--input-type=module");
        info.ArgumentList.Add("-e");
        info.ArgumentList.Add(script);
        Process? started;
        try { started = Process.Start(info); }
        catch (System.ComponentModel.Win32Exception) { return null; }
        using var process = started ?? throw new InvalidOperationException("node did not start");
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
        return JsonDocument.Parse(output).RootElement.Clone();
    }

    [Fact]
    public void A_URL_is_told_from_a_folder_and_the_clone_target_uses_the_separator_of_the_parent()
    {
        if (Run("console.log(JSON.stringify([S.isGitUrl('https://github.com/o/r.git'), S.isGitUrl('git@github.com:o/r.git'), S.isGitUrl('C:/code/app'), S.isGitUrl('/home/me/app'),"
            + "S.cloneTarget('https://github.com/o/r.git', 'D:/code/'), S.cloneTarget('git@h:o/my-app.git', 'D:/code'), S.cloneTarget('https://h/o/r', '')]));") is not { } r) return;
        Assert.Equal("[true,true,false,false,\"D:/code/r\",\"D:/code/my-app\",\"\"]", r.GetRawText());
    }

    [Fact]
    public void The_clone_resolves_with_the_target_when_it_is_done_and_shows_progress_on_the_way()
    {
        if (Run("const views = [{ id: 'a', state: 'running', target: 'T', seconds: 0, bytes: 0 }, { id: 'a', state: 'running', target: 'T', seconds: 1, bytes: 2048 }, { id: 'a', state: 'done', target: 'T', seconds: 2, bytes: 0 }];"
            + "let i = 0; const seen = [];"
            + "const target = await S.cloneRepository({ url: 'u', parent: 'p', start: async () => views[i++], read: async () => views[i++], wait: async () => {}, onProgress: v => seen.push(S.progressText(v)) });"
            + "console.log(JSON.stringify([target, seen.length, seen[1].includes('1 s, 2 KB so far')]));") is not { } r) return;
        Assert.Equal("[\"T\",3,true]", r.GetRawText());
    }

    [Fact]
    public void A_failed_clone_rejects_with_gits_message_and_output()
    {
        if (Run("let m = null, o = null; try { await S.cloneRepository({ url: 'u', parent: 'p', start: async () => ({ id: 'a', state: 'failed', target: 'T', problem: 'fatal: not found', output: 'all of it' }) }); } catch (e) { m = e.message; o = e.output; }"
            + "console.log(JSON.stringify([m, o]));") is not { } r) return;
        Assert.Equal("[\"fatal: not found\",\"all of it\"]", r.GetRawText());
    }

    [Fact]
    public void The_choice_applies_only_when_build_test_or_empty_repository_checks_failed()
    {
        if (Run("const f = names => ({ checks: names.map(n => ({ name: n, status: 'fail' })).concat([{ name: 'folder', status: 'ok' }]) });"
            + "console.log(JSON.stringify([N.covers(f(['build command', 'test command'])), N.covers(f(['config', 'base branch', 'writable paths'])), N.covers(f(['git repository'])), N.covers(f(['build command', 'identity'])), N.covers(f([]))]));") is not { } r) return;
        Assert.Equal("[true,true,false,false,false]", r.GetRawText());
    }
}
