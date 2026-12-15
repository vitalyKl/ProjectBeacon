'use strict';

// Accessibility matrix for the main flows (audit step: visual/accessibility
// matrix). Runs axe-core (WCAG 2.x A/AA automated rules) over anonymous and
// authenticated customer pages and records violations by impact.
//
// Report: out/acceptance-a11y/a11y-matrix.md (gitignored).

const { chromium } = require('@playwright/test');
const path = require('path');
const fs = require('fs');
const axeSource = require('axe-core').source;

const BASE = process.env.BEACON_ACCEPT_BASE || 'http://localhost:5083';
const OUT = path.resolve(__dirname, '..', 'out', 'acceptance-a11y');
const PASSWORD = 'P15-e2e-pass-2026';
const LOGIN = process.env.BEACON_ACCEPT_LOGIN || 'acc-orgowner';

const anonymousPages = [
  { path: '/', name: 'landing' },
  { path: '/login', name: 'login' },
];

const authPages = [
  { path: '/dashboard', name: 'dashboard' },
  { path: '/board', name: 'board' },
  { path: '/settings', name: 'settings' },
  { path: '/organization', name: 'organization' },
  { path: '/chat', name: 'chat' },
  { path: '/backlog', name: 'backlog' },
  { path: '/roadmap', name: 'roadmap' },
  { path: '/context', name: 'context' },
  { path: '/settings/workstations', name: 'workstations' },
  { path: '/settings/agents', name: 'agents' },
];

async function runAxe(page, name, note, results) {
  await page.addScriptTag({ content: axeSource });
  const report = await page.evaluate(async () => {
    // @ts-expect-error axe injected above
    return window.axe.run(document, { resultTypes: ['violations'] });
  });
  const violations = report.violations || [];
  const summary = violations
    .map((v) => `${v.impact}:${v.id}(${v.nodes.length})`)
    .join(', ');
  results.push(`${name.padEnd(13)} violations=${violations.length}${note ? ' ' + note : ''}${summary ? ' | ' + summary : ''}`);
  return violations.length;
}

const results = [];
const failures = [];
let browser = null;

// Writes the report and derives the exit code from failures. Called from a
// finally block so a mid-run exception can never leave the previous run's
// artifact on disk (same pattern as role-route-matrix.js).
function writeReport() {
  const report = results.join('\n');
  fs.mkdirSync(OUT, { recursive: true });
  fs.writeFileSync(path.join(OUT, 'a11y-matrix.md'), report, 'utf8');
  console.log(report);
  if (failures.length) {
    console.log('FAILURES: ' + failures.join('; '));
    process.exitCode = 1;
  }
}

async function main() {
  browser = await chromium.launch();

  // Anonymous pass.
  {
    const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
    const page = await ctx.newPage();
    for (const p of anonymousPages) {
      await page.goto(BASE + p.path, { waitUntil: 'networkidle', timeout: 20000 });
      await page.waitForTimeout(600);
      await runAxe(page, p.name, `url=${new URL(page.url()).pathname}`, results);
    }
    await ctx.close();
  }

  // Authenticated pass.
  {
    const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
    const page = await ctx.newPage();
    await page.goto(BASE + '/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForSelector('input[name="password"]', { timeout: 15000 });
    await page.fill('input[name="login"]', LOGIN);
    await page.fill('input[name="password"]', PASSWORD);
    const nav = page.waitForURL(/\/(dashboard|login\?error)/, { timeout: 25000 });
    const submit = page.locator('button[type="submit"]').first();
    if (await submit.count()) await submit.click();
    else await page.keyboard.press('Enter');
    await nav;
    // A failed login must not be scanned as if it were the authenticated pages,
    // but the already-collected anonymous evidence must still be written.
    let loginOk = true;
    if (page.url().includes('login?error')) {
      results.push('LOGIN-ERROR login failed for ' + LOGIN + ' - authenticated pass skipped');
      failures.push('login failed for ' + LOGIN);
      loginOk = false;
    }
    if (!loginOk) {
      await ctx.close();
      // The finally block in the entry point writes the report and the exit
      // code; the failures list already carries the login failure.
      return;
    }
    // Task detail needs a seeded id; reuse the first task link the dashboard
    // renders so the matrix never hardcodes a database row.
    {
      try {
        // domcontentloaded + selector wait: the dashboard keeps a SignalR
        // connection open, so networkidle may never settle there.
        await page.goto(BASE + '/dashboard', { waitUntil: 'domcontentloaded', timeout: 15000 });
        await page.waitForSelector('a[href*="/task/"]', { timeout: 10000 });
        const href = await page.evaluate(() => {
          const a = document.querySelector('a[href*="/task/"]');
          return a ? a.getAttribute('href') : null;
        });
        if (href) authPages.push({ path: href, name: 'task' });
        else {
          // The dashboard rendered but exposed no task anchor: either the
          // acceptance database lost its tasks or the link markup regressed.
          // Both are environment failures, not a silent skip.
          results.push('task          NOT SCANNED (dashboard rendered no task anchor)');
          failures.push('task page not scanned: no anchor on dashboard');
        }
      } catch (e) {
        // A failed discovery must never look like a clean run: record it in
        // the report and in the failures so the exit code reflects it.
        const reason = (e && e.message ? e.message : String(e)).split('\n')[0].slice(0, 80);
        results.push('task          NOT SCANNED (' + reason + ')');
        failures.push('task page not scanned: ' + reason);
      }
    }
    for (const p of authPages) {
      try {
        await page.goto(BASE + p.path, { waitUntil: 'networkidle', timeout: 15000 });
      } catch {
        // networkidle may not settle with SignalR; continue with current DOM.
      }
      await page.waitForTimeout(900);
      // Record the settled URL so a swallowed navigation timeout can never
      // silently label one page's DOM as another page's violations.
      const finalPath = new URL(page.url()).pathname;
      const note = finalPath === p.path ? `url=${finalPath}` : `URL-MISMATCH(final=${finalPath})`;
      if (finalPath !== p.path) failures.push(p.name + ' scanned at unexpected url ' + finalPath);
      await runAxe(page, p.name, note, results);
    }
    await ctx.close();
  }
}

(async () => {
  try {
    await main();
  } finally {
    if (browser) {
      try {
        await browser.close();
      } catch {
        // A dead or already-closed browser needs no further cleanup.
      }
    }
    writeReport();
  }
})().catch((e) => {
  console.error(e);
  process.exit(1);
});