import { h, clear, badge, put, toast } from './dom.js';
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
export function publisherCard(draft, savedType, checkUrl = null, base = null) {
  const box = h('section', { class: 'card stack', 'data-part': 'publisher' });
  // Task 1134: the warning of a local publisher on a GitHub project, and the offer to publish drafts made before a remote publisher was saved.
  let status = null;
  let publishing = false;
  async function readStatus() {
    if (!base) return;
    try { status = await get(`${base}/publisher/status`); } catch { status = null; }
    paint();
  }
  async function publishWaiting() {
    publishing = true; paint();
    try {
      const r = await post(`${base}/pool/publish-drafts`);
      const bad = r?.results?.find(x => x.status === 'failed' || x.status === 'refused');
      toast(`Published ${r?.published ?? 0} of ${r?.results?.length ?? 0} waiting drafts.` + (bad ? ' ' + bad.message : ''), !!bad);
    } catch (e) { toast(e?.message || 'Publishing failed.', true); }
    publishing = false;
    await readStatus();
  }
  const statusBlocks = saved => [
    saved === LOCAL && status?.warning
      ? h('div', { class: 'banner warn', role: 'status', 'data-part': 'publisher-local-warning' }, status.warning, ' ', h('b', {}, 'Choose "Push drafts as pull requests to GitHub" below and save.'))
      : null,
    saved !== LOCAL && status?.publishableDrafts > 0
      ? h('div', { class: 'banner info', role: 'status', 'data-part': 'publisher-publish-waiting' },
        `${status.publishableDrafts} draft${status.publishableDrafts === 1 ? ' was' : 's were'} made while drafts stayed on this computer. Nothing is pushed until you click. `,
        h('button', { type: 'button', class: 'bt', 'data-act': 'publish-waiting', disabled: publishing, onclick: publishWaiting }, publishing ? 'Publishing…' : 'Publish waiting drafts'))
      : null,
  ];
  const ado = draft.ado || {};
  const hasConnection = draft.taskSource === ADO || savedType() === ADO;
  let checks = null; // null: not run; 'running'; { lines } or { error }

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
      ...statusBlocks(saved),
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
  readStatus();
  // Settings calls this after a save: the saved type changed, so the status (and the publish offer) is read again.
  box.refresh = readStatus;
  if (savedType() === GITHUB && (draft.publisher ?? GITHUB) === GITHUB) runChecks();
  return box;
}
