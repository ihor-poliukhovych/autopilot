// The "MCP servers" section of Settings (ADR 0174): the servers of the project's .mcp.json, a switch per server and, per step,
// the exact tool names that step may call. It writes into draft.mcp; the page saves it with the section.
import { get } from './api.js';
import { h } from './dom.js';

const STEP_LABELS = { triage: 'Triage', investigate: 'Investigate', build: 'Build', review: 'Review', schedule: 'Automations' };

/** Tool names from the text of one input: separated by commas, spaces or new lines, each once. */
export function parseTools(text) {
  return [...new Set(String(text || '').split(/[\s,]+/).filter(Boolean))];
}

/** The `mcp` value from the rows of the page: only a switched-on server with at least one tool is kept. */
export function entriesOf(rows) {
  return rows.filter(r => r.on).map(r => {
    const tools = {};
    for (const [step, text] of Object.entries(r.steps)) {
      const names = parseTools(text);
      if (names.length) tools[step] = names;
    }
    return { server: r.server, tools };
  });
}

export async function mcpBody(body, key, draft) {
  const view = await get(`/projects/${encodeURIComponent(key)}/mcp-servers`);
  const saved = draft.mcp || [];
  const hadSetting = draft.mcp != null;
  const steps = view.steps && view.steps.length ? view.steps : Object.keys(STEP_LABELS);
  const names = [...new Set([...view.servers, ...saved.map(e => e.server)])];
  const rows = names.map(server => {
    const entry = saved.find(e => e.server === server);
    return { server, on: !!entry, steps: Object.fromEntries(steps.map(s => [s, ((entry && entry.tools && entry.tools[s]) || []).join(', ')])) };
  });
  const sync = () => {
    const entries = entriesOf(rows);
    draft.mcp = entries.length ? entries : (hadSetting ? [] : null);
  };

  body.append(h('section', { class: 'card stack' },
    h('div', { class: 'purpose' }, 'Servers of this project\'s own .mcp.json (in its folder of the workspace, next to autopilot.json) and of the repository\'s .mcp.json that its agents may use. The same name in both: the project\'s own file wins. Agent tools cannot read or write the project\'s own file. Name the exact tools each step may call; a step with no tool gets nothing from the server. A wildcard is refused. Prefer read-only tools: Autopilot cannot tell whether an outside tool writes. Credentials stay in the server\'s own environment, never here.')));
  for (const problem of view.problems || []) {
    body.append(h('div', { class: 'banner warn', 'data-part': 'mcp-problem' }, problem));
  }
  if (names.length === 0) {
    body.append(h('p', { class: 'hint', 'data-part': 'mcp-none' }, 'No MCP servers in the project\'s .mcp.json.'));
    return;
  }

  for (const row of rows) {
    const missing = !view.servers.includes(row.server);
    const fields = h('div', { class: 'stack', hidden: !row.on });
    for (const step of steps) {
      const input = h('input', { type: 'text', class: 'mono', 'data-mcp-server': row.server, 'data-mcp-step': step, placeholder: 'tool names, for example get_error_groups', value: row.steps[step] });
      input.addEventListener('input', () => { row.steps[step] = input.value; sync(); });
      fields.append(h('label', { class: 'field' }, h('span', {}, STEP_LABELS[step] || step), input));
    }

    const toggle = h('input', { type: 'checkbox', 'data-mcp-switch': row.server, checked: row.on });
    toggle.addEventListener('change', () => { row.on = toggle.checked; fields.hidden = !row.on; sync(); });
    const origin = (view.origins || []).find(o => o.server === row.server);
    body.append(h('section', { class: 'card stack', 'data-mcp-row': row.server },
      h('label', {}, toggle, ' ', h('b', {}, row.server)),
      origin ? h('div', { class: 'hint mono', 'data-mcp-origin': row.server }, `from ${origin.source === 'project' ? 'the project\'s own .mcp.json' : 'the repository\'s .mcp.json'}: ${origin.file}`) : null,
      origin && origin.overrides ? h('div', { class: 'banner warn', 'data-mcp-overrides': row.server }, 'The project\'s own .mcp.json has a server of this name, and it is used instead of the one in the repository\'s .mcp.json.') : null,
      missing ? h('div', { class: 'banner warn' }, 'This server is listed but is not in .mcp.json. Runs go on without it.') : null,
      fields));
  }
}
