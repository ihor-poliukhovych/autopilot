/**
 * The saved draft of the add-project wizard, one per repository folder, so a person who leaves the wizard
 * can continue where they left off without analyzing the folder and running the checks again.
 * Kept in localStorage under a key built from the normalized folder path. When localStorage is unavailable
 * or full, the draft stays in memory only (it then survives page changes, not a reload).
 */
export const DRAFT_PREFIX = 'autopilot.wizard.draft:';
export const LAST_FOLDER = 'autopilot.wizard.lastFolder';

/** The same folder typed in different ways gives the same key: trimmed, forward slashes, no trailing slash, lower case. */
export function normalizeFolder(folder) {
  return String(folder ?? '').trim().replace(/\\/g, '/').replace(/\/+$/, '').toLowerCase();
}

export function draftKey(folder) {
  return DRAFT_PREFIX + normalizeFolder(folder);
}

export function createDraftStore({ storage } = {}) {
  const memory = new Map();
  let memoryLast = '';
  const ls = () => { try { return storage === undefined ? globalThis.localStorage : storage; } catch { return null; } };

  return {
    /** Saves the record of a folder. Returns true when it is in localStorage, false when only in memory. */
    save(folder, record) {
      if (!normalizeFolder(folder)) return false;
      const key = draftKey(folder);
      const json = JSON.stringify({ ...record, folder, savedAt: new Date().toISOString() });
      try {
        const s = ls();
        if (!s) throw new Error('no storage');
        s.setItem(key, json);
        s.setItem(LAST_FOLDER, folder);
        memory.delete(key);
        memoryLast = '';
        return true;
      } catch {
        memory.set(key, json);
        memoryLast = folder;
        return false;
      }
    },

    /** The saved record of a folder, or null. */
    load(folder) {
      if (!normalizeFolder(folder)) return null;
      const key = draftKey(folder);
      let json = null;
      try { json = ls()?.getItem(key) ?? null; } catch { json = null; }
      json ??= memory.get(key) ?? null;
      if (!json) return null;
      try {
        const record = JSON.parse(json);
        return record && record.draft ? record : null;
      } catch { return null; }
    },

    remove(folder) {
      const key = draftKey(folder);
      memory.delete(key);
      const s = (() => { try { return ls(); } catch { return null; } })();
      try { s?.removeItem(key); } catch { /* the draft stays only in memory, which is gone now */ }
      try { if (normalizeFolder(s?.getItem(LAST_FOLDER)) === normalizeFolder(folder)) s.removeItem(LAST_FOLDER); } catch { /* ignore */ }
      if (normalizeFolder(memoryLast) === normalizeFolder(folder)) memoryLast = '';
    },

    /** The folder of the most recently saved draft, or ''. */
    lastFolder() {
      let v = null;
      try { v = ls()?.getItem(LAST_FOLDER) ?? null; } catch { v = null; }
      return v || memoryLast || '';
    },
  };
}

/** The one store of the page: its memory fallback survives moving between pages of the app. */
export const wizardDrafts = createDraftStore();
