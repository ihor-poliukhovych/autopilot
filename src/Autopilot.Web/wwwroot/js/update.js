import { get, post, put } from './api.js';
import { h, clear, put as fill, toast, busy, badge, ago, ask } from './dom.js';

// The Update button. The page asks the server about the latest release at most once a day (the server decides);
// "Check for updates" asks at once. Nothing is installed without a click on "Update".

const POLL_MS = 1500;
const RESTART_WAIT_MS = 3 * 60 * 1000;

const wait = ms => new Promise(resolve => setTimeout(resolve, ms));

/** The text for the footer: "Autopilot 1.0.0 (abc1234)". */
export const versionLabel = status => `Autopilot ${status.current.display}`;

const plural = (n, word) => `${n} ${word}${n === 1 ? '' : 's'}`;

/** The command a person runs to start a pool run that this app cannot start again. */
const manualCommand = p => p.command || `autopilot pool run --project ${p.key}`;

/** "Running now: project dev-autopilot, 4 agents, 4 tasks." */
function runningText(status) {
  const pools = status.pools || [];
  const agents = pools.reduce((n, p) => n + p.agents, 0);
  const tasks = pools.reduce((n, p) => n + p.tasks, 0);
  const keys = status.busy.map(p => p.key).join(', ');
  const parts = [`project ${keys}`];
  if (agents) parts.push(plural(agents, 'agent'));
  if (tasks) parts.push(plural(tasks, 'task'));
  return `Running now: ${parts.join(', ')}.`;
}

/** Pools whose run this app cannot start again after the update (it was started by something else). */
const notRestartable = status => (status.pools || []).filter(p => p.pool && !p.restartable);

/** Work is running: what runs, and two ways to update instead of a refusal. */
function choice(box, status, reload) {
  const agents = (status.pools || []).reduce((n, p) => n + p.agents, 0);
  const manual = notRestartable(status);
  const wait = h('button', { type: 'button', class: 'primary' }, 'Pause, update when the agents finish ', h('span', { class: 'update-rec' }, '(recommended)'));
  wait.addEventListener('click', () => busy(wait, () => start(box, status, reload, 'wait')));
  const stop = h('button', { type: 'button', class: 'danger' }, 'Update now, stop the agents');
  stop.addEventListener('click', () => busy(stop, async () => {
    const sentence = manual.length
      ? `The pool run was started by something else, so it will not start again by itself. You start it again after the update.`
      : 'The pool run starts again after the update.';
    const ok = await ask({
      title: 'Stop the agents and update?',
      body: h('p', { class: 'muted' }, `${agents ? plural(agents, 'running agent') : 'The running work'} stop${agents === 1 ? 's' : ''}. Their tasks start again from the last step they finished. ${sentence}`),
      confirm: 'Stop and update', danger: true, cancel: 'Back',
    });
    if (ok) await start(box, status, reload, 'stop');
  }));
  box.replaceChildren(h('div', { class: 'update-choice', role: 'group', 'aria-label': 'Work is running' },
    h('p', { class: 'small muted', role: 'status' }, runningText(status)),
    manual.length ? h('div', { class: 'update-manual' }, badge('Start the pool again yourself', 'warn'),
      h('p', { class: 'small muted' }, 'The run was started by something else, so it will not restart on its own.')) : null,
    wait, stop));
}

/** The pools the update could not start again: the exact command, never left silent. */
function poolNote(p) {
  const manual = (p.pools || []).filter(x => !x.restarted);
  if (!manual.length) return null;
  return h('div', { class: 'update-manual' }, badge('Start the pool again yourself', 'warn'),
    ...manual.map(x => h('div', {}, h('p', { class: 'small muted' }, `Project ${x.key}: the pool run is not running.`), x.command ? h('pre', {}, x.command) : null)));
}

