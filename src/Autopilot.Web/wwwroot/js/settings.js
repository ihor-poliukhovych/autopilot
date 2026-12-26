import { get, put, post } from './api.js';
import { TRUST_DEFAULT, rulesOf, defaultFor, defaultText, detectedFrom, isDetectedValue, canReset, riskWarnings, confirmGate, changedValues } from './settingsrules.js';
import { claudeAccountBlock } from './claudeaccount.js';
import { signInsBlock } from './signins.js';
import { h, clear, toast, busy, badge, ask } from './dom.js';
import { importPanel } from './importpanel.js';
import { connectAzureDevOps } from './connect.js';
import { publisherCard } from './publishercard.js';
import { queryNotSaved } from './adoquery.js';
import { modelPanel } from './modelpanel.js';
import { notifyPanel } from './notifypanel.js';
import { syncLogBlock } from './synclog.js';
import { settingsHistoryBlock } from './settingshistory.js';
import { settingsDeployedBlock } from './settingsdeployed.js';
import { settingsTrustedSitesBlock } from './settingstrusted.js';
import { intakePanel } from './intakepanel.js';
import { adoIntakePanel } from './adointakepanel.js';
import { httpIntakePanel } from './httpintakepanel.js';
import { settingsNamingBlock } from './naming.js';
import { repoAssetsBlock } from './repoassets.js';
import { STEPS, trustField, runChecks, gateLimitProblems, MODEL_FIELDS, modelsSection, modelIdProblem } from './setupform.js';
import { updateBlock } from './update.js';
import { releasesBody } from './releasessettings.js';
import { mcpBody } from './mcpsettings.js';
import { createPoolModel, poolField, poolDefaultText, poolRiskWarnings } from './settingspool.js';
import { buildIndex, search, LABELS } from './settingssearch.js';
import { btn } from './buttons.js';
import { projectChecklist, openItems } from './projectchecklist.js';
import { SECTIONS, STATUS_TEXT, createSettingsModel, getPath, setPath, sectionById } from './settingsmodel.js';

const base = key => `/projects/${encodeURIComponent(key)}`;
const CHIP_KIND = { ok: 'ok', attention: 'warn', notset: '' };
// The project checklist. Not one of SECTIONS: it has no draft fields and nothing to save, and it is listed only while shown.
const SETUP = { id: 'setup', title: 'Setup', sentence: 'What this project still needs a person to look at.', steps: [] };
const sectionFor = id => (id === SETUP.id ? SETUP : sectionById(id));

/**
 * The Settings page: a left list of sections, one section on screen at a time. The body of a section is built
 * from the same STEPS components as the setup wizard (setupform.js), and only when the section is opened, so
 * nothing is read or checked for sections nobody looks at. Save is per section (settingsmodel.js).
 * No Save shows before something changed (#859): then one bar under the section names the changes, with a quiet
 * Discard and one blue Save, and each changed field gets a blue border. The project name is one of those changes.
 */
