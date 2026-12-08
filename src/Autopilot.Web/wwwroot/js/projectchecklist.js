// The project checklist (task 321), drawn above the Inbox and Tasks pages of a project until no item is open.
// GET /projects/{key}/checklist derives "done" from state that already exists; "Skip" and "Bring back" are stored per project.
// Task 840: GET .../detect shows what the repository already answers (free, reads only); POST .../setup applies the ticked
// steps. Nothing is written without "Use it" or the dialog's "Set up".
import { get, post } from './api.js';
import { h, clear, toast, busy } from './dom.js';
import { btn } from './buttons.js';

const project = key => `/projects/${encodeURIComponent(key)}`;
const base = key => `${project(key)}/checklist`;
const MARK = { done: 'Done', open: 'To do', skipped: 'Skipped' };
const ANALYSIS_FAILED = ['failed', 'skipped-budget'];
const ASSET_CHOICES = [['none', 'Keep them off'], ['rules', 'Rules only'], ['rules+skills', 'Rules and skills']];
const TEMPLATES = [['branch', 'Branch'], ['commit', 'Commit'], ['pullRequestTitle', 'Pull request']];
const POLL_MS = 3000;

const foundTemplates = naming => (naming ? TEMPLATES.map(([id, label]) => [label, naming[id]]).filter(([, t]) => t?.template) : []);
const allAssetFiles = assets => (assets?.groups ?? []).flatMap(g => g.files.map(f => ({ ...f, group: g.title, locked: g.locked })));
const size = bytes => (bytes < 1024 ? `${bytes} B` : `${Math.round(bytes / 1024)} KB`);

