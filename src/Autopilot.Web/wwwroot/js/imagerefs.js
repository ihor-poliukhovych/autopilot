// What an image address in a description may be, and whether a text draws a picture. No requests are made here.
import { renderMarkdownNodes } from './markdown.js';
import { isRepoFilePath } from './repofile.js';

// Only a name the server's store can have made: no slash, no dot segment, a known extension.
export const NAME = '[0-9a-f]{32}\\.(?:png|jpg|gif|webp)';
const REFERENCE = new RegExp(`^attachment:(${NAME})$`);

/** The stored name of "attachment:<name>", or null for any other address. */
export const attachmentName = reference => REFERENCE.exec(String(reference ?? ''))?.[1] ?? null;

/**
 * The page's address of an image that lives in the tracker (the attachment endpoint of a work item), or null for any other
 * address. The server fetches it with the tracker's own sign-in, so the browser never asks the tracker and holds no token.
 */
export const trackerImageUrl = (key, reference) => {
  try {
    const url = new URL(String(reference ?? ''));
    if (url.protocol !== 'https:' || !/\/_apis\/wit\/attachments\//i.test(url.pathname)) return null;
    return `/api/projects/${encodeURIComponent(key)}/tracker-image?url=${encodeURIComponent(url.href)}`;
  } catch { return null; }
};

/**
 * True when `descriptionNodes` (attachments.js) draws a picture, a mockup or a file preview for this text. It asks the same
 * Markdown reader, so a reference inside code or a table, which stays text, does not count.
 */
export function drawsPicture(text) {
  let found = false;
  renderMarkdownNodes(text, {
    image: (_alt, reference) => { if (attachmentName(reference) || trackerImageUrl('', reference)) found = true; return null; },
    block: target => { if (isRepoFilePath(target)) found = true; return null; },
  });
  return found;
}

/**
 * Makes the viewer step through the pictures of all these parts of one description, in this order: every list the tiles
 * use (`images` of a `descriptionNodes` root) gets the pictures of all parts.
 */
export function joinImages(roots) {
  const lists = roots.map(r => r.images).filter(Boolean);
  const all = lists.flat();
  for (const list of lists) list.splice(0, list.length, ...all);
}