export async function render({ view, key, rest = [], refreshState, onChecklist = () => {} }) {
  const draft = await get(`${base(key)}/setup`);
  // Settings that are stored and checked but that nothing acts on yet (ADR 0186) are not shown.
  const planned = new Set(await (async () => { try { const list = await get(`${base(key)}/planned-settings`); return Array.isArray(list) ? list : []; } catch { return []; } })());
  const model = createSettingsModel(draft);
  const original = { ...draft };
  let knownModels = null;
  let detected = null; // filled only when "Detect from the repository" is pressed
  // #/p/<key>/settings/<section> opens that section (the Pool header's "Sign in again" link).
  let current = sectionById(rest?.[0]) || rest?.[0] === SETUP.id ? rest[0] : SECTIONS[0].id;
  let poolModel = null; // the pool settings are read only when the Pool section is first opened
  const isDirty = id => (id === SETUP.id ? false : id === 'pool' ? !!poolModel && poolModel.isDirty() : model.isDirty(id));

  const right = h('div', { class: 'app-right settings-groups' });
  const barBox = h('div', { class: 'set-bar-box', 'aria-live': 'polite' });
  const changesBox = h('div', { class: 'set-changes-box', 'aria-live': 'polite' });
  let changesFor = null;
  const navButtons = {};
  const setupChip = h('span', { class: 'set-row-value' });
  const setupRow = h('button', { type: 'button', class: 'set-row', 'data-section': SETUP.id, hidden: true, onclick: () => open(SETUP.id) },
    h('span', { class: 'set-row-name' }, SETUP.title), setupChip);
  const nav = h('nav', { class: 'card set-nav', 'aria-label': 'Settings sections' },
    setupRow,
    ...SECTIONS.map(s => {
      const chip = h('span', { class: 'set-row-value' });
      const button = h('button', { type: 'button', class: 'set-row', 'data-section': s.id, onclick: () => open(s.id) },
        h('span', { class: 'set-row-name' }, s.title), chip);
      navButtons[s.id] = { button, chip };
      return button;
    }));
  // Search: covers every setting (settingssearch.js) and opens the section that holds the chosen one.
  const searchIndex = buildIndex(draft, planned);
  const results = h('ul', { class: 'set-results', role: 'listbox', 'aria-label': 'Search results', hidden: true });
  const searchBox = h('input', { type: 'search', class: 'set-search', placeholder: 'Search all settings', 'aria-label': 'Search all settings', autocomplete: 'off' });
  async function jump(entry) {
    searchBox.value = ''; clear(results); results.hidden = true;
    await open(entry.section);
    const sel = `[data-default-for="${entry.id}"], [data-pool-field="${entry.id.replace(/^pool\./, '')}"]`;
    const hit = right.querySelector(sel);
    const field = hit ? hit.closest('label.field, .field') || hit : right.querySelector('.set-band');
    const more = field && field.closest('details'); if (more) more.open = true;
    if (field) { field.classList.add('set-found'); field.scrollIntoView?.({ block: 'center' }); }
  }
  searchBox.addEventListener('input', () => {
    clear(results);
    const found = search(searchIndex, searchBox.value).slice(0, 8);
    for (const e of found) {
      results.append(h('li', {}, h('button', { type: 'button', class: 'set-result', role: 'option', 'data-setting': e.id, onclick: () => jump(e) },
        h('span', {}, e.label), h('span', { class: 'muted' }, e.sectionTitle))));
    }
    if (searchBox.value.trim() && !found.length) results.append(h('li', { class: 'hint' }, 'No setting matches.'));
    results.hidden = !results.children.length;
  });
  searchBox.addEventListener('keydown', e => { if (e.key === 'Enter') { const first = search(searchIndex, searchBox.value)[0]; if (first) jump(first); } });
  // The display name shown in the switcher and on the home cards; the key (folder names) never changes.
  const nameInput = h('input', { type: 'text', class: 'set-name-input', id: 'project-display-name', maxlength: '80', autocomplete: 'off', value: draft.displayName ?? '' });
  const nameResult = h('div', { 'aria-live': 'polite' });
  // The name has no Save of its own (#859): a change shows in the bar under the section, and its Save renames.
  const nameChanged = () => nameInput.value.trim() !== (original.displayName ?? '').trim();
  async function saveName(result) {
    clear(nameResult);
    const name = nameInput.value.trim();
    if (!name) { result.append(h('div', { class: 'banner bad' }, h('b', {}, 'Not saved. '), 'The project name cannot be empty.')); return false; }
    try {
      await put(`${base(key)}/name`, { displayName: name });
      nameInput.value = name;
      model.setSavedValue('displayName', name); original.displayName = name; // a later section save sends the saved copy, which must not undo the rename
      await refreshState();
      toast('Project renamed.');
      return true;
    } catch (e) { result.append(h('div', { class: 'banner bad' }, h('b', {}, 'Not saved. '), e.message)); return false; }
  }
  nameInput.addEventListener('input', () => paintBar());
  nameInput.addEventListener('keydown', e => { if (e.key === 'Enter') { e.preventDefault(); barBox.querySelector('[data-action="save-settings"]')?.click(); } });
  const nameBlock = h('div', { class: 'card set-name', 'data-block': 'project-name' },
    h('label', { for: 'project-display-name' }, h('b', {}, 'Project name')),
    h('div', { class: 'set-name-row' }, nameInput), nameResult);
  const left = h('div', { class: 'app-left settings-left' }, searchBox, results, nameBlock, nav,
    h('p', { class: 'hint' }, 'The same pieces as the setup wizard. Each section is saved on its own.'));
  view.append(h('div', { class: 'settings-page', 'data-page': 'settings' }, h('div', { class: 'app-layout settings-layout' }, left, right)));

  let checklist = null; // the last view the checklist read or got back from a button
  let checklistBlock = null;
  const setupDone = h('p', { class: 'hint', 'data-part': 'setup-done' }, 'Every setup item is done or skipped.');

  /** The Setup row of the left list: listed while the checklist is shown, or while the person is on it. */
  function paintSetup() {
    const here = current === SETUP.id;
    setupRow.hidden = !checklist?.visible && !here;
    setupRow.classList.toggle('current', here);
    if (here) setupRow.setAttribute('aria-current', 'true'); else setupRow.removeAttribute('aria-current');
    const left = openItems(checklist);
    clear(setupChip);
    if (checklist) setupChip.append(badge(left ? `${left} to do` : 'OK', left ? 'warn' : 'ok'));
    setupDone.hidden = !checklist || checklist.visible;
  }

  /** Reads the checklist again: on the first draw, when Setup is opened and after a save that may close an item. */
  async function loadChecklist() {
    checklistBlock = await projectChecklist(key, {
      onChange: next => { checklist = next; onChecklist(next); paintSetup(); },
      openSection: async id => {
        await open(id);
        const rare = right.querySelector('[data-advanced="rare"]');
        if (rare) rare.open = true; // Naming sits under "Show advanced settings"
      },
    });
  }

  /** Status chips and the dirty mark in the left list. */
  function paintNav() {
    paintSetup();
    for (const s of SECTIONS) {
      const { button, chip } = navButtons[s.id];
      const status = model.status(s.id);
      button.classList.toggle('current', s.id === current);
      if (s.id === current) button.setAttribute('aria-current', 'true'); else button.removeAttribute('aria-current');
      button.classList.toggle('dirty', isDirty(s.id));
      clear(chip);
      chip.append(isDirty(s.id) ? '● ' : '', badge(STATUS_TEXT[status], CHIP_KIND[status]));
    }
  }

  /** The names of the changed fields of the open section, in the order of the section. */
  function changedPaths(id) {
    if (id === SETUP.id) return [];
    if (id === 'pool') return poolModel ? poolModel.dirtyFields().map(k => `pool.${k}`) : [];
    return model.dirtyFields(id);
  }
  const labelOf = path => (path.startsWith('pool.') ? poolField(path.slice(5))?.label : null)
    || rulesOf(current).find(r => r.path === path)?.label || LABELS[path] || path;

  // Fields the person typed in: the fallback for a changed setting whose field has no label to find it by.
  const touched = new Set();
  /** The blue border on each changed field: found by its label, else the fields typed in. */
  function markChanged(paths) {
    for (const el of right.querySelectorAll('.set-changed')) el.classList.toggle('set-changed', false);
    nameInput.classList.toggle('set-changed', nameChanged());
    if (!paths.length) { touched.clear(); return; }
    const fields = [...right.querySelectorAll('label.field, .field')];
    let unmatched = false;
    for (const p of paths) {
      const names = new Set([labelOf(p), LABELS[p]].filter(Boolean));
      const hit = fields.find(f => { const l = f.querySelector('.lbl'); return l && names.has(l.textContent); });
      if (hit) hit.classList.toggle('set-changed', true); else unmatched = true;
    }
    if (unmatched) for (const f of touched) if (right.contains(f)) f.classList.toggle('set-changed', true);
  }

  /**
   * The unsaved-changes bar under the section: shown only once something changed, with one blue Save.
   * The same bar is kept while its text stays the same: a field's change event on blur must not replace the
   * Discard or Save button that the person is clicking.
   */
  let barKey = null;
  function paintBar() {
    paintNav();
    const unsaved = right.querySelector('[data-part="ado-unsaved"]');
    if (unsaved) unsaved.hidden = !queryNotSaved(draft, model.saved());
    const paths = changedPaths(current);
    markChanged(paths);
    const labels = [...new Set([...(nameChanged() ? ['Project name'] : []), ...paths.map(labelOf)])];
    const sectionDirty = labels.length > 0 && isDirty(current);
    const warnings = !sectionDirty ? [] : current === 'pool' ? poolRiskWarnings(poolModel.draft, poolModel.saved()) : riskWarnings(current, draft, model.saved());
    const key = labels.length ? JSON.stringify([current, labels, warnings.map(w => w.id)]) : null;
    if (key !== null && key === barKey && barBox.querySelector('[data-part="set-save-bar"]')) return;
    barKey = key;
    clear(barBox);
    if (!labels.length) return;
    const s = sectionFor(current);
    const result = h('div');
    for (const w of warnings) {
      barBox.append(h('div', { class: 'banner warn', role: 'alert', 'data-risk': w.id }, h('b', {}, `${w.title}. `), w.text, ' You will be asked to confirm when you save.'));
    }
    const save = btn({ label: 'Save', kind: 'primary', attrs: { 'data-action': 'save-settings' } });
    save.addEventListener('click', () => busy(save, async () => {
      clear(result);
      const paths = ['displayName', ...changedPaths(s.id)];
      const snap = () => ({ ...model.saved(), displayName: original.displayName ?? '', pool: poolModel ? poolModel.saved() : {} });
      const before = snap();
      if (nameChanged() && !await saveName(result)) return;
      if (isDirty(s.id)) await saveSection(s.id, result); else paintBar();
      showChanges(s.id, changedValues(paths, before, snap(), p => (p === 'displayName' ? 'Project name' : labelOf(p))));
    }));
    const discard = btn({ label: 'Discard', kind: 'text', attrs: { 'data-action': 'discard-settings' }, onclick: () => {
      nameInput.value = original.displayName ?? '';
      clear(nameResult);
      if (s.id === 'pool') poolModel?.undo(); else if (s.id !== SETUP.id) model.undo(s.id);
      touched.clear();
      open(s.id);
    } });
    const n = labels.length;
    barBox.append(h('div', { class: 'set-bar', role: 'group', 'aria-label': 'Unsaved changes', 'data-part': 'set-save-bar' },
      h('span', {}, `${n} unsaved ${n === 1 ? 'change' : 'changes'}: ${labels.join(', ')}`), discard, save), result);
  }

  /** After a save: every value that changed, with its old and new value. Nothing changed, no list. */
  function showChanges(id, changes) {
    clear(changesBox);
    changesFor = id;
    if (!changes.length) return;
    changesBox.append(h('div', { class: 'card', 'data-part': 'saved-changes' },
      h('b', {}, `Saved ${changes.length} ${changes.length === 1 ? 'change' : 'changes'}:`),
      h('ul', {}, ...changes.map(c => h('li', { 'data-changed': c.path }, h('b', {}, c.label), `: ${c.old} → ${c.new}`)))));
  }

  let publisherBox = null; // the publisher card of the open Tasks section, re-read after a save (task 1134)

  async function saveSection(id, result) {
    clear(result);
    if (id === 'pool') return savePool(result);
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
      touched.clear();
      await put(`${base(key)}/setup`, model.sectionPayload(id));
      model.markSaved(id);
      await refreshState();
      toast(`Saved ${sectionById(id).title}.`);
      paintBar();
      await loadChecklist();
      if (id === 'tasks' && publisherBox?.refresh) await publisherBox.refresh();
    } catch (e) {
      result.append(h('div', { class: 'banner bad' }, h('b', {}, 'Not saved. '), ...(e.problems || [e.message]).map(p => h('div', {}, p))));
    }
  }

  /** Saves the Pool section: only the changed fields, under the names PUT /pool/settings accepts. */
  async function savePool(result) {
    try {
      const problems = poolModel.problems();
      if (problems.length) {
        result.append(h('div', { class: 'banner bad' }, h('b', {}, 'Not saved. '), ...problems.map(p => h('div', {}, p))));
        return;
      }
      if (poolRiskWarnings(poolModel.draft, poolModel.saved()).length) {
        const ok = await ask({ title: 'Confirm a risky setting', confirm: 'Save anyway', danger: true,
          body: poolRiskWarnings(poolModel.draft, poolModel.saved()).map(w => `${w.title}: ${w.text}`).join('\n\n') });
        if (!ok) return;
      }
      await put(`${base(key)}/pool/settings`, poolModel.payload());
      poolModel.markSaved();
      toast('Saved Pool.');
      paintBar();
    } catch (e) {
      result.append(h('div', { class: 'banner bad' }, h('b', {}, 'Not saved. '), ...(e.problems || [e.message]).map(p => h('div', {}, p))));
    }
  }

  /** The Pool body. Read only now, when the section is opened. Edits go to the pool draft; the schedule saves on its own. */
  async function poolBody(body) {
    const [status, schedule, { scheduleBlock }] = await Promise.all([
      get(`${base(key)}/pool/status`), get(`${base(key)}/pool/schedule`), import('./poolunattended.js')]);
    if (current !== 'pool') return;
    const s = status.settings;
    if (!poolModel) poolModel = createPoolModel(s);
    const d = poolModel.draft;
    const maxC = s.maxConcurrency || 4;
    const row = (f, control) => {
      const line = h('p', { class: 'hint set-default', 'data-default-for': `pool.${f.key}` }, poolDefaultText(f));
      if (poolModel.canReset(f.key)) {
        line.append(' ', h('button', { type: 'button', class: 'bt g', 'data-reset': `pool.${f.key}`, onclick: () => { poolModel.reset(f.key); open('pool'); } }, 'Reset to default'));
      }
      return h('label', { class: 'field', 'data-pool-field': f.key }, h('span', { class: 'lbl' }, f.label), control, f.hint ? h('p', { class: 'hint' }, f.hint) : null, line);
    };
    const num = (f, placeholder) => {
      const input = h('input', { type: 'number', inputmode: 'numeric', min: f.min, max: f.max, step: 1, placeholder: placeholder || '' });
      input.value = d[f.key] ?? '';
      input.addEventListener('input', () => { d[f.key] = input.value.trim() === '' ? null : Number(input.value); });
      return input;
    };
    const check = f => {
      const box = h('input', { type: 'checkbox', checked: !!d[f.key] });
      box.addEventListener('change', () => { d[f.key] = box.checked; });
      return box;
    };
    const f = poolField;
    const slider = h('input', { type: 'range', min: 1, max: maxC, step: 1, value: d.concurrency, 'aria-label': 'Agents at once' });
    const sliderOut = h('output', {}, String(d.concurrency));
    slider.addEventListener('input', () => { d.concurrency = Number(slider.value); sliderOut.textContent = slider.value; });
    const overlap = h('select', {}, [['off', 'Never wait'], ['serial-list', 'Hot files only'], ['strict', 'Any shared path']]
      .map(([v, t]) => h('option', { value: v, selected: v === d.overlap }, t)));
    overlap.addEventListener('change', () => { d.overlap = overlap.value; });
    const serial = h('textarea', { rows: 4, class: 'mono', spellcheck: 'false' });
    serial.value = (d.serialPaths || []).join('\n');
    serial.addEventListener('input', () => { d.serialPaths = serial.value.split(/[\r\n,]+/).map(p => p.trim()).filter(Boolean); });
    const sched = scheduleBlock(key, s, schedule, () => open('pool'));
    const more = h('details', { class: 'set-more' }, h('summary', {}, 'More options'),
      row(f('masterEnabled'), check(f('masterEnabled'))), row(f('overlap'), overlap), row(f('serialPaths'), serial), row(f('selfCheckMinutes'), num(f('selfCheckMinutes'))), row(f('taskSignalNoCommitHours'), num(f('taskSignalNoCommitHours'))),
      row(f('maxCpuPercent'), num(f('maxCpuPercent'))), row(f('maxMemoryPercent'), num(f('maxMemoryPercent'))));
    body.append(h('section', { class: 'card stack' },
      h('div', { class: 'purpose' }, 'A change applies to the next task. Working agents finish first.'),
      h('div', { class: 'form-grid' },
        row(f('concurrency'), h('span', { class: 'row' }, slider, sliderOut, h('span', { class: 'muted' }, `of ${maxC}`))),
        row(f('unattended'), check(f('unattended'))),
        h('div', { class: 'field', 'data-pool-field': 'schedule' }, h('span', { class: 'lbl' }, 'Schedule'), sched.row, sched.form),
        row(f('maxAgentRuns'), num(f('maxAgentRuns'), 'no limit')),
        row(f('stopAtUsagePercent'), num(f('stopAtUsagePercent'), '80')),
        row(f('integrationEnabled'), check(f('integrationEnabled'))),
        more)));
  }

  /** The default hint, the "detected" badge with its reason and the reset link under one setting. */
  function defaultLine(sectionId, rule) {
    const value = getPath(draft, rule.path);
    const line = h('p', { class: 'hint set-default', 'data-default-for': rule.path }, defaultText(rule, detected));
    if (isDetectedValue(rule, value, detected)) {
      line.append(' ', badge('detected', 'info'), h('span', { class: 'muted' }, ` ${detected[rule.path].reason}`));
    }
    if (canReset(rule, value, detected)) {
      line.append(' ', h('button', { type: 'button', class: 'bt g', 'data-reset': rule.path, onclick: () => {
        setPath(draft, rule.path, defaultFor(rule, detected));
        open(sectionId);
      } }, 'Reset to default'));
    }
    return line;
  }

  /** Adds defaults and badges to the wizard fields of a section and moves the rare ones under "More options". */
  function decorate(sectionId, root) {
    const grid = root.matches('.form-grid') ? root : root.querySelector('.form-grid');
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
      line.append(' ', h('button', { type: 'button', class: 'bt g', 'data-reset': 'trust', onclick: () => { draft.trust = TRUST_DEFAULT; open(sectionId); } }, 'Reset to default'));
    }
    return line;
  }

  /** Says that the import reads the saved query while the page shows another; paintBar shows and hides it. */
  function unsavedQueryNotice() {
    const result = h('div');
    const save = h('button', { type: 'button', class: 'bt', 'data-action': 'save-query' }, 'Save');
    save.addEventListener('click', () => busy(save, () => saveSection('tasks', result)));
    const notice = h('div', { class: 'banner warn', role: 'status', 'data-part': 'ado-unsaved' },
      h('span', {}, 'Not saved yet: the import still uses the saved query. '), save, result);
    notice.hidden = !queryNotSaved(draft, model.saved());
    return notice;
  }

  /** A step of the wizard as a card; its Check button runs only when pressed. */
  function stepCard(def, sectionId) {
    const results = h('div', { 'aria-live': 'polite' });
    // Quiet helpers (#859): they must not look like Save.
    const checkBtn = h('button', { type: 'button', class: 'bt g', 'data-action': 'check' }, 'Check');
    checkBtn.addEventListener('click', () => busy(checkBtn, () => runChecks(def.id, draft, results, { projectKey: key })));
    const detectBtn = rulesOf(sectionId).some(r => r.detectable)
      ? h('button', { type: 'button', class: 'bt g', 'data-detect': sectionId }, 'Detect from the repository') : null;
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
      def.id === 3 && !planned.has('trust') ? [trustField(draft), trustDefault(sectionId)] : null,
      def.id === 4 ? unsavedQueryNotice() : null,
      h('div', { class: 'row' }, checkBtn, detectBtn), results);
  }

  /** Context and skills: the repository's agent files and the context documents. */
  async function contextBody(body) {
    body.append(h('section', { class: 'card stack' },
      h('div', { class: 'purpose' }, 'The repository\'s own agent files that were found, and which of them the agent may see. Nothing changes until you press Save.'),
      repoAssetsBlock(draft, { projectKey: key })));
    body.append(kbStorageCard(draft));
    body.append(kbFolderCard(draft, key));
    await contextEditor(body, key, draft);
  }

  /** Advanced: everything rare, collapsed until opened, with a raw JSON view for experts. */
  function advancedBody(body) {
    body.append(h('section', { class: 'card' },
      h('p', {}, badge('merged by a person', 'ok'), ' The agent never merges. It ends every run with a draft; a person reviews and merges it in their own tool. This cannot be switched off.')));
    const rare = h('details', { class: 'set-more set-advanced', 'data-advanced': 'rare' }, h('summary', {}, 'Show advanced settings'));
    rare.append(h('section', { class: 'card stack' },
      h('div', { class: 'purpose' }, 'How the agent names branches, commits and pull request titles. Saved in autopilot.json.'),
      settingsNamingBlock(draft, { projectKey: key })));
    rare.append(notifyPanel({ url: `${base(key)}/notifications` }));
    rare.append(syncLogBlock(key));
    rare.append(updateBlock());
    const area = h('textarea', { class: 'mono', rows: 14, spellcheck: 'false', 'aria-label': 'Advanced settings as JSON' });
    area.value = model.rawJson();
    const result = h('div', { 'aria-live': 'polite' });
    const apply = h('button', { type: 'button', class: 'bt', 'data-raw-apply': 'true' }, 'Apply JSON');
    apply.addEventListener('click', () => {
      clear(result);
      const r = model.applyRawJson(area.value);
      if (!r.ok) { result.append(h('div', { class: 'banner bad' }, ...r.problems.map(p => h('div', {}, p)))); return; }
      paintBar();
      area.value = model.rawJson();
      result.append(h('p', { class: 'hint' }, 'Applied. Press Save to keep it.'));
    });
    body.append(settingsTrustedSitesBlock(key));
    body.append(settingsDeployedBlock(key));
    body.append(settingsHistoryBlock(key));
    body.append(rare, h('details', { class: 'set-more set-raw', 'data-advanced': 'raw' }, h('summary', {}, 'Raw JSON'),
      h('section', { class: 'card stack' },
        h('div', { class: 'purpose' }, 'The Advanced settings as JSON, for experts. Settings of other sections are edited in their own section.'),
        area, h('div', { class: 'row' }, apply), result)));
  }

  async function open(id, { checklistIsFresh = false } = {}) {
    current = id;
    const s = sectionFor(id);
    const body = h('div', { class: 'set-group-body' });
    const band = h('h2', { class: 'set-band', id: `settings-${id}`, tabindex: '-1' }, s.title);
    clear(right);
    right.append(h('section', { class: 'set-group', 'aria-labelledby': `settings-${id}` },
      band, h('p', { class: 'set-sentence' }, s.sentence), body));
    right.append(barBox, changesBox);
    if (changesFor !== id) clear(changesBox);
    paintBar();
    if (id === SETUP.id) {
      if (!checklistIsFresh) await loadChecklist();
      if (current !== id) return;
      if (checklist?.visible && checklistBlock) body.append(checklistBlock);
      else if (checklist) body.append(setupDone);
      else body.append(h('div', { class: 'banner bad' }, 'The setup checklist could not be read.'));
      // The last Skip removes the block: the line below it then says why the section is empty.
      if (checklist?.visible) body.append(setupDone);
    }
    if (id === 'tasks') {
      const ado = draft.ado || {};
      const where = draft.taskSource === 'azure-devops'
        ? `Azure DevOps: ${ado.organizationUrl || 'organization not set'} / ${ado.project || 'project not set'}`
        : 'Local tasks, written in this tool';
      body.append(h('section', { class: 'card', 'data-current-source': 'true' },
        h('p', {}, h('b', {}, 'Current source: '), where)));
      if (draft.taskSource === 'local') {
        body.append(h('section', { class: 'card', 'data-connect-panel': 'true' },
          connectAzureDevOps(draft, { onSourceChange: () => open(id) })));
      }
    }
    if (id === 'tasks') {
      publisherBox = publisherCard(draft, () => model.saved().publisher, `${base(key)}/publisher/github-check`, base(key));
      body.append(publisherBox);
    }
    for (const stepId of s.steps) body.append(stepCard(STEPS.find(d => d.id === stepId), id));
    if (id === 'tasks' && draft.taskSource !== 'local') body.append(importPanel(key));
    if (id === 'tasks' && draft.taskSource === 'azure-devops') body.append(adoIntakePanel({ url: `${base(key)}/intake-ado` }));
    if (id === 'tasks' && draft.taskSource === 'local') body.append(intakePanel({ url: `${base(key)}/intake-github` }));
    if (id === 'tasks' && draft.taskSource === 'local') body.append(httpIntakePanel({ url: `${base(key)}/intake-http` }));
    if (id === 'agent') {
      if (knownModels === null) {
        try { knownModels = await get('/models/known'); } catch { knownModels = []; /* the selectors then offer Default and Other only */ }
      }
      if (current !== id) return;
      body.append(h('section', { class: 'card stack' },
        h('div', { class: 'purpose' }, 'The model each agent role uses. Saved in autopilot.json; Default leaves the key null, so the claude CLI picks the model.'),
        modelsSection(draft, knownModels, { projectKey: key })), modelPanel({ url: `${base(key)}/models`, level: 'project' }));
    }
    if (id === 'pool') {
      try { await poolBody(body); } catch (e) { body.append(h('div', { class: 'banner bad' }, `The pool settings could not be read: ${e.message}`)); }
      paintBar();
    }
    if (id === 'releases') {
      try { await releasesBody(body, key); } catch (e) { body.append(h('div', { class: 'banner bad' }, `The releases could not be read: ${e.message}`)); }
    }
    if (id === 'mcp') {
      try { await mcpBody(body, key, draft); } catch (e) { body.append(h('div', { class: 'banner bad' }, `The MCP servers could not be read: ${e.message}`)); }
    }
    if (id === 'signin') body.append(claudeAccountBlock(key), signInsBlock());
    if (id === 'context') await contextBody(body);
    if (id === 'advanced') advancedBody(body);
  }

  // Any edit in the open section updates the chips and the bar; the inputs write into the draft first.
  const onEdit = ev => {
    const field = ev?.target?.closest?.('label.field, .field');
    if (field) touched.add(field);
    paintBar();
  };
  right.addEventListener('input', onEdit);
  right.addEventListener('change', onEdit);
  // A bare #/p/<key>/settings opens Setup while the checklist has something to show; Setup reads it itself.
  if (!rest?.[0]) { await loadChecklist(); if (checklist?.visible) current = SETUP.id; }
  else if (current !== SETUP.id) await loadChecklist();
  await open(current, { checklistIsFresh: !rest?.[0] });
  // #/p/<key>/settings/pool/<field>: open More options when the field is there, scroll to it and focus its input.
  if (current === 'pool' && rest?.[1] && poolField(rest[1])) {
    const row = right.querySelector(`[data-pool-field="${rest[1]}"]`);
    if (row) {
      const more = row.closest('details'); if (more) more.open = true;
      row.scrollIntoView?.({ block: 'center' });
      row.querySelector('input, select, textarea')?.focus();
    }
  }
}