/** The checklist block of a project, or null when there is nothing to show (all items done or skipped, or the read failed). */
export async function projectChecklist(key, {
  read = () => get(base(key)),
  skip = id => post(`${base(key)}/${encodeURIComponent(id)}/skip`),
  restore = id => post(`${base(key)}/${encodeURIComponent(id)}/restore`),
  detect = () => get(`${base(key)}/detect`),
  setup = body => post(`${base(key)}/setup`, body),
  analysis = () => get(`${project(key)}/onboarding/state`),
  wait = ms => new Promise(resolve => setTimeout(resolve, ms)),
} = {}) {
  let view;
  try { view = await read(); } catch { return null; }
  if (!view?.visible) return null;
  const block = h('section', { class: 'card onb-checklist', 'data-part': 'project-checklist', 'aria-label': 'Project checklist' });

  let detection = null;       // the last answer of the free detection
  let detectionError = null;
  let detecting = null;       // its running request
  let run = null;             // the state of the onboarding analysis
  let polling = false;
  let hero = null;
  let asking = false;         // one dialog at a time

  const open = id => view.items.some(i => i.id === id && i.state === 'open');
  const running = () => run?.state === 'running';

  const change = async (button, action, id) => {
    await busy(button, async () => {
      try { show(await action(id)); } catch (e) { toast(e.message, true); }
    });
  };

  function show(next) {
    view = next;
    draw();
    refresh();
  }

  /** The free detection (once per drawn card, again only when an item it covers has no answer yet) and the analysis state. */
  function refresh() {
    if (!view.visible) return;
    const missing = (open('conventions') && !detection?.conventions) || (open('repo-assets') && !detection?.repoAssets);
    if (missing && !detecting && !detectionError) {
      detecting = (async () => {
        try { detection = await detect(); } catch (e) { detectionError = e.message; }
        detecting = null;
        draw();
      })();
      draw();
    }
    if (open('style-rule') && !polling) watch();
  }

  async function watch() {
    polling = true;
    try {
      for (;;) {
        const before = run?.state;
        run = await analysis();
        if (before === 'running' && !running()) view = await read();
        draw();
        if (!running()) break;
        await wait(POLL_MS);
        if (!block.isConnected) break;
      }
    } catch { /* the row stays as it is; the next visit of the page reads again */ }
    polling = false;
  }

  const status = text => h('div', { class: 'onb-detecting', role: 'status', 'data-part': 'checklist-status' }, h('span', { class: 'onb-spin', 'aria-hidden': 'true' }), text);
  const quiet = text => h('div', { class: 'onb-detecting', 'data-part': 'checklist-nothing' }, text);
  const failure = text => h('div', { class: 'onb-error', role: 'alert', 'data-part': 'checklist-error' }, text);
  const found = (...children) => h('div', { class: 'onb-detected', 'data-part': 'checklist-detected' }, ...children);

  /** What a row shows under its detail, and the extra button the detection gives it. */
  function extras(item) {
    const none = { lines: [], action: null };
    if (item.state !== 'open') return none;
    if (item.id === 'style-rule') {
      if (running()) return { lines: [status(run.message)], action: null };
      if (item.proposalId) return none;
      if (run && ANALYSIS_FAILED.includes(run.state)) return { lines: [failure(run.message)], action: null };
      if (run && ['completed', 'stopped-by-limit'].includes(run.state)) return { lines: [quiet(run.message)], action: null };
      return none;
    }
    if (item.id !== 'conventions' && item.id !== 'repo-assets') return none;
    const part = item.id === 'conventions' ? detection?.conventions : detection?.repoAssets;
    if (!part) {
      if (detecting) return { lines: [status(item.id === 'conventions' ? 'Reading the git history…' : 'Looking for agent files…')], action: null };
      return detectionError ? { lines: [failure(detectionError)], action: null } : none;
    }
    if (part.error) return { lines: [failure(part.error)], action: null };
    if (item.id === 'conventions') {
      const templates = foundTemplates(part.naming);
      if (!templates.length) return { lines: [quiet(`Nothing to detect: ${part.naming?.commit?.reason ?? 'no naming pattern was found.'}`)], action: null };
      const use = btn({ label: 'Use it', attrs: { 'data-part': 'checklist-use' } });
      use.addEventListener('click', () => change(use, () => setup({ conventions: true, style: false, repoAssets: null, confirm: true })));
      return {
        lines: templates.map(([label, t]) => found(
          h('span', {}, 'Detected: ', h('b', { class: 'mono' }, t.template), ` (${label.toLowerCase()})`),
          h('span', { class: 'ev' }, t.evidence))),
        action: use,
      };
    }
    const files = allAssetFiles(part.assets);
    if (!files.length) return none;
    const recommended = (ASSET_CHOICES.find(([v]) => v === part.recommended)?.[1] ?? '').toLowerCase();
    const names = files.slice(0, 3).map(f => f.relativePath).join(', ') + (files.length > 3 ? ', …' : '');
    const review = btn({ label: 'Review…', attrs: { 'data-part': 'checklist-review' } });
    review.addEventListener('click', () => openDialog(review, 'repo-assets'));
    return {
      lines: [found(
        h('span', {}, 'Detected: ', h('b', {}, `${files.length} file${files.length === 1 ? '' : 's'}`), ` (${names})`),
        h('span', { class: 'ev' }, `Recommended: ${recommended}. Needs your choice.`))],
      action: review,
    };
  }

  const row = item => {
    const { lines, action } = extras(item);
    const actions = h('div', { class: 'onb-actions' });
    if (item.state === 'open') {
      if (action) actions.append(action);
      const reviews = item.id === 'repo-assets' && action;
      const busyAnalysis = item.id === 'style-rule' && running();
      if (item.link && !reviews && !busyAnalysis) {
        actions.append(h('a', { class: 'bt', href: item.link, 'data-part': 'checklist-open' }, item.proposalId ? 'Open the proposal' : 'Open'));
      }
      const skipButton = btn({ label: 'Skip', attrs: { 'data-part': 'checklist-skip' } });
      skipButton.addEventListener('click', () => change(skipButton, skip, item.id));
      actions.append(skipButton);
    } else if (item.state === 'skipped') {
      const back = btn({ label: 'Bring back', attrs: { 'data-part': 'checklist-restore' } });
      back.addEventListener('click', () => change(back, restore, item.id));
      actions.append(back);
    }
    const detail = h('div', { class: item.state === 'open' && item.proposalId ? 'onb-waiting' : 'muted small' }, item.detail);
    return h('li', { class: `onb-item ${item.state}`, 'data-id': item.id, 'data-state': item.state },
      h('span', { class: 'onb-mark', 'data-part': 'checklist-mark' }, MARK[item.state] ?? item.state),
      h('div', { class: 'onb-text' }, h('b', {}, item.title), running() && item.id === 'style-rule' ? null : detail, ...lines),
      actions);
  };

  function draw() {
    clear(block);
    if (!view.visible) { block.remove(); return; }
    const left = view.items.filter(i => i.state === 'open').length;
    hero = btn({
      label: 'Set up from the repository…', kind: 'primary', disabled: running(), title: running() ? 'The setup is running' : null,
      attrs: { 'data-part': 'checklist-setup' },
    });
    const button = hero;
    button.addEventListener('click', () => openDialog(button));
    block.append(h('div', { class: 'onb-head' },
      h('div', {}, h('h2', {}, 'Finish setting up this project'),
        h('p', { class: 'muted small' }, `${left} of ${view.items.length} still to do. This list goes away when every item is done or skipped.`)),
      button));
    const list = h('ul', { class: 'onb-list' });
    for (const item of view.items) list.append(row(item));
    block.append(list);
  }

  /** The one confirmation dialog. `only` ticks just that step (the row's "Review…"). */
  async function openDialog(opener, only = null) {
    if (asking) return;
    asking = true;
    await busy(opener, async () => {
      if (detecting) await detecting;
      if (open('style-rule')) {
        try { run = await analysis(); } catch { run = null; }
      }
    });

    const step = (id, title, tag, tagKind, ticked, ...rows) => {
      const box = h('input', { type: 'checkbox', id: `onb-step-${id}`, 'data-part': `setup-${id}`, checked: only ? only === id : ticked });
      box.addEventListener('change', () => enable());
      return {
        id, box,
        el: h('div', { class: 'su-step' },
          h('div', { class: 'su-step-head' }, box, h('label', { for: `onb-step-${id}` }, title), h('span', { class: `su-tag ${tagKind}` }, tag)),
          h('div', { class: 'su-rows' }, ...rows)),
      };
    };
    const line = (name, ...value) => h('div', { class: 'su-row' }, h('span', { class: 'k' }, name), h('span', {}, ...value));
    const steps = [];
    let radios = [];

    const naming = open('conventions') ? detection?.conventions : null;
    if (naming?.naming) {
      const any = foundTemplates(naming.naming).length > 0;
      const conventions = step('conventions', 'Conventions', 'Free', 'free', any, ...TEMPLATES.map(([id, label]) => {
        const t = naming.naming[id];
        return t?.template
          ? line(label, h('code', {}, t.template), h('span', { class: 'ev' }, t.evidence))
          : line(label, h('span', { class: 'muted' }, `Not detected; the default stays. ${t?.reason ?? ''}`));
      }));
      if (!any) conventions.box.disabled = true, conventions.box.checked = false;
      steps.push(conventions);
    }

    const style = view.items.find(i => i.id === 'style-rule');
    if (style?.state === 'open' && run && run.state !== 'not-available' && !running()) {
      const e = run.estimate;
      steps.push(step('style-rule', 'Style rule', 'Agent run', 'paid', !style.proposalId,
        line('Estimate', `${e.agentRuns} agent run, at most ${e.maxSteps} steps and ${e.maxTokens.toLocaleString('en-US')} tokens`),
        line('Result', 'A Code style proposal to review on the Knowledge page. Nothing goes into the repository before you accept it.')));
    }

    const assets = open('repo-assets') ? detection?.repoAssets : null;
    if (assets?.assets && allAssetFiles(assets.assets).length > 0) {
      radios = ASSET_CHOICES.map(([value]) => h('input', { type: 'radio', name: 'onb-assets', value, 'data-part': 'setup-asset-choice', checked: value === assets.recommended }));
      steps.push(step('repo-assets', 'Repository assets', 'Your choice', 'person', true,
        h('ul', { class: 'su-files' }, ...allAssetFiles(assets.assets).map(f => h('li', {}, h('code', {}, f.relativePath),
          h('span', { class: 'muted' }, `${f.group}${f.locked ? ' (never used)' : ''} · ${size(f.sizeBytes)}`)))),
        h('fieldset', { class: 'su-radio' }, h('legend', { class: 'small muted' }, 'What may the agent see?'),
          ...ASSET_CHOICES.map(([value, label], i) => h('label', {}, radios[i], ` ${label}`,
            value === assets.recommended ? h('span', { class: 'su-tag free' }, 'Recommended') : null))),
        h('div', { class: 'su-warn' }, assets.assets.warning)));
    }

    const dialog = h('dialog', { class: 'onb-dialog', 'data-part': 'setup-dialog', 'aria-labelledby': 'onb-setup-title' });
    const close = () => {
      asking = false;
      dialog.close();
      dialog.remove();
      (hero && !hero.disabled ? hero : opener).focus();
    };
    const cancel = btn({ label: 'Cancel', attrs: { 'data-part': 'setup-cancel' }, onclick: close });
    const confirm = btn({ label: 'Set up', kind: 'primary', attrs: { 'data-part': 'setup-confirm' } });
    const ticked = id => steps.some(s => s.id === id && s.box.checked);
    function enable() { confirm.disabled = !steps.some(s => s.box.checked); }
    confirm.addEventListener('click', () => busy(confirm, async () => {
      try {
        const next = await setup({
          conventions: ticked('conventions'),
          style: ticked('style-rule'),
          repoAssets: ticked('repo-assets') ? radios.find(r => r.checked)?.value ?? null : null,
          confirm: true,
        });
        close();
        show(next);
      } catch (e) { toast(e.message, true); }
    }));
    dialog.addEventListener('cancel', e => { e.preventDefault(); close(); });
    const problems = [naming?.error, assets?.error].filter(Boolean);
    dialog.append(
      h('h2', { id: 'onb-setup-title' }, 'Set up from the repository'),
      h('p', { class: 'muted small' }, steps.length
        ? 'Autopilot read the repository. Untick what you do not want. Nothing is written until you press Set up.'
        : 'There is nothing to set up from the repository. Open the remaining items one by one.'),
      ...problems.map(failure),
      ...steps.map(s => s.el),
      h('div', { class: 'su-foot' }, cancel, confirm));
    enable();
    document.body.append(dialog);
    dialog.showModal();
    (steps.find(s => !s.box.disabled)?.box ?? cancel).focus();
  }

  draw();
  refresh();
  return block;
}