/** Shows the log of a running update and follows it until it ends or the app comes back with the new version. */
async function follow(box, before) {
  const log = h('pre', { class: 'update-log', 'aria-live': 'polite' }, 'Starting...');
  const result = h('div', { 'aria-live': 'polite' });
  const waiting = h('div', { class: 'update-wait', role: 'status', 'aria-live': 'polite' });
  box.replaceChildren(h('div', { class: 'stack' }, waiting, h('p', { class: 'small muted' }, 'Updating. This takes a minute; Autopilot may close and start again.'), log, result));
  let total = 0;
  const show = (p, node) => result.replaceChildren(node, poolNote(p));
  const cancel = h('button', { type: 'button', class: 'link' }, 'Cancel');
  cancel.addEventListener('click', () => busy(cancel, async () => { try { await post('/update/cancel'); } catch (e) { toast(e.message, true); } }));
  function drawWaiting(p) {
    const w = p.waiting;
    if (!p.running || p.mode !== 'wait' || !w || (!w.agents && !w.merging)) { waiting.replaceChildren(); return; }
    total = Math.max(total, w.agents);
    waiting.replaceChildren(h('h2', {}, 'Pool paused'),
      h('p', { class: 'small muted' }, w.agents
        ? `Waiting for ${w.agents} of ${total} agents to finish, then the update runs and the pool resumes.`
        : 'Waiting for a merge to finish, then the update runs and the pool resumes.'),
      h('div', { class: 'row' }, badge(w.agents ? `${w.agents} running` : 'merging', 'run'), cancel));
  }
  const until = Date.now() + RESTART_WAIT_MS;
  let seenDown = false;
  while (Date.now() < until) {
    await wait(POLL_MS);
    let p;
    try { p = await get('/update/progress'); } catch { seenDown = true; log.textContent += '\nWaiting for Autopilot to start again...'; continue; }
    log.textContent = p.lines.join('\n') || 'Starting...';
    log.scrollTop = log.scrollHeight;
    drawWaiting(p);
    if (p.running) continue;
    if (p.result === 'updated' && (seenDown || p.current !== before)) {
      show(p, h('div', { class: 'banner ok' }, h('b', {}, 'Updated. '), 'Autopilot restarted with the new version.', ' ',
        h('button', { type: 'button', onclick: () => location.reload() }, 'Reload the page')));
      return;
    }
    if (p.result === 'updated') {
      show(p, h('div', { class: 'banner ok' }, h('b', {}, 'Installed. '), p.message || 'Restart Autopilot to use the new version.'));
      return;
    }
    if (p.result === 'manual') {
      show(p, h('div', { class: 'banner' }, p.message, p.command ? h('pre', {}, p.command) : null));
      return;
    }
    if (p.result) {
      const failed = p.result === 'failed';
      show(p, h('div', { class: 'banner ' + (failed ? 'bad' : '') },
        h('b', {}, p.cancelled ? 'Cancelled. ' : p.result === 'rollback' ? 'Rolled back. ' : 'Not updated. '), p.cancelled ? 'The pool goes on.' : p.message || ''));
      return;
    }
  }
  result.replaceChildren(h('div', { class: 'banner bad' }, 'Autopilot did not come back in time. Run "autopilot ui" yourself; the log is in the updates folder of the workspace.'));
}

/** Presses Update: starts it on the server, then follows the log. Running work shows the choice; other refusals are shown in place. */
async function start(box, status, reload, mode = null) {
  if (!mode && status.busy.length) { choice(box, status, reload); return; }
  try {
    await post('/update/start', mode ? { mode } : {});
  } catch (e) {
    const fresh = mode ? null : await get('/update').catch(() => null);
    if (fresh && fresh.busy.length) { choice(box, fresh, reload); return; }
    box.replaceChildren(h('div', { class: 'banner bad' }, e.message));
    return;
  }
  await follow(box, status.current.number);
}

/** "Release 1.0.1 is available" (the release feed) or "4 commits behind main" (a clone). */
export function headlineOf(status) {
  if (status.latest.release) return `Release ${status.latest.release} is available`;
  const n = status.latest.behind;
  return n ? `${n} commit${n === 1 ? '' : 's'} behind main` : 'main has moved on';
}

function releaseText(status) {
  const headline = headlineOf(status);
  return h('span', {}, `${headline}. `,
    h('a', { href: status.latest.compareUrl, target: '_blank', rel: 'noopener noreferrer' }, 'What\'s new ↗'));
}

