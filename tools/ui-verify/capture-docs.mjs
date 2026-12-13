// Recaptures the screenshots in docs/images (the README and docs/UI.md) from a running Autopilot UI.
// It only reads pages (and fills the add-project wizard up to its summary; it never creates a project).
// Point it at a UI that runs on a throwaway workspace with the example project, never at your live workspace:
//   CAPTURE_URL=http://localhost:5391 CAPTURE_PROJECT=library-catalogue CAPTURE_TASK=3 CAPTURE_REPO='C:\ap-shots\library-catalogue' node capture-docs.mjs
// CAPTURE_TASK is a task that went through the pool (its pipeline shows the five steps). CAPTURE_OUT defaults to ../../docs/images.
// A page that shows an e-mail address or a user-profile path stops the run, so nothing personal ends up in an image.
import { mkdirSync } from 'node:fs';
import { dirname, join, resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { chromium } from 'playwright';

const here = dirname(fileURLToPath(import.meta.url));
const base = (process.env.CAPTURE_URL ?? '').replace(/\/$/, '');
const project = process.env.CAPTURE_PROJECT ?? 'library-catalogue';
const task = process.env.CAPTURE_TASK ?? '3';
const repo = process.env.CAPTURE_REPO ?? '';
const out = resolve(process.env.CAPTURE_OUT ?? join(here, '..', '..', 'docs', 'images'));
if (!/^http:\/\/(localhost|127\.0\.0\.1):\d+$/.test(base) || /:(5291|5088)$/.test(base)) {
  console.error('Set CAPTURE_URL to a local throwaway UI, e.g. http://localhost:5391 (not 5291 or 5088).');
  process.exit(2);
}
mkdirSync(out, { recursive: true });

// Shows a sample address instead of the sign-in of the machine, then fails on anything personal that is left.
async function clean(page) {
  await page.evaluate(() => {
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let n = walker.nextNode(); n; n = walker.nextNode()) n.nodeValue = n.nodeValue.replace(/[\w.+-]+@[\w-]+(\.[\w-]+)+/g, 'you@example.com');
  });
  const text = await page.evaluate(() => document.body.innerText + [...document.querySelectorAll('input')].map(i => i.value).join(' '));
  const hit = /ipoli|poliukh|AppData\\|\\Users\\/i.exec(text);
  if (hit) throw new Error(`personal text "${hit[0]}" is on the page`);
}

const pages = [
  { name: 'tasks', width: 1400, height: 900, hash: `tasks/${task}`, ready: 'text=Members can borrow a fourth book' },
  { name: 'task', width: 1400, height: 1000, hash: `tasks/${task}`, tab: 'Pipeline' },
  { name: 'pipeline', width: 1400, height: 900, hash: 'pipeline' },
  { name: 'pool', width: 1400, height: 1000, hash: 'pool', ready: 'text=Settings in effect', menu: 'Open the final PR' },
  { name: 'inbox', width: 1400, height: 1000, hash: 'inbox', ready: 'text=Answered by the master' },
  { name: 'automations', width: 1400, height: 900, hash: 'automations' },
  { name: 'add-project', width: 1400, height: 900, wizard: true },
  { name: 'tasks-phone', width: 500, height: 1000, hash: 'tasks', suffix: 'phone-dark', only: 'dark' },
];

const browser = await chromium.launch();
try {
  for (const theme of ['dark', 'light']) {
    const context = await browser.newContext({ colorScheme: theme });
    const page = await context.newPage();
    const errors = [];
    page.on('pageerror', e => errors.push(e.message));
    for (const spec of pages) {
      if (spec.only && spec.only !== theme) continue;
      await page.setViewportSize({ width: spec.width, height: spec.height });
      if (spec.wizard) {
        if (!repo) { console.log('skip add-project: CAPTURE_REPO is not set'); continue; }
        await page.goto(`${base}/#/new`);
        await page.locator('input').first().fill(repo);
        await page.getByRole('button', { name: 'Analyze the folder' }).click();
        await page.getByRole('button', { name: 'Show everything on one page' }).click();
        await page.getByText('All checks passed').first().waitFor({ timeout: 90000 });
        await page.waitForTimeout(1000);
      } else {
        await page.goto(`${base}/#/p/${encodeURIComponent(project)}/${spec.hash}`);
        if (spec.ready) await page.locator(spec.ready).first().waitFor({ timeout: 15000 });
        if (spec.tab) await page.getByRole('tab', { name: spec.tab }).or(page.locator('.ptabs').getByText(spec.tab, { exact: true })).first().click();
        await page.waitForTimeout(2500);
        // The header's more menu holds the action that opens the draft PR of the integration branch.
        if (spec.menu) { await page.locator('button:has-text("…"), button:has-text("⋯")').first().click(); await page.getByText(spec.menu).first().waitFor(); }
      }
      await clean(page);
      const file = join(out, spec.name === 'tasks-phone' ? `readme-${spec.name.replace('-phone', '')}-${spec.suffix}.png` : `readme-${spec.name}-${theme}.png`);
      await page.screenshot({ path: file, fullPage: false });
      console.log('wrote', file);
    }
    if (errors.length) console.log(`script errors in ${theme}:`, errors);
    await context.close();
  }
} finally {
  await browser.close();
}
