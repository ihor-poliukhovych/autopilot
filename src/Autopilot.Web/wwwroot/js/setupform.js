// The setup steps, shared by the add-project wizard (one step at a time) and the settings page (all at once).
import { get, post } from './api.js';
import { h, clear, put, field, badge, toast, busy } from './dom.js';
import { contextPicker } from './contextpicker.js';
import { pipelineField } from './pipelinechoice.js';
import { notWritable } from './pathcover.js';

const getPath = (obj, path) => path.split('.').reduce((o, k) => (o == null ? o : o[k]), obj);
function setPath(obj, path, value) {
  const keys = path.split('.');
  const last = keys.pop();
  keys.reduce((o, k) => o[k], obj)[last] = value;
}

function text(draft, path, { mono = false, placeholder = '', type = 'text', onchange } = {}) {
  const input = h('input', { type, class: mono ? 'mono' : '', placeholder, autocomplete: 'off', spellcheck: 'false' });
  input.value = getPath(draft, path) ?? '';
  input.addEventListener('input', () => { setPath(draft, path, input.value); if (onchange) onchange(input.value); });
  return input;
}
function lines(draft, path, rows = 5) {
  const area = h('textarea', { class: 'mono', rows, spellcheck: 'false' });
  area.value = (getPath(draft, path) || []).join('\n');
  area.addEventListener('input', () => setPath(draft, path, area.value.split('\n').map(s => s.trim()).filter(Boolean)));
  return area;
}
function number(draft, path, min = 1) {
  const input = h('input', { type: 'number', min, step: 1 });
  input.value = getPath(draft, path);
  input.addEventListener('input', () => setPath(draft, path, Number(input.value)));
  return input;
}
/** The two merge gate size limits (test files and test lines do not count): the draft property, the config name, the label, the default and the range allowed when saving. */
export const GATE_LIMITS = [
  { path: 'maxFilesChanged', name: 'gate.maxFilesChanged', label: 'Most files changed (tests not counted)', def: 6, min: 1, max: 200,
    example: 'For example, a front-end change to a component, its template, its style and two translation files is already 5 files.' },
  { path: 'maxSourceLinesChanged', name: 'gate.maxSourceLinesChanged', label: 'Most source lines changed (tests not counted)', def: 150, min: 10, max: 5000,
    example: 'Added and removed lines both count.' },
];

/**
 * Problems with the limits the person changed, in plain words. A value equal to the one the page loaded is not
 * checked, so an old config with an out-of-range limit can still be saved. `original` is the draft as loaded.
 */
export function gateLimitProblems(draft, original) {
  const problems = [];
  for (const l of GATE_LIMITS) {
    const value = draft[l.path];
    if (original && value === original[l.path]) continue;
    if (typeof value !== 'number' || !Number.isFinite(value) || !Number.isInteger(value)) problems.push(`${l.name} must be a whole number.`);
    else if (value < l.min || value > l.max) problems.push(`${l.name} must be between ${l.min} and ${l.max}.`);
  }
  const tests = draft.maxTestLinesChanged;
  if (tests != null && !(original && tests === original.maxTestLinesChanged)) {
    if (typeof tests !== 'number' || !Number.isFinite(tests) || !Number.isInteger(tests)) problems.push('gate.maxTestLinesChanged must be a whole number.');
    else if (tests < 10 || tests > 20000) problems.push('gate.maxTestLinesChanged must be between 10 and 20000, or empty for no limit.');
  }
  return problems;
}

/** The built-in gate presets (autopilot.json may add more under gate.presets): files, source lines, test lines. */
export const GATE_PRESETS = {
  small: { maxFilesChanged: 3, maxSourceLinesChanged: 80, maxTestLinesChanged: 400 },
  normal: { maxFilesChanged: 6, maxSourceLinesChanged: 150, maxTestLinesChanged: null },
  large: { maxFilesChanged: 15, maxSourceLinesChanged: 600, maxTestLinesChanged: 2000 },
};

/** The test lines limit: empty means tests are not limited. */
function testLimitField(draft) {
  const input = h('input', { type: 'number', step: 1, 'aria-label': 'Most test lines changed', 'data-role': 'maxTestLinesChanged' });
  input.value = draft.maxTestLinesChanged ?? '';
  input.addEventListener('input', () => { draft.maxTestLinesChanged = input.value === '' ? null : Number(input.value); });
  return { input, el: field('Most test lines changed', input,
    'Empty (the default) means test lines are not limited. Allowed when saving: whole numbers from 10 to 20000. Added and removed lines both count.') };
}

