// Takes one headless screenshot of each page in pages.json, in light and dark.
// The site runs against a throwaway workspace in the temp folder with demo data, on a free port.
// Never the live workspace, never a fixed port.
import { spawn, spawnSync } from 'node:child_process';
import { existsSync, mkdirSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';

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
  git('add', '.');
  git('-c', 'user.name=demo', '-c', 'user.email=demo@example.com', 'commit', '-q', '-m', 'init');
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

if (!existsSync(cliDll)) {
  console.log('Building the CLI (Release) ...');
  run(['build', join(root, 'src', 'Autopilot.Cli'), '-c', 'Release', '-v', 'q']);
}

const temp = mkdtempSync(join(tmpdir(), 'ui-verify-'));
let site;
let browser;
try {
  const workspace = seed(temp);
  site = await startSite(workspace);
  console.log(`Site: ${site.url} (workspace ${workspace})`);
  mkdirSync(outDir, { recursive: true });
  browser = await chromium.launch();
  const failures = [];
  for (const theme of config.themes) {
    const context = await browser.newContext({ viewport: { width: 1440, height: 900 }, colorScheme: theme });
    // The page follows the system theme until a click stores a choice; store it so the check is explicit.
    await context.addInitScript(t => { try { localStorage.setItem('autopilot-theme', t); } catch { /* none */ } }, theme);
    const page = await context.newPage();
    const errors = [];
    page.on('pageerror', e => errors.push(String(e)));
    for (const entry of config.pages) {
      errors.length = 0;
      await page.goto(site.url + entry.hash);
      await page.waitForLoadState('networkidle');
      await page.waitForTimeout(500);
      const shown = await page.evaluate(() => document.documentElement.dataset.theme ?? null);
      const file = join(outDir, `${entry.name}.${theme}.png`);
      await page.screenshot({ path: file, fullPage: true });
      const bad = errors.length > 0 || (shown !== null && shown !== theme);
      if (bad) failures.push(`${entry.name} (${theme}): theme=${shown}, errors=${errors.join(' | ')}`);
      console.log(`${bad ? 'FAIL' : 'ok  '} ${entry.name} ${theme} -> ${file}`);
    }
    await context.close();
  }
  if (failures.length > 0) {
    console.error(`\n${failures.length} page(s) had script errors or the wrong theme:\n${failures.join('\n')}`);
    process.exitCode = 1;
  }
} finally {
  if (browser) await browser.close();
  if (site) stopSite(site.child);
  try { rmSync(temp, { recursive: true, force: true, maxRetries: 5, retryDelay: 300 }); } catch { /* the OS cleans the temp folder later */ }
}
