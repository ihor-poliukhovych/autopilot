import { get, post } from './api.js';
import { h, clear, toast, emptyState, ago } from './dom.js';
import { btn } from './buttons.js';
import { savedText } from './kb-updates.js';
import { renderEditAccept } from './knowledge-editor.js';
import { SKILL_ROUTE } from './knowledge-skill.js';
import { renderMarkdown } from './taskedit-editor.js';

const base = key => `/projects/${encodeURIComponent(key)}/kb/proposals`;

// The project skill is not a repository file, so there is no pull request or uncommitted file to name.
const appliedText = (proposal, text, update) => (proposal.targetPath === SKILL_ROUTE ? 'Saved the project skill. The next agent run gets it.' : savedText(text, update));

/** How many diff lines an open proposal shows before "Show all". */
export const DIFF_PREVIEW = 14;

/** One diff line with its colour class. A new entry has no diff, so its text is shown as added lines. */
export function diffLines(proposal) {
  const text = proposal.diff ?? proposal.content ?? '';
  const added = proposal.kind === 'NewEntry';
  return text.replace(/\r\n/g, '\n').replace(/\n$/, '').split('\n').map(line => {
    let kind = '';
    if (added) kind = 'add';
    else if (line.startsWith('@@')) kind = 'hunk';
    else if (line.startsWith('+') && !line.startsWith('+++')) kind = 'add';
    else if (line.startsWith('-') && !line.startsWith('---')) kind = 'del';
    return h('span', { class: 'ln ' + kind }, (added ? '+' : '') + line);
  });
}

/** The lines of a stored diff that can still be read when it does not apply: hunk headers and added lines. */
export function readableLines(diff) {
  return diffLines({ kind: 'ChangeEntry', diff }).filter(l => l.className === 'ln hunk' || l.className === 'ln add');
}

/** Markdown text without its front matter block, for the rendered Result view. */
export function bodyOf(text) {
  return String(text ?? '').replace(/^---\r?\n[\s\S]*?\r?\n---\r?\n?/, '');
}