/** Preset name plus the three limits. Choosing a built-in preset fills the three limits; they stay editable. */
function gateLimitFields(draft) {
  const test = testLimitField(draft);
  const inputs = {};
  const rows = GATE_LIMITS.map(l => {
    const f = limitField(draft, l);
    inputs[l.path] = f.input;
    return f.el;
  });
  const preset = h('input', { type: 'text', list: 'gate-presets', 'aria-label': 'Gate preset', 'data-role': 'gatePreset', placeholder: 'none' });
  preset.value = draft.gatePreset ?? '';
  preset.addEventListener('input', () => {
    draft.gatePreset = preset.value.trim();
    const p = GATE_PRESETS[draft.gatePreset.toLowerCase()];
    if (!p) return;
    for (const l of GATE_LIMITS) { draft[l.path] = p[l.path]; inputs[l.path].value = p[l.path]; }
    draft.maxTestLinesChanged = p.maxTestLinesChanged;
    test.input.value = p.maxTestLinesChanged ?? '';
  });
  const list = h('datalist', { id: 'gate-presets' }, ...Object.keys(GATE_PRESETS).map(n => h('option', { value: n })));
  return [
    field('Gate preset', h('div', {}, preset, list),
      'A named set of the three limits: small (3 files, 80 source lines, 400 test lines), normal (6, 150, no test limit) or large (15, 600, 2000), or a name from gate.presets in autopilot.json. ' +
      'Choosing one fills the limits below; you can still change them. A task can override all of this with a "Gate: files=N source=N tests=N" line at the top of its text.'),
    ...rows, test.el,
  ];
}

function limitField(draft, l) {
  const input = h('input', { type: 'number', step: 1, 'aria-label': l.label });
  input.value = draft[l.path];
  const loaded = draft[l.path];
  input.addEventListener('input', () => { draft[l.path] = input.value === '' ? NaN : Number(input.value); });
  return { input, el: field(l.label, input,
    `Default ${l.def}. Current value ${loaded}. Allowed when saving: whole numbers from ${l.min} to ${l.max}. ` +
    `A change over this limit is stopped by the gate and goes to a person (needs-human) instead of becoming a draft for review. ${l.example} ` +
    'A larger limit loosens this review check: bigger changes pass the gate without a closer look, and the change is recorded in the history. ' +
    'Press Check to compare the limit with the recent merged changes of this repository.') };
}

/** Help of "Changed source code must come with a test change", with an example of what it blocks. */
export const TEST_CHANGE_HELP =
  'When this is on, a change that touches files outside the test files must also add or change a test file, or it goes to a person (needs-human). ' +
  'For example, a change that only edits a stylesheet (button.css) or only a template (button.html) touches no test file, so it is blocked. ' +
  'Turn it off if such changes are common in this repository.';

function check(draft, path, label, hint) {
  const box = h('input', { type: 'checkbox' });
  box.checked = !!getPath(draft, path);
  box.addEventListener('change', () => setPath(draft, path, box.checked));
  return h('label', { class: 'radio-line' }, box, h('span', {}, label, hint ? h('div', { class: 'hint' }, hint) : null));
}

/** Reads the effective model of each role for the draft: of a registered project (`projectKey`) or of the wizard draft. */
export function loadEffectiveModels(draft, projectKey) {
  return projectKey ? post(`/projects/${encodeURIComponent(projectKey)}/setup/models`, draft) : post('/wizard/models', draft);
}

const MODEL_SOURCE_TEXT = {
  task: 'from a task label', pool: 'from the pool settings', project: 'from the project settings',
  default: 'built-in default, used because no task, pool or project setting names a valid model',
};

/** One line saying which model a role uses and where it comes from, e.g. "Effective model: opus (from the project settings)". */
export function effectiveModelText(m) {
  return `Effective model: ${m.model} (${MODEL_SOURCE_TEXT[m.source] || m.source})`;
}

function renderEffectiveModel(target, m) {
  clear(target);
  if (!m) return;
  target.append(h('div', { class: 'hint' }, effectiveModelText(m)),
    ...(m.problems || []).map(p => h('div', { class: 'banner warn' }, p)));
}

