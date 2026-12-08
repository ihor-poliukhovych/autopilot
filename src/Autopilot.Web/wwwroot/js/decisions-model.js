// Pure helpers of the Decisions group of the Knowledge page (no DOM), so Node tests can load them.

/** The sections every decision record has (the same list as docs/adr/README.md and the server's check). */
export const REQUIRED_HEADINGS = ['Status', 'Date', 'Context', 'Decision', 'Consequences'];

export const STATUS_FILTERS = [['', 'All statuses'], ['accepted', 'Accepted'], ['proposed', 'Proposed'], ['superseded', 'Superseded'], ['other', 'Other']];

/** The folder of the decision records, the Decisions group of the Knowledge tree. */
export const ADR_FOLDER = 'docs/adr';

/** The entry path of a record file on the Knowledge page. */
export const recordPath = file => `${ADR_FOLDER}/${file}`;

/** The record file of an entry path (docs/adr/0007-x.md), or null for any other path (README.md, template.md, other folders). */
export function fileOfPath(path) {
  const m = /^docs\/adr\/(\d{4}-[a-z0-9][a-z0-9-]*\.md)$/.exec(String(path ?? ''));
  return m ? m[1] : null;
}

/** Address of a record on the Knowledge page. */
export const recordHref = (key, file) => `#/p/${encodeURIComponent(key)}/knowledge/${encodeURIComponent(recordPath(file))}`;

/** The records that match the search text (number, title, status) and the status filter. */
export function filterRecords(items, { q = '', status = '' } = {}) {
  const words = String(q).toLowerCase().split(/\s+/).filter(Boolean);
  return (items || []).filter(r => {
    if (status && r.statusKind !== status) return false;
    const hay = `${r.number} ${r.title} ${r.status}`.toLowerCase();
    return words.every(w => hay.includes(w));
  });
}

/** The required "## Heading" sections a markdown text lacks, in the usual order. */
export function missingHeadings(markdown) {
  const present = new Set(String(markdown ?? '').replace(/\r\n?/g, '\n').split('\n')
    .filter(l => l.startsWith('## ')).map(l => l.slice(3).trim().toLowerCase()));
  return REQUIRED_HEADINGS.filter(h => !present.has(h.toLowerCase()));
}

/** The badge colour of a status kind. */
export const statusTone = kind => ({ accepted: 'ok', proposed: 'info', superseded: '', other: 'warn' })[kind] ?? 'warn';

/** The short text of a status chip: "superseded by 0012" stays whole, the rest is the kind. */
export const statusText = r => r.statusKind === 'superseded' && r.supersededBy ? `superseded by ${r.supersededBy}` : (r.status || r.statusKind);

/** Rewrites links to known records ("0007-x.md") into page addresses so they open in the reader. */
export function linkRecords(markdown, key, known) {
  return String(markdown ?? '').replace(/\[([^\]\n]+)\]\(([^)\s]+)\)/g, (whole, label, href) => {
    const name = String(href).split(/[#?]/)[0].split('/').pop();
    return known.has(name) ? `[${label}](${recordHref(key, name)})` : whole;
  });
}

/** The file name from a page address made by linkRecords, or null. */
export function fileOfAddress(key, href) {
  const prefix = `#/p/${encodeURIComponent(key)}/knowledge/`;
  if (!href || !href.startsWith(prefix)) return null;
  try { return fileOfPath(decodeURIComponent(href.slice(prefix.length))); } catch { return null; }
}

/** The records a person may pick to replace `file`: every other record that is not itself superseded. */
export const supersedeChoices = (items, file) => (items || []).filter(r => r.file !== file && r.statusKind !== 'superseded');

/** The record picked first in the supersede dialog: the next number after `file`, or else the newest choice. */
export function defaultReplacement(choices, file) {
  const number = String(file).slice(0, 4);
  return choices.find(r => r.number > number) ?? choices[choices.length - 1] ?? null;
}

/** The text without its first "# NNNN. Title" line: the reader shows the title in its own header. */
export const withoutTitle = markdown => String(markdown ?? '').replace(/^\s*#[ \t]+[^\n]*\n?/, '');

/** One line for a changed file of the working tree. */
export const changedLine = c => `${c.state} ${c.path}`;
