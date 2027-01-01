using Autopilot.Core.Tasks;

namespace Autopilot.Web.Tests;

/// <summary>
/// The questions of a task in the Pipeline panel (D-046): every question with the answer it got, one line each; only the
/// open one is expanded with its answer card.
/// </summary>
public sealed class TaskQuestionsTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 10, 0, 0, TimeSpan.Zero);

    private static TaskHistoryEntry Triage(int minute, string label, string reason) =>
        new(minute, 7, LocalTaskService.HistoryKind.Triage, $"Triage: {label} (medium risk).", reason, T0.AddMinutes(minute), false);

    private static TaskComment Comment(int minute, string body) => new(minute, 7, "ipoli", body, T0.AddMinutes(minute), false);

    [Fact]
    public void Each_question_gets_the_first_answer_after_it_and_the_last_one_may_be_open()
    {
        var questions = TaskQuestions.Of(
            [Triage(0, "needs-human", "Split it or not?"), Triage(5, "agent-ready", "Clear now."), Triage(9, "needs-human", "Which path?")],
            [Comment(1, "Unrelated remark."), Comment(2, "Answer to the triage question:\n\nOption A: split it."), Comment(3, "Answer to the triage question:\n\nA second answer.")]);

        Assert.Equal(2, questions.Count);
        Assert.Equal("Split it or not?", questions[0].Question);
        Assert.Equal("Option A: split it.", questions[0].Answer);
        Assert.Equal(T0.AddMinutes(2), questions[0].AnsweredAt);
        Assert.Equal("Which path?", questions[1].Question);
        Assert.Null(questions[1].Answer);
        Assert.Empty(TaskQuestions.Of([Triage(0, "agent-ready", "Clear.")], []));
    }

    [Fact]
    public async Task The_steps_read_lists_the_questions_of_a_local_task()
    {
        await using var ui = new UiFixture();
        await ui.CreateProjectAsync();
        await ui.PostAsync("/api/projects/demo/tasks", new { title = "One", body = "Do it." });
        var tasks = new LocalTaskService(ui.Workspace, "demo");
        tasks.AppendHistory(1, LocalTaskService.HistoryKind.Triage, "Triage: needs-human (low risk).", "Split it or not?");
        tasks.Comment(1, "Answer to the triage question:\n\nOption A: split it.", "ipoli");

        var (_, body) = await ui.GetAsync("/api/projects/demo/tasks/1/steps");

        var q = Assert.Single(body.GetProperty("questions").EnumerateArray());
        Assert.Equal("Split it or not?", q.GetProperty("question").GetString());
        Assert.Equal("Option A: split it.", q.GetProperty("answer").GetString());
        var (_, none) = await ui.GetAsync("/api/projects/demo/tasks/99/steps");
        Assert.Empty(none.GetProperty("questions").EnumerateArray());
    }

    [Fact]
    public void The_panel_lists_answered_questions_on_one_line_and_the_open_one_hangs_under_the_next_step_bar()
    {
        // Task 853: the open question's card is the next-step bar's form, on every tab; the Questions section keeps the answered ones.
        var r = PipelineLiveStepsTests.RunNode("""
            const { detailPanel } = await import('./pipeline.js');
            const card = { detail: { meta: [], result: '-', note: '-' }, stages: [], dots: [], outsideAutopilot: false };
            const steps = { log: [], cost: { rows: [] }, stages: [], live: false, questions: [
              { question: 'Split it or not?', askedAt: '2026-11-29T10:00:00Z', answer: 'Option A: split it.', answeredAt: '2026-11-29T10:02:00Z' },
              { question: 'Which path?', askedAt: '2026-11-29T10:09:00Z', answer: null, answeredAt: null },
            ] };
            const openCard = document.createElement('div'); openCard.setAttribute('data-own', 'answer-card');
            const p = detailPanel('k', { id: 7, title: 't', lastRun: { id: 'r' }, triage: { label: 'needs-human' } }, card, { tab: 'progress' }, () => {}, [], async () => {}, steps, openCard);
            const items = find(p, e => has(e, 'pq'));
            const form = find(p, e => e.attrs['data-part'] === 'next-form')[0];
            console.log(JSON.stringify({
              items: items.map(e => [...e.set].join(' ')),
              answered: text(items[0]),
              formHasCard: find(form, e => e.attrs['data-own'] === 'answer-card').length,
              answeredHasCard: find(items[0], e => e.attrs['data-own'] === 'answer-card').length,
            }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["q pq answered"], v.GetProperty("items").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("Split it or not?", v.GetProperty("answered").GetString());
        Assert.Contains("→ Option A: split it.", v.GetProperty("answered").GetString());
        Assert.Equal(1, v.GetProperty("formHasCard").GetInt32());
        Assert.Equal(0, v.GetProperty("answeredHasCard").GetInt32());
    }

    [Fact]
    public void An_answered_question_waiting_for_triage_gets_no_answer_card_in_the_panel()
    {
        var api = """
            export const get = async url => [
              { id: '7', title: 'T', question: 'Which path?', stale: true, canAnswer: true, answer: 'Option A', options: ['A', 'B'] },
              { id: '8', title: 'U', question: 'Use `x` and **bold** <script>s</script>?', stale: false, canAnswer: true, options: ['Keep `y` <b>z</b>', '**B**'] },
            ];
            export const post = async () => ({}); export const put = async () => ({});
            """;
        var r = PipelineLiveStepsTests.RunNode("""
            const { questionBlock } = await import('./pipeline.js');
            const q = await questionBlock('k', { id: 7 }, () => {});
            q.stop();
            const needs = await import('./needs.js');
            const view = document.createElement('div');
            await needs.render({ view, key: 'k', only: '8' });
            const qd = find(view, e => has(e, 'question'))[0];
            const opts = find(view, e => has(e, 'option'));
            console.log(JSON.stringify({ cards: find(q.element, e => has(e, 'need')).length,
              qCode: find(qd, e => e.tag === 'code').map(text), qStrong: find(qd, e => e.tag === 'strong').map(text), qText: text(qd),
              oCode: find(opts[0], e => e.tag === 'code').map(text), oText: text(opts[0]), oStrong: find(opts[1], e => e.tag === 'strong').map(text),
              tags: find(view, e => e.tag === 'script' || e.tag === 'b').length }));
            """, api);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("cards").GetInt32());
        Assert.Equal(["x"], v.GetProperty("qCode").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["bold"], v.GetProperty("qStrong").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("<script>s</script>", v.GetProperty("qText").GetString());
        Assert.Equal(["y"], v.GetProperty("oCode").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("<b>z</b>", v.GetProperty("oText").GetString());
        Assert.Equal(["B"], v.GetProperty("oStrong").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("tags").GetInt32());
    }

    [Fact]
    public void The_triage_reason_and_a_question_row_are_markdown_and_html_in_them_stays_text()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { triageNotes } = await import('./tasks.js');
            const { questionsSection } = await import('./taskquestions.js');
            const notes = triageNotes({ triage: { label: 'needs-human', risk: 'low', reason: 'Use `x` and **bold** <b>raw</b>\n\nSecond paragraph.' } });
            const reason = find(notes, e => e.attrs['data-part'] === 'triage-reason')[0];
            const head = (t, c) => { const e = document.createElement('h3'); e.append(t, c); return e; };
            // The row title is its own <b>, so the test looks for a raw <b> in the text body only.
            const section = questionsSection([{ question: 'Use `y` and **strong** <b>raw</b>?', answer: 'Yes' }], null, head);
            console.log(JSON.stringify({
              rCode: find(reason, e => e.tag === 'code').map(text), rStrong: find(reason, e => e.tag === 'strong').map(text),
              rB: find(reason, e => e.tag === 'b').length, rText: text(reason), rParas: find(reason, e => e.tag === 'p').length,
              qCode: find(section, e => e.tag === 'code').map(text), qStrong: find(section, e => e.tag === 'strong').map(text),
              qB: find(find(section, e => has(e, 'desc-md'))[0], e => e.tag === 'b').length, qText: text(section) }));
            """, """
            export const get = async () => ({}); export const post = async () => ({}); export const put = async () => ({}); export const del = async () => ({});
            export const upload = async () => ({}); export const api = async () => ({}); export class ApiError extends Error {}
            """);
        if (r is not { } v) return;
        Assert.Equal(["x"], v.GetProperty("rCode").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["bold"], v.GetProperty("rStrong").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("rB").GetInt32());
        Assert.Contains("<b>raw</b>", v.GetProperty("rText").GetString());
        Assert.Equal(2, v.GetProperty("rParas").GetInt32());
        Assert.Contains("y", v.GetProperty("qCode").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("strong", v.GetProperty("qStrong").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(0, v.GetProperty("qB").GetInt32());
        Assert.Contains("<b>raw</b>", v.GetProperty("qText").GetString());
    }

    [Fact]
    public void An_option_button_shows_the_text_of_a_link_and_no_link()
    {
        var api = """
            export const get = async () => [{ id: '8', title: 'U', question: 'Which?', stale: false, canAnswer: true, options: ['See [the docs](https://example.com/d) first', 'B'] }];
            export const post = async () => ({}); export const put = async () => ({});
            """;
        var r = PipelineLiveStepsTests.RunNode("""
            const needs = await import('./needs.js');
            const view = document.createElement('div');
            await needs.render({ view, key: 'k', only: '8' });
            const opt = find(view, e => has(e, 'option'))[0];
            console.log(JSON.stringify({ links: find(opt, e => e.tag === 'a').length, text: text(opt) }));
            """, api);
        if (r is not { } v) return;
        Assert.Equal(0, v.GetProperty("links").GetInt32());
        Assert.Contains("See the docs first", v.GetProperty("text").GetString());
    }

    [Fact]
    public void When_the_last_question_is_answered_the_panel_shows_no_open_box_even_with_a_card_element()
    {
        var r = PipelineLiveStepsTests.RunNode("""
            const { questionsBlock } = await import('./pipeline.js');
            const card = document.createElement('div');
            const answered = questionsBlock([{ question: 'Which path?', answer: 'Option A' }], card);
            const trackerOnly = questionsBlock([], card);
            console.log(JSON.stringify({ answered: find(answered, e => has(e, 'pq')).map(e => [...e.set].join(' ')),
              tracker: find(trackerOnly, e => has(e, 'pq')).map(e => [...e.set].join(' ')) }));
            """);
        if (r is not { } v) return;
        Assert.Equal(["q pq answered"], v.GetProperty("answered").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(["q pq open qopen"], v.GetProperty("tracker").EnumerateArray().Select(x => x.GetString()));
    }

    [Fact]
    public void A_quiet_question_card_with_nothing_to_answer_draws_nothing()
    {
        var api = """
            export const get = async () => [];
            export const post = async () => ({}); export const put = async () => ({});
            """;
        var r = PipelineLiveStepsTests.RunNode("""
            const needs = await import('./needs.js');
            const view = document.createElement('div');
            await needs.render({ view, key: 'k', only: '7', quiet: true, openOnly: true });
            console.log(JSON.stringify({ text: text(view).trim() }));
            """, api);
        if (r is not { } v) return;
        Assert.Equal("", v.GetProperty("text").GetString());
    }
}
