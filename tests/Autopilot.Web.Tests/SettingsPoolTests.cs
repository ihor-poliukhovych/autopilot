using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Autopilot.Web.Tests;

/// <summary>The Pool section of the Settings page (settingspool.js): its save field names must be the ones PUT /pool/settings accepts.</summary>
public sealed class SettingsPoolTests
{
    private const string Script = """
        const { POOL_FIELDS, createPoolModel, poolRiskWarnings } = await import('./settingspool.js');
        const view = { concurrency: 2, unattended: false, maxAgentRuns: null, stopAtUsagePercent: 80, integrationEnabled: true,
          masterEnabled: true, overlap: 'off', serialPaths: [], selfCheckMinutes: 20 };
        const m = createPoolModel(view);
        const clean = { dirty: m.isDirty(), payload: m.payload() };
        m.draft.concurrency = 4; m.draft.unattended = true; m.draft.maxAgentRuns = 50; m.draft.serialPaths = ['db/migrations/**'];
        const edited = { dirty: m.isDirty(), payload: m.payload(), risks: poolRiskWarnings(m.draft, m.saved()).map(w => w.id) };
        m.markSaved();
        m.draft.maxAgentRuns = null;
        const noLimit = m.payload().maxAgentRuns;
        m.draft.maxAgentRuns = 50;
        const afterSave = { dirty: m.isDirty(), risks: poolRiskWarnings(m.draft, m.saved()).length };
        m.draft.selfCheckMinutes = 2;
        const problems = m.problems();
        m.draft.selfCheckMinutes = 20; m.draft.maxCpuPercent = 60; m.draft.maxMemoryPercent = 101;
        const machine = { payload: m.payload(), problems: m.problems(), cpuDefault: POOL_FIELDS.find(f => f.key === 'maxCpuPercent').def, memDefault: POOL_FIELDS.find(f => f.key === 'maxMemoryPercent').def };
        m.undo();
        const afterUndo = m.isDirty();
        m.draft.concurrency = 3;
        const canReset = m.canReset('concurrency'); m.reset('concurrency');
        console.log(JSON.stringify({ keys: POOL_FIELDS.map(f => f.key), clean, edited, noLimit, afterSave, problems, machine, afterUndo, canReset, resetTo: m.draft.concurrency }));
        """;

    private static string Wwwroot(string relative)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", "wwwroot", relative);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(relative);
    }

    private static JsonElement? RunNode()
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-settings-pool-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "check.mjs"), Script);
            File.Copy(Wwwroot("js/settingspool.js"), Path.Combine(work, "settingspool.js"));
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            info.ArgumentList.Add(Path.Combine(work, "check.mjs"));
            Process process;
            try { process = Process.Start(info)!; }
            catch (Win32Exception) { return null; }
            using (process)
            {
                var error = process.StandardError.ReadToEndAsync();
                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                Assert.True(process.ExitCode == 0, error.Result);
                return JsonDocument.Parse(output).RootElement.Clone();
            }
        }
        finally
        {
            try { Directory.Delete(work, true); } catch (IOException) { }
        }
    }

    private static string Camel(string name) => char.ToLowerInvariant(name[0]) + name[1..];

    [Fact]
    public void Pool_save_field_names_are_the_ones_PUT_pool_settings_accepts()
    {
        // The server side: every property of the body PUT /pool/settings binds (PoolSettingsBody), by its JSON name.
        var accepted = typeof(PoolSettingsBody).GetProperties().Select(p => Camel(p.Name)).Order().ToArray();
        // The page side: the keys of POOL_FIELDS, read from the source so this holds without Node.
        var source = File.ReadAllText(Wwwroot("js/settingspool.js"));
        var block = source[source.IndexOf("export const POOL_FIELDS", StringComparison.Ordinal)..];
        block = block[..block.IndexOf("];", StringComparison.Ordinal)];
        var sent = Regex.Matches(block, @"\{ key: '(\w+)'").Select(m => m.Groups[1].Value).Order().ToArray();
        Assert.Equal(accepted, sent);
        // The endpoint is the one the page calls.
        Assert.Contains("pool.MapPut(\"/settings\"", File.ReadAllText(FindSource("Endpoints.cs")));
        Assert.Contains("put(`${base(key)}/pool/settings`, poolModel.payload())", File.ReadAllText(Wwwroot("js/settings.js")));
    }

    private static string FindSource(string file)
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var path = Path.Combine(dir.FullName, "src", "Autopilot.Web", file);
            if (File.Exists(path)) return path;
            dir = dir.Parent;
        }

        throw new FileNotFoundException(file);
    }

    [Fact]
    public void Pool_model_sends_only_changed_fields_and_asks_before_unattended()
    {
        if (RunNode() is not { } r) return;
        Assert.False(r.GetProperty("clean").GetProperty("dirty").GetBoolean());
        var edited = r.GetProperty("edited");
        Assert.True(edited.GetProperty("dirty").GetBoolean());
        var payload = edited.GetProperty("payload");
        Assert.Equal(4, payload.GetProperty("concurrency").GetInt32());
        Assert.True(payload.GetProperty("unattended").GetBoolean());
        Assert.Equal(50, payload.GetProperty("maxAgentRuns").GetInt32());
        Assert.False(payload.TryGetProperty("stopAtUsagePercent", out _)); // unchanged: not sent
        Assert.Equal(["unattended"], edited.GetProperty("risks").EnumerateArray().Select(x => x.GetString()!).ToArray());
        Assert.Equal(0, r.GetProperty("noLimit").GetInt32()); // no limit is sent as 0
        Assert.Equal(0, r.GetProperty("afterSave").GetProperty("risks").GetInt32());
        Assert.NotEmpty(r.GetProperty("problems").EnumerateArray()); // a self-check under 5 minutes is refused
        var machine = r.GetProperty("machine"); // the machine limits: 1 to 100, defaults 75 and 80
        Assert.Equal(60, machine.GetProperty("payload").GetProperty("maxCpuPercent").GetInt32());
        Assert.Single(machine.GetProperty("problems").EnumerateArray());
        Assert.Equal(75, machine.GetProperty("cpuDefault").GetInt32());
        Assert.Equal(80, machine.GetProperty("memDefault").GetInt32());
        Assert.False(r.GetProperty("afterUndo").GetBoolean());
        Assert.True(r.GetProperty("canReset").GetBoolean());
        Assert.Equal(1, r.GetProperty("resetTo").GetInt32());
    }

    [Fact]
    public void Pool_settings_are_read_only_when_the_section_opens()
    {
        var settings = File.ReadAllText(Wwwroot("js/settings.js"));
        Assert.DoesNotContain("pool/status", settings[..settings.IndexOf("async function poolBody", StringComparison.Ordinal)]);
        Assert.Contains("import('./poolunattended.js')", settings);
    }
}
