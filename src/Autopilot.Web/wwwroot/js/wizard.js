import { post } from './api.js';
import { h, clear, toast, busy, badge, field, ask } from './dom.js';
import { connectAzureDevOps } from './connect.js';
import { repoAssetsBlock } from './repoassets.js';
import { STEPS, runChecks, analyzeFolder, renderChecks, evidenceBox, needsBox, identityFields } from './setupform.js';

// The wizard has three views of one draft:
//   folder   - the only thing a person has to do: choose the repository folder and press Analyze.
//   review   - one page: every detected value (editable, with its evidence), what is still unknown, the live
//              checks, and the 'Add this project' button.
//   advanced - the same settings one step at a time, each step with its own check.
export async function render({ view, go, refreshState }) {
  let draft = null;
  let analysis = null;
  let contextWarning = '';
  let mode = 'folder';
  let step = 1;
  let folderText = '';
  const passed = new Set();
  const last = new Map(); // the newest check result of each step, shown again when you come back
  const holder = h('div', { class: 'wizard' });
  view.append(holder);

  const draw = () => {
    clear(holder);
    if (mode === 'folder') drawFolder();
    else if (mode === 'review') drawReview();
    else drawAdvanced();
    window.scrollTo({ top: 0 });
  };

  // ----- 1. the folder -----
  function drawFolder() {
    const input = h('input', { type: 'text', class: 'mono', placeholder: 'C:\\code\\my-app  or  /home/me/my-app', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Repository folder' });
    input.value = folderText;
    const message = h('div', { 'aria-live': 'polite' });
    const analyze = h('button', { class: 'primary', type: 'button' }, 'Analyze the folder');
    const run = () => busy(analyze, async () => {
      folderText = input.value.trim();
      clear(message);
      if (!folderText) { message.append(h('div', { class: 'banner bad' }, 'Type or paste the full path of the repository folder first.')); return; }
      message.append(h('p', {}, h('span', { class: 'spinner' }), ' Reading the folder…'));
      try {
        const found = await analyzeFolder(folderText);
        draft = found.draft;
        analysis = found.analysis;
        contextWarning = found.contextWarning;
        // Local tasks stay the default; a detected Azure DevOps remote is offered as the labelled alternative, its values kept in the draft.
        draft.taskSource = 'local';
        passed.clear();
        last.clear();
        mode = 'review';
        draw();
      } catch (e) {
        clear(message);
        message.append(h('div', { class: 'banner bad' }, e.message));
      }
    });
    analyze.addEventListener('click', run);
    input.addEventListener('keydown', ev => { if (ev.key === 'Enter') run(); });
    holder.append(
      h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Add a project'),
        h('p', {}, 'Choose the repository folder. Autopilot reads it and fills in every setting for you to review.'))),
      h('section', { class: 'card stack' },
        h('h2', {}, 'Step 1: the repository folder'),
        h('div', { class: 'purpose' }, 'Only reads the folder: it never writes into it, uses no model and sends nothing anywhere. A folder inside a repository is treated as the whole repository.'),
        field('Repository folder', input, 'The top folder of the git repository (the one that contains .git).'),
        h('div', { class: 'row' }, analyze),
        message));
    input.focus();
  }

  // ----- 2. one page to review and finish -----
  function drawReview() {
    const results = h('div', { 'aria-live': 'polite' });
    const create = h('button', { class: 'primary', type: 'button', disabled: true }, 'Add this project');
    const recheck = h('button', { type: 'button' }, 'Run the checks again');
    const check = async () => {
      const result = await runChecks(6, draft, results);
      create.disabled = !result?.passed;
      return result;
    };
    recheck.addEventListener('click', () => busy(recheck, check));
    create.addEventListener('click', () => busy(create, async () => {
      const result = await check();
      if (!result?.passed) return;
      try {
        await post('/projects', draft);
        await refreshState();
        toast('Project created.');
        go(`p/${encodeURIComponent(draft.key)}/tasks`);
      } catch (e) {
        clear(results);
        results.append(h('div', { class: 'banner bad' }, e.message), ...(e.problems || []).slice(1).map(p => h('p', {}, p)));
      }
    }));

    const section = (title, purpose, group, body) => h('section', { class: 'card stack' },
      h('h2', {}, title), h('div', { class: 'purpose' }, purpose), group ? evidenceBox(analysis, group) : null, body);
    const steps = Object.fromEntries(STEPS.map(s => [s.id, s]));
    const build = id => steps[id].build(draft, { mode: 'review', analysis, contextWarning });

    // Changing the task source marks the full results out of date at once and checks the task source again.
    const sourceResults = h('div', { 'aria-live': 'polite' });
    let sourceRun = 0;
    const onSourceChange = async () => {
      const run = ++sourceRun;
      if (results.firstChild && !results.querySelector('.stale')) {
        results.prepend(h('p', { class: 'stale' }, badge('Out of date', 'warn'), ' The task source changed after these checks ran. Press "Run the checks again" to check everything.'));
      }
      const result = await runChecks(4, draft, sourceResults);
      if (run !== sourceRun) return;
      if (result && !result.passed) create.disabled = true;
    };
    const sourceBody = h('div', { class: 'stack' },
      connectAzureDevOps(draft, { analysis, wizard: true, onSourceChange }), sourceResults);

    holder.append(
      h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Review the project'),
        h('p', {}, 'Everything below was found in the folder. Change anything that is wrong, then create the project once the checks pass.'))),
      h('section', { class: 'card stack' }, h('h2', {}, 'What still needs you'), needsBox(analysis)),
      section('Project', 'The repository, the branch the agent starts from, and the name of the project.', 'folder', identityFields(draft)),
      section('Build and test', 'The commands that must pass on the base branch. The checks below run them on a clean copy of that branch, like the merge gate, so this can take a few minutes.', 'commands', build(2)),
      section('Paths', 'Where the agent may write, which changes always need a close look, and the rule documents the agent reads on every run.', 'paths', build(3)),
      section('Repository assets', 'The repository\'s own agent files that were found, and which of them the agent may see. Everything is off by default.', null, repoAssetsBlock(draft, { folder: draft.repositoryFolder })),
      section('Task source', 'Where the work comes from. Secrets are never typed here: only the names of environment variables that hold them.', 'source', sourceBody),
      section('Agent', 'Who the agent commits as, the commands each role may run (detected from the stack), and the limits the gate enforces.', 'agent', build(5)),
      h('section', { class: 'card stack' },
        h('h2', {}, 'Checks'),
        h('div', { class: 'purpose' }, 'Every required check runs on these values: the folder, the base branch, the build and the tests on a clean checkout, the paths, the task source and its connection. The project can be created only when none fails.'),
        h('div', { class: 'row' }, recheck, create),
        results),
      h('div', { class: 'row' },
        h('button', { type: 'button', onclick: () => { mode = 'advanced'; step = 1; draw(); } }, 'Advanced: go through the settings step by step'),
        h('button', { type: 'button', onclick: async () => {
          if (await ask({ title: 'Start again?', body: 'Your changes on this page are dropped and the folder is analyzed again.', confirm: 'Start again' })) { mode = 'folder'; draw(); }
        } }, 'Choose another folder')));
    busy(recheck, check);
  }

  // ----- the advanced view: the old step by step wizard, with the detected evidence on top -----
  function drawAdvanced() {
    holder.append(
      h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Add a project: step by step'),
        h('p', {}, 'Each step explains what it is for, checks the value live, and says how to fix a problem.'))),
      h('ol', { class: 'steps' }, [...STEPS.map(s => s.title), 'Summary'].map((title, i) =>
        h('li', { class: i + 1 === step ? 'current' : passed.has(i + 1) ? 'done' : '' }, `${i + 1}. ${title}`))));
    if (step <= STEPS.length) drawStep(STEPS[step - 1]); else drawSummary();
  }

  function drawStep(def) {
    const results = h('div', { 'aria-live': 'polite' });
    if (last.has(def.id)) results.append(h('p', {}, last.get(def.id).passed ? badge('Last check passed', 'ok') : badge('Last check failed', 'bad')), renderChecks(last.get(def.id)));
    const next = h('button', { class: 'primary', type: 'button' }, step === STEPS.length ? 'Check and go to the summary' : 'Check and continue');
    const checkOnly = h('button', { type: 'button' }, 'Check this step');
    const run = async () => {
      const result = await runChecks(def.id, draft, results);
      if (result) last.set(def.id, result);
      if (result?.passed) passed.add(def.id); else passed.delete(def.id);
      return result;
    };
    checkOnly.addEventListener('click', () => busy(checkOnly, run));
    next.addEventListener('click', () => busy(next, async () => {
      const result = await run();
      if (result?.passed) { step += 1; draw(); }
    }));
    const group = { 1: 'folder', 2: 'commands', 3: 'paths', 4: 'source', 5: 'agent' }[def.id];
    holder.append(h('section', { class: 'card stack' },
      h('h2', {}, `Step ${def.id}: ${def.title}`),
      h('div', { class: 'purpose' }, def.purpose),
      group ? evidenceBox(analysis, group) : null,
      def.id === 1 ? identityFields(draft) : def.build(draft, { mode: 'new', analysis, contextWarning, onSourceChange: () => run() }),
      h('div', { class: 'row' },
        step > 1 ? h('button', { type: 'button', onclick: () => { step -= 1; draw(); } }, 'Back') : h('button', { type: 'button', onclick: () => { mode = 'review'; draw(); } }, 'Back to the review page'),
        checkOnly, next),
      results));
  }

  async function drawSummary() {
    const results = h('div', { 'aria-live': 'polite' });
    const create = h('button', { class: 'primary', type: 'button', disabled: true }, 'Add this project');
    holder.append(h('section', { class: 'card stack' },
      h('h2', {}, 'Summary'),
      h('div', { class: 'purpose' }, 'Every required check runs once more on the whole setup. The project can be created only when none of them fails.'),
      summaryList(),
      h('div', { class: 'row' }, h('button', { type: 'button', onclick: () => { step -= 1; draw(); } }, 'Back'), create),
      results));
    const result = await runChecks(6, draft, results);
    create.disabled = !result?.passed;
    create.addEventListener('click', () => busy(create, async () => {
      try {
        await post('/projects', draft);
        await refreshState();
        toast('Project created.');
        go(`p/${encodeURIComponent(draft.key)}/tasks`);
      } catch (e) {
        clear(results);
        results.append(h('div', { class: 'banner bad' }, e.message), ...(e.problems || []).slice(1).map(p => h('p', {}, p)));
      }
    }));
  }

  function summaryList() {
    const rows = [
      ['Folder', draft.repositoryFolder], ['Base branch', draft.baseBranch], ['Key', draft.key],
      ['Build', draft.buildCommand], ['Test', draft.testCommand],
      ['Writable paths', draft.writablePaths.join(', ')],
      ['Task source', draft.taskSource === 'local' ? 'Local tasks' : `Azure DevOps (${draft.ado.organizationUrl}, ${draft.ado.project})`],
      ['Repository assets', draft.repoAssets || 'none'],
      ['Agent identity', `${draft.identity.name} <${draft.identity.email}>`],
      ['Merging', 'Always by a person'],
    ];
    return h('dl', { class: 'wizard-summary' },
      rows.flatMap(([k, v]) => [h('dt', { class: 'muted' }, k), h('dd', {}, v || '-')]));
  }

  draw();
}