/** The title of a new entry's text: its front matter title, else its first heading, else null. */
export function frontMatterTitle(content) {
  const text = String(content ?? '');
  const m = /^---\r?\n([\s\S]*?)\r?\n---/.exec(text);
  const line = m && /^title:\s*(.+)$/m.exec(m[1]);
  if (line) return line[1].trim().replace(/^(['"])(.*)\1$/, '$2');
  const head = /^#\s+(.+)$/m.exec(m ? text.slice(m[0].length) : text);
  return head ? head[1].trim() : null;
}

/**
 * The sentence of a proposal's bar: Change "<entry title>" or New entry "<title>", with "Needs a rewrite:" in front
 * when it cannot be accepted as written. `titles` maps a path to the title of an entry on the page.
 */
export function proposalSentence(p, titles) {
  const named = p.targetPath === SKILL_ROUTE
    ? (p.kind === 'NewEntry' ? 'New project skill' : 'Change the project skill')
    : p.kind === 'NewEntry'
      ? `New entry “${frontMatterTitle(p.content) || p.targetPath}”`
      : `Change “${titles?.get(p.targetPath) || p.targetPath}”`;
  const lower = `${named[0].toLowerCase()}${named.slice(1)}`;
  if (p.conflict && p.kind === 'ChangeEntry') return `Conflicts with the file: ${lower}`;
  if (p.needsRewrite || p.malformed) return `Needs a rewrite: ${lower}`;
  return p.cannotApply ? `Out of date: ${lower}` : named;
}

/**
 * The review queue of knowledge proposals, drawn into `view`: one next-step bar per proposal (the D-087 style) with
 * Reject and Accept, the first one open with its diff, the others closed to their bar. After a decision the next opens.
 * `titles` (path to entry title) names the changed entries; `changed()` runs after an accept or reject; `onCount(n)`
 * gets the number that wait after each read (null when the read failed).
 */
export async function renderProposals({ view, key, changed, titles = new Map(), onCount, onDirty }) {
  const list = h('div', { class: 'kb-props', 'data-part': 'kb-proposals' });
  let open = null;
  let items = [];
  const views = new Map(); // proposal id to 'changes' or 'result'

  // Accepting commits and pushes to the knowledge pull request, which can take many seconds: the item says so at once,
  // and every Accept and Reject waits until it is done, so two saves never race on the branch.
  let busy = null;

  async function decide(proposal, action) {
    if (busy) return;
    busy = { id: proposal.id, action };
    draw();
    const at = items.findIndex(x => x.id === proposal.id);
    try {
      const result = await post(`${base(key)}/${proposal.id}/${action}`);
      toast(action === 'accept' ? appliedText(proposal, `Applied ${proposal.targetPath}.`, result?.update) : 'Proposal rejected.');
      open = items[at + 1]?.id ?? items[at - 1]?.id ?? null;
    } catch (e) { toast(e.message, true); }
    busy = null;
    await paint();
    changed?.();
  }

  // Refresh rebuilds the change on the current file by a three-way merge on the server (no model call). A clean merge turns
  // the item into a normal change; a conflict or a malformed diff offers Edit and accept instead.
  async function refreshOne(proposal) {
    if (busy) return;
    busy = { id: proposal.id, action: 'refresh' };
    draw();
    let outcome = null;
    try {
      const result = await post(`${base(key)}/${proposal.id}/refresh`);
      outcome = result?.refresh ?? null;
      if (outcome === 'merged') toast(`Refreshed ${proposal.targetPath}. You can accept it now.`);
      open = proposal.id;
    } catch (e) { toast(`Cannot refresh: ${e.message}`, true); }
    busy = null;
    await paint();
    const part = outcome === 'merged' ? 'kb-accept' : outcome ? 'kb-edit-accept' : 'kb-refresh';
    list.querySelector(`section[data-id="${proposal.id}"]`)?.querySelector(`[data-part="${part}"]`)?.focus();
    changed?.();
  }

  // Edit and accept takes the right pane in place of the queue; Cancel brings the queue back on the same proposal.
  let editing = false;
  function editAccept(proposal) {
    if (busy || editing) return;
    editing = true;
    const pane = view.querySelector('[data-part="kb-proposals-view"]');
    const host = h('div', { 'data-part': 'kb-edit-accept-host' });
    const leave = () => { host.remove(); editing = false; if (pane) pane.hidden = false; onDirty?.(false); };
    const proposed = data => (data.malformed
      ? h('div', {}, h('pre', { class: 'kb-diff' }, ...(data.addedLines || []).map(l => h('span', { class: 'ln add' }, `+${l}`))),
        h('p', { class: 'muted small' }, 'The diff could not be read as a whole, so only its added lines are shown.'))
      : h('pre', { class: 'kb-diff' }, ...diffLines({ kind: 'ChangeEntry', diff: data.diff })));
    host.append(renderEditAccept({
      key, proposal, sentence: proposalSentence(proposal, titles), proposed, onDirty,
      onClose: async () => { leave(); open = proposal.id; await paint(); list.querySelector(`section[data-id="${proposal.id}"]`)?.querySelector('[data-part="kb-edit-accept"]')?.focus(); },
      onDone: async result => {
        toast(appliedText(proposal, `Applied ${proposal.targetPath} (edited).`, result?.update));
        const at = items.findIndex(x => x.id === proposal.id);
        open = items[at + 1]?.id ?? items[at - 1]?.id ?? null;
        leave();
        await paint();
        changed?.();
      },
    }));
    if (pane) pane.hidden = true;
    view.append(host);
  }

  function card(p) {
    const isOpen = p.id === open;
    const lines = diffLines(p);
    const diffId = `kb-diff-${p.id}`;
    // A proposal that needs a rewrite, or no longer fits the file (the server's cannotApply), can only be rejected.
    const blocked = p.needsRewrite || !!p.cannotApply;
    // A change that cannot apply is refreshed first; one that is malformed, or whose refresh conflicted, is edited by hand.
    const isChange = p.kind === 'ChangeEntry';
    const hand = blocked && isChange && (!!p.malformed || !!p.conflict);
    const refreshable = blocked && isChange && !hand;
    const state = blocked ? 'wait' : p.kind === 'NewEntry' ? 'new' : 'chg';
    const toggle = h('button', {
      type: 'button', class: 'kb-prop-toggle', 'data-part': 'kb-prop-toggle', 'aria-expanded': String(isOpen), 'aria-controls': diffId,
      onclick: () => { open = isOpen ? null : p.id; draw(); },
    },
    h('span', { class: 'kb-tw', 'aria-hidden': 'true' }, isOpen ? '▾' : '▸'),
    h('span', { class: 'kb-dot', 'aria-hidden': 'true' }),
    h('b', { class: 'kb-prop-title' }, proposalSentence(p, titles)));
    const added = lines.filter(l => l.className === 'ln add').length;
    const removed = lines.filter(l => l.className === 'ln del').length;
    const sources = p.sourceTaskIds || [];
    const meta = h('div', { class: 'kb-prop-meta' },
      h('code', {}, p.targetPath),
      sources.length ? h('span', {}, 'from ', ...sources.flatMap((id, i) => [i ? ' ' : '', h('a', { href: `#/p/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}` }, `#${id}`)])) : null,
      p.createdAt ? h('span', {}, ago(p.createdAt)) : null,
      p.refreshedAt ? h('span', { class: 'kb-prop-rev', 'data-part': 'kb-refreshed' }, `refreshed ${ago(p.refreshedAt)}`) : null,
      h('span', {}, p.kind === 'NewEntry' ? `${lines.length} lines` : `+${added} −${removed}`));
    const dot = text => String(text).replace(/\.$/, '');
    const reason = hand && p.conflict ? 'The same lines changed in the file since this was written. Edit the text yourself and accept it.'
      : hand ? `${p.rewriteReason || p.cannotApply} Edit and accept shows its added lines next to the file.`
        : p.needsRewrite ? p.rewriteReason
          : p.cannotApply ? (isChange
            ? `The file changed after this was written (${dot(p.cannotApply)}). Refresh rebuilds the change on the current file.`
            : `The file changed after this was written, so it cannot be applied (${dot(p.cannotApply)}). Reject it; a later task can propose it again.`)
            : p.reason;
    const mine = busy?.id === p.id;
    const actions = mine
      ? h('div', { class: 'kb-nb-acts kb-prop-busy', 'data-part': 'kb-prop-busy', role: 'status' },
        h('span', { class: 'te-spinner', 'aria-hidden': 'true' }),
        busy.action === 'accept' ? (p.targetPath === SKILL_ROUTE ? 'Saving the project skill…' : 'Saving to the pull request…') : busy.action === 'refresh' ? 'Refreshing on the current file' : 'Rejecting…')
      : h('div', { class: 'kb-nb-acts' },
        // #859: an open proposal that can only be rejected has Reject as its one blue step; closed ones keep the plain Reject.
        btn({ label: 'Reject', kind: isOpen && blocked && !isChange ? 'primary' : 'secondary', disabled: !!busy, attrs: { 'data-part': 'kb-reject' }, onclick: () => decide(p, 'reject') }),
        refreshable ? btn({ label: 'Refresh', kind: 'primary', disabled: !!busy, attrs: { 'data-part': 'kb-refresh' }, onclick: () => refreshOne(p) }) : null,
        hand ? btn({ label: 'Edit and accept', kind: 'primary', disabled: !!busy, attrs: { 'data-part': 'kb-edit-accept' }, onclick: () => editAccept(p) }) : null,
        blocked ? null : btn({ label: 'Accept', kind: 'primary', disabled: !!busy, attrs: { 'data-part': 'kb-accept' }, onclick: () => decide(p, 'accept') }));
    const bar = h('div', { class: `kb-nb ${state}` },
      h('div', { class: 'kb-nb-txt' }, toggle, reason ? h('span', { class: 'kb-nb-why', 'data-part': p.needsRewrite || (hand && !p.conflict) ? 'kb-needs-rewrite' : p.cannotApply || p.conflict ? 'kb-cannot-apply' : 'kb-reason' }, reason) : null, meta),
      actions);
    let diff = null;
    if (isOpen) {
      const isNew = p.kind === 'NewEntry';
      const broken = blocked && isChange;
      const resultText = isNew ? p.content : (!blocked && typeof p.result === 'string' ? p.result : null);
      const view = resultText === null ? 'changes' : isNew ? 'result' : (views.get(p.id) || 'changes');
      const shown = broken ? readableLines(p.diff ?? p.content) : lines;
      const tab = (name, label) => h('button', {
        type: 'button', class: 'kb-prop-tab' + (view === name ? ' on' : ''), 'data-part': `kb-view-${name}`, 'aria-pressed': String(view === name),
        onclick: () => { views.set(p.id, name); draw(); list.querySelector(`section[data-id="${p.id}"] [data-part="kb-view-${name}"]`)?.focus(); },
      }, label);
      const tabs = !isNew && resultText !== null
        ? h('div', { class: 'kb-prop-tabs', role: 'group', 'aria-label': 'View of the proposal' }, tab('changes', 'Changes'), tab('result', 'Result')) : null;
      let body;
      let more = null;
      if (view === 'result') {
        body = h('div', { class: 'kb-prop-result md', id: diffId, 'data-part': 'kb-result' });
        body.innerHTML = renderMarkdown(bodyOf(resultText));
      } else {
        const long = shown.length > DIFF_PREVIEW;
        const pre = h('pre', { class: 'kb-diff', id: diffId }, ...(long ? shown.slice(0, DIFF_PREVIEW) : shown));
        body = pre;
        more = long ? btn({
          label: `Show all ${shown.length} lines`, kind: 'text', attrs: { 'data-part': 'kb-show-all' },
          onclick: ev => { clear(pre); pre.append(...shown); ev.currentTarget.remove(); },
        }) : null;
      }
      const note = broken
        ? h('p', { class: 'muted small kb-prop-note', 'data-part': 'kb-broken-note' }, 'This change does not apply as it is. Only its hunk headers and added lines are shown.')
        : blocked && isNew ? h('p', { class: 'muted small kb-prop-note', 'data-part': 'kb-broken-note' }, 'This entry cannot be accepted as it is. Its proposed text is shown.') : null;
      diff = h('div', { class: 'kb-prop-diff' }, tabs, note, body, more ? h('div', { class: 'kb-prop-more' }, more) : null);
    }
    return h('section', { class: 'kb-prop' + (isOpen ? ' open' : ''), 'data-id': p.id, 'data-part': 'kb-proposal', 'aria-busy': mine ? 'true' : null }, bar, diff);
  }

  function draw() {
    clear(list);
    if (!items.length) {
      list.append(emptyState('Search or pick an entry on the left. Changes that finished tasks suggest show up here.', null, 'Nothing waits for you'));
      return;
    }
    for (const p of items) list.append(card(p));
  }

  async function paint() {
    try { items = await get(base(key)); } catch (e) {
      items = [];
      clear(list).append(emptyState(e.message, null, 'Cannot read the proposals'));
      onCount?.(null);
      return;
    }
    if (!items.some(x => x.id === open)) open = items[0]?.id ?? null;
    onCount?.(items.length);
    draw();
  }

  view.append(h('div', { class: 'card kb-pane', 'data-part': 'kb-proposals-view', role: 'region', 'aria-label': 'Knowledge proposals' },
    h('h2', {}, 'Proposals to review'),
    h('p', { class: 'kb-pane-sub' }, 'Finished tasks suggest these changes. Accepting one commits it to the knowledge pull request; agents read it once that is merged. A change to the project skill is saved at once and never committed.'),
    list));
  await paint();
}
