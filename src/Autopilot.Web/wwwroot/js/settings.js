import { get, put, post } from './api.js';
import { TRUST_DEFAULT, rulesOf, defaultFor, defaultText, detectedFrom, isDetectedValue, canReset, riskWarnings, confirmGate } from './settingsrules.js';
import { claudeAccountBlock } from './claudeaccount.js';
import { h, clear, toast, busy, badge, ask } from './dom.js';
import { importPanel } from './importpanel.js';
import { modelPanel } from './modelpanel.js';
import { notifyPanel } from './notifypanel.js';
import { settingsNamingBlock } from './naming.js';
import { repoAssetsBlock } from './repoassets.js';
import { STEPS, trustField, runChecks, gateLimitProblems, MODEL_FIELDS, modelsSection, modelIdProblem } from './setupform.js';
import { updateBlock } from './update.js';
import { SECTIONS, STATUS_TEXT, createSettingsModel, getPath, setPath, sectionById } from './settingsmodel.js';

const base = key => `/projects/${encodeURIComponent(key)}`;
const CHIP_KIND = { ok: 'ok', attention: 'warn', notset: '' };

/**
 * The Settings page: a left list of sections, one section on screen at a time. The body of a section is built
 * from the same STEPS components as the setup wizard (setupform.js), and only when the section is opened, so
 * nothing is read or checked for sections nobody looks at. Save is per section (settingsmodel.js).
 */
