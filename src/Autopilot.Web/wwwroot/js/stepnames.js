// The pipeline steps as the scripts know them (task 635, ADR 0095): ids, names, order and the old names that read as a step.
// The one list is in Core (PipelineDisplaySteps); this module keeps no copy of it. It holds what the server sent: the cards'
// own dots (each has an id and a name), or the answer of GET /api/pipeline/steps. Scripts compare steps by id.

import { visibleDots } from './stepdots.js';

let registry = { steps: [], aliases: {} };
let loading = null;

/** Remembers a registry ({ steps: [{ id, name, subSteps }], aliases: { 'old name': 'id' } }), as the endpoint returns it. */
export function setStepRegistry(r) {
  registry = { steps: (r && r.steps) || [], aliases: (r && r.aliases) || {} };
}

export function stepRegistry() { return registry; }

/** Reads the registry once from the server (`get` is the page's JSON reader); a failed read leaves the cards' dots as the source. */
export function ensureStepRegistry(get) {
  if (registry.steps.length) return Promise.resolve(registry);
  if (!loading) {
    try {
      loading = Promise.resolve(get('/pipeline/steps')).then(r => { if (r && r.steps) setStepRegistry(r); return registry; }, () => { loading = null; return registry; });
    } catch { loading = null; return Promise.resolve(registry); }
  }
  return loading;
}

/** The ids of the steps in order. */
export const stepIds = () => registry.steps.map(s => s.id);

/** The display name of a step id (the id itself while no registry is known). */
export const stepName = id => { const s = registry.steps.find(x => x.id === id); return s ? s.name : String(id || ''); };

/** The names in order: from the first card that has dots (the server's own), else from the registry. */
export function stepNames(cards) {
  for (const c of Object.values(cards || {})) { const v = visibleDots(c); if (v.length) return v.map(d => d.step); }
  return registry.steps.map(s => s.name);
}

/**
 * The id of the step a name stands for: a current name, an old name (Start, Qualify, Implement, Verify dev...), a runner stage
 * or a slot stage, ignoring case. A stage with a tail ("reviewer round 2", "implementer, slice 1 of 3") reads by its first word.
 * Null when nobody knows it.
 */
export function stepIdOf(name) {
  const text = String(name || '').trim().toLowerCase();
  if (!text) return null;
  const aliases = registry.aliases;
  if (aliases[text]) return aliases[text];
  const head = /^[a-z-]+/.exec(text);
  return head && aliases[head[0]] ? aliases[head[0]] : null;
}

/** A name read from stored data, a saved filter or an address, shown as the current step name; an unknown name stays as it is. */
export function currentName(name) {
  const id = stepIdOf(name);
  return id ? stepName(id) : name;
}
