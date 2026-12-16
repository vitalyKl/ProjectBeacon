'use strict';

// Screen-reader readiness audit (audit plan Phase 7 item 693, keyboard and
// screen-reader review): dumps the Chromium accessibility tree — the structure a
// screen reader consumes — for the main customer pages and verifies:
//   * every interactive node (button/link/textbox/combobox/tab/menuitem/switch/
//     checkbox/option) carries a non-empty accessible name;
//   * navigation and main landmarks exist;
//   * heading levels do not skip (h2 after h1, etc.);
//   * no focusable element is hidden with aria-hidden.
// The axe scan (a11y-matrix.js) covers rule violations; this audit covers the
// consumption model. A voice screen-reader pass (Narrator/NVDA) still requires a
// human operator and is recorded separately in the journal.
//
// Verdicts per page: OK | FAIL. Exit code 0 only when every page is OK and there
// were no console errors.

const { chromium } = require('@playwright/test');
const path = require('path');
const fs = require('fs');

const BASE = process.env.BEACON_ACCEPT_BASE || 'http://localhost:5083';
const OUT = path.resolve(__dirname, '..', 'out', 'acceptance', 'a11y-tree');
const PASSWORD = 'P15-e2e-pass-2026';
const LOGIN = 'acc-orgowner';

const INTERACTIVE = new Set([
  'button', 'link', 'textbox', 'combobox', 'tab', 'menuitem', 'menuitemcheckbox',
  'menuitemradio', 'switch', 'checkbox', 'radio', 'option', 'listbox', 'slider', 'spinbutton',
]);

const PAGES = [
  '/dashboard', '/board', '/backlog', '/roadmap', '/settings', '/organization',
  '/chat', '/settings/workstations',
];

const results = [];
const consoleErrors = [];

function record(page, verdict, detail) {
  results.push({ page, verdict, detail: detail || '' });
  console.log(`AXTREE ${page} ${verdict}${detail ? ' - ' + detail : ''}`);
}

async function auditPage(page, route) {
  const client = await page.context().newCDPSession(page);
  await client.send('Accessibility.enable');
  const { nodes } = await client.send('Accessibility.getFullAXTree');
  await client.detach();

  const missingNames = [];
  const headings = [];
  let hasNavigation = false;
  let hasMain = false;
  for (const node of nodes) {
    const role = node.role && node.role.value;
    if (!role) continue;
    if (node.ignored) continue;
    if (role === 'navigation') hasNavigation = true;
    if (role === 'main') hasMain = true;
    if (role === 'heading') {
      const levelProp = (node.properties || []).find((p) => p.name === 'level');
      headings.push({ level: levelProp ? levelProp.value.value : 0, name: node.name && node.name.value });
    }
    if (INTERACTIVE.has(role)) {
      const name = node.name && node.name.value;
      if (!name || !name.trim()) {
        missingNames.push(role + (node.backendDOMNodeId ? '' : '') + `#${nodes.indexOf(node)}`);
      }
    }
  }

  const headingSkips = [];
  let prev = 0;
  for (const h of headings) {
    if (prev > 0 && h.level > prev + 1) headingSkips.push(`h${prev}->h${h.level}`);
    prev = h.level;
  }

  const hiddenFocusable = await page.evaluate(() => {
    const sel = 'a[href], button, input, select, textarea, [tabindex]';
    const bad = [];
    for (const el of document.querySelectorAll(sel)) {
      const ti = el.getAttribute('tabindex');
      const focusable = ti === null || Number(ti) >= 0;
      if (!focusable) continue;
      if (el.closest('[aria-hidden="true"]')) bad.push(el.tagName + '.' + (el.className || '').toString().slice(0, 40));
    }
    return bad;
  });

  // WCAG 2.2 target size (minimum): interactive controls below 24x24 px are
  // recorded as informational detail, not a verdict failure of this audit.
  const smallTargets = await page.evaluate(() => {
    const sel = 'a[href], button, input, select, textarea, [role="button"], [role="tab"], [role="menuitem"]';
    const bad = [];
    for (const el of document.querySelectorAll(sel)) {
      const r = el.getBoundingClientRect();
      if (r.width === 0 || r.height === 0) continue;
      if (r.width < 24 || r.height < 24) bad.push(`${el.tagName}:${Math.round(r.width)}x${Math.round(r.height)}`);
    }
    return bad;
  });

  const problems = [];
  if (missingNames.length) problems.push(`unnamed-interactive(${missingNames.length})`);
  if (!hasNavigation) problems.push('no-navigation-landmark');
  if (!hasMain) problems.push('no-main-landmark');
  if (headingSkips.length) problems.push(`heading-skip(${headingSkips.join(',')})`);
  if (hiddenFocusable.length) problems.push(`aria-hidden-focusable(${hiddenFocusable.length})`);

  if (problems.length) {
    record(route, 'FAIL', problems.join('; ') + ` | unnamed: ${missingNames.slice(0, 6).join(', ')}`);
  } else {
    record(route, 'OK', `${nodes.length} AX nodes, ${headings.length} headings, landmarks ok, tap-targets<24px: ${smallTargets.length}`
      + (smallTargets.length ? ' | small: ' + smallTargets.slice(0, 10).join(', ') : ''));
  }
}

