// The one Pipeline choice of the project settings and the setup form: a select of the registered pipelines with the
// description and the ordered steps of the selected one, read only, under it. A different set of steps is a different pipeline.
import { get } from './api.js';
import { h, clear, field } from './dom.js';

/** The pipeline with this id (any case), else the first one, else null. */
export function pipelineById(pipelines, id) {
  const list = pipelines || [];
  const wanted = String(id || '').trim().toLowerCase();
  return list.find(p => p.id.toLowerCase() === wanted) || null;
}

/** The read only part under the select: the description and the ordered steps. */
export function pipelineDetails(pipeline) {
  if (!pipeline) return h('p', { class: 'muted small' }, 'This pipeline is not known. Choose one from the list.');
  return h('div', { class: 'pipeline-details', 'data-part': 'pipeline-details' },
    h('p', { class: 'pipeline-desc', 'data-part': 'pipeline-description' }, pipeline.description),
    h('ol', { class: 'pipeline-steps', 'data-part': 'pipeline-steps', 'aria-label': `Steps of ${pipeline.name}` },
      pipeline.steps.map(s => h('li', {}, s))));
}

/**
 * The Pipeline field. `draft.pipeline` is the chosen id and changes with the select. `choices` is the answer of
 * GET /pipelines, passed in by a test; without it the list is read from the server.
 */
export function pipelineField(draft, choices) {
  const select = h('select', { 'aria-label': 'Pipeline', 'data-part': 'pipeline-select' });
  const details = h('div', { 'aria-live': 'polite' });
  let list = [];
  const show = () => { clear(details); details.append(pipelineDetails(pipelineById(list, select.value))); };
  const fill = pipelines => {
    list = pipelines;
    clear(select);
    const known = pipelineById(list, draft.pipeline);
    if (!known && draft.pipeline) select.append(h('option', { value: draft.pipeline, selected: true }, `${draft.pipeline} (unknown)`));
    for (const p of list) select.append(h('option', { value: p.id, selected: known?.id === p.id }, p.name));
    if (known) draft.pipeline = known.id;
    show();
  };
  select.addEventListener('change', () => { draft.pipeline = select.value; show(); });
  if (choices) fill(choices.pipelines);
  else get('/pipelines').then(c => fill(c.pipelines), e => { clear(details); details.append(h('div', { class: 'banner warn' }, `The pipelines could not be read: ${e.message}`)); });
  return h('div', { class: 'pipeline-choice', 'data-part': 'pipeline' },
    field('Pipeline (pipeline)', select, 'The steps a work item goes through. A different set of steps is a different pipeline. Saved in autopilot.json.'), details);
}
