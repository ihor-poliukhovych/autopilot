// Runs the project switcher's model in Node. Usage: node projectswitch-harness.mjs <scenario> <jsDir>
import { pathToFileURL } from 'node:url';
import { join } from 'node:path';

const [, , scenario, jsDir] = process.argv;
const m = await import(pathToFileURL(join(jsDir, 'projectswitchmodel.js')).href);
const projects = [
  { key: 'dev-autopilot', displayName: 'Autopilot' },
  { key: 'shop-site', displayName: 'Shop' },
];

if (scenario === 'keys') {
  const k = await import(pathToFileURL(join(jsDir, 'projectswitchkeys.js')).href);
  const mem = new Map();
  const store = { getItem: (x) => mem.get(x) ?? null, setItem: (x, v) => mem.set(x, v) };
  k.rememberProject(store, 'shop-site');
  const gone = { getItem: () => 'old', setItem() {} };
  console.log(JSON.stringify({
    down: k.listKeyAction('ArrowDown', 0, 3),
    wrap: k.listKeyAction('ArrowDown', 2, 3),
    up: k.listKeyAction('ArrowUp', 0, 3),
    first: k.listKeyAction('ArrowDown', -1, 3),
    enter: k.listKeyAction('Enter', 1, 3),
    enterNone: k.listKeyAction('Enter', -1, 3),
    esc: k.listKeyAction('Escape', 1, 3),
    other: k.listKeyAction('a', 1, 3),
    ctrlK: k.isOpenShortcut({ key: 'k', ctrlKey: true }),
    metaK: k.isOpenShortcut({ key: 'k', metaKey: true }),
    altP: k.isOpenShortcut({ key: 'P', altKey: true }),
    plainK: k.isOpenShortcut({ key: 'k' }),
    remembered: k.rememberedProject(store, projects),
    forgotten: k.rememberedProject(gone, projects),
  }));
}

if (scenario === 'recent') {
  const k = await import(pathToFileURL(join(jsDir, 'projectswitchkeys.js')).href);
  const three = [...projects, { key: 'blog', displayName: 'Blog' }];
  const mem = new Map();
  const store = { getItem: (x) => mem.get(x) ?? null, setItem: (x, v) => mem.set(x, v) };
  const names = (list) => list.map((i) => i.name);
  const none = names(m.switcherItems(three, 'blog', k.readRecent(store)));
  k.touchRecent(store, 'shop-site', 100);
  k.touchRecent(store, 'blog', 200);
  const both = names(m.switcherItems(three, 'blog', k.readRecent(store)));
  k.touchRecent(store, 'shop-site', 300);
  const again = names(m.switcherItems(three, 'shop-site', k.readRecent(store)));
  console.log(JSON.stringify({ none, both, again, bad: names(m.switcherItems(three, null, k.readRecent({ getItem: () => 'x{' }))) }));
}

if (scenario === 'search') {
  const many = ['Alpha', 'Beta', 'Gamma', 'Delta', 'Epsilon', 'Zeta'].map((n) => ({ key: n.toLowerCase(), displayName: n }));
  const names = (list) => list.map((i) => i.name);
  const items = m.switcherItems(many, 'alpha');
  console.log(JSON.stringify({
    five: m.showSearch(5), six: m.showSearch(6), two: m.showSearch(2),
    all: names(m.filterItems(items, '')),
    filtered: names(m.filterItems(items, ' ET ')),
    none: names(m.filterItems(items, 'zzz')),
  }));
}

if (scenario === 'counts') {
  const list = [{ key: 'a', displayName: 'A', taskSource: 'local' }, { key: 'b', displayName: 'B', taskSource: 'azure-devops' }, { key: 'c', displayName: 'C' }];
  console.log(JSON.stringify({ items: m.switcherItems(list, 'a', {}, { a: { inbox: 2, running: 1 }, b: { inbox: '3', running: null } }) }));
}

if (scenario === 'items') {
  console.log(JSON.stringify({
    items: m.switcherItems(projects, 'shop-site'),
    label: m.buttonLabel(projects, 'shop-site'),
    none: m.buttonLabel(projects, null),
    empty: m.buttonLabel([], null),
  }));
}
