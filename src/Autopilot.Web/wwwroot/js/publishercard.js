import { h, clear, badge, put } from './dom.js';
import { get, post } from './api.js';

const LOCAL = 'local';
const ADO = 'azure-devops';
const GITHUB = 'github';

/**
 * "Where drafts go" (task 965): the publisher, chosen on its own. The task source never sets it. `savedType()` is the
 * last saved publisher type; the draft's `publisher` is what the person has picked. A type the page does not know is
 * shown read only and kept on save. Choosing GitHub (ADR 0197) runs the doctor checks of that publisher through
 * `checkUrl` (a POST that returns the check lines) and shows them; "Check again" runs them again.
 */
export function publisherCard(draft, savedType, checkUrl = null, draftsUrl = null) {
  const box = h('section', { class: 'card stack', 'data-part': 'publisher' });
  const ado = draft.ado || {};
  const hasConnection = draft.taskSource === ADO || savedType() === ADO;
  let checks = null; // null: not run; 'running'; { lines } or { error }
  let drafts = null; // where drafts go, read once from draftsUrl (task 1134): { warning, waiting }

  async function runChecks() {
    if (!checkUrl) return;
    checks = 'running';
    paint();
    try { const lines = await post(checkUrl); checks = Array.isArray(lines) ? { lines } : { error: 'The check returned nothing.' }; } catch (e) { checks = { error: e?.message || 'The check could not run.' }; }
    paint();
  }

  function checkBlock() {
    if (!checkUrl || !checks) return null;
    if (checks === 'running') return h('p', { class: 'hint', role: 'status', 'data-part': 'github-checks' }, 'Checking the GitHub remote and gh sign-in…');
    if (checks.error) return h('div', { class: 'banner warn', role: 'status', 'data-part': 'github-checks' }, checks.error);
    return h('div', { class: 'stack', 'data-part': 'github-checks' }, ...checks.lines.map(c =>
      h('div', { class: `check ${c.status}` },
        h('span', { class: 'name' }, c.name), badge(c.status, c.status === 'ok' ? 'ok' : c.status === 'fail' ? 'bad' : c.status === 'warn' ? 'warn' : ''),
        h('div', { class: 'detail' }, c.detail),
        c.fix && c.status !== 'ok' ? h('div', { class: 'fix' }, h('b', {}, 'How to fix: '), c.fix) : null)));
  }

  function paint() {
    clear(box);
    const saved = savedType();
    const picked = draft.publisher ?? saved;
    const name = 'publisher-' + Math.random().toString(36).slice(2, 8);
    const option = (value, label, hint, { disabled = false, hintId } = {}) => {
      const input = h('input', { type: 'radio', name, value, checked: picked === value, disabled, 'aria-describedby': hintId });
      input.addEventListener('change', () => {
        draft.publisher = value;
        if (value === GITHUB) { runChecks(); } else { checks = null; paint(); }
      });
      return h('label', { class: 'radio-line' }, input,
        h('span', {}, h('b', {}, label), saved === value ? [' ', badge('saved', 'info')] : null,
          h('div', { class: 'hint', id: hintId }, hint)));
    };
    const adoOption = hasConnection
      ? option(ADO, 'Push drafts as pull requests to Azure DevOps', `Repository ${ado.repository || 'not set'} in ${ado.project || 'not set'}. Code leaves this computer.`)
      : option(ADO, 'Push drafts as pull requests to Azure DevOps', 'Connect Azure DevOps above first: it needs the organization, project and repository.', { disabled: true, hintId: 'publisher-ado-reason' });
    const githubOption = option(GITHUB, 'Push drafts as pull requests to GitHub',
      'Pushes the task branch to the project remote and opens one pull request, or updates the one that is open. It never marks it ready, approves or merges. Uses your gh sign-in. Code leaves this computer.');
    const other = saved !== LOCAL && saved !== ADO && saved !== GITHUB
      ? h('label', { class: 'radio-line' }, h('input', { type: 'radio', checked: picked === saved, disabled: true, name: name + '-other' }),
        h('span', {}, h('b', {}, `Other: ${saved} (set in autopilot.json)`)))
      : null;
    const leaving = saved === LOCAL && (picked === ADO || picked === GITHUB);
    put(box,
      h('div', { class: 'purpose' }, 'Where a finished draft goes when the gate passes. Changing the task source does not change this.'),
      // The GitHub intake promises a pull request while the publisher is local (same text as `autopilot doctor`).
      saved === LOCAL && drafts?.warning ? h('div', { class: 'banner warn', role: 'status', 'data-part': 'local-publisher-warning' }, drafts.warning) : null,
      saved === LOCAL && drafts?.waiting?.length ? h('p', { class: 'hint', 'data-part': 'waiting-drafts' },
        `${drafts.waiting.length} draft${drafts.waiting.length === 1 ? '' : 's'} stay${drafts.waiting.length === 1 ? 's' : ''} as a local branch, not pushed (${drafts.waiting.map(x => '#' + x).join(', ')}). After you pick a publisher and save, you can publish them.`) : null,
      h('fieldset', {}, h('legend', {}, 'Where drafts go'),
        option(LOCAL, 'Keep drafts on this computer', 'A local branch and a bundle under .autopilot/. Nothing is pushed.'),
        adoOption, githubOption, other),
      picked === GITHUB && checkUrl
        ? h('div', { class: 'row' }, h('button', { type: 'button', class: 'bt g', 'data-act': 'github-check', onclick: runChecks, disabled: checks === 'running' }, 'Check again'))
        : null,
      picked === GITHUB ? checkBlock() : null,
      leaving
        ? h('div', { class: 'banner warn', role: 'status' }, `Drafts will leave this computer. After you save, every draft that passes the gate is pushed to ${picked === GITHUB ? 'GitHub' : 'Azure DevOps'} as a pull request.`)
        : null,
      saved === ADO && picked === ADO && draft.taskSource === LOCAL
        ? h('p', { class: 'hint' }, 'The task source is now local tasks. Drafts still go to Azure DevOps until you pick "Keep drafts on this computer".')
        : null);
  }

  paint();
  if (draftsUrl) {
    get(draftsUrl).then(d => { drafts = d; paint(); }).catch(() => { /* the card works without the hint */ });
  }
  if (savedType() === GITHUB && (draft.publisher ?? GITHUB) === GITHUB) runChecks();
  return box;
}
