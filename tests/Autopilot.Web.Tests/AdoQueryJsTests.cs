using System.Diagnostics;
using System.Text.Json;

namespace Autopilot.Web.Tests;

/// <summary>
/// The Azure DevOps query block (js/adoquery.js), run in Node against the shared fake DOM. When Node is not installed each
/// test returns without asserting.
/// </summary>
public sealed class AdoQueryJsTests
{
    private static JsonElement? Run(string body)
    {
        var dom = new Uri(KnowledgePageTests.Find("tests", "Autopilot.Web.Tests", "js", "fakedom.mjs"));

        var script = $$"""
            const { FakeElement, FakeNode, FakeText } = await import('{{dom.AbsoluteUri}}');
            globalThis.Node = FakeNode;
            globalThis.document = { createElement: t => new FakeElement(t), createTextNode: t => new FakeText(t), getElementById: () => null };
            const posts = [];
            const found = { displayName: 'Ada Agent', uniqueName: 'ada@contoso.com', tag: 'autopilot-shop', tagQuery: 'TAG', assignedQuery: 'MINE' };
            globalThis.fetch = async url => { posts.push(String(url)); return { ok: true, status: 200, headers: { get: () => null }, text: async () => JSON.stringify(found) }; };
            const Q = await import('{{new Uri(WwwrootFiles.FullPath("js/adoquery.js")).AbsoluteUri}}');
            const tick = async () => { for (let i = 0; i < 10; i++) await new Promise(r => setImmediate(r)); };
            const draft = { key: 'shop', taskSource: 'azure-devops', ado: { organizationUrl: 'https://dev.azure.com/acme', project: 'Shop', query: '' } };
            const radio = (q, value) => q.query.querySelectorAll('input').find(i => i.value === value);
            const pick = (q, value) => radio(q, value).fire('change', {});
            {{body}}
            """;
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
    public void The_account_shows_without_a_click_and_the_tag_preset_is_the_default()
    {
        if (Run("""
            const q = Q.adoQuery(draft); await q.load(); await tick();
            const first = [q.account.textContent, radio(q, 'tag').checked, q.query.textContent.includes('Items tagged autopilot-shop'),
              q.query.textContent.includes('Items assigned to Ada Agent'), draft.ado.query, posts.length];
            pick(q, 'assigned');
            console.log(JSON.stringify([...first, draft.ado.query]));
            """) is not { } r) return;
        Assert.Equal("[\"Signed in as Ada Agent (ada@contoso.com)\",true,true,true,\"\",1,\"MINE\"]", r.GetRawText());
    }
}
