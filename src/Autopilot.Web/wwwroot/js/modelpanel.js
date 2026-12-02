// Model and effort of the project, the pool or one task (task 315). The server resolves every value with
// ModelResolver and names its source; this file only shows what it sends and posts what the person picked.
import { get, put } from './api.js';
import { h, clear, put as fill, toast, busy } from './dom.js';

const SOURCE_TEXT = { cli: 'command line', task: 'task label', pool: 'pool', project: 'project', default: 'default' };

export function sourceText(source) { return SOURCE_TEXT[source] ?? source; }

function select(label, name, value, ids, notSet) {
  const options = [h('option', { value: '' }, notSet)];
  const list = value && !ids.includes(value) ? [...ids, value] : ids;
  for (const id of list) options.push(h('option', { value: id, selected: id === value }, id));
  return h('label', { class: 'model-field' }, h('span', {}, label), h('select', { name, 'aria-label': label }, ...options));
}

export function resolvedTable(view) {
  return h('table', { class: 'model-table', 'data-part': 'resolved-models' },
    h('thead', {}, h('tr', {}, ['Role', 'Model', 'Source', 'Effort', 'Source'].map(t => h('th', {}, t)))),
    h('tbody', {}, view.roles.map(r => h('tr', { 'data-role': r.role },
      h('th', { scope: 'row' }, r.role),
      h('td', { 'data-field': 'model' }, r.model),
      h('td', { 'data-field': 'model-source' }, sourceText(r.modelSource)),
      h('td', { 'data-field': 'effort' }, r.effort),
      h('td', { 'data-field': 'effort-source' }, sourceText(r.effortSource))))));
}

/**
 * `url` answers GET with the view and PUT with the same view after a save. `level` is project, pool or task.
 * A project also edits the model of each role; the effort is one value for the whole project.
 */
export function modelPanel({ url, level, onSaved } = {}) {
  const holder = h('section', { class: 'card stack model-panel', 'data-part': `models-${level}` });
  const intro = {
    project: 'The model and effort each role uses, and where the value comes from. Empty means the built-in default.',
    pool: 'Model and effort for every role while the pool runs. Empty falls through to the project, then the default.',
    task: 'Model and effort of this task, kept as the labels model: and effort:. Empty removes the label.',
  }[level];

  async function load() {
    let view;
    try { view = await get(url); } catch (e) { clear(holder); holder.append(h('div', { class: 'banner bad' }, e.message)); return; }
    draw(view);
  }

  function draw(view) {
    const form = h('form', { class: 'model-form', onsubmit: ev => ev.preventDefault() });
    const fields = [
      select(level === 'project' ? 'Model for every role' : 'Model', 'model', view.model ?? '', view.knownModels, 'Default'),
      select('Effort', 'effort', view.effort ?? '', view.efforts, 'Default'),
    ];
    if (level === 'project') {
      for (const r of view.roles) fields.push(select(`${r.role} model`, r.role, r.configuredModel ?? '', view.knownModels, 'Not set'));
    }
    const save = h('button', { type: 'submit', class: 'primary sm', 'data-action': 'save-models' }, 'Save');
    form.append(...fields, save);
    form.onsubmit = ev => {
      ev.preventDefault();
      const v = name => form.elements[name].value;
      const body = { model: v('model'), effort: v('effort') };
      if (level === 'project') {
        body.triage = v('triage'); body.implementer = v('implementer'); body.reviewer = v('reviewer'); body.master = v('master');
      }
      busy(save, async () => {
        try { draw(await put(url, body)); toast('Saved.'); if (onSaved) onSaved(); }
        catch (e) { toast(e.message, true); }
      });
    };
    clear(holder);
    fill(holder,
      h('div', { class: 'purpose' }, intro),
      resolvedTable(view),
      view.problems.length ? h('ul', { class: 'banner bad model-problems', 'data-part': 'model-problems' }, view.problems.map(p => h('li', {}, p))) : null,
      form);
  }

  load();
  return holder;
}