/** The model fields of the Models section: the draft path, the autopilot.json key, the label and the effective-model role. */
export const MODEL_FIELDS = [
  { path: 'triage.model', key: 'roles.triage.model', label: 'Triage', role: 'triage' },
  { path: 'implementer.model', key: 'roles.implementer.model', label: 'Implementer', role: 'implementer' },
  { path: 'reviewer.model', key: 'roles.reviewer.model', label: 'Reviewer', role: 'reviewer' },
  { path: 'masterModel', key: 'pool.master.model', label: 'Pool master', role: null },
];

/** The note next to every model field: the pool reads the models when it starts. */
export const MODEL_RESTART_NOTE = 'applies after pool restart';

const OTHER_MODEL = /^[A-Za-z0-9._-]{1,100}$/;

/** What a selector shows for a stored value: 'default' (null or empty), a known id, or 'other' with the free text. */
export function modelChoice(value, knownIds) {
  const v = (value || '').trim();
  if (!v) return { choice: 'default', other: '' };
  const known = (knownIds || []).find(id => id.toLowerCase() === v.toLowerCase());
  return known ? { choice: known, other: '' } : { choice: 'other', other: v };
}

/** The value a selector stores: null for Default (and for an empty Other), the id, or the trimmed free text. */
export function modelValue(choice, other) {
  if (choice === 'default') return null;
  if (choice === 'other') { const v = (other || '').trim(); return v || null; }
  return choice;
}

/** The same rule as the server's save check: null is fine, a known id is fine, another id must match OTHER_MODEL. */
export function modelIdProblem(key, value, knownIds) {
  if (value == null || value === '') return null;
  if ((knownIds || []).some(id => id.toLowerCase() === String(value).trim().toLowerCase()) || OTHER_MODEL.test(value)) return null;
  return `${key} is "${value}". Choose Default, one of ${(knownIds || []).join(', ')}, or another id of 1 to 100 letters, digits, '.', '-' or '_' without spaces.`;
}

/**
 * The Models section of the Settings page: one selector per role (triage, implementer, reviewer, pool master) with
 * Default, the known model ids and Other with a free-text id. Every field says when a change applies.
 */
export function modelsSection(draft, knownIds, ctx = {}) {
  const effective = {};
  let timer = null;
  const refresh = async () => {
    try {
      const models = await loadEffectiveModels(draft, ctx.projectKey);
      for (const m of models) if (effective[m.role]) renderEffectiveModel(effective[m.role], m);
    } catch { /* the line stays as it was */ }
  };
  const later = () => { clearTimeout(timer); timer = setTimeout(refresh, 400); };
  const one = f => {
    const start = modelChoice(getPath(draft, f.path), knownIds);
    const select = h('select', { 'aria-label': `${f.label} model`, 'data-model': f.key },
      h('option', { value: 'default', selected: start.choice === 'default' }, 'Default'),
      ...(knownIds || []).map(id => h('option', { value: id, selected: start.choice === id }, id)),
      h('option', { value: 'other', selected: start.choice === 'other' }, 'Other'));
    const other = h('input', { type: 'text', class: 'mono', placeholder: 'another model id', autocomplete: 'off', spellcheck: 'false', 'aria-label': `${f.label} other model id` });
    other.value = start.other;
    other.hidden = start.choice !== 'other';
    const store = () => { other.hidden = select.value !== 'other'; setPath(draft, f.path, modelValue(select.value, other.value)); later(); };
    select.addEventListener('change', store);
    other.addEventListener('input', store);
    const box = f.role ? (effective[f.role] = h('div', { 'aria-live': 'polite', 'data-role': f.role })) : null;
    return field(`${f.label} (${f.key})`, h('div', { class: 'stack' }, select, other, box),
      `Default stores null: the claude CLI picks the model. Other takes any id of letters, digits, '.', '-' and '_'. Note: ${MODEL_RESTART_NOTE}.`);
  };
  refresh();
  return h('div', { class: 'form-grid', 'data-part': 'models' }, ...MODEL_FIELDS.map(one));
}

export const TRUST_LEVELS = [
  ['ask', 'Ask', 'Every result waits for a person. The default, and the only level that has behaviour today.'],
  ['safe', 'Safe', 'Later: low-risk results that the gate passes may be queued for a quick look. Not active yet; the setting is stored.'],
  ['high', 'High', 'Later: only high-risk results need close review. Not active yet; the setting is stored.'],
];

