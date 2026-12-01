import { get, post } from './api.js';
import { h, clear, toast, emptyState } from './dom.js';
import { waited } from './inbox.js';

// The Needs-you list of the workspace (#/needs): what waits for a person in every project, one action per item. It reads each project's
// own inbox (GET /projects/{key}/inbox), so it shows exactly what the Inbox tab shows. Master decisions answered
// today (inbox/answered) are a count with a link to that project's Inbox, so they can be reviewed.

const base = key => `/projects/${encodeURIComponent(key)}`;
const KIND = { paused: 'Paused', parked: 'Parked', question: 'Question', done: 'Done?' };

/** Reads every project's inbox; one failing project becomes an error entry and does not hide the others. */
export async function loadHome(projects) {
  return Promise.all(projects.map(async p => {
    const [inbox, answered] = await Promise.all([
      get(`${base(p.key)}/inbox`).then(items => ({ items: items || [] }), e => ({ error: e?.message || 'could not be read' })),
      get(`${base(p.key)}/inbox/answered`).then(a => a || [], () => []),
    ]);
    return { project: p, items: inbox.items || [], error: inbox.error || null, answered };
  }));
}

export async function render({ view, state }) {
  const projects = state?.projects || [];
  const list = h('ul', { class: 'w-list home-list' });
  const body = h('div', { 'data-page': 'home' });
  view.append(h('h1', {}, 'Needs you'), body);
  let stopped = false;

  async function load() {
    const results = await loadHome(projects);
    if (stopped) return;
    clear(list);
    clear(body);
    const decisions = [];
    const errors = [];
    let count = 0;
    for (const r of results) {
      const name = r.project.displayName || r.project.key;
      if (r.error) errors.push(h('div', { class: 'banner bad', 'data-part': 'home-error', 'data-project': r.project.key }, `${name}: the inbox could not be read (${r.error}).`));
      for (const item of r.items) { list.append(row(r.project, item)); count++; }
      if (r.answered.length) {
        decisions.push(h('li', { 'data-part': 'home-decisions', 'data-project': r.project.key },
          h('a', { href: `#/p/${encodeURIComponent(r.project.key)}/inbox` },
            `${name}: ${r.answered.length} master decision${r.answered.length === 1 ? '' : 's'} answered today, review in the Inbox`)));
      }
    }
    body.append(...errors);
    if (count) body.append(list);
    else if (!errors.length) body.append(emptyState('Questions, parked tasks and pauses from every project show up here.', { href: '#/projects', label: 'Go to Projects' }, 'Nothing waits for you'));
    if (decisions.length) body.append(h('h2', {}, 'Decisions to review'), h('ul', { class: 'home-decisions' }, ...decisions));
  }

  function row(project, item) {
    const key = project.key;
    const name = project.displayName || key;
    const act = async (path, done) => {
      try { await post(`${base(key)}${path}`); toast(done); await load(); } catch (e) { toast(e.message, true); }
    };
    let action;
    if (item.kind === 'paused') action = h('button', { type: 'button', class: 'outline sm', 'data-action': 'resume', onclick: () => act('/pool/resume', 'Pause lifted. If no pool run is working, start it with Run pool.') }, 'Resume');
    else if (item.kind === 'parked') action = h('button', { type: 'button', class: 'outline sm', 'data-action': 'retry', onclick: () => act(`/pool/parked/${encodeURIComponent(item.id)}/unpark`, `#${item.id} is back in the pool.`) }, 'Retry');
    else action = h('a', { class: 'btn outline sm', 'data-action': 'answer', href: `#/p/${encodeURIComponent(key)}/inbox` }, item.kind === 'done' ? 'Review' : 'Answer');
    const why = item.kind === 'question' ? (item.question?.question || '').split(/\r?\n/).find(l => l.trim()) || item.parkReason : item.parkReason;
    return h('li', { class: 'w-row', 'data-kind': item.kind, 'data-project': key, 'data-id': item.id ?? '' },
      h('div', { class: 'w-line' },
        h('span', { class: 'kind ' + (item.kind === 'question' ? 'q' : 'act') }, KIND[item.kind] || item.kind),
        h('span', { class: 'w-project', 'data-part': 'project' }, name),
        item.kind === 'paused' ? null : h('span', { class: 'w-id' }, `#${item.id}`),
        h('span', { class: 'w-title', title: item.title }, item.title || ''),
        h('span', { class: 'w-end' }, h('span', { class: 'age' }, waited(item.createdAt)), action)),
      why ? h('div', { class: 'w-why', title: why }, why) : null);
  }

  await load();
  return () => { stopped = true; };
}
