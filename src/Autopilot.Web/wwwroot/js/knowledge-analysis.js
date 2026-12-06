import { get, post } from './api.js';
import { h, clear, toast, ask } from './dom.js';
import { btn } from './buttons.js';

const base = key => `/projects/${encodeURIComponent(key)}/onboarding`;

/** "up to 1 agent run, 30 steps and 200,000 tokens" from the estimate the server returns. */
export function estimateText(e) {
  const runs = Number(e.agentRuns);
  return `up to ${runs} agent ${runs === 1 ? 'run' : 'runs'}, ${e.maxSteps} steps and ${Number(e.maxTokens).toLocaleString('en')} tokens`;
}

/**
 * The explicit analysis action of the Knowledge page: { button, status }. The button (a text button in the page bar)
 * reads the estimate, shows the cost and asks; the start endpoint is called only after the person confirms. Progress
 * goes to `status` (a line under the bar, hidden while empty) and the finished line links to the proposals (onProposals).
 */
export function analysisAction({ key, onProposals, poll = 3000 }) {
  const status = h('p', { class: 'kb-analysis-status', role: 'status', 'aria-live': 'polite', 'data-part': 'kb-analysis-status' });
  const button = btn({ label: 'Analyze the repository…', kind: 'text', title: 'An agent reads the repository and proposes entries. It asks first and shows the cost.',
    attrs: { 'data-part': 'kb-analysis-btn' }, onclick: () => begin() });

  const link = text => btn({ label: text, kind: 'text', attrs: { 'data-part': 'kb-analysis-proposals' }, onclick: () => onProposals?.() });
  const say = (...items) => { clear(status); status.append(...items); status.hidden = !status.textContent; };
  let watching = false;

  function paint(s) {
    button.disabled = s.state === 'running';
    if (s.state === 'running') say(h('span', { class: 'spinner' }), ' The analysis is running in the background. The project can be used meanwhile.');
    else if (s.state === 'completed' || s.state === 'stopped-by-limit') say(`${s.message} `, link('Review the proposals'));
    else if (s.state === 'not-available' || s.state === 'failed' || s.state === 'skipped-budget') say(s.message);
    else say('');
  }

  async function watch() {
    if (watching) return;
    watching = true;
    try {
      for (let i = 0; i < 2000; i++) {
        const s = await get(`${base(key)}/state`);
        paint(s);
        if (s.state !== 'running') return;
        await new Promise(r => setTimeout(r, poll));
      }
    } catch (e) {
      say(`The progress could not be read (${e.message}).`);
    } finally {
      watching = false;
    }
  }

  async function begin() {
    button.disabled = true;
    try {
      const state = await get(`${base(key)}/state`);
      if (state.state === 'running') { paint(state); watch(); return; }
      if (state.state === 'not-available') { paint(state); return; }
      const estimate = await get(`${base(key)}/estimate`);
      const ok = await ask({
        title: 'Analyze the repository?',
        body: [
          h('p', {}, 'An agent reads the repository and proposes knowledge base entries for you to review. It runs in the background and never writes into the repository.'),
          h('p', { 'data-part': 'kb-analysis-estimate' }, 'Estimated cost: ', h('strong', {}, estimateText(estimate)), '.'),
        ],
        confirm: 'Start the analysis',
      });
      if (!ok) return;
      const started = await post(`${base(key)}/start`, { confirm: true });
      paint(started);
      watch();
    } catch (e) {
      say(`The analysis did not start: ${e.message}`);
      toast(e.message, true);
    } finally {
      if (!watching) button.disabled = false;
    }
  }

  // Shows a run that is already going (started earlier or from another tab) without asking anything.
  // A build without the analysis hides the button instead of leaving a line under the bar that nobody can act on.
  get(`${base(key)}/state`).then(s => {
    if (s.state === 'not-available') { button.hidden = true; return; }
    paint(s);
    if (s.state === 'running') watch();
  }, () => {});

  status.hidden = true;
  return { button, status };
}
