// Runs the project switcher's model in Node. Usage: node projectswitch-harness.mjs <scenario> <jsDir>
import { pathToFileURL } from 'node:url';
import { join } from 'node:path';

const [, , scenario, jsDir] = process.argv;
const m = await import(pathToFileURL(join(jsDir, 'projectswitchmodel.js')).href);
const projects = [
  { key: 'dev-autopilot', displayName: 'Dev Autopilot' },
  { key: 'shop-site', displayName: 'Shop' },
];

if (scenario === 'items') {
  console.log(JSON.stringify({
    items: m.switcherItems(projects, 'shop-site'),
    label: m.buttonLabel(projects, 'shop-site'),
    none: m.buttonLabel(projects, null),
    empty: m.buttonLabel([], null),
  }));
}