/** Example build and test commands per detected stack kind (the `kind` of an analysis stack). */
const COMMAND_EXAMPLES = {
  dotnet: ['dotnet build', 'dotnet test'],
  node: ['npm run build', 'npm test'],
  python: ['python -m compileall -q src', 'python -m pytest'],
  go: ['go build ./...', 'go test ./...'],
  rust: ['cargo build', 'cargo test'],
  maven: ['mvn -B compile', 'mvn -B test'],
  gradle: ['./gradlew build -x test', './gradlew test'],
};

/**
 * The hints under the Build and Test command fields. With an analysis they give examples for the first detected
 * stack that has some; without one (the settings page) they are stack-agnostic.
 */
export function commandHints(analysis) {
  const kind = ((analysis && analysis.stacks) || []).map(s => String(s.kind).toLowerCase()).find(k => COMMAND_EXAMPLES[k]);
  if (kind) {
    const [build, test] = COMMAND_EXAMPLES[kind];
    return { build: `For example: ${build}`, test: `For example: ${test}` };
  }
  return {
    build: 'The command that builds the project, as you would type it in the repository folder (often the one your CI runs).',
    test: 'The command that runs the tests, as you would type it in the repository folder (often the one your CI runs).',
  };
}

export const STEPS = [
  {
    id: 1, title: 'Folder', purpose: 'Where the repository is, and the branch the agent starts from. Nothing is written to the repository.',
    build(draft, ctx) {
      const folder = text(draft, 'repositoryFolder', { mono: true, placeholder: 'C:\\code\\my-app  or  /home/me/my-app' });
      const key = text(draft, 'key', { mono: true });
      if (ctx.onFolder) folder.addEventListener('change', () => ctx.onFolder());
      if (ctx.mode !== 'new') { folder.disabled = true; key.disabled = true; }
      return h('div', { class: 'form-grid' },
        field('Repository folder', folder, ctx.mode === 'new' ? 'The top folder of the git repository (the one that contains .git).' : 'Fixed after the project is created.'),
        field('Base branch', text(draft, 'baseBranch', { mono: true }), 'Agent branches start here and drafts target it, for example main.'),
        field('Project key', key, ctx.mode === 'new' ? 'Short name: lower-case letters, digits, - and _. It cannot be changed later.' : 'Fixed after the project is created.'),
        field('Display name', text(draft, 'displayName')));
    },
  },
  {
    id: 2, title: 'Build and test', purpose: 'The commands that must pass on the base branch. The check runs them on a clean copy of that branch, exactly like the merge gate, so it can take a while.',
    build(draft, ctx = {}) {
      const hints = commandHints(ctx.analysis);
      return h('div', { class: 'form-grid' },
        field('Build command', text(draft, 'buildCommand', { mono: true }), hints.build),
        field('Test command', text(draft, 'testCommand', { mono: true }), hints.test));
    },
  },
  {
    id: 3, title: 'Paths', purpose: 'Where the agent may write, and which changes always need a close look. A change touching a risk path is never treated as low risk.',
    build(draft, ctx = {}) {
      const contextLines = lines(draft, 'context', 3);
      // When the folder was analyzed, the rule documents found on the base commit are offered as checkboxes, all off.
      const picker = ctx.analysis ? contextPicker(draft, ctx.analysis.context, ctx.contextWarning || '', list => { contextLines.value = list.join('\n'); }) : null;
      const writableArea = lines(draft, 'writablePaths');
      const notWritableLine = h('p', { class: 'muted small', 'data-part': 'not-writable' });
      const drawNotWritable = () => {
        const names = ctx.analysis ? notWritable(ctx.analysis.rootEntries, draft.writablePaths) : [];
        notWritableLine.hidden = !names.length;
        notWritableLine.textContent = names.length ? 'Not writable: ' + names.join(', ') + '. Root files are excluded unless a writable pattern covers them, so a task that changes one is refused.' : '';
      };
      writableArea.addEventListener('input', drawNotWritable);
      drawNotWritable();
      return h('div', { class: 'form-grid' },
        field('Writable paths', h('div', { class: 'stack' }, writableArea, notWritableLine), 'One pattern per line, for example src/** and tests/**. The agent cannot write anywhere else.'),
        field('Risk paths', lines(draft, 'riskPaths', 7), 'Patterns for security, configuration and project files. The agent cannot write them either.'),
        field('Test files', lines(draft, 'testPaths', 5), 'Patterns that mark a test file for the gate, for example **/*.test.ts or **/*Tests/**. With "a source change must come with a test change" on, a change must touch one of them.'),
        picker,
        field('Context documents', contextLines, 'Optional. Files or folders with project rules the agent reads on every run, for example docs/agent-rules.md. The agent cannot change them.'));
    },
  },
  {
    id: 4, title: 'Task source', purpose: 'Where the work comes from. Either write tasks here, or connect Azure DevOps. Secrets are never typed here: only the names of environment variables that hold them.',
    build(draft, ctx) {
      const source = h('div', {});
      const adoBox = h('div', { class: 'stack' });
      const preview = h('div', { class: 'stack' });
      const renderAdo = () => {
        clear(adoBox);
        if (draft.taskSource !== 'azure-devops') return;
        const auth = h('select', {}, [['pat', 'Personal access token (variable)'], ['az', 'Azure CLI sign-in'], ['service-principal', 'Service principal (three variables)']]
          .map(([v, l]) => h('option', { value: v, selected: draft.ado.auth === v }, l)));
        const authFields = h('div', { class: 'form-grid' });
        const drawAuth = () => {
          clear(authFields);
          if (draft.ado.auth === 'pat') authFields.append(field('Token variable name', text(draft, 'ado.tokenVariable', { mono: true }), 'The NAME of an environment variable that holds the token, starting with AUTOPILOT_. Set its value in your operating system.'));
          else if (draft.ado.auth === 'service-principal') authFields.append(
            field('Tenant id variable', text(draft, 'ado.tenantVariable', { mono: true })),
            field('Client id variable', text(draft, 'ado.clientIdVariable', { mono: true })),
            field('Client secret variable', text(draft, 'ado.clientSecretVariable', { mono: true }), 'Names only. The values stay in your environment.'));
          else authFields.append(h('p', { class: 'muted' }, 'Uses the account you are signed in with in the Azure CLI ("az login"). No variable needed.'));
        };
        auth.addEventListener('change', () => { draft.ado.auth = auth.value; drawAuth(); });
        drawAuth();
        const showPage = async (button, skip) => {
          await busy(button, async () => {
            clear(preview);
            preview.append(h('span', { class: 'spinner' }), ' Reading work items…');
            try {
              const page = await post('/wizard/azure-devops/preview', { draft, skip });
              clear(preview);
              if (!page.items.length) {
                preview.append(h('p', { class: 'banner' }, 'The connection works but the query returned no open items. Check the query, or tag an item "autopilot".'));
                return;
              }
              const last = page.skip + page.items.length;
              preview.append(h('div', { class: 'stack' },
                h('p', {}, `Items ${page.skip + 1} to ${last} of ${page.total}${page.truncated ? ' (the query matches more; only the first are counted)' : ''}. Nothing was changed.`),
                h('ul', {}, page.items.map(i => h('li', {}, `#${i.id} ${i.title}`, h('span', { class: 'muted' }, ` (${[i.type, i.state].filter(Boolean).join(', ')})`)))),
                h('div', { class: 'row' },
                  page.skip > 0 ? h('button', { type: 'button', onclick: ev => showPage(ev.currentTarget, Math.max(0, page.skip - page.take)) }, 'Previous') : null,
                  page.hasMore ? h('button', { type: 'button', onclick: ev => showPage(ev.currentTarget, page.skip + page.take) }, 'Next') : null)));
            } catch (e) { clear(preview); preview.append(h('div', { class: 'banner bad' }, e.message)); }
          });
        };
        const previewBtn = h('button', { type: 'button', onclick: ev => showPage(ev.currentTarget, 0) }, 'Preview work items');
        adoBox.append(h('div', { class: 'form-grid' },
          field('Organization address', text(draft, 'ado.organizationUrl', { mono: true, placeholder: 'https://dev.azure.com/your-organization' })),
          field('Azure DevOps project', text(draft, 'ado.project')),
          field('Git repository name', text(draft, 'ado.repository'), 'Where draft pull requests are opened.'),
          field('Authentication', auth)),
          authFields,
          field('Query (optional)', text(draft, 'ado.query', { mono: true, placeholder: 'Leave empty: open items tagged autopilot' }), 'A WIQL query. Empty uses the built-in one.'),
          h('div', {}, previewBtn), preview);
      };
      // One choice. When the analysis found an Azure DevOps remote, that option says "detected" and where; local stays the default.
      const guess = ctx && ctx.analysis && ctx.analysis.azureDevOps;
      const where = guess ? `${guess.organizationUrl.value} / ${guess.project.value} / ${guess.repository.value}` : null;
      const radio = (value, label, hint, extra = null) => {
        const input = h('input', { type: 'radio', name: 'task-source', value, checked: draft.taskSource === value });
        input.addEventListener('change', () => {
          draft.taskSource = value;
          renderAdo();
          if (ctx && ctx.onSourceChange) ctx.onSourceChange(value);
        });
        return h('label', { class: 'radio-line' }, input, h('span', {}, h('b', {}, label), extra ? [' ', extra] : null, h('div', { class: 'hint' }, hint)));
      };
      source.append(radio('local', 'Local tasks', 'Write tasks and comments in this tool. Nothing is sent to any tracker. You can connect Azure DevOps later in the project settings.'),
        radio('azure-devops', 'Azure DevOps',
          where
            ? `This repository's remote is on Azure DevOps (${where}). Read work items from there and write back labels, comments and draft pull requests.`
            : 'Read work items from Azure DevOps and write back labels, comments and draft pull requests.',
          where ? badge('detected', 'info') : null));
      renderAdo();
      return h('div', { class: 'stack' }, h('div', { role: 'radiogroup', 'aria-label': 'Task source' }, source), adoBox);
    },
  },
  {
    id: 5, title: 'Agent', purpose: 'Who the agent commits as, which models each role uses, and how much it may do before the gate looks at the result.',
    build(draft, ctx = {}) {
      const effective = {};
      let timer = null;
      const refresh = async () => {
        try {
          const models = await loadEffectiveModels(draft, ctx.projectKey);
          for (const m of models) if (effective[m.role]) renderEffectiveModel(effective[m.role], m);
        } catch { /* the line stays as it was; the checks name the problem */ }
      };
      const later = () => { clearTimeout(timer); timer = setTimeout(refresh, 400); };
      const role = (label, path) => h('fieldset', {}, h('legend', {}, label),
        h('div', { class: 'form-grid' },
          // On the Settings page the Models section holds the model of each role.
          ctx.mode === 'edit' ? null : field('Model', h('div', { class: 'stack' },
            text(draft, `${path}.model`, { mono: true, placeholder: 'empty: the effective model below is used', onchange: later }),
            effective[path] = h('div', { 'aria-live': 'polite', 'data-role': path })),
          'A model name or alias such as sonnet or opus. When empty, the pool or project model is used, else the built-in default.'),
          field('Most tool calls', number(draft, `${path}.maxToolCalls`), 'After this many calls every further call is denied.'),
          path === 'triage' ? null : field('Allowed commands', lines(draft, `${path}.allowedCommands`, 6), 'One command per line. A shell command runs when it equals a line or starts with it followed by a space. The configured build and test commands are always allowed for the implementer.')));
      refresh();
      return h('div', { class: 'stack' },
        pipelineField(draft),
        h('fieldset', {}, h('legend', {}, 'Agent identity'), h('div', { class: 'form-grid' },
          field('Name', text(draft, 'identity.name'), 'The author name of the agent\'s commits.'),
          field('Email', text(draft, 'identity.email'), 'An address without spaces, for example autopilot@localhost.'))),
        role('Triage', 'triage'), role('Implementer', 'implementer'), role('Reviewer', 'reviewer'),
        h('fieldset', {}, h('legend', {}, 'Limits the gate enforces'), h('div', { class: 'form-grid' },
          ...gateLimitFields(draft),
          check(draft, 'requireTestChange', 'Changed source code must come with a test change', TEST_CHANGE_HELP))));
    },
  },
];

