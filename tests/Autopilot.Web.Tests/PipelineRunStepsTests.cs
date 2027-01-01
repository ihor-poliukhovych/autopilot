using System.Diagnostics;
using System.Text.Json;
using Autopilot.Core;
using Autopilot.Core.Runs;

namespace Autopilot.Web.Tests;

/// <summary>The run log by stage and the Cost block of the Pipeline detail panel, built from the stored steps (task 366).</summary>
public sealed class PipelineRunStepsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private static AgentRunRecord Run(long id, string role, int minute, int? round = null, int? attempt = null, bool? ok = true, decimal? cost = 0.01m, int length = 1, string? error = null) =>
        new(id, "7", "pool-1", role, round, attempt, T0.AddMinutes(minute), ok is null ? null : T0.AddMinutes(minute + length), ok,
            ok is null || AgentRunRoles.IsHarnessStep(role) ? TokenUsage.Zero : new TokenUsage(100, 20, 1000, 10), AgentRunRoles.IsHarnessStep(role) ? 0m : cost, null, error);

    [Fact]
    public void The_log_groups_consecutive_steps_by_stage_oldest_first_with_the_time_range()
    {
        var log = PipelineRunView.LogOf([
            Run(1, AgentRunRoles.Triage, 0),
            Run(2, AgentRunRoles.Builder, 2, 1, 1, length: 5),
            Run(3, AgentRunRoles.Reviewer, 8, 1, 1),
            Run(4, AgentRunRoles.Approve, 10, attempt: 1),
            Run(5, AgentRunRoles.DraftPr, 12, attempt: 1),
            Run(6, AgentRunRoles.Merge, 13, attempt: 1),
        ]);

        Assert.Equal(["Triage", "Build", "Gate", "Merge"], log.Select(g => g.Stage));
        var build = log[1];
        Assert.Equal("2026-11-29 10:02:00 UTC", build.From);
        Assert.Equal("2026-11-29 10:09:00 UTC", build.To);
        Assert.Equal(2, build.Lines.Count);
        var line = build.Lines[0];
        Assert.Equal("builder round 1", line.Actor);
        Assert.Equal("attempt 1", line.Step);
        Assert.Equal("done", line.State);
        Assert.Equal("5 min · 1,130 tokens · $0.01", line.Message);
        Assert.False(line.Problem);
        Assert.Equal(["approve"], log[2].Lines.Select(l => l.Actor));
        Assert.Equal(["draft-pr", "merge"], log[3].Lines.Select(l => l.Actor));
    }

    [Fact]
    public void A_second_attempt_starts_new_blocks_and_a_failed_or_running_step_is_marked()
    {
        var log = PipelineRunView.LogOf([
            Run(1, AgentRunRoles.Builder, 0, 1, 1),
            Run(2, AgentRunRoles.Approve, 2, attempt: 1, ok: false, error: "tests failed"),
            Run(3, AgentRunRoles.Master, 3),
            Run(4, AgentRunRoles.Builder, 4, 1, 2, ok: null),
        ]);

        Assert.Equal(["Build", "Gate", "Build"], log.Select(g => g.Stage));
        var failed = log[1].Lines[0];
        Assert.Equal("failed", failed.State);
        Assert.True(failed.Problem);
        Assert.Contains("tests failed", failed.Message, StringComparison.Ordinal);
        Assert.Equal("master", log[1].Lines[1].Actor);
        var running = log[2].Lines[0];
        Assert.Equal("running", running.State);
        Assert.False(running.Problem);
        Assert.Null(log[2].To);
        Assert.Empty(PipelineRunView.LogOf([]));
    }

    [Fact]
    public void The_cost_has_a_total_one_row_per_step_and_n_a_when_the_cli_gave_no_cost()
    {
        var cost = PipelineRunView.CostOf([
            Run(1, AgentRunRoles.Triage, 0, cost: 0.25m),
            Run(2, AgentRunRoles.Builder, 2, 1, 1, cost: null),
            Run(3, AgentRunRoles.Approve, 5),
        ]);

        Assert.Equal("$0.25", cost.Total);
        Assert.Equal(0.25m, cost.CostUsd);
        Assert.Equal(200, cost.InputTokens);
        Assert.Equal(40, cost.OutputTokens);
        Assert.Equal(2020, cost.CacheTokens);
        Assert.Equal(1, cost.RunsWithoutCost);
        Assert.Contains("not a bill", cost.Note, StringComparison.Ordinal);
        Assert.Equal(["triage", "builder round 1", "approve"], cost.Rows.Select(r => r.Name));
        Assert.Equal(["$0.25", "n/a", "$0.00"], cost.Rows.Select(r => r.Amount));
        Assert.Equal("2026-11-29 10:02:00 UTC", cost.Rows[1].StartedAt);

        var none = PipelineRunView.CostOf([]);
        Assert.Equal("n/a", none.Total);
        Assert.Empty(none.Rows);
    }

    private static AgentRunRecord Slice(long id, int slice, int minute, TokenUsage? usage, long? context = null) =>
        new(id, "7", "pool-1", AgentRunRoles.Builder, slice, 1, T0.AddMinutes(minute), T0.AddMinutes(minute + 1), true,
            usage ?? TokenUsage.Zero, 0.01m, null, null, UsageKnown: usage is not null, ContextTokens: context, Slice: slice);

    [Fact]
    public void The_cost_has_a_token_total_per_slice_and_for_the_task_and_an_unknown_step_adds_nothing_and_is_named()
    {
        var cost = PipelineRunView.CostOf([
            Slice(1, 1, 0, new TokenUsage(100, 20, 1000, 10), context: 50_000),
            Slice(2, 2, 2, null),
            Slice(3, 3, 4, new TokenUsage(10, 5, 0, 0)),
            Run(4, AgentRunRoles.Approve, 6),
        ]);

        Assert.Equal(1130 + 15, cost.TotalTokens);
        Assert.Equal(1, cost.RunsWithUnknownUsage);
        Assert.Equal("1,145 tokens, incomplete: 1 step unknown", cost.Tokens);
        var slices = cost.Slices!;
        Assert.Equal(["Slice 1", "Slice 2", "Slice 3"], slices.Select(s => s.Label));
        Assert.Equal("1,130 tokens", slices[0].Tokens);
        Assert.Equal("50,000", slices[0].Context);
        Assert.Equal("unknown", slices[1].Tokens); // not "0 tokens"
        Assert.Equal(0, slices[1].TotalTokens);
        Assert.Equal("unknown", slices[1].Context);
        Assert.Equal("15 tokens", slices[2].Tokens);
        Assert.Equal("unknown", slices[2].Context);
        var rows = cost.Rows;
        Assert.Equal(["1,130 tokens", "unknown", "15 tokens", null], rows.Select(r => r.Tokens));
        Assert.Equal(["50,000", "unknown", "unknown", null], rows.Select(r => r.Context));
        Assert.Equal([1, 2, 3, null], rows.Select(r => r.Slice));

        var none = PipelineRunView.CostOf([Run(1, AgentRunRoles.Triage, 0) with { UsageKnown = false, Usage = TokenUsage.Zero }]);
        Assert.Equal("unknown", none.Tokens);
        Assert.Equal(0, none.TotalTokens);
        Assert.Empty(none.Slices!);
        var line = Assert.Single(Assert.Single(PipelineRunView.LogOf([Slice(1, 1, 0, null)])).Lines);
        Assert.Contains("tokens unknown", line.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(" 0 tokens", line.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_steps_endpoint_returns_a_token_total_per_slice_next_to_the_task_total()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var store = new AgentRunStore(ui.Workspace, "demo");
        var a = store.Start("7", AgentRunRoles.Builder, 1, null, null, T0, slice: 1);
        store.Finish(a, T0.AddMinutes(1), true, new TokenUsage(10, 5, 0, 0), 0.5m, "m", null, usageKnown: true, contextTokens: 7_000);
        var b = store.Start("7", AgentRunRoles.Builder, 2, null, null, T0.AddMinutes(2), slice: 2);
        store.Finish(b, T0.AddMinutes(3), true, TokenUsage.Zero, null, "m", null, usageKnown: false);

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks/7/steps");

        var cost = body.GetProperty("cost");
        Assert.Equal("15 tokens, incomplete: 1 step unknown", cost.GetProperty("tokens").GetString());
        Assert.Equal(1, cost.GetProperty("runsWithUnknownUsage").GetInt32());
        var slices = cost.GetProperty("slices").EnumerateArray().ToList();
        Assert.Equal(2, slices.Count);
        Assert.Equal("15 tokens", slices[0].GetProperty("tokens").GetString());
        Assert.Equal("7,000", slices[0].GetProperty("context").GetString());
        Assert.Equal("unknown", slices[1].GetProperty("tokens").GetString());
        Assert.Equal("unknown", slices[1].GetProperty("context").GetString());
        var rows = cost.GetProperty("rows").EnumerateArray().ToList();
        Assert.Equal("unknown", rows[1].GetProperty("tokens").GetString());
        Assert.Equal(2, rows[1].GetProperty("slice").GetInt32());
    }

    [Fact]
    public async Task The_steps_endpoint_returns_the_log_and_cost_of_one_task()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var store = new AgentRunStore(ui.Workspace, "demo");
        var id = store.Start("7", AgentRunRoles.Triage, null, null, null, T0);
        store.Finish(id, T0.AddMinutes(1), true, new TokenUsage(10, 5, 0, 0), 0.5m, "m", null);
        store.Start("8", AgentRunRoles.Triage, null, null, null, T0);

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks/7/steps");

        var group = Assert.Single(body.GetProperty("log").EnumerateArray());
        Assert.Equal("Triage", group.GetProperty("stage").GetString());
        Assert.Equal("$0.50", body.GetProperty("cost").GetProperty("total").GetString());
        Assert.Single(body.GetProperty("cost").GetProperty("rows").EnumerateArray());

        var (_, empty) = await ui.GetAsync("/api/projects/demo/tasks/99/steps");
        Assert.Empty(empty.GetProperty("log").EnumerateArray());
        Assert.Equal("n/a", empty.GetProperty("cost").GetProperty("total").GetString());
    }

    [Fact]
    public async Task The_pipeline_page_shows_a_slow_gate_step_with_its_time_and_the_median()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        var runFolder = Path.Combine(Path.GetTempPath(), "autopilot-slow-" + Guid.NewGuid().ToString("N"));
        try
        {
            var watch = new Autopilot.Core.Facts.SlowStepWatch(Path.Combine(runFolder, "times.json"), runFolder, () => "cpu load 93%");
            foreach (var minutes in new[] { 10, 11, 12 })
            {
                watch.Check("gate-head", "test", "dotnet test", TimeSpan.FromMinutes(minutes), T0);
            }

            Assert.NotNull(watch.Check("gate-head", "test", "dotnet test", TimeSpan.FromMinutes(52), T0));

            var steps = PipelineRunView.For(new AgentRunStore(ui.Workspace, "demo"), "7", runFolder: runFolder);

            var slow = Assert.Single(steps.SlowSteps!);
            Assert.Equal("gate-head test", slow.Step);
            Assert.Equal("52 min 0 s", slow.Time);
            Assert.Equal("11 min 0 s", slow.Median);

            var json = System.Text.Json.JsonSerializer.Serialize(steps.SlowSteps, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            var r = Eval("const { slowStepsBlock } = await import('./pipeline.js');\n" +
                $"const block = slowStepsBlock({json});\n" +
                "console.log(JSON.stringify({ rows: find(block, e => e.attrs['data-row'] === 'slow-step').map(text), none: slowStepsBlock([]) }));");
            if (r is { } v)
            {
                Assert.Equal("gate-head test: 52 min 0 s (median 11 min 0 s)", Assert.Single(v.GetProperty("rows").EnumerateArray()).GetString());
                Assert.Equal(JsonValueKind.Null, v.GetProperty("none").ValueKind);
            }
        }
        finally
        {
            if (Directory.Exists(runFolder)) Directory.Delete(runFolder, true);
        }
    }

    private static JsonElement? Eval(string body)
    {
        var work = Path.Combine(Path.GetTempPath(), "autopilot-steps-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(work);
        try
        {
            File.WriteAllText(Path.Combine(work, "package.json"), "{\"type\":\"module\"}");
            File.WriteAllText(Path.Combine(work, "api.js"), "export const get = () => {}; export const post = () => {}; export const put = () => {};");
            foreach (var name in new[] { "pipeline.js", "release.js", "releasemodel.js", "dom.js", "taskdetails.js", "markdown.js","needs.js", "ui.js", "pipeline-list.js", "task-row.js", "stepdots.js", "stepnames.js", "taskquestions.js", "nextbar.js" })
                File.Copy(WwwrootFiles.FullPath("js/" + name), Path.Combine(work, name));
            File.WriteAllText(Path.Combine(work, "check.mjs"), FakeDom + body);
            var info = new ProcessStartInfo("node") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = work, StandardOutputEncoding = System.Text.Encoding.UTF8 };
            info.ArgumentList.Add(Path.Combine(work, "check.mjs"));
            Process process;
            try { process = Process.Start(info)!; }
            catch (System.ComponentModel.Win32Exception) { return null; }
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

    internal const string FakeDom = """
        class FakeEl {
          constructor(tag) { this.tag = tag; this.attrs = {}; this.listeners = {}; this.set = new Set(); this.kids = []; this.dataset = {}; this.style = {}; }
          setAttribute(k, v) { this.attrs[k] = v; if (k === 'class') this.className = v; }
          getAttribute(k) { return this.attrs[k]; }
          removeAttribute(k) { delete this.attrs[k]; }
          addEventListener(t, f) { this.listeners[t] = f; }
          set className(v) { this.set = new Set(String(v).split(' ').filter(Boolean)); this.attrs.class = String(v); }
          get className() { return [...this.set].join(' '); }
          get classList() { const s = this; return { toggle: (c, on) => { (on ?? !s.set.has(c)) ? s.set.add(c) : s.set.delete(c); s.attrs.class = [...s.set].join(' '); }, contains: c => s.set.has(c), add: c => { s.set.add(c); s.attrs.class = [...s.set].join(' '); }, remove: c => { s.set.delete(c); s.attrs.class = [...s.set].join(' '); } }; }
          append(...k) { this.kids.push(...k.filter(x => x !== null && x !== undefined)); }
          appendChild(k) { this.kids.push(k); return k; }
          replaceChildren(...k) { this.kids = k; }
          replaceWith() {}
          querySelector() { return null; }
          querySelectorAll() { return []; }
          focus() {}
          remove() {}
          get textContent() { return text(this); }
          set textContent(v) { this.kids = [{ text: String(v) }]; }
        }
        const text = e => (e.text !== undefined ? e.text : (e.kids || []).map(text).join(''));
        const find = (e, pred, out = []) => { if (e && e.attrs && pred(e)) out.push(e); ((e && e.kids) || []).forEach(k => find(k, pred, out)); return out; };
        const has = (e, c) => e.set && e.set.has(c);
        globalThis.Node = FakeEl;
        const toasts = new FakeEl('div');
        const liveSlot = new FakeEl('div'); // the header slot of the live indicator (task 654)
        globalThis.document = { createElement: t => new FakeEl(t), createTextNode: t => ({ text: t }), getElementById: id => (id === 'header-live' ? liveSlot : toasts), documentElement: new FakeEl('html') };

        """;

    [Fact]
    public void The_log_block_is_one_open_section_per_step_and_marks_failed_lines()
    {
        var r = Eval("""
            const { logBlock } = await import('./pipeline.js');
            const block = logBlock([
              { stage: 'Build', from: 'a', to: 'b', lines: [{ time: 'a', actor: 'implementer round 1', state: 'done', message: 'ok', problem: false }] },
              { stage: 'Approve',from: 'b', to: 'c', lines: [{ time: 'b', actor: 'gate', state: 'failed', message: 'tests failed', problem: true }] },
            ]);
            const groups = find(block, e => e.tag === 'section' && has(e, 'slog'));
            console.log(JSON.stringify({
              groups: groups.length,
              open: groups.map(g => !!g.open),
              dropdowns: find(block, e => e.tag === 'details' || e.tag === 'summary').length,
              summaries: find(block, e => has(e, 'log-heading')).map(text),
              problems: find(block, e => has(e, 'problem')).map(text),
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(2, v.GetProperty("groups").GetInt32());
        Assert.Equal(0, v.GetProperty("dropdowns").GetInt32());
        Assert.Equal("Build a – b", v.GetProperty("summaries")[0].GetString());
        Assert.Contains("tests failed", Assert.Single(v.GetProperty("problems").EnumerateArray()).GetString());
    }

    [Fact]
    public void The_log_block_shows_Open_log_only_on_a_step_with_a_log()
    {
        var r = Eval("""
            const { logBlock } = await import('./pipeline.js');
            const block = logBlock([
              { stage: 'Build', lines: [
                { time: 'a', actor: 'implementer round 1', state: 'done', message: 'ok', logDir: 'runs/7/1-implementer' },
                { time: 'b', actor: 'reviewer round 1', state: 'done', message: 'ok' } ] },
              { stage: 'Approve', lines: [{ time: 'c', actor: 'gate', state: 'failed', message: 'x', problem: true }] },
            ], { key: 'demo', taskId: '7' });
            const noCtx = logBlock([{ stage: 'Approve', lines: [{ time: 'c', actor: 'x', logDir: 'runs/7/1-implementer' }] }]);
            const links = find(block, e => e.attrs['data-action'] === 'open-log');
            console.log(JSON.stringify({ links: links.map(text), noCtx: find(noCtx, e => e.attrs['data-action'] === 'open-log').length,
              rowsWithLink: find(block, e => has(e, 'log-line')).map(row => find(row, e => e.attrs['data-action'] === 'open-log').length) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["Open log"], v.GetProperty("links").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("noCtx").GetInt32());
        Assert.Equal([1, 0, 0], v.GetProperty("rowsWithLink").EnumerateArray().Select(x => x.GetInt32()));
    }

    [Fact]
    public void The_cost_block_shows_the_total_the_rows_and_n_a()
    {
        var r = Eval("""
            const { costBlock } = await import('./pipeline.js');
            const block = costBlock({ total: '$0.2500', inputTokens: 200, outputTokens: 40, cacheTokens: 2020, runsWithoutCost: 1, note: 'API-price equivalent, not a bill.',
              rows: [{ name: 'triage', startedAt: 't1', amount: '$0.2500', inputTokens: 100, outputTokens: 20, cacheReadTokens: 1000, cacheCreationTokens: 10 },
                     { name: 'implementer round 1', startedAt: 't2', amount: 'n/a', inputTokens: 100, outputTokens: 20, cacheReadTokens: 1000, cacheCreationTokens: 10 }] });
            const none = costBlock({ total: 'n/a', rows: [] });
            console.log(JSON.stringify({
              total: find(block, e => e.attrs['data-row'] === 'cost-total').map(text),
              rows: find(block, e => e.attrs['data-row'] === 'cost-run').map(text),
              note: text(block).includes('not a bill'),
              none,
            }));
            """);
        if (r is not { } v) return;
        Assert.Contains("$0.2500", Assert.Single(v.GetProperty("total").EnumerateArray()).GetString());
        var rows = v.GetProperty("rows").EnumerateArray().Select(x => x.GetString()!).ToArray();
        Assert.Equal(2, rows.Length);
        Assert.Contains("n/a", rows[1]);
        Assert.True(v.GetProperty("note").GetBoolean());
        Assert.Equal(JsonValueKind.Null, v.GetProperty("none").ValueKind);
    }

    [Fact]
    public void The_cost_block_shows_the_slice_totals_and_the_task_total_and_unknown_for_a_step_without_usage()
    {
        var r = Eval("""
            const { costBlock } = await import('./pipeline.js');
            const row = (name, slice, tokens, context) => ({ name, startedAt: 't', amount: '$0.01', inputTokens: 1, outputTokens: 1, cacheReadTokens: 0, cacheCreationTokens: 0, slice, tokens, context });
            const withUsage = costBlock({ total: '$0.02', inputTokens: 2, outputTokens: 2, cacheTokens: 0, note: 'n', tokens: '3,000 tokens',
              slices: [{ label: 'Slice 1', tokens: '1,000 tokens', context: '50,000' }, { label: 'Slice 2', tokens: '2,000 tokens', context: 'unknown' }],
              rows: [row('implementer round 1', 1, '1,000 tokens', '50,000'), row('implementer round 2', 2, '2,000 tokens', 'unknown')] });
            const without = costBlock({ total: 'n/a', inputTokens: 0, outputTokens: 0, cacheTokens: 0, note: 'n', tokens: 'unknown',
              slices: [{ label: 'Slice 1', tokens: 'unknown', context: 'unknown' }],
              rows: [row('implementer round 1', 1, 'unknown', 'unknown')] });
            const partial = costBlock({ total: '$0.02', inputTokens: 1, outputTokens: 1, cacheTokens: 0, note: 'n', tokens: '1,000 tokens, incomplete: 1 step unknown',
              slices: [], rows: [row('implementer round 1', null, '1,000 tokens', 'unknown')] });
            const t = (b, sel) => find(b, e => e.attrs['data-row'] === sel).map(text);
            console.log(JSON.stringify({
              total: t(withUsage, 'tokens-total'), slices: t(withUsage, 'tokens-slice'), steps: t(withUsage, 'tokens-step'),
              noneTotal: t(without, 'tokens-total'), noneSlices: t(without, 'tokens-slice'), noneSteps: t(without, 'tokens-step'),
              partial: t(partial, 'tokens-total'),
            }));
            """);
        if (r is not { } v) return;
        string[] Strings(string name) => [.. v.GetProperty(name).EnumerateArray().Select(x => x.GetString()!)];
        Assert.Equal(["Tokens (task total): 3,000 tokens"], Strings("total"));
        Assert.Equal(["Slice 1: 1,000 tokens · context 50,000", "Slice 2: 2,000 tokens · context unknown"], Strings("slices"));
        Assert.Equal(["implementer round 1 (slice 1): 1,000 tokens · context 50,000", "implementer round 2 (slice 2): 2,000 tokens · context unknown"], Strings("steps"));
        Assert.Equal(["Tokens (task total): unknown"], Strings("noneTotal"));
        Assert.Equal(["Slice 1: unknown · context unknown"], Strings("noneSlices"));
        Assert.Equal(["implementer round 1 (slice 1): unknown · context unknown"], Strings("noneSteps"));
        Assert.Equal(["Tokens (task total): 1,000 tokens, incomplete: 1 step unknown"], Strings("partial"));
    }

    [Fact]
    public void Each_cost_run_is_one_row_with_name_date_and_price_and_the_tokens_in_the_tooltip()
    {
        var r = Eval("""
            const { costBlock } = await import('./pipeline.js');
            const block = costBlock({ total: '$1.00', inputTokens: 1, outputTokens: 1, cacheTokens: 1, note: 'API-price equivalent, not a bill.',
              rows: [{ name: 'implementer round 1', startedAt: '2026-11-29 11:50:00 UTC', amount: '$1.00', inputTokens: 100, outputTokens: 20, cacheReadTokens: 1000, cacheCreationTokens: 10 }] });
            const row = find(block, e => e.attrs['data-row'] === 'cost-run')[0];
            console.log(JSON.stringify({
              cells: row.kids.map(c => ({ cls: c.attrs.class || '', text: text(c) })), tip: row.attrs.title,
              blocks: find(row, e => e.tag === 'br' || e.tag === 'div' || e.tag === 'p').length,
              total: find(block, e => e.attrs['data-row'] === 'cost-total').length,
              note: text(block).includes('not a bill'),
            }));
            """);
        if (r is not { } v) return;
        var cells = v.GetProperty("cells").EnumerateArray().Select(c => (Cls: c.GetProperty("cls").GetString()!, Text: c.GetProperty("text").GetString()!)).ToArray();
        Assert.Equal(3, cells.Length);
        Assert.Equal("implementer round 1", cells[0].Text);
        Assert.Contains("29 Nov 11:50", cells[1].Text);
        Assert.Equal("$1.00", cells[2].Text);
        Assert.Equal("100 in · 20 out · 1,010 cache", v.GetProperty("tip").GetString());
        Assert.Equal(1, v.GetProperty("blocks").GetInt32()); // the row itself, nothing nested inside it
        Assert.Equal(1, v.GetProperty("total").GetInt32());
        Assert.True(v.GetProperty("note").GetBoolean());
    }

    [Fact]
    public void Every_log_step_is_always_open_there_is_no_dropdown()
    {
        var r = Eval("""
            const { logBlock } = await import('./pipeline.js');
            const block = logBlock([
              { stage: 'Triage', lines: [{ time: 'a', actor: 'triage', state: 'done', message: 'ok' }] },
              { stage: 'Build',lines: [{ time: 'b', actor: 'implementer', state: 'done', message: 'ok' }] },
              { stage: 'Review', lines: [{ time: 'c', actor: 'reviewer', state: 'running', message: 'x' }] },
            ]);
            console.log(JSON.stringify({ open: find(block, e => e.tag === 'section' && has(e, 'slog')).map(g => g.tag !== 'details'), dropdowns: find(block, e => e.tag === 'details').length }));
            """);
        if (r is not { } v) return;
        Assert.Equal([true, true, true], v.GetProperty("open").EnumerateArray().Select(x => x.GetBoolean()));
        Assert.Equal(0, v.GetProperty("dropdowns").GetInt32());
    }

    // #528
    [Fact]
    public void The_task_page_shows_the_model_from_runs_jsonl_and_default_when_it_is_missing()
    {
        var file = Path.Combine(Path.GetTempPath(), $"runs-{Guid.NewGuid():N}.jsonl");
        try
        {
            File.WriteAllLines(file, [
                """{"role":"triage","model":"claude-haiku-5-5"}""",
                """{"role":"implementer"}""",
                "not json",
                """{"role":"reviewer","model":null}""",
                """{"role":"implementer","model":"claude-opus-5-5"}""",
            ]);

            var models = PipelineRunView.ModelsOf(file);

            Assert.Equal(["triage", "implementer", "reviewer"], models.Select(m => m.Role));
            Assert.Equal(new PipelineStageModel("Triage", "triage", "claude-haiku-5-5"), models[0]);
            Assert.Equal("claude-opus-5-5", models[1].Model);
            Assert.Equal(PipelineRunView.DefaultModel, models[2].Model);
            Assert.Equal("default", models[2].Model);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [Fact]
    public void A_missing_runs_jsonl_gives_no_models() =>
        Assert.Empty(PipelineRunView.ModelsOf(Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.jsonl")));

    [Fact]
    public void A_role_without_a_model_field_reads_default()
    {
        var file = Path.Combine(Path.GetTempPath(), $"runs-{Guid.NewGuid():N}.jsonl");
        try
        {
            File.WriteAllLines(file, ["""{"role":"implementer","ok":true}"""]);

            var model = Assert.Single(PipelineRunView.ModelsOf(file));

            Assert.Equal("default", model.Model);
            Assert.Equal("Build", model.Stage);
        }
        finally
        {
            File.Delete(file);
        }
    }
}