/** Where the project's knowledge entries are kept (kb.storage, ADR 0118). Saved with the section. */
function kbStorageCard(draft) {
  const select = h('select', { 'aria-label': 'Where knowledge is kept', 'data-field': 'kb.storage' },
    h('option', { value: 'repository' }, 'In the repository: a branch and a pull request'),
    h('option', { value: 'workspace' }, 'In the Autopilot workspace: saved at once, nothing pushed'));
  select.value = draft.kb?.storage === 'workspace' ? 'workspace' : 'repository';
  select.addEventListener('change', () => { if (!draft.kb || typeof draft.kb !== 'object') draft.kb = {}; draft.kb.storage = select.value; });
  return h('section', { class: 'card stack', 'data-part': 'kb-storage' },
    h('h3', {}, 'Where knowledge is kept'),
    h('div', { class: 'purpose' }, 'Entries kept in the workspace are given to the agents next to the repository entries; one at the same path wins. Changing this does not move existing entries.'),
    select);
}

/**
 * A knowledge folder of the person's choice (kb.folder, ADR 0274): a full path on this computer. Saved with the section by the
 * page's Save bar. The hint comes from the read-only folder-check when the field loses focus with a changed value.
 */
function kbFolderCard(draft, key) {
  const original = typeof draft.kb?.folder === 'string' ? draft.kb.folder : '';
  const input = h('input', { type: 'text', class: 'mono', id: 'kb-folder-input', 'data-field': 'kb.folder', placeholder: 'C:\\Users\\me\\notes or /home/me/notes', autocomplete: 'off', spellcheck: 'false', value: original });
  const hint = h('p', { class: 'hint', id: 'kb-folder-hint', 'data-part': 'kb-folder-hint' });
  const status = h('div', { 'data-part': 'kb-folder-status' });
  const clearRow = h('div', { class: 'row' });
  let checked = original;
  let asked = 0;

  const notSet = 'Not set: the project uses only its own knowledge and the workspace home folder.';
  const setDraft = value => {
    if (!draft.kb || typeof draft.kb !== 'object') draft.kb = {};
    if (value) draft.kb.folder = value;
    else if (original) draft.kb.folder = null;
    else delete draft.kb.folder;
  };
  const redraw = () => {
    clear(clearRow);
    if (input.value.trim()) clearRow.append(h('button', { type: 'button', class: 'bt g', 'data-part': 'kb-folder-clear', onclick: () => { input.value = ''; setDraft(''); checked = ''; hint.textContent = notSet; clear(status); invalid(null); redraw(); input.focus?.(); } }, 'Clear'));
  };
  const invalid = problem => {
    if (problem) {
      input.setAttribute('aria-invalid', 'true');
      input.setAttribute('aria-describedby', 'kb-folder-problem');
      clear(status).append(h('p', { class: 'small', id: 'kb-folder-problem', 'data-part': 'kb-folder-problem', style: 'color: var(--red)' }, problem));
    } else {
      input.removeAttribute('aria-invalid');
      input.setAttribute('aria-describedby', 'kb-folder-hint');
    }
  };
  const plural = (n, one, many) => `${n} ${n === 1 ? one : many}`;
  async function check() {
    const value = input.value.trim();
    const mine = ++asked;
    if (!value) { hint.textContent = notSet; clear(status); invalid(null); return; }
    let r;
    try { r = await post(`${base(key)}/kb/folder-check`, { path: value }); }
    catch (e) { if (mine === asked) hint.textContent = e.message; return; }
    if (mine !== asked) return;
    clear(status);
    invalid(r.ok ? null : r.problem);
    if (!r.ok) { hint.textContent = ''; return; }
    if (!r.exists) {
      hint.textContent = '';
      status.append(h('div', { class: 'banner', role: 'status', 'data-part': 'kb-folder-missing' },
        `The folder ${value} was not found. You can still save it: the Knowledge page warns, and runs go on without it.`));
      return;
    }
    hint.textContent = `Found ${plural(r.files, 'file', 'files')} in ${plural(r.folders, 'folder', 'folders')}; ${r.empty} ${r.empty === 1 ? 'file is' : 'files are'} empty and ${r.empty === 1 ? 'is' : 'are'} not given to agents.`;
  }
  input.addEventListener('input', () => { setDraft(input.value.trim()); redraw(); });
  input.addEventListener('blur', () => { if (input.value.trim() !== checked) { checked = input.value.trim(); check(); } });
  hint.textContent = original ? '' : notSet;
  redraw();
  if (original) check();

  return h('section', { class: 'card stack', 'data-part': 'kb-folder' },
    h('h3', {}, 'Your knowledge folder'),
    h('div', { class: 'purpose' }, 'A folder on this computer with Markdown files. Its entries are shown on the Knowledge page and given to the agents after the project\'s own entries. Agents only read it; only you can set it here.'),
    h('div', {}, h('label', { for: 'kb-folder-input', class: 'small' }, h('b', {}, 'Folder (a full path)')), input, status, hint),
    clearRow);
}

