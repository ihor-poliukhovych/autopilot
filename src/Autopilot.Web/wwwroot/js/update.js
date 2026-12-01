import { get, post, put } from './api.js';
import { h, clear, put as fill, toast, busy, badge, ago } from './dom.js';

// The Update button. The page asks the server about the latest release at most once a day (the server decides);
// "Check for updates" asks at once. Nothing is installed without a click on "Update".

const POLL_MS = 1500;
const RESTART_WAIT_MS = 3 * 60 * 1000;

const wait = ms => new Promise(resolve => setTimeout(resolve, ms));

/** The text for the footer: "Autopilot 0.1.0 (abc1234)". */
export const versionLabel = status => `Autopilot ${status.current.display}`;

/** The warning for an update while work runs: names the busy projects, offers to pause their pools or to continue anyway. */
function busyNote(status, reload, proceed) {
  if (!status.busy.length) return null;
  const pause = h('button', { type: 'button' }, 'Pause the pool');
  pause.addEventListener('click', () => busy(pause, async () => {
    for (const p of status.busy) {
      try { await post(`/projects/${encodeURIComponent(p.key)}/pool/pause`); } catch (e) { toast(e.message, true); }
    }
    toast('The pool is paused. It stops starting new tasks; wait for the running work to finish, then update.');
    await reload();
  }));
  const anyway = h('button', { type: 'button' }, 'Continue anyway');
  anyway.addEventListener('click', () => busy(anyway, proceed));
  return h('div', { class: 'update-busy banner warn', role: 'alert' },
    h('p', { class: 'small' }, h('b', {}, 'Work is running: '), status.busy.map(p => `${p.key} (${p.reason})`).join('; '), '.'),
    h('p', { class: 'small' }, 'It is safer to pause the pool and let the work finish. If you continue, running tasks may be interrupted. If running work keeps the program files locked, the install fails.'),
    h('div', { class: 'row' }, pause, anyway));
}

/** Shows the log of a running update and follows it until it ends or the app comes back with the new version. */
async function follow(box, before) {
  const log = h('pre', { class: 'update-log', 'aria-live': 'polite' }, 'Starting...');
  const result = h('div', { 'aria-live': 'polite' });
  box.replaceChildren(h('div', { class: 'stack' }, h('p', { class: 'small muted' }, 'Updating. This takes a minute; Autopilot may close and start again.'), log, result));
  const until = Date.now() + RESTART_WAIT_MS;
  let seenDown = false;
  while (Date.now() < until) {
    await wait(POLL_MS);
    let p;
    try { p = await get('/update/progress'); } catch { seenDown = true; log.textContent += '\nWaiting for Autopilot to start again...'; continue; }
    log.textContent = p.lines.join('\n') || 'Starting...';
    log.scrollTop = log.scrollHeight;
    if (p.running) continue;
    if (p.result === 'updated' && (seenDown || p.current !== before)) {
      result.replaceChildren(h('div', { class: 'banner ok' }, h('b', {}, 'Updated. '), 'Autopilot restarted with the new version.', ' ',
        h('button', { type: 'button', onclick: () => location.reload() }, 'Reload the page')));
      return;
    }
    if (p.result === 'updated') {
      result.replaceChildren(h('div', { class: 'banner ok' }, h('b', {}, 'Installed. '), p.message || 'Restart Autopilot to use the new version.'));
      return;
    }
    if (p.result === 'manual') {
      result.replaceChildren(h('div', { class: 'banner' }, p.message, p.command ? h('pre', {}, p.command) : null));
      return;
    }
    if (p.result) {
      const failed = p.result === 'failed';
      result.replaceChildren(h('div', { class: 'banner ' + (failed ? 'bad' : '') },
        h('b', {}, p.result === 'rollback' ? 'Rolled back. ' : 'Not updated. '), p.message || ''));
      return;
    }
  }
  result.replaceChildren(h('div', { class: 'banner bad' }, 'Autopilot did not come back in time. Run "autopilot ui" yourself; the log is in the updates folder of the workspace.'));
}

/** Presses Update: starts it on the server, then follows the log. Running work gives a warning; other refusals are shown in place. */
async function start(box, status, reload, force = false) {
  try {
    await post('/update/start', { force });
  } catch (e) {
    const fresh = force ? status : await get('/update').catch(() => status);
    const warning = force ? null : busyNote(fresh, reload, () => start(box, fresh, reload, true));
    box.replaceChildren(warning || h('div', { class: 'banner bad' }, e.message));
    return;
  }
  await follow(box, status.current.number);
}

function releaseText(status) {
  const n = status.latest.behind;
  const headline = n ? `${n} commit${n === 1 ? '' : 's'} behind main` : 'main has moved on';
  return h('span', {}, `${headline}. `,
    h('a', { href: status.latest.compareUrl, target: '_blank', rel: 'noopener noreferrer' }, 'What\'s new'));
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

  const n = status.latest.behind;
  const headline = n ? `${n} commit${n === 1 ? '' : 's'} behind main` : 'main has moved on';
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
    h('a', { href: status.latest.compareUrl, target: '_blank', rel: 'noopener noreferrer' }, 'What\'s new'),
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

/** The clone Update pulls from: the one this build came from, or one chosen here. */
function cloneField(status, draw) {
  const input = h('input', { type: 'text', class: 'mono', id: 'update-clone', placeholder: 'Folder of your clone of the repository', 'aria-label': 'Clone folder', value: status.cloneSource === 'chosen' ? status.clone : '' });
  const save = h('button', { type: 'button' }, 'Remember');
  save.addEventListener('click', () => busy(save, async () => {
    try { await draw(await put('/update/settings', { setClone: true, clonePath: input.value.trim() })); toast(input.value.trim() ? 'Remembered.' : 'Back to the clone this build came from.'); }
    catch (e) { toast(e.message, true); }
  }));
  return h('div', { class: 'stack' },
    h('p', { class: 'small muted' }, status.clone ? `Updates are pulled in ${status.clone}${status.cloneSource === 'built' ? ' (the clone this build came from).' : '.'}` : 'Autopilot does not know the clone this build came from. Enter it below.'),
    h('div', { class: 'row' }, input, save));
}

/** The Settings block: the version, the check switch, "Check for updates" and the same Update flow. */
export function updateBlock() {
  const body = h('div', { class: 'stack', 'aria-live': 'polite' }, h('p', { class: 'muted' }, 'Reading the version...'));
  const card = h('section', { class: 'card stack' },
    h('div', { class: 'purpose' }, 'Autopilot looks at the latest commit of main on GitHub once a day. It sends nothing about your projects, paths or you, and it never updates by itself. Update does what you would do by hand: git pull in your clone, dotnet pack, dotnet tool update.'),
    body);

  async function draw(status) {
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
      h('p', {}, h('b', {}, versionLabel(status)), ' ', status.latest ? badge('behind main', 'warn') : badge('up to date', 'ok')),
      status.latest ? h('p', {}, releaseText(status)) : null,
      status.latest ? commitList(status) : null,
      h('p', { class: 'small muted' }, status.checkedAt ? `Last checked ${ago(status.checkedAt)}.` : 'Not checked yet.'),
      h('label', { class: 'row small', for: 'update-check-on' }, toggle, 'Check for new commits of main once a day'),
      cloneField(status, draw),
      where,
      h('div', { class: 'row' }, ...row),
      box);
  }

  get('/update').then(draw).catch(e => { clear(body).append(h('div', { class: 'banner bad' }, e.message)); });
  return card;
}