/** The subjects of the new commits, newest first, folded away by default. */
function commitList(status) {
  const commits = status.latest.commits || [];
  if (!commits.length) return null;
  return h('details', { class: 'update-commits small' }, h('summary', {}, 'The new commits'),
    h('ul', {}, ...commits.map(c => h('li', {}, h('code', {}, c.sha), ' ', c.subject))));
}

const ARROW = 'M8 13V3M3.5 7.5 8 3l4.5 4.5';

/** The up-arrow icon of the pill (decorative; the button carries the label). */
function arrow() {
  const svg = document.createElementNS('http://www.w3.org/2000/svg', 'svg');
  svg.setAttribute('width', '14'); svg.setAttribute('height', '14'); svg.setAttribute('viewBox', '0 0 16 16'); svg.setAttribute('aria-hidden', 'true');
  const path = document.createElementNS('http://www.w3.org/2000/svg', 'path');
  path.setAttribute('d', ARROW); path.setAttribute('fill', 'none'); path.setAttribute('stroke', 'currentColor');
  path.setAttribute('stroke-width', '1.7'); path.setAttribute('stroke-linecap', 'round'); path.setAttribute('stroke-linejoin', 'round');
  svg.append(path);
  return svg;
}

let outsideBound = false;

/** The update pill in the header: "Update · 4". Hidden when there is nothing newer. A click opens the popover under it. */
export async function updateBanner(host) {
  let status;
  try { status = await get('/update'); } catch { return; }
  const footer = document.getElementById('app-version');
  if (footer) footer.textContent = versionLabel(status) + ' · ';
  if (!status.latest) { host.hidden = true; host.replaceChildren(); return; }

  const n = status.latest.release ? null : status.latest.behind;
  const headline = headlineOf(status);
  const box = h('div', { class: 'update-progress' });
  const popId = 'update-pop';
  const pill = h('button', { type: 'button', class: 'update-pill', 'aria-expanded': 'false', 'aria-controls': popId, 'aria-haspopup': 'dialog', 'aria-label': `Update available: ${headline}` },
    arrow(), h('span', { class: 'update-pill-label' }, n ? 'Update · ' : 'Update'), n ? h('span', { class: 'update-pill-n' }, String(n)) : null);
  const update = h('button', { type: 'button', class: 'primary' }, 'Update');
  update.addEventListener('click', () => busy(update, async () => {
    const fresh = await get('/update').catch(() => status);
    await start(box, fresh, () => updateBanner(host));
  }));
  const hide = h('button', { type: 'button', class: 'update-hide' }, 'Hide for now');
  const pop = h('div', { class: 'update-pop', id: popId, role: 'dialog', 'aria-label': 'Update', hidden: true },
    h('h2', {}, headline),
    h('a', { href: status.latest.compareUrl, target: '_blank', rel: 'noopener noreferrer' }, 'What\'s new ↗'),
    commitList(status),
    h('div', { class: 'update-row' }, update, hide),
    box);

  const open = on => { pop.hidden = !on; pill.setAttribute('aria-expanded', String(on)); };
  const close = back => { open(false); if (back) pill.focus(); };
  pill.addEventListener('click', () => open(pop.hidden));
  hide.addEventListener('click', () => { open(false); host.hidden = true; });
  host.onkeydown = e => { if (e.key === 'Escape' && !pop.hidden) { e.stopPropagation(); close(true); } };
  if (!outsideBound) {
    outsideBound = true;
    document.addEventListener('click', e => {
      const p = host.querySelector('.update-pop');
      if (p && !p.hidden && !host.contains(e.target)) { p.hidden = true; host.querySelector('.update-pill')?.setAttribute('aria-expanded', 'false'); }
    });
  }
  host.hidden = false;
  host.replaceChildren(pill, pop);
}

