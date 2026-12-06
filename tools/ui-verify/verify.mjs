// Takes one headless screenshot of each page in pages.json, in light and dark.
// The site runs against a throwaway workspace in the temp folder with demo data, on a free port.
// Never the live workspace, never a fixed port.
import { spawn, spawnSync } from 'node:child_process';
import { copyFileSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import AxeBuilder from '@axe-core/playwright';
import { chromium } from 'playwright';
import pixelmatch from 'pixelmatch';
import { PNG } from 'pngjs';

const here = dirname(fileURLToPath(import.meta.url));
const root = resolve(here, '..', '..');
const config = JSON.parse(readFileSync(join(here, 'pages.json'), 'utf8'));
const outDir = resolve(process.env.UI_VERIFY_OUT ?? join(here, 'out'));
const cliDll = join(root, 'src', 'Autopilot.Cli', 'bin', 'Release', 'net10.0', 'autopilot.dll');

function run(args) {
  const result = spawnSync('dotnet', args, { encoding: 'utf8' });
  if (result.status !== 0) throw new Error(`dotnet ${args.join(' ')} failed:\n${result.stdout}\n${result.stderr}`);
  return result.stdout;
}

function seed(temp) {
  const workspace = join(temp, 'workspace');
  const repo = join(temp, 'repo');
  mkdirSync(workspace, { recursive: true });
  mkdirSync(repo, { recursive: true });
  const git = (...args) => spawnSync('git', args, { cwd: repo, encoding: 'utf8' });
  git('init', '-q', '-b', 'main');
  writeFileSync(join(repo, 'README.md'), '# Demo\n');
  // Decision records for the Decisions page; the second one is edited after the commit, so the page lists a changed file.
  const adr = (number, title, status, date) => `# ${number}. ${title}\n\n## Status\n\n${status}\n\n## Date\n\n${date}\n\n## Context\n\nThe demo needs a place for this decision.\n\n## Decision\n\nWe keep it in a markdown file.\n\n## Consequences\n\nGood: it is easy to read. Bad: it is easy to forget.\n`;
  mkdirSync(join(repo, 'docs', 'adr'), { recursive: true });
  writeFileSync(join(repo, 'docs', 'adr', '0001-keep-tasks-in-files.md'), adr('0001', 'Keep tasks in files', 'superseded by 0003', '2026-10-02'));
  writeFileSync(join(repo, 'docs', 'adr', '0002-no-secrets-in-the-repo.md'), adr('0002', 'No secrets in the repository', 'accepted', '2026-10-09'));
  writeFileSync(join(repo, 'docs', 'adr', '0003-tasks-live-in-a-database.md'), adr('0003', 'Tasks live in a database', 'proposed', '2026-11-05'));
  git('add', '.');
  git('-c', 'user.name=demo', '-c', 'user.email=demo@example.com', 'commit', '-q', '-m', 'init');
  writeFileSync(join(repo, 'docs', 'adr', '0002-no-secrets-in-the-repo.md'), adr('0002', 'No secrets in the repository', 'accepted', '2026-10-10'));
  const cli = (...args) => run([cliDll, '--workspace', workspace, ...args]);
  cli('project', 'add', config.project, '--repo', repo, '--name', 'Demo project', '--source', 'local', '--base-branch', 'main');
  const task = (title, body, ...labels) => cli('--project', config.project, 'task', 'add', title, '--body', body, ...labels.flatMap(l => ['--label', l]), '--at', 'The page loads without an error.');
  task('Show the build date in the footer', 'The footer should show when the build was made.\n\n- Read it from the build info.\n- Keep it on one line.', 'P2');
  task('Fix the typo on the Settings page', 'The label "Concurency" is misspelled.', 'P3');
  task('Add a CSV export of the task list', 'A person wants to open the list in a spreadsheet.', 'P2', 'stage-later');
  cli('--project', config.project, 'pool', 'add', '1');
  return workspace;
}

function startSite(workspace) {
  return new Promise((resolveStart, reject) => {
    const child = spawn('dotnet', [cliDll, '--workspace', workspace, 'ui', '--port', '0', '--no-open'], { stdio: ['ignore', 'pipe', 'pipe'] });
    let text = '';
    const timer = setTimeout(() => reject(new Error(`The site did not start in 60 s:\n${text}`)), 60000);
    const onData = chunk => {
      text += chunk;
      const match = /running at (http:\/\/\S+)/.exec(text);
      if (match) { clearTimeout(timer); resolveStart({ child, url: match[1] }); }
    };
    child.stdout.on('data', onData);
    child.stderr.on('data', onData);
    child.on('exit', code => { clearTimeout(timer); reject(new Error(`The site exited with ${code}:\n${text}`)); });
  });
}

function stopSite(child) {
  child.removeAllListeners('exit');
  if (process.platform === 'win32') spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F']);
  else child.kill('SIGTERM');
}

const updateBaselines = process.argv.includes('--update-baselines');
const baselineDir = join(here, 'baselines');
const diffDir = join(outDir, 'diff');
// Visual diff tolerance: a pixel counts as different above this colour distance (0..1, pixelmatch scale),
// and a page fails when more than this share of its pixels differ.
const PIXEL_THRESHOLD = 0.1;
const MAX_DIFF_SHARE = 0.002;
const MAX_TABS = 80;

function loadAllowList() {
  const file = join(here, 'axe-allowlist.json');
  return existsSync(file) ? JSON.parse(readFileSync(file, 'utf8')) : [];
}

// Waits until the page layout stops changing (late data, animations), so a screenshot is the same on every run.
async function settle(page) {
  let last = '';
  let stable = 0;
  for (let i = 0; i < 50 && stable < 4; i++) {
    await page.waitForTimeout(300);
    const now = await page.evaluate(() => `${document.documentElement.scrollHeight}:${document.body.getElementsByTagName('*').length}:${document.body.innerText.length}`);
    stable = now === last ? stable + 1 : 0;
    last = now;
  }
}

async function compareWithBaseline(name, file) {
  const baseline = join(baselineDir, name);
  if (updateBaselines) {
    mkdirSync(baselineDir, { recursive: true });
    copyFileSync(file, baseline);
    return [];
  }
  if (!existsSync(baseline)) return [`no baseline ${name}; run with --update-baselines`];
  const a = PNG.sync.read(readFileSync(baseline));
  const b = PNG.sync.read(readFileSync(file));
  if (a.width !== b.width || a.height !== b.height) {
    return [`size differs from baseline: ${a.width}x${a.height} -> ${b.width}x${b.height}`];
  }
  const diff = new PNG({ width: a.width, height: a.height });
  const count = pixelmatch(a.data, b.data, diff.data, a.width, a.height, { threshold: PIXEL_THRESHOLD });
  const share = count / (a.width * a.height);
  if (share <= MAX_DIFF_SHARE) return [];
  mkdirSync(diffDir, { recursive: true });
  const diffFile = join(diffDir, name);
  writeFileSync(diffFile, PNG.sync.write(diff));
  return [`differs from baseline in ${(share * 100).toFixed(2)}% of pixels (limit ${MAX_DIFF_SHARE * 100}%): ${diffFile}`];
}

async function axeCheck(page, pageName, viewportName, theme, allow, stats) {
  const result = await new AxeBuilder({ page }).analyze();
  const out = [];
  for (const v of result.violations) {
    if (v.impact !== 'serious' && v.impact !== 'critical') continue;
    const allowed = allow.some(a => a.rule === v.id && (!a.pages || a.pages.includes(pageName)));
    if (allowed) { stats.axeAllowed++; continue; }
    const targets = v.nodes.slice(0, 3).map(n => n.target.join(' ')).join(' ; ');
    out.push(`axe ${v.impact} ${v.id} (${v.nodes.length} element(s)): ${v.help} [${targets}]`);
  }
  return out;
}

// Presses Tab through the page. Each focused element must be visible and show a focus indicator
// (outline, ring or another style change compared with the same element unfocused). Focus must not fall to the body mid-walk.
async function focusWalk(page) {
  const out = [];
  await page.evaluate(() => { window.scrollTo(0, 0);
    // Put the sequential focus start at the top of the document, as after a fresh page load.
    const start = document.createElement('span');
    start.tabIndex = -1;
    document.body.prepend(start);
    start.focus();
    start.remove(); window.__uvSeen = new WeakSet(); });
  let count = 0;
  for (let i = 0; i < MAX_TABS; i++) {
    await page.keyboard.press('Tab');
    const info = await page.evaluate(() => {
      const el = document.activeElement;
      if (!el || el === document.body || el === document.documentElement) return { lost: true };
      if (window.__uvSeen.has(el)) return { repeat: true };
      window.__uvSeen.add(el);
      const describe = e => e.tagName.toLowerCase() + (e.id ? '#' + e.id : '') + (e.className && typeof e.className === 'string' ? '.' + e.className.trim().split(/\s+/).join('.') : '')
        + ((e.textContent || e.getAttribute('aria-label') || '').trim() ? ` "${(e.getAttribute('aria-label') || e.textContent).trim().slice(0, 30)}"` : '');
      const snap = e => {
        const s = getComputedStyle(e);
        return {
          outline: s.outlineStyle !== 'none' && parseFloat(s.outlineWidth) > 0 && !/rgba\(\d+, \d+, \d+, 0\)/.test(s.outlineColor),
          other: [s.boxShadow, s.borderColor, s.backgroundColor, s.color, s.textDecorationLine, s.outlineOffset].join('|'),
        };
      };
      const rect = el.getBoundingClientRect();
      const s = getComputedStyle(el);
      const visible = rect.width > 0 && rect.height > 0 && s.visibility !== 'hidden' && s.display !== 'none';
      const focused = snap(el);
      el.blur();
      const plain = snap(el);
      el.focus({ focusVisible: true });
      return { name: describe(el), visible, indicator: focused.outline || focused.other !== plain.other };
    });
    if (info.repeat) return out;
    if (info.lost) {
      // Leaving the last element ends the walk; a page with no focusable element at all is a failure.
      if (count === 0) { out.push('focus: no element could be reached with Tab'); return out; }
      // After the last element focus may fall to the body once, then the next Tab must wrap to an element already seen.
      await page.keyboard.press('Tab');
      const fresh = await page.evaluate(() => {
        const el = document.activeElement;
        if (!el || el === document.body || el === document.documentElement || window.__uvSeen.has(el)) return null;
        return el.outerHTML.slice(0, 120);
      });
      if (fresh !== null) out.push(`focus: focus fell to the page body after ${count} element(s) and then continued at ${fresh}`);
      return out;
    }
    count++;
    if (!info.visible) out.push(`focus: Tab reached an element that is not visible: ${info.name}`);
    else if (!info.indicator) out.push(`focus: no visible focus indicator on ${info.name}`);
  }
  out.push(`focus: the walk did not end within ${MAX_TABS} Tab presses (possible focus trap)`);
  return out;
}

if (!existsSync(cliDll)) {
  console.log('Building the CLI (Release) ...');
  run(['build', join(root, 'src', 'Autopilot.Cli'), '-c', 'Release', '-v', 'q']);
}

// A fixed folder name: the pages print the workspace and repo paths, and a random name would change every screenshot.
const temp = join(tmpdir(), 'ui-verify-run');
rmSync(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 });
mkdirSync(temp, { recursive: true });
let site;
let browser;
try {
  const workspace = seed(temp);
  site = await startSite(workspace);
  console.log(`Site: ${site.url} (workspace ${workspace})`);
  mkdirSync(outDir, { recursive: true });
  browser = await chromium.launch();
  const failures = [];
  const allow = loadAllowList();
  const stats = { axeAllowed: 0 };
  for (const viewport of config.viewports) {
    for (const theme of config.themes) {
      const context = await browser.newContext({ viewport: { width: viewport.width, height: viewport.height }, colorScheme: theme });
      // The page follows the system theme until a click stores a choice; store it so the check is explicit.
      await context.addInitScript(t => { try { localStorage.setItem('autopilot-theme', t); } catch { /* none */ } }, theme);
      const page = await context.newPage();
      const errors = [];
      page.on('pageerror', e => errors.push(String(e)));
      for (const entry of config.pages) {
        errors.length = 0;
        const label = `${entry.name} ${viewport.name} ${theme}`;
        const problems = [];
        await page.goto(site.url + entry.hash);
        await page.waitForLoadState('networkidle');
        await settle(page);
        const shown = await page.evaluate(() => document.documentElement.dataset.theme ?? null);
        if (shown !== null && shown !== theme) problems.push(`theme is ${shown}`);

        const name = `${entry.name}.${viewport.name}.${theme}.png`;
        const file = join(outDir, name);
        // The footer shows the build commit; mask it so the baselines do not change with every commit.
        await page.screenshot({ path: file, fullPage: true, mask: [page.locator('#app-version')], maskColor: '#808080' });
        problems.push(...await compareWithBaseline(name, file));
        problems.push(...await axeCheck(page, entry.name, viewport.name, theme, allow, stats));
        problems.push(...await focusWalk(page));
        if (errors.length > 0) problems.push(`script errors: ${errors.join(' | ')}`);

        if (problems.length > 0) failures.push(`${label}\n    ${problems.join('\n    ')}`);
        console.log(`${problems.length > 0 ? 'FAIL' : 'ok  '} ${label}`);
      }
      await context.close();
    }
  }
  if (updateBaselines) console.log(`\nBaselines written to ${baselineDir}`);
  if (stats.axeAllowed > 0) console.log(`\n${stats.axeAllowed} axe violation(s) skipped by axe-allowlist.json (known issues, see README).`);
  if (failures.length > 0) {
    console.error(`\n${failures.length} page(s) failed:\n${failures.join('\n')}`);
    process.exitCode = 1;
  }
} finally {
  if (browser) await browser.close();
  if (site) stopSite(site.child);
  try { rmSync(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 }); } catch { /* the OS cleans the temp folder later */ }
}
