import { h, svgIcon } from './dom.js';

export const LOCK_TEXT = 'Edited in the tracker';

/** The lock icon shown next to a field that tracker projects keep read only. `part` is its data-part. */
export function lockIcon(part) {
  return h('span', { class: 'te-lock', 'data-part': part, role: 'img', 'aria-label': LOCK_TEXT, title: LOCK_TEXT },
    svgIcon('M3.5 5.5V4a2.5 2.5 0 015 0v1.5M2.5 5.5h7v5h-7z', 14));
}

const pad = n => String(n).padStart(2, '0');

/** 'YYYY-MM-DD HH:mm' (local time) of a date or an ISO string; '' when there is none or it is not a date. */
export function formatSyncTime(value) {
  if (value === null || value === undefined || value === '') return '';
  const d = value instanceof Date ? value : new Date(value);
  if (Number.isNaN(d.getTime())) return '';
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
}

/** The text of the tracker info banner. */
export function trackerBannerText(lastSyncedAt) {
  const when = formatSyncTime(lastSyncedAt);
  return `Title, text and labels are edited in the tracker. ${when ? `Last sync: ${when}` : 'Not synced yet'}.`;
}

/** { url, text } of the GitHub issue a task came from ("GitHub #41"), or null. Only an https github.com link is used. */
export function githubIssue(task) {
  const m = /^github:[^#]+#(\d+)$/i.exec(task?.externalId || '');
  if (!m) return null;
  let url = null;
  try { const u = new URL(task.externalUrl || ''); if (u.protocol === 'https:' && u.hostname === 'github.com') url = u.href; } catch { url = null; }
  return url ? { url, text: `GitHub #${m[1]}` } : null;
}

/**
 * Tracker props for renderShell from a task detail (TaskDetailView as JSON): a task with an external id or url
 * is a tracker task. Returns { readOnly, trackerUrl, lastSyncedAt }.
 */
export function trackerProps(detail) {
  const task = detail?.task || {};
  // A task taken in from a GitHub issue (task 625) is a local task: it stays editable and only links to its issue.
  const issue = githubIssue(task);
  if (issue) return { readOnly: false, trackerUrl: null, lastSyncedAt: null, issue };
  const readOnly = !!(task.externalId || task.externalUrl);
  return { readOnly, trackerUrl: readOnly ? task.externalUrl || null : null, lastSyncedAt: readOnly ? detail?.lastSyncedAt ?? null : null };
}

/**
 * The options the edit page passes to renderShell: the given ones plus the tracker props of the task's detail
 * (GET /projects/<key>/tasks/<id>, read with the injected `get`). A detail that cannot be read leaves the page as it is.
 */
export async function shellOptions(key, id, get, options = {}) {
  let detail = null;
  try { detail = await get(`/projects/${encodeURIComponent(key)}/tasks/${encodeURIComponent(id)}`); } catch { detail = null; }
  return { ...options, ...trackerProps(detail), spec: detail?.spec ?? null, investigation: detail?.investigation ? { ...detail.investigation, workItemId: detail.workItemId } : null };
}
