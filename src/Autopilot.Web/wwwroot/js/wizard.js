import { get, post } from './api.js';
import { signInButton, signInGuide, commandBox, cachedAccount } from './claudeaccount.js';
import { h, clear, put, toast, busy, badge, field, ask } from './dom.js';
import { btn } from './buttons.js';
import { connectAzureDevOps } from './connect.js';
import { repoAssetsBlock } from './repoassets.js';
import { STEPS, runChecks, analyzeFolder, renderChecks, needsBox, identityFields, verdictLine, markOutdated } from './setupform.js';
import { namingBlock } from './naming.js';
import { leaveGuard } from './taskedit-guard.js';
import { wizardDrafts } from './wizard-draft.js';
import { isGitUrl, urlFields, cloneRepository, progressText } from './wizard-source.js';
import { noBuildChoice, covers } from './wizard-nobuild.js';
import { FACT_STEPS } from './wizard-facts.js';

// The wizard has three views of one draft:
//   folder   - the only thing a person has to do: choose the repository folder and press Analyze.
//   advanced - the default after an analysis: the settings one step at a time, each step with its own fields,
//              evidence and check result, then a short summary with 'Add this project'.
//   review   - the secondary view ('Show everything on one page'): every detected value on one page, what is still
//              unknown, the live checks, and the 'Add this project' button.
// The chosen view is remembered in localStorage (VIEW_KEY); without it the wizard opens step by step.
// After an analysis the draft is saved in the browser per folder (wizard-draft.js) and offered again on the folder
// step; while there is a draft that is not a project yet, leaving the page asks first.
export const VIEW_KEY = 'autopilot.wizard.view';
const readView = () => {
  try { return globalThis.localStorage?.getItem(VIEW_KEY) === 'review' ? 'review' : 'advanced'; } catch { return 'advanced'; }
};
const writeView = mode => {
  try { globalThis.localStorage?.setItem(VIEW_KEY, mode === 'review' ? 'review' : 'steps'); } catch { /* storage unavailable: the choice lasts until reload */ }
};