/** The clone Update pulls from when the source is the clone: the one this build came from, or one chosen here. */
function cloneField(status, draw) {
  const input = h('input', { type: 'text', class: 'mono', id: 'update-clone', placeholder: 'Folder of your clone of the repository', 'aria-label': 'Clone folder', value: status.cloneSource === 'chosen' ? status.clone : '' });
  const save = h('button', { type: 'button' }, 'Remember');
  save.addEventListener('click', () => busy(save, async () => {
    try { await draw(await put('/update/settings', { setClone: true, clonePath: input.value.trim() })); toast(input.value.trim() ? 'Remembered.' : 'Back to the clone this build came from.'); }
    catch (e) { toast(e.message, true); }
  }));
  return h('div', { class: 'stack' },
    h('p', { class: 'small muted' }, status.source === 'feed'
      ? 'Updates install the newest release from NuGet.org. To update from a clone of the repository instead (the head of main), enter its folder below.'
      : status.clone ? `Updates are pulled in ${status.clone}${status.cloneSource === 'built' ? ' (the clone this build came from).' : '.'}` : 'Autopilot does not know the clone this build came from. Enter it below.'),
    h('div', { class: 'row' }, input, save));
}

/** The Settings block: the version, the check switch, "Check for updates" and the same Update flow. */
export function updateBlock() {
  const body = h('div', { class: 'stack', 'aria-live': 'polite' }, h('p', { class: 'muted' }, 'Reading the version...'));
  const purpose = h('div', { class: 'purpose' }, 'Autopilot looks for a newer version once a day. It sends nothing about your projects, paths or you, and it never updates by itself.');
  const card = h('section', { class: 'card stack' },
    purpose,
    body);

  async function draw(status) {
    purpose.textContent = status.source === 'feed'
      ? 'Autopilot asks NuGet.org for the newest release once a day. It sends nothing about your projects, paths or you, and it never updates by itself. Update does what autopilot update does: dotnet tool update --global Autopilot.'
      : 'Autopilot looks at the latest commit of main on GitHub once a day. It sends nothing about your projects, paths or you, and it never updates by itself. Update builds from your clone, as autopilot update --from-clone does: git pull, dotnet pack, dotnet tool update.';
    const box = h('div', { class: 'update-progress' });
    const check = h('button', { type: 'button' }, 'Check for updates');
    check.addEventListener('click', () => busy(check, async () => {
      try {
        const next = await post('/update/check');
        if (!next.latest && next.outcome === 'unknown') toast('Could not reach the release feed. Try again later.', true);
        else if (!next.latest) toast('This is the latest release.');
        await draw(next);
        updateBanner(document.getElementById('update-host'));
      } catch (e) { toast(e.message, true); }
    }));
    const toggle = h('input', { type: 'checkbox', id: 'update-check-on' });
    toggle.checked = status.checkEnabled;
    toggle.addEventListener('change', async () => {
      try {
        const next = await put('/update/settings', { checkEnabled: toggle.checked });
        toast(next.checkEnabled ? 'Autopilot will check once a day.' : 'The daily check is off. Nothing is sent.');
        await draw(next);
      } catch (e) { toast(e.message, true); toggle.checked = !toggle.checked; }
    });
    const row = [check];
    if (status.latest) {
      const update = h('button', { type: 'button', class: 'primary' }, 'Update');
      update.addEventListener('click', () => busy(update, async () => start(box, await get('/update').catch(() => status), async () => draw(await get('/update')))));
      row.unshift(update);
    }

    const where = status.install === 'tool' ? null : h('p', { class: 'small muted' },
      'This copy was not installed as a global .NET tool, so Autopilot cannot replace itself. Update shows the commands to run.');
    fill(clear(body),
      h('p', {}, h('b', {}, versionLabel(status)), ' ', status.latest ? badge(status.latest.release ? 'update available' : 'behind main', 'warn') : badge('up to date', 'ok')),
      status.latest ? h('p', {}, releaseText(status)) : null,
      status.latest ? commitList(status) : null,
      h('p', { class: 'small muted' }, status.checkedAt ? `Last checked ${ago(status.checkedAt)}.` : 'Not checked yet.'),
      h('label', { class: 'row small', for: 'update-check-on' }, toggle, status.source === 'feed' ? 'Check for a new release once a day' : 'Check for new commits of main once a day'),
      cloneField(status, draw),
      where,
      h('div', { class: 'row' }, ...row),
      box);
  }

  get('/update').then(draw).catch(e => { clear(body).append(h('div', { class: 'banner bad' }, e.message)); });
  return card;
}