async function contextEditor(view, key, draft) {
  const card = h('section', { class: 'card stack' },
    h('p', { class: 'muted' }, 'Rules and background the agent reads before every run, such as architecture notes and conventions. The agent can read them but never change them. They are read from the base branch, so commit them there.'));
  view.append(card);
  const files = await get(`${base(key)}/context`);
  const select = h('select', { 'aria-label': 'Context file' }, [h('option', { value: '' }, files.length ? 'Choose a file' : 'No context files yet'), ...files.map(f => h('option', { value: f }, f))]);
  const newPath = h('input', { type: 'text', class: 'mono', placeholder: 'docs/agent-rules.md', 'aria-label': 'New file path' });
  const editor = h('textarea', { class: 'mono', rows: 14, spellcheck: 'false', 'aria-label': 'File text' });
  // Like the rest of the page, Save shows only once the text changed (#859).
  const save = h('button', { class: 'bt p', type: 'button', hidden: true }, 'Save document');
  let current = null;

  select.addEventListener('change', async () => {
    if (!select.value) return;
    await open(select.value);
  });
  async function open(path) {
    try { const f = await get(`${base(key)}/context/file?path=${encodeURIComponent(path)}`); current = path; editor.value = f.text; save.hidden = true; }
    catch (e) { toast(e.message, true); }
  }
  card.append(
    h('div', { class: 'row' }, select, h('span', { class: 'muted' }, 'or a new file'), newPath, h('button', { type: 'button', class: 'bt', onclick: async () => {
      if (!newPath.value.trim()) return;
      current = newPath.value.trim(); editor.value = ''; save.hidden = false; editor.focus();
    } }, 'Start a new document')),
    editor, h('div', {}, save));
  editor.addEventListener('input', () => { if (current) save.hidden = false; });
  save.addEventListener('click', () => busy(save, async () => {
    try { await put(`${base(key)}/context/file`, { path: current, text: editor.value }); toast(`Saved ${current}.`); save.hidden = true; }
    catch (e) { toast((e.problems || [e.message]).join(' '), true); }
  }));
  if (!draft.context.length) card.append(h('p', { class: 'hint' }, 'To list a file here, first add its path or folder under "Context documents" in the Access and safety section and save.'));
}