export async function render({ view, go, refreshState, drafts = wizardDrafts, win = globalThis.window }) {
  let draft = null;
  let analysis = null;
  let contextWarning = '';
  let naming = null; // the Naming section's detected values and evidence from the analysis
  let mode = 'folder';
  let step = 1;
  let folderText = '';
  let created = false;
  const passed = new Set();
  const last = new Map(); // the newest check result of each step, shown again when you come back
  const earlier = new Set(); // steps whose shown result was restored from a saved draft, not run on this visit
  const holder = h('div', { class: 'wizard' });
  view.append(holder);

  const persist = () => {
    if (!draft || created || mode === 'folder') return;
    drafts.save(folderText, { draft, analysis, contextWarning, naming, mode, step, passed: [...passed], checks: [...last.entries()] });
  };
  // Every edit of a field saves the draft again (the field handlers update the draft first, the event then bubbles here).
  for (const type of ['input', 'change', 'click']) holder.addEventListener(type, persist);
  // On the review page an edited field marks the shown check results out of date (set by drawReview).
  let reviewEdit = null;
  for (const type of ['input', 'change']) holder.addEventListener(type, () => reviewEdit?.());

  const off = leaveGuard({ isDirty: () => !!draft && !created && mode !== 'folder' }, {
    win,
    message: 'Leave the add-project wizard? The project is not created yet. Your draft is kept in this browser and offered again when you come back.',
  });

  const draw = () => {
    clear(holder);
    reviewEdit = null;
    if (mode === 'folder') drawFolder();
    else if (mode === 'review') drawReview();
    else drawAdvanced();
    persist();
    win?.scrollTo?.({ top: 0 });
  };

  const restore = record => {
    folderText = record.folder;
    draft = record.draft;
    draft.addWithoutBuild = false; // the choice is made again on this visit
    analysis = record.analysis ?? null;
    contextWarning = record.contextWarning || '';
    naming = record.naming ?? null;
    passed.clear();
    for (const id of record.passed || []) passed.add(id);
    last.clear();
    earlier.clear();
    for (const [id, result] of record.checks || []) { last.set(id, result); earlier.add(id); }
    mode = record.mode === 'review' || record.mode === 'advanced' ? record.mode : readView();
    step = Number(record.step) || 1;
    draw();
  };

  const createProject = async results => {
    try {
      await post('/projects', draft);
    } catch (e) {
      clear(results);
      results.append(h('div', { class: 'banner bad' }, e.message), ...(e.problems || []).slice(1).map(p => h('p', {}, p)));
      return;
    }
    created = true;
    off();
    drafts.remove(folderText);
    try {
      await refreshState();
      toast('Project created.');
      go(`p/${encodeURIComponent(draft.key)}/tasks`);
    } catch (e) {
      clear(results);
      results.append(h('div', { class: 'banner bad' }, e.message));
    }
  };

  // Switching views keeps the draft, the passed steps and the last check results; the choice is remembered.
  const switchView = to => {
    mode = to;
    writeView(to);
    if (to === 'advanced') step = 1;
    else if (last.has(6)) earlier.add(6);
    draw();
  };

  // Reads the folder again (nothing is written) and replaces the draft by the new analysis.
  const runAnalysis = async folder => {
    const found = await analyzeFolder(folder);
    folderText = folder;
    draft = found.draft;
    analysis = found.publisherWarning ? { ...found.analysis, publisherWarning: found.publisherWarning } : found.analysis;
    contextWarning = found.contextWarning;
    naming = found.naming ?? null;
    // Local tasks stay the default; a detected Azure DevOps remote is offered as the labelled alternative, its values kept in the draft.
    draft.taskSource = 'local';
    draft.addWithoutBuild = false;
    passed.clear();
    last.clear();
    earlier.clear();
    mode = readView();
    step = 1;
  };

  // Back to the empty first screen to pick another folder. Nothing is analyzed here.
  const chooseAnotherButton = () => h('button', { type: 'button', 'data-part': 'choose-another', onclick: async () => {
    if (await ask({ title: 'Start again?', body: 'Your changes on this page and the draft saved in this browser are dropped, and you go back to the first screen to choose a folder.', confirm: 'Start again' })) {
      drafts.remove(folderText);
      draft = null;
      mode = 'folder';
      draw();
    }
  } }, 'Choose another folder (start again)');

  // The same folder is read again; the settings you changed here are replaced by what the folder says now.
  const analyzeAgainButton = () => {
    const button = h('button', { type: 'button', 'data-part': 'analyze-again' }, 'Analyze again');
    button.addEventListener('click', async () => {
      if (!await ask({ title: 'Analyze again?', body: 'Your changes on this page and the draft saved in this browser are dropped, and the same folder is read again.', confirm: 'Analyze again' })) return;
      await busy(button, async () => {
        const folder = folderText;
        drafts.remove(folder);
        try { await runAnalysis(folder); draw(); } catch (e) { toast(e.message, true); }
      });
    });
    return button;
  };

  const earlierNote = () => h('p', {}, badge('From earlier', 'info'), ' ', h('span', { class: 'muted' }, 'These results were saved when you were here before. The checks run again before the project is created.'));

  // ----- 1. the folder -----
  function drawFolder() {
    const input = h('input', { type: 'text', class: 'mono', placeholder: 'C:\\code\\my-app  or  https://github.com/owner/repo.git', autocomplete: 'off', spellcheck: 'false', 'aria-label': 'Repository folder or git URL' });
    const url = urlFields(input);;
    input.value = folderText;
    const message = h('div', { 'aria-live': 'polite' });
    const analyze = h('button', { class: 'primary', type: 'button' }, 'Analyze the folder');
    const labelButton = () => { analyze.textContent = isGitUrl(input.value) ? 'Clone and analyze' : 'Analyze the folder'; };
    // The agent CLI account (task 614) is read in the background, by the same read as Settings (607), and the answer is
    // kept for ten minutes. It never holds Analyze back: the analysis uses no model. Its state sits next to the button.
    const accountNotice = h('div', { 'aria-live': 'polite', 'data-part': 'account-notice' });
    const accountState = h('span', { class: 'muted', 'data-part': 'account-state' }, 'Agent CLI sign-in: checking in the background…');
    const showAccount = (state, account) => {
      clear(accountNotice); clear(accountState);
      accountState.append('Agent CLI sign-in: ', state === 'ok' ? badge('signed in', 'ok') : state === 'no' ? badge('not signed in', 'bad') : badge('could not be checked', 'warn'));
      if (state === 'ok') return;
      const check = h('button', { type: 'button', 'data-part': 'account-check' }, 'Check again');
      check.addEventListener('click', () => busy(check, () => checkAccount(true)));
      const guide = h('div');
      const body = h('div', { class: 'stack' });
      if (state === 'no') {
        body.append(h('p', {}, h('b', {}, 'The agent CLI is not signed in. '), account.problem || 'Sign in to Claude Code on this computer before agents can run.'));
        const command = account.signInCommand || 'claude auth login';
        const signIn = signInButton('primary sm', 'Sign in', start => { clear(guide); guide.append(signInGuide(start)); });
        body.append(h('div', { class: 'row' }, signIn, check), guide,
          h('p', { class: 'muted' }, 'You can analyze the folder now. If the sign-in cannot be started from here, run this in a terminal on this computer, sign in, then press Check again:'), commandBox(command));
      } else {
        body.append(h('p', {}, h('b', {}, 'Could not check the agent CLI sign-in. '), account.problem || 'The check did not answer.'),
          h('p', {}, 'You can analyze the folder now. Make sure the claude program is installed and on PATH (run "claude --version" in a terminal), then press Check again. If it is installed, run "claude auth login" and sign in.'),
          h('div', { class: 'row' }, check));
      }
      accountNotice.append(h('div', { class: 'banner warn', role: 'alert' }, body));
    };
    // Server texts (ClaudeAuth.StatusAsync): "...did not answer in N seconds." (timeout) and "Claude Code was not found ..."
    // (CLI missing) mean the check could not be done. "...is not signed in on this computer." and a failed real call
    // after a stored profile mean not signed in. Anything else printed by the CLI is also not a sign-in answer.
    const isUnknownProblem = problem => {
      const p = problem || '';
      if (/did not answer|was not found|ended with exit code/i.test(p)) return true;
      if (/not signed in|not logged in|real call failed/i.test(p)) return false;
      return p.length > 0 && !/sign|log ?in|auth/i.test(p);
    };
    const checkAccount = async (force = false) => {
      let account;
      try { account = await cachedAccount({ force }); }
      catch (e) { showAccount('unknown', { problem: e.message }); return; }
      if (!account || typeof account.loggedIn !== 'boolean') showAccount('unknown', {});
      else if (account.loggedIn) showAccount('ok', account);
      else if (isUnknownProblem(account.problem)) showAccount('unknown', account);
      else showAccount('no', account);
    };
    const run = async () => { await busy(analyze, analyzeNow); };
    const analyzeNow = async () => {
      folderText = input.value.trim();
      clear(message);
      if (!folderText) { message.append(h('div', { class: 'banner bad' }, 'Type or paste the full path of the repository folder, or a git URL, first.')); return; }
      const progress = h('p', {}, h('span', { class: 'spinner' }), ' Reading the folder…');
      message.append(progress);
      try {
        if (isGitUrl(folderText)) {
          // Task 645: clone first into an empty folder under the parent, with the person's own git credentials; then analyze the clone.
          progress.lastChild.textContent = ' Starting git clone…';
          folderText = await cloneRepository({ url: folderText, parent: url.parent(), onProgress: view => { progress.lastChild.textContent = ` ${progressText(view)}`; } });
          progress.lastChild.textContent = ' Cloned. Reading the folder…';
        }
        await runAnalysis(folderText);
        draw();
      } catch (e) {
        clear(message);
        message.append(h('div', { class: 'banner bad' }, e.message), ...(e.output ? [h('pre', { class: 'mono', 'data-part': 'clone-output' }, e.output)] : []));
      }
    };
    analyze.addEventListener('click', run);
    input.addEventListener('keydown', ev => { if (ev.key === 'Enter') run(); });
    // A saved draft of the typed folder, or else of the most recent folder, can be continued without a new analysis.
    const resume = h('div', { 'data-part': 'wizard-resume' });
    const offer = () => {
      clear(resume);
      const typed = input.value.trim();
      const record = (typed && drafts.load(typed)) || drafts.load(drafts.lastFolder());
      if (!record) return;
      const when = record.savedAt ? new Date(record.savedAt).toLocaleString() : '';
      resume.append(h('div', { class: 'banner' },
        h('p', {}, 'You started adding ', h('code', {}, record.folder), ' earlier', when ? ` (saved ${when})` : '', '. Your edits, the analysis and the check results were kept.'),
        h('div', { class: 'row' }, h('button', { type: 'button', class: 'primary', onclick: () => restore(record) }, 'Continue where you left off'))));
    };
    input.addEventListener('input', offer);
    input.addEventListener('input', () => { labelButton(); url.refresh(); });
    offer();
    holder.append(
      h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Add a project'),
        h('p', {}, 'Choose the repository folder, or type a git URL to clone it first. Autopilot reads it and fills in every setting for you to review.'))),
      h('section', { class: 'card stack' },
        accountNotice,
        h('h2', {}, 'Step 1: the repository folder or git URL'),
        h('div', { class: 'purpose' }, 'A folder is only read: Autopilot never writes into it, uses no model and sends nothing anywhere. A folder inside a repository is treated as the whole repository. A git URL (https or ssh) is cloned first into an empty folder with your own git credentials; none is stored.'),
        field('Repository folder or git URL', input, 'The top folder of the git repository (the one that contains .git), or a URL such as https://github.com/owner/repo.git.'),
        url.box,
        resume,
        h('div', { class: 'row' }, analyze, accountState),
        message));
    input.focus();
    labelButton();
    url.refresh();
    checkAccount();
  }

  // ----- 2. one page to review and finish -----
  function drawReview() {
    const results = h('div', { 'aria-live': 'polite' });
    const create = h('button', { class: 'primary', type: 'button', disabled: true }, 'Add this project');
    const recheck = h('button', { type: 'button' }, 'Run the checks again');
    // Every field edit counts up; Create is enabled only when the newest run passed on the values as they are now.
    let edits = 0;
    let running = false;
    const markStale = text => {
      // The shown results are greyed and their verdict becomes "Out of date": no "All checks passed" next to it.
      if (!markOutdated(results, text)) return;
      if (!running) showBar([h('b', {}, 'Out of date. '), 'A value changed after the checks ran. Press "Run the checks again".'], 'warn');
    };
    const editedText = 'A value changed after these checks ran. Press "Run the checks again" to check everything.';
    reviewEdit = () => {
      edits += 1;
      if (running) return; // the results of the running checks are marked when they arrive
      create.disabled = true;
      markStale(editedText);
    };
    // The result bar: first thing under the title and sticky, it says what the checks found and keeps Add this project next to it.
    const barText = h('div', { class: 'what', 'data-part': 'result-text' }, 'Checking the project…');
    const jump = h('button', { type: 'button', 'data-part': 'goto-failed', hidden: true }, 'Go to the failed check');
    const bar = h('div', { class: 'review-result', role: 'status', 'data-part': 'review-result' }, barText, h('div', { class: 'acts' }, jump, create));
    const failedNames = result => result.checks.filter(c => c.status === 'fail').map(c => c.name);
    const showBar = (text, tone, failed = false) => {
      clear(barText);
      barText.append(...text);
      bar.className = `review-result${tone ? ` ${tone}` : ''}`;
      jump.hidden = !failed;
    };
    // Scrolls to the first failed check and outlines it.
    const focusFailed = () => {
      const el = results.querySelector?.('.check.fail');
      if (!el) return;
      for (const old of results.querySelectorAll('.check.focus')) old.classList.remove('focus');
      el.classList.add('focus');
      el.setAttribute('tabindex', '-1');
      el.scrollIntoView?.({ block: 'center', behavior: 'smooth' });
      el.focus?.({ preventScroll: true });
    };
    jump.addEventListener('click', focusFailed);
    const summarize = result => {
      if (!result) return showBar(['The checks could not run. Press "Run the checks again".'], 'bad');
      const failed = failedNames(result);
      if (failed.length) showBar([h('b', {}, `${failed.length} check${failed.length === 1 ? '' : 's'} failed: `), `${failed.join(', ')}. Add this project is off until ${failed.length === 1 ? 'it passes' : 'they pass'}${covers(result) ? ', or you choose "Add without a passing build and test"' : ''}.`], 'bad', true);
      else if (result.passed) showBar([h('b', {}, 'All checks passed. '), 'The project can be added.'], 'ok');
      else showBar([h('b', {}, 'Something needs fixing. '), 'Add this project is off until the checks pass.'], 'bad');
    };
    // The edit count at which the newest run passed (-1: none); creating is set while Create runs the checks and POST /projects.
    let passedAt = -1;
    // The edit count of a run that passed on this visit: Add this project trusts it and does not run the checks again.
    let freshAt = -1;
    let creating = false;
    // Invalid naming templates block creating the project; the message sits in the Naming section.
    let namingOk = true;
    // Task 644: the edit count at which the newest run failed only on what the choice 'Add without a passing build and test' covers.
    let coveredAt = -1;
    const choice = noBuildChoice(draft, analysis, { onChange: () => { create.disabled = creating || !ready(); } });
    const ready = () => namingOk && (passedAt === edits || (choice.checked() && coveredAt === edits));
    const check = async (force = false) => {
      const at = edits;
      running = true;
      create.disabled = true;
      let result;
      showBar(['Checking… ', h('span', { class: 'muted' }, 'The build and the tests run on a clean checkout, this can take a minute.')], '');
      try { result = await runChecks(6, draft, results, { force }); } finally { running = false; }
      if (result) { last.set(6, result); earlier.delete(6); persist(); }
      passedAt = result?.passed ? at : -1;
      freshAt = passedAt;
      coveredAt = result && !result.passed && covers(result) ? at : -1;
      choice.show(coveredAt === at);
      summarize(result);
      if (result && !result.passed) focusFailed();
      create.disabled = creating || !ready();
      if (result && edits !== at) markStale(editedText);
      return result;
    };
    recheck.addEventListener('click', () => busy(recheck, () => check(true)));
    create.addEventListener('click', async () => {
      if (create.disabled || creating) return;
      creating = true;
      create.disabled = true;
      recheck.disabled = true;
      try {
        // The last run passed on these values on this visit: reuse it instead of running the 30 s check again.
        const result = (freshAt === edits || (coveredAt === edits && choice.checked())) && ready() ? last.get(6) : await check();
        if ((result?.passed || (choice.checked() && covers(result))) && ready()) await createProject(results);
      } finally {
        creating = false;
        recheck.disabled = false;
        create.disabled = !ready();
      }
    });

    const section = (title, purpose, body) => h('section', { class: 'card stack' }, h('h2', {}, title), h('div', { class: 'purpose' }, purpose), body);
    const steps = Object.fromEntries(STEPS.map(s => [s.id, s]));
    const build = id => steps[id].build(draft, { mode: 'review', analysis, contextWarning });

    // Changing the task source marks the full results out of date at once and checks the task source again.
    const sourceResults = h('div', { 'aria-live': 'polite' });
    let sourceRun = 0;
    const onSourceChange = async () => {
      const run = ++sourceRun;
      if (!running) markStale('The task source changed after these checks ran. Press "Run the checks again" to check everything.');
      const result = await runChecks(4, draft, sourceResults);
      if (run !== sourceRun) return;
      if (result && !result.passed) create.disabled = true;
    };
    const sourceBody = h('div', { class: 'stack' },
      connectAzureDevOps(draft, { analysis, wizard: true, onSourceChange }), sourceResults);
    const namingBody = namingBlock(draft, naming, { onValidity: ok => { namingOk = ok; create.disabled = creating || !ready(); } });

    holder.append(
      h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Review the project'),
        h('p', {}, 'Everything below was found in the folder. Change anything that is wrong, then create the project once the checks pass.'),
        h('p', { class: 'modes', 'data-part': 'modes' }, 'Prefer one setting at a time? ',
          h('button', { type: 'button', class: 'link view-link', 'data-part': 'view-link', onclick: () => switchView('advanced') }, 'Go through the settings step by step'), '.'))),
      bar,
      choice.block,
      h('section', { class: 'card stack' }, h('h2', {}, 'What still needs you'), needsBox(analysis)),
      section('Project', 'The repository, the branch the agent starts from, and the name of the project.', identityFields(draft, analysis)),
      section('Build and test', 'The commands that must pass on the base branch. The checks below run them on a clean copy of that branch, like the merge gate, so this can take a few minutes.', build(2)),
      section('Paths', 'Where the agent may write, which changes always need a close look, and the rule documents the agent reads on every run.', build(3)),
      section('Naming', 'How branches, commits and pull request titles are named. Proposed from the history of the repository; change a template if the proposal is wrong. An empty field uses the default.', namingBody),
      section('Repository assets', 'The repository\'s own agent files that were found, and which of them the agent may see. Everything is off by default.', repoAssetsBlock(draft, { folder: draft.repositoryFolder })),
      section('Task source', 'Where the work comes from. Secrets are never typed here: only the names of environment variables that hold them.', sourceBody),
      section('Agent', 'Who the agent commits as, the commands each role may run (detected from the stack), and the limits the gate enforces.', build(5)),
      h('section', { class: 'card stack' },
        h('h2', {}, 'Checks'),
        h('div', { class: 'purpose' }, 'Every required check runs on these values: the folder, the base branch, the build and the tests on a clean checkout, the paths, the task source and its connection. The project can be created only when none fails.'),
        h('div', { class: 'row' }, recheck),
        results),
      h('div', { class: 'row' }, chooseAnotherButton(), analyzeAgainButton()));
    // Restored from a saved draft: show the earlier results (labelled) once instead of running the long checks again.
    if (earlier.has(6) && last.has(6)) {
      const prior = last.get(6);
      earlier.delete(6);
      results.append(earlierNote(), verdictLine(prior.passed ? badge('All checks passed', 'ok') : badge('Something needs fixing', 'bad')), renderChecks(prior));
      passedAt = prior.passed ? edits : -1;
      create.disabled = !prior.passed || !namingOk;
      summarize(prior);
    } else {
      busy(recheck, check);
    }
  }

  // ----- the advanced view: the old step by step wizard, with the detected evidence on top -----
  function drawAdvanced() {
    const titles = [...STEPS.map(s => s.title), ...FACT_STEPS.map(s => s.title), 'Summary'];
    holder.append(
      h('div', { class: 'page-head' }, h('div', {}, h('h1', {}, 'Add a project: step by step'),
        h('p', {}, 'Each step explains what it is for, checks the value live, and says how to fix a problem.'),
        h('button', { type: 'button', class: 'link view-link', 'data-part': 'view-link', onclick: () => switchView('review') }, 'Show everything on one page'))),
      h('p', { class: 'step-count muted', 'data-part': 'step-count' }, `Step ${step} of ${titles.length}`),
      h('ol', { class: 'steps', 'aria-label': 'Progress' }, titles.map((title, i) =>
        h('li', { class: i + 1 === step ? 'current' : passed.has(i + 1) ? 'done' : '', 'aria-current': i + 1 === step ? 'step' : null },
          // Every tab can be opened at any time: a step needs a passing check only for the summary, not to be looked at.
          h('button', { type: 'button', class: 'link step-tab', 'data-step': String(i + 1), onclick: () => { step = i + 1; draw(); } }, `${i + 1}. ${title}`)))));
    if (step <= STEPS.length) drawStep(STEPS[step - 1]);
    else if (step <= STEPS.length + FACT_STEPS.length) drawFactStep(FACT_STEPS[step - STEPS.length - 1]);
    else drawSummary();
  }

  function drawStep(def) {
    const results = h('div', { 'aria-live': 'polite' });
    if (last.has(def.id)) put(results, earlier.has(def.id) ? earlierNote() : null, verdictLine(last.get(def.id).passed ? badge('Last check passed', 'ok') : badge('Last check failed', 'bad')), renderChecks(last.get(def.id)));
    const next = h('button', { class: 'primary', type: 'button' }, 'Check and continue');
    // A value edited after the check: the shown result is greyed and says "Out of date"; the step needs its check again.
    let running = false;
    let edits = 0;
    reviewEdit = () => {
      edits += 1;
      if (running) return;
      passed.delete(def.id);
      markOutdated(results, 'A value changed after this check ran. Press "Check and continue".');
    };
    const run = async (force = false) => {
      await Promise.resolve(); // a change event reaches the page's edit listener after the field's own handler, which may have started this run
      const at = edits;
      running = true;
      let result;
      try { result = await runChecks(def.id, draft, results, { force }); } finally { running = false; }
      if (result) { last.set(def.id, result); earlier.delete(def.id); }
      if (result?.passed && edits === at) passed.add(def.id); else passed.delete(def.id);
      if (result && edits !== at) markOutdated(results, 'A value changed while this check ran. Press "Check and continue".');
      persist();
      return result && edits === at ? result : (result ? { ...result, passed: false } : result);
    };
    next.addEventListener('click', () => busy(next, async () => {
      const result = await run();
      if (result?.passed) { step += 1; draw(); }
    }));
    holder.append(h('section', { class: 'card stack' },
      h('h2', {}, `Step ${def.id}: ${def.title}`),
      h('div', { class: 'purpose' }, def.purpose),
      def.id === 1 ? identityFields(draft, analysis) : def.build(draft, { mode: 'new', analysis, contextWarning, onSourceChange: () => run() }),
      results,
      h('div', { class: 'row' },
        step > 1 ? h('button', { type: 'button', onclick: () => { step -= 1; draw(); } }, 'Back') : h('span', { class: 'row' }, chooseAnotherButton(), analyzeAgainButton()),
        next)));
  }

  // An evidence step: what the folder says, an edit field where it is a setting, no check of its own.
  function drawFactStep(def) {
    const finalStep = step === STEPS.length + FACT_STEPS.length;
    const next = h('button', { class: 'primary', type: 'button', 'data-part': 'fact-continue' }, finalStep ? 'Continue to the summary' : 'Continue');
    next.addEventListener('click', () => { passed.add(def.id); step += 1; draw(); });
    holder.append(h('section', { class: 'card stack', 'data-part': 'fact-step' },
      h('h2', {}, `Step ${step}: ${def.title}`),
      h('div', { class: 'purpose' }, def.purpose),
      def.build(draft, { naming, onValidity: ok => { next.disabled = !ok; } }),
      h('div', { class: 'row' }, h('button', { type: 'button', onclick: () => { step -= 1; draw(); } }, 'Back'), next)));
  }

  async function drawSummary() {
    const results = h('div', { 'aria-live': 'polite' });
    const create = h('button', { class: 'primary', type: 'button', disabled: true }, 'Add this project');
    const recheck = h('button', { type: 'button' }, 'Run the checks again');
    // Steps whose last check failed or never ran: each is listed with a link to that step, instead of a disabled button.
    const open = STEPS.filter(s => !last.get(s.id)?.passed);
    if (open.length) {
      // Task 644: a repository without a passing build and test can still be added after the explicit choice. The full check runs
      // here, and the choice is offered only when it failed on the build, the tests or what an empty repository lacks.
      const openResults = h('div', { 'aria-live': 'polite' });
      const openCreate = h('button', { class: 'primary', type: 'button', disabled: true }, 'Add this project');
      let covered = false;
      const openChoice = noBuildChoice(draft, analysis, { onChange: () => { openCreate.disabled = !(covered && openChoice.checked()); } });
      const openCheck = async () => {
        openCreate.disabled = true;
        const result = await runChecks(6, draft, openResults, { force: false });
        if (result) { last.set(6, result); earlier.delete(6); persist(); }
        covered = !!result && !result.passed && covers(result);
        openChoice.show(covered);
        openCreate.disabled = !(covered && openChoice.checked());
        // The Add button exists only while the choice does: a failing step is otherwise a link, not a disabled button.
        if (covered) openRow.append(openCreate); else openCreate.remove();
        return result;
      };
      const openRun = h('button', { type: 'button', 'data-part': 'summary-check' }, 'Check everything');
      openRun.addEventListener('click', () => busy(openRun, openCheck));
      openCreate.addEventListener('click', async () => {
        if (openCreate.disabled) return;
        openCreate.disabled = true;
        try {
          const result = await openCheck();
          if (result && !result.passed && covers(result) && openChoice.checked()) await createProject(openResults);
        } finally { openCreate.disabled = !(covered && openChoice.checked()); }
      });
      const openRow = h('div', { class: 'row' }, h('button', { type: 'button', onclick: () => { step -= 1; draw(); } }, 'Back'), openRun);
      holder.append(h('section', { class: 'card stack', 'data-part': 'summary' },
        h('h2', {}, 'Summary'),
        h('div', { class: 'purpose' }, 'The project can be added when every step has passed its check. These steps still need a passing check:'),
        h('ul', { class: 'summary-todo', 'data-part': 'summary-todo' }, open.map(s => h('li', {},
          h('button', { type: 'button', class: 'link', 'data-step': String(s.id), onclick: () => { step = s.id; draw(); } }, `${s.id}. ${s.title}`),
          ' ', last.has(s.id) ? badge('Last check failed', 'bad') : badge('Not checked yet', 'warn')))),
        summaryList(),
        identityConfirm(),
        openRow,
        openChoice.block,
        openResults));
      return;
    }
    holder.append(h('section', { class: 'card stack' },
      h('h2', {}, 'Summary'),
      h('div', { class: 'purpose' }, 'Every required check runs once more on the whole setup. The project can be created only when none of them fails.'),
      summaryList(),
      identityConfirm(),
      h('div', { class: 'row' }, h('button', { type: 'button', onclick: () => { step -= 1; draw(); } }, 'Back'), recheck, create),
      results));
    // Create stays disabled while the checks run (and while the project is being created) and is enabled only when they passed.
    let creating = false;
    let ok = false;
    const check = async (force = false) => {
      create.disabled = true;
      const result = await runChecks(6, draft, results, { force });
      if (result) { last.set(6, result); earlier.delete(6); persist(); }
      ok = !!result?.passed;
      create.disabled = creating || !ok;
      return result;
    };
    // Create runs the checks once more, so a draft that changed (or results from earlier) are never trusted.
    create.addEventListener('click', async () => {
      if (create.disabled || creating) return;
      creating = true;
      create.disabled = true;
      try {
        const result = await check();
        if (result?.passed) await createProject(results);
      } finally {
        creating = false;
        create.disabled = !ok;
      }
    });
    recheck.addEventListener('click', () => { if (!creating) busy(recheck, () => check(true)); });
    await check();
  }

  // Agent commits use the placeholder author unless someone chooses one. While the draft still has it, the summary asks:
  // use the repository's git author when it has one, or keep the placeholder on purpose.
  let identityKept = false;
  const isPlaceholderIdentity = () => draft.identity.name === 'Autopilot' && draft.identity.email === 'autopilot@localhost';
  function identityConfirm() {
    const box = h('div', { 'data-part': 'identity-confirm' });
    const redraw = () => {
      clear(box);
      if (!isPlaceholderIdentity() || identityKept) return;
      const git = analysis && analysis.gitAuthor && analysis.gitAuthor.name && analysis.gitAuthor.email ? analysis.gitAuthor : null;
      const keep = btn({ label: 'Keep the placeholder', kind: 'text', attrs: { 'data-part': 'identity-keep' }, onclick: () => { identityKept = true; redraw(); } });
      box.append(h('div', { class: 'banner warn' },
        h('b', {}, 'Confirm who the agent commits as.'),
        h('p', {}, 'The agent commits as the placeholder Autopilot <autopilot@localhost>. A repository that requires a team account or a real address would reject or mislabel these commits, and the first pushed branch would already carry the wrong author.'),
        h('div', { class: 'row' },
          git ? btn({ label: `Use the repository's git author: ${git.name} <${git.email}>`, kind: 'primary', attrs: { 'data-part': 'identity-use-git' }, onclick: () => { draft.identity.name = git.name; draft.identity.email = git.email; persist(); draw(); } }) : null,
          keep),
        git ? null : h('p', { class: 'muted' }, 'The repository has no git user.name and user.email. Set the author in the Agent step, or keep the placeholder.')));
    };
    redraw();
    return box;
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
  return () => off();
}