async function main() {
  fs.mkdirSync(OUT, { recursive: true });
  let browser = null;
  try {
    browser = await chromium.launch();
    const context = await browser.newContext({ viewport: { width: 1440, height: 900 } });
    const page = await context.newPage();
    page.on('console', (msg) => {
      if (msg.type() === 'error') consoleErrors.push(msg.text());
    });
    page.on('pageerror', (err) => consoleErrors.push(err.message));

    await page.goto(BASE + '/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForSelector('input[name="password"]', { timeout: 15000 });
    await page.fill('input[name="login"]', LOGIN);
    await page.fill('input[name="password"]', PASSWORD);
    const nav = page.waitForURL(/\/(dashboard|login\?error)/, { timeout: 25000 });
    const submit = page.locator('button[type="submit"]').first();
    if (await submit.count()) await submit.click(); else await page.keyboard.press('Enter');
    await nav;
    if (page.url().includes('error')) throw new Error('login failed for ' + LOGIN);

    for (const route of PAGES) {
      await page.goto(BASE + route, { waitUntil: 'domcontentloaded', timeout: 20000 });
      await page.waitForTimeout(1200);
      // Record the settled URL so a swallowed redirect can never label one
      // page's DOM as another route's violations (same guard as a11y-matrix).
      const settled = new URL(page.url()).pathname;
      if (settled !== route) {
        record(route, 'FAIL', `settled URL ${settled} is not the audited route ${route}`);
        continue;
      }
      await auditPage(page, route);
    }
  } finally {
    try {
      if (browser) await browser.close();
    } catch (err) {
      // A leaked browser process must not print a passing matrix, mirroring
      // the mobile matrix's close-failure verdict.
      record('browser-close', 'FAIL', err.message);
      console.error('BROWSER CLOSE FAILED: ' + err.message);
    }
    // The report is written from finally so a mid-run exception can never leave
    // the previous run's artifact on disk (same guard as a11y-matrix).
    const report = results.map((r) => `${r.page}\t${r.verdict}\t${r.detail}`).join('\n');
    fs.writeFileSync(path.join(OUT, 'report.txt'), report + '\n');
  }

  if (consoleErrors.length) {
    fs.writeFileSync(path.join(OUT, 'console-errors.txt'), consoleErrors.join('\n') + '\n');
    console.log(`CONSOLE ERRORS: ${consoleErrors.length}`);
  }
  const failed = results.some((r) => r.verdict !== 'OK');
  console.log(failed || consoleErrors.length ? 'MATRIX FAILED' : 'MATRIX PASSED');
  process.exit(failed || consoleErrors.length ? 1 : 0);
}

main().catch((err) => {
  console.error('MATRIX ERROR: ' + (err && err.message ? err.message : err));
  process.exit(2);
});