export const STEP_COUNT = STEPS.length + 1; // the summary is the last step

export function trustField(draft) {
  const box = h('fieldset', {}, h('legend', {}, 'Trust'));
  for (const [value, label, hint] of TRUST_LEVELS) {
    const input = h('input', { type: 'radio', name: 'trust', value, checked: draft.trust === value });
    input.addEventListener('change', () => { draft.trust = value; });
    box.append(h('label', { class: 'radio-line' }, input, h('span', {}, h('b', {}, label), h('div', { class: 'hint' }, hint))));
  }
  return box;
}

/** A check's detail as trimmed, non-empty lines. */
const detailLines = detail => String(detail || '').split('\n').map(l => l.trim()).filter(Boolean);

/**
 * The detail of a check. One line stays a plain line. A longer one (a failed command with its output) shows the
 * first line and the explanations ("> ..." lines) at once, and the whole text in an expandable block with a Copy
 * button, so the output is never cut to one line. `clipboard` is injectable for tests.
 */
export function outputBlock(detail, { clipboard } = {}) {
  const lines = detailLines(detail);
  if (lines.length <= 1) return h('div', { class: 'detail' }, lines.join('\n'));
  const full = lines.join('\n');
  const explained = lines.filter(l => l.startsWith('>')).map(l => l.replace(/^>\s*/, ''));
  const status = h('span', { class: 'muted small', 'data-part': 'copy-status', role: 'status' }, '');
  const copy = h('button', { type: 'button', class: 'sm', 'data-part': 'copy-output' }, 'Copy output');
  copy.addEventListener('click', async () => {
    const target = clipboard ?? globalThis.navigator?.clipboard;
    try {
      if (!target) throw new Error('no clipboard');
      await target.writeText(full);
      status.textContent = 'Copied';
    } catch {
      status.textContent = 'Copy failed, select the text and copy it by hand';
    }
  });
  return h('div', { class: 'detail' },
    h('div', { 'data-part': 'check-headline' }, lines[0]),
    ...explained.map(e => h('div', { class: 'explain', 'data-part': 'check-explanation' }, e)),
    h('details', { class: 'output-block', 'data-part': 'check-output' },
      h('summary', {}, `Full output (${lines.length} lines)`),
      h('div', { class: 'row' }, copy, status),
      h('pre', { class: 'mono output-text', 'data-part': 'output-text' }, full)));
}

