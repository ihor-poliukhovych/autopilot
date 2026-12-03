import { get } from './api.js';
import { h, badge, emptyState, ago } from './dom.js';
import { pipelineHref } from './pipelinelink.js';

export function render({ view, state, go }) {
  view.append(
    h('div', { class: 'page-head' },
      h('div', {}, h('h1', {}, 'Projects'),
        h('p', {}, `Workspace: ${state.workspace}`)),
      h('div', { class: 'row' },
        h('a', { class: 'btn', href: '#/needs' }, 'Needs you'),
        h('button', { class: 'primary', type: 'button', onclick: () => go('new') }, 'Add a project'))));
  if (!state.projects.length) {
    view.append(h('div', { class: 'card' }, emptyState('Point Autopilot at a git repository. The wizard checks each step before you go on, so nothing is saved half-configured.', { label: 'Add your first project', onclick: () => go('new') }, 'No projects yet')));
    return;
  }
  view.append(h('div', { class: 'grid' }, state.projects.map(p => {
    // The pill shows only while a run is active; it opens Pipeline filtered to running.
    const pill = h('a', { class: 'chip run', href: pipelineHref(p.key, true), 'data-part': 'run-active', hidden: true }, h('span', { class: 'dot' }), 'Run active');
    get(`/projects/${encodeURIComponent(p.key)}/runs`).then(d => { if (d.status.busy) pill.hidden = false; }).catch(() => { /* the pill is optional */ });
    return h('article', { class: 'card' },
    h('h2', {}, h('a', { href: `#/p/${encodeURIComponent(p.key)}/pipeline` }, p.displayName), ' ', pill),
    h('p', { class: 'muted small', 'data-part': 'repo' }, p.repositoryFolder),
    h('p', { class: 'muted small', 'data-part': 'last-activity' }, p.lastActivity ? `Last activity ${ago(p.lastActivity)}` : 'No activity yet'),
    h('div', { class: 'row' },
      badge(p.taskSource === 'local' ? 'Local tasks' : 'Azure DevOps', 'info'),
      badge(`base: ${p.baseBranch}`),
      badge('merged by a person', 'ok')),
    h('div', { class: 'row', style: 'margin-top:.75rem' },
      h('a', { class: 'btn primary', href: `#/p/${encodeURIComponent(p.key)}/pipeline` }, 'Pipeline'),
      h('a', { class: 'btn', href: `#/p/${encodeURIComponent(p.key)}/tasks` }, 'Tasks'),
      h('a', { class: 'btn', href: pipelineHref(p.key, false) }, 'Runs'),
      h('a', { class: 'btn', href: `#/p/${encodeURIComponent(p.key)}/settings` }, 'Settings')));
  })));
}