export async function render({ view, key, refreshState }) {
  const draft = await get(`${base(key)}/setup`);
  const model = createSettingsModel(draft);
  const original = { ...draft };
  let knownModels = null;
  let detected = null; // filled only when "Detect from the repository" is pressed
  let current = SECTIONS[0].id;

  const right = h('div', { class: 'app-right settings-groups' });
  const barBox = h('div', { class: 'set-bar-box', 'aria-live': 'polite' });
  const navButtons = {};
  const nav = h('nav', { class: 'card set-nav', 'aria-label': 'Settings sections' },
    ...SECTIONS.map(s => {
      const chip = h('span', { class: 'set-row-value' });
      const button = h('button', { type: 'button', class: 'set-row', 'data-section': s.id, onclick: () => open(s.id) },
        h('span', { class: 'set-row-name' }, s.title), chip);
      navButtons[s.id] = { button, chip };
      return button;
    }));
  const left = h('div', { class: 'app-left settings-left' }, nav,
    h('p', { class: 'hint' }, 'The same pieces as the setup wizard. Each section is saved on its own.'));
  view.append(h('div', { class: 'settings-page', 'data-page': 'settings' }, h('div', { class: 'app-layout settings-layout' }, left, right)));

  /** Status chips and the dirty mark in the left list. */
  function paintNav() {
    for (const s of SECTIONS) {
      const { button, chip } = navButtons[s.id];
      const status = model.status(s.id);
      button.classList.toggle('current', s.id === current);
      if (s.id === current) button.setAttribute('aria-current', 'true'); else button.removeAttribute('aria-current');
      button.classList.toggle('dirty', model.isDirty(s.id));
      clear(chip);
      chip.append(model.isDirty(s.id) ? '● ' : '', badge(STATUS_TEXT[status], CHIP_KIND[status]));
    }
  }

  /** The unsaved-changes bar: shown only while the open section has changes. */
  function paintBar() {
    clear(barBox);
    paintNav();
    if (!model.isDirty(current)) return;
    const s = sectionById(current);
    const result = h('div');
    for (const w of riskWarnings(current, draft, model.saved())) {
      barBox.append(h('div', { class: 'banner warn', role: 'alert', 'data-risk': w.id }, h('b', {}, `${w.title}. `), w.text, ' You will be asked to confirm when you save.'));
    }
    const save = h('button', { class: 'primary', type: 'button' }, `Save ${s.title}`);
    save.addEventListener('click', () => busy(save, () => saveSection(s.id, result)));
    const undo = h('button', { type: 'button', onclick: () => { model.undo(s.id); open(s.id); } }, 'Undo');
    barBox.append(h('div', { class: 'set-bar', role: 'group', 'aria-label': 'Unsaved changes' },
      h('span', {}, h('b', {}, 'Unsaved changes'), ` in ${s.title}.`), undo, save), result);
  }

  async function saveSection(id, result) {
    clear(result);
    try {
      const problems = id === 'agent'
        ? [...gateLimitProblems(draft, original),
          ...MODEL_FIELDS.map(f => modelIdProblem(f.key, getPath(draft, f.path), knownModels || [])).filter(Boolean)]
        : [];
      if (problems.length) {
        result.append(h('div', { class: 'banner bad' }, h('b', {}, 'Not saved. '), ...problems.map(p => h('div', {}, p))));
        return;
      }
      if (!await confirmGate(id, draft, model.saved(), ask)) return; // a risky switch needs a confirm; no is no save
      await put(`${base(key)}/setup`, model.sectionPayload(id));
      model.markSaved(id);
      await refreshState();
      toast(`Saved ${sectionById(id).title}.`);
      paintBar();
    } catch (e) {
      result.append(h('div', { class: 'banner bad' }, h('b', {}, 'Not saved. '), ...(e.problems || [e.message]).map(p => h('div', {}, p))));
    }
  }

  /** The default hint, the "detected" badge with its reason and the reset link under one setting. */
  function defaultLine(sectionId, rule) {
    const value = getPath(draft, rule.path);
    const line = h('p', { class: 'hint set-default', 'data-default-for': rule.path }, defaultText(rule, detected));
    if (isDetectedValue(rule, value, detected)) {
      line.append(' ', badge('detected', 'info'), h('span', { class: 'muted' }, ` ${detected[rule.path].reason}`));
    }
    if (canReset(rule, value, detected)) {
      line.append(' ', h('button', { type: 'button', class: 'link', 'data-reset': rule.path, onclick: () => {
        setPath(draft, rule.path, defaultFor(rule, detected));
        open(sectionId);
      } }, 'Reset to default'));
    }
    return line;
  }

  /** Adds defaults and badges to the wizard fields of a section and moves the rare ones under "More options". */
  function decorate(sectionId, root) {
    const grid = root.querySelector('.form-grid');
    const more = h('details', { class: 'set-more' }, h('summary', {}, 'More options'));
    for (const rule of rulesOf(sectionId)) {
      const f = [...root.querySelectorAll('label.field')].find(l => { const s = l.querySelector('.lbl'); return s && s.textContent === rule.label; });
      if (!f) continue;
      f.append(defaultLine(sectionId, rule));
      if (rule.more) more.append(f);
    }
    if (grid && more.children.length > 1) grid.append(more);
  }

  /** The trust level's default and the reset link (the Trust fieldset has no label of its own). */
  function trustDefault(sectionId) {
    const line = h('p', { class: 'hint set-default', 'data-default-for': 'trust' }, `Default: ${TRUST_DEFAULT}`);
    if (draft.trust !== TRUST_DEFAULT) {
      line.append(' ', h('button', { type: 'button', class: 'link', 'data-reset': 'trust', onclick: () => { draft.trust = TRUST_DEFAULT; open(sectionId); } }, 'Reset to default'));
    }
    return line;
  }

  /** A step of the wizard as a card; its Check button runs only when pressed. */
  function stepCard(def, sectionId) {
    const results = h('div', { 'aria-live': 'polite' });
    const checkBtn = h('button', { type: 'button' }, 'Check');
    checkBtn.addEventListener('click', () => busy(checkBtn, () => runChecks(def.id, draft, results, { projectKey: key })));
    const detectBtn = rulesOf(sectionId).some(r => r.detectable)
      ? h('button', { type: 'button', 'data-detect': sectionId }, 'Detect from the repository') : null;
    if (detectBtn) {
      detectBtn.addEventListener('click', () => busy(detectBtn, async () => {
        try { detected = detectedFrom(await post('/wizard/analyze', { folder: draft.repositoryFolder })); open(sectionId); }
        catch (e) { toast(e.message, true); }
      }));
    }
    const body = def.build(draft, { mode: 'edit', projectKey: key });
    decorate(sectionId, body);
    return h('section', { class: 'card stack' },
      h('div', { class: 'purpose' }, def.purpose), body,
      def.id === 3 ? [trustField(draft), trustDefault(sectionId)] : null,
      h('div', { class: 'row' }, checkBtn, detectBtn), results);
  }

  async function advancedBody(body) {
    body.append(h('section', { class: 'card' },
      h('p', {}, badge('merged by a person', 'ok'), ' The agent never merges. It ends every run with a draft; a person reviews and merges it in their own tool. This cannot be switched off.')));
    body.append(h('section', { class: 'card stack' },
      h('div', { class: 'purpose' }, 'How the agent names branches, commits and pull request titles. Saved in autopilot.json.'),
      settingsNamingBlock(draft, { projectKey: key })));
    body.append(notifyPanel({ url: `${base(key)}/notifications` }));
    body.append(claudeAccountBlock(key));
    body.append(h('section', { class: 'card stack' },
      h('div', { class: 'purpose' }, 'The repository\'s own agent files that were found, and which of them the agent may see. Nothing changes until you press Save.'),
      repoAssetsBlock(draft, { projectKey: key })));
    body.append(updateBlock());
    await contextEditor(body, key, draft);
  }

  async function open(id) {
    current = id;
    const s = sectionById(id);
    const body = h('div', { class: 'set-group-body' });
    const band = h('h2', { class: 'set-band', id: `settings-${id}`, tabindex: '-1' }, s.title);
    clear(right);
    right.append(h('section', { class: 'set-group', 'aria-labelledby': `settings-${id}` },
      band, h('p', { class: 'set-sentence' }, s.sentence), body));
    right.append(barBox);
    paintBar();
    for (const stepId of s.steps) body.append(stepCard(STEPS.find(d => d.id === stepId), id));
    if (id === 'tasks' && draft.taskSource !== 'local') body.append(importPanel(key));
    if (id === 'agent') {
      if (knownModels === null) {
        try { knownModels = await get('/models/known'); } catch { knownModels = []; /* the selectors then offer Default and Other only */ }
      }
      if (current !== id) return;
      body.append(h('section', { class: 'card stack' },
        h('div', { class: 'purpose' }, 'The model each agent role uses. Saved in autopilot.json; Default leaves the key null, so the claude CLI picks the model.'),
        modelsSection(draft, knownModels, { projectKey: key })), modelPanel({ url: `${base(key)}/models`, level: 'project' }));
    }
    if (id === 'advanced') await advancedBody(body);
  }

  // Any edit in the open section updates the chips and the bar; the inputs write into the draft first.
  const onEdit = () => paintBar();
  right.addEventListener('input', onEdit);
  right.addEventListener('change', onEdit);
  await open(current);
}