export function renderChecks(result, options = {}) {
  const box = h('div', {});
  for (const c of result.checks) {
    box.append(h('div', { class: `check ${c.status}` },
      h('span', { class: 'name' }, c.name), h('span', {}, badge(c.status, c.status === 'ok' ? 'ok' : c.status === 'fail' ? 'bad' : c.status === 'warn' ? 'warn' : '')),
      c.detail ? outputBlock(c.detail, options) : null,
      c.fix && c.status !== 'ok' ? h('div', { class: 'fix' }, h('b', {}, 'How to fix: '), c.fix) : null));
  }
  if (!result.checks.length) box.append(h('p', { class: 'muted' }, 'No checks for this step.'));
  return box;
}

/** The time a check has been running, for the progress line: "0 s", "45 s", "1 min 20 s". */
export function elapsedText(ms) {
  const total = Math.max(0, Math.floor(ms / 1000));
  const min = Math.floor(total / 60);
  return min ? `${min} min ${total % 60} s` : `${total} s`;
}

/** Runs the checks of a step and shows them in `target`. Resolves to the result (or null on a transport error). */
export async function runChecks(step, draft, target, { projectKey, force = false } = {}) {
  clear(target);
  // The progress line shows how long the checks have been running; the timer stops when they end or fail.
  const started = Date.now();
  const elapsed = h('span', { 'data-part': 'check-elapsed' }, elapsedText(0));
  const timer = setInterval(() => { elapsed.textContent = elapsedText(Date.now() - started); }, 1000);
  target.append(h('p', {}, h('span', { class: 'spinner' }), ' Checking… ', elapsed, ' ', step === 2 || step === 6 ? h('span', { class: 'muted' }, 'The build and the tests run, this can take a few minutes.') : null));
  try {
    const result = projectKey
      ? await post(`/projects/${encodeURIComponent(projectKey)}/setup/check`, { step, draft, force })
      : await post('/wizard/check', { step, draft, force });
    clear(target);
    put(target, h('p', {}, result.passed ? badge('All checks passed', 'ok') : badge('Something needs fixing', 'bad')),
      result.reused ? h('p', { class: 'muted', 'data-part': 'reused-note' }, 'The build and the tests were not run again: the last passed result is reused because nothing they depend on changed. Press "Run the checks again" (or "Check this step") to run them for real.') : null,
      renderChecks(result));
    return result;
  } catch (e) {
    clear(target);
    target.append(h('div', { class: 'banner bad' }, e.message));
    toast(e.message, true);
    return null;
  } finally {
    clearInterval(timer);
  }
}