async function contextEditor(view, key, draft) {
  const card = h('section', { class: 'card stack' },
    h('p', { class: 'muted' }, 'Rules and background the agent reads before every run, such as architecture notes and conventions. The agent can read them but never change them. They are read from the base branch, so commit them there.'));
  view.append(card);
  const files = await get(`${base(key)}/context`);
  const select = h('select', { 'aria-label': 'Context file' }, [h('option', { value: '' }, files.length ? 'Choose a file' : 'No context files yet'), ...files.map(f => h('option', { value: f }, f))]);
  const newPath = h('input', { type: 'text', class: 'mono', placeholder: 'docs/agent-rules.md', 'aria-label': 'New file path' });
  const editor = h('textarea', { class: 'mono', rows: 14, spellcheck: 'false', 'aria-label': 'File text' });
  const save = h('button', { class: 'primary', type: 'button', disabled: true }, 'Save document');
  let current = null;

  select.addEventListener('change', async () => {
    if (!select.value) return;
    await open(select.value);
  });
  async function open(path) {
    try { const f = await get(`${base(key)}/context/file?path=${encodeURIComponent(path)}`); current = path; editor.value = f.text; save.disabled = false; }
    catch (e) { toast(e.message, true); }
  }
  card.append(
    h('div', { class: 'row' }, select, h('span', { class: 'muted' }, 'or a new file'), newPath, h('button', { type: 'button', onclick: async () => {
      if (!newPath.value.trim()) return;
      current = newPath.value.trim(); editor.value = ''; save.disabled = false; editor.focus();
    } }, 'Start a new document')),
    editor, h('div', {}, save));
  save.addEventListener('click', () => busy(save, async () => {
    try { await put(`${base(key)}/context/file`, { path: current, text: editor.value }); toast(`Saved ${current}.`); }
    catch (e) { toast((e.problems || [e.message]).join(' '), true); }
  }));
  if (!draft.context.length) card.append(h('p', { class: 'hint' }, 'To list a file here, first add its path or folder under "Context documents" in the Access and safety section and save.'));
}