export async function loadDefaults(folder, baseBranch) {
  return post('/wizard/defaults', { folder, baseBranch });
}

/** Reads the folder (nothing is written) and returns { draft, analysis }: every value with the evidence behind it. */
export async function analyzeFolder(folder) {
  return post('/wizard/analyze', { folder });
}

const CONFIDENCE_KIND = { high: 'ok', medium: 'info', low: 'warn' };

function evidenceRow(label, d) {
  if (!d) return h('div', { class: 'evidence-row' }, h('span', { class: 'lbl' }, label), badge('not detected', 'warn'), h('div', { class: 'muted ev' }, 'Nothing in the folder says what this is. Fill it in below.'));
  const level = String(d.confidence).toLowerCase();
  return h('div', { class: 'evidence-row' },
    h('span', { class: 'lbl' }, label), h('code', {}, d.value),
    badge('detected', 'info'), badge(`${level} confidence`, CONFIDENCE_KIND[level] || ''),
    h('div', { class: 'muted ev' }, d.evidence),
    d.alternatives && d.alternatives.length ? h('div', { class: 'muted ev' }, `Other choices: ${d.alternatives.join('; ')}`) : null);
}

/** What the analyzer found for one part of the setup, with the file or rule behind each value. */
export function evidenceBox(analysis, group) {
  if (!analysis) return null;
  const rows = [];
  if (group === 'folder') {
    rows.push(evidenceRow('Base branch', analysis.baseBranch), ...(analysis.readFrom ? [evidenceRow('Files read from', analysis.readFrom)] : []), evidenceRow('Project key', analysis.key), evidenceRow('Display name', analysis.displayName));
  } else if (group === 'commands') {
    rows.push(evidenceRow('Build', analysis.build), ...(analysis.checks || []).map(d => evidenceRow('In the build', d)), evidenceRow('Test', analysis.test));
  } else if (group === 'paths') {
    rows.push(...analysis.writablePaths.map(d => evidenceRow('Writable', d)), ...analysis.riskPaths.map(d => evidenceRow('Risk', d)), ...(analysis.testPaths || []).map(d => evidenceRow('Test files', d)), ...analysis.context.map(d => evidenceRow('Context', d)));
    if (!analysis.writablePaths.length) rows.unshift(evidenceRow('Writable', null));
  } else if (group === 'agent') {
    rows.push(...(analysis.agentCommands || []).map(d => evidenceRow('Implementer', d)));
  } else if (group === 'source') {
    rows.push(evidenceRow('Task source', analysis.taskSource));
    const ado = analysis.azureDevOps;
    if (ado) rows.push(evidenceRow('Organization', ado.organizationUrl), evidenceRow('Project', ado.project), evidenceRow('Repository', ado.repository));
  }
  return h('details', { class: 'evidence', open: rows.length <= 6 },
    h('summary', {}, `What was detected (${rows.length} value${rows.length === 1 ? '' : 's'}, with evidence)`), h('div', { class: 'stack' }, rows));
}

/** The values the analyzer cannot know, as a list the person works through. */
export function needsBox(analysis) {
  const notes = [...(analysis.needsInput || []).map(n => n.question), ...(analysis.warnings || [])];
  if (!notes.length) return h('p', {}, badge('Nothing to ask', 'ok'), ' Every value was found in the folder.');
  return h('div', { class: 'banner warn' },
    h('b', {}, (analysis.needsInput || []).length ? 'Please check these:' : 'Worth knowing:'),
    h('ul', {}, notes.map(n => h('li', {}, n))));
}

/** The few fields every project has: base branch, key, display name. The folder is fixed once analyzed. */
export function identityFields(draft) {
  const folder = text(draft, 'repositoryFolder', { mono: true });
  folder.disabled = true;
  return h('div', { class: 'form-grid' },
    field('Repository folder', folder, 'The repository that was analyzed. To use another folder, start again.'),
    field('Base branch', text(draft, 'baseBranch', { mono: true }), 'Agent branches start here and drafts target it.'),
    field('Project key', text(draft, 'key', { mono: true }), 'Short name: lower-case letters, digits, - and _. It cannot be changed later.'),
    field('Display name', text(draft, 'displayName')));
}

export { get };
