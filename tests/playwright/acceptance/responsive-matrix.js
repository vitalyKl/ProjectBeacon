'use strict';

// Phase 7 / UI-COMPOSITION-REFACTOR responsive + keyboard verification.
// Main authenticated pages x eight widths (1920..360): horizontal-overflow measurement.
// Screenshots are written only for the two widths the committed screenshot baseline lacks
// (1920 and 430); the other six are already covered by screenshot-matrix.js.
// Keyboard pass: at 1440 the Tasks nav link is reached by Tab and activated with Enter
// (active-route behavior); at 390 keyboard focus reachability on page content is recorded.
//
// Verdicts: OK | OVERFLOW | FAIL | ERR. Exit code 0 only when no OVERFLOW/FAIL/ERR and no console errors.

const { chromium } = require('@playwright/test');
const path = require('path');
const fs = require('fs');

const BASE = process.env.BEACON_ACCEPT_BASE || 'http://localhost:5083';
const OUT = path.resolve(__dirname, '..', 'out', 'acceptance', 'responsive');
const PASSWORD = 'P15-e2e-pass-2026';
const LOGIN = 'acc-orgowner';
const WIDTHS = (process.env.BEACON_RESPONSIVE_WIDTHS
  || '1920,1440,1280,1024,768,430,390,360')
  .split(',').map((w) => Number(w.trim())).filter((w) => Number.isFinite(w) && w > 0);
if (WIDTHS.length === 0) {
  console.error('BEACON_RESPONSIVE_WIDTHS produced no valid widths; refusing to report a pass without coverage');
  process.exit(2);
}
// Optional culture override: switch the culture cookie after login and measure the
// same overflow contract with the longer localized strings (evidence for the
// long-translation check). Screenshots are skipped in override runs.
const CULTURE = process.env.BEACON_RESPONSIVE_CULTURE || '';
const PAGES = [
  { path: '/dashboard', name: 'dashboard' },
  { path: '/board', name: 'board' },
  { path: '/settings', name: 'settings' },
  { path: '/organization', name: 'organization' },
  { path: '/chat', name: 'chat' },
  { path: '/roadmap', name: 'roadmap' },
];

const results = [];
const consoleErrors = [];

function record(kind, route, verdict, detail) {
  results.push({ kind, route, verdict, detail: detail || '' });
  console.log(`${kind.toUpperCase()} ${route} ${verdict}${detail ? ' - ' + detail : ''}`);
}

function attachConsole(page, label) {
  page.on('console', (msg) => {
    if (msg.type() === 'error') consoleErrors.push(`${label}: ${msg.text()}`);
  });
  page.on('pageerror', (err) => consoleErrors.push(`${label}: ${err.message}`));
}

async function login(page) {
  await page.goto(BASE + '/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
  await page.waitForSelector('input[name="password"]', { timeout: 15000 });
  await page.fill('input[name="login"]', LOGIN);
  await page.fill('input[name="password"]', PASSWORD);
  const nav = page.waitForURL(/\/(dashboard|login\?error)/, { timeout: 25000 });
  await page.locator('button[type="submit"]').first().click();
  await nav;
  return !page.url().includes('error');
}

async function overflow(page) {
  return page.evaluate(() => ({
    scrollWidth: document.documentElement.scrollWidth,
    innerWidth: window.innerWidth,
  }));
}

async function main() {
  fs.mkdirSync(OUT, { recursive: true });
  const browser = await chromium.launch();
  // A single login is enough: the auth endpoints are rate limited, so repeated
  // logins per width would eventually 429. The session cookie is reused through
  // a storageState file that is deleted after the run.
  const stateFile = path.join(OUT, '.session-state.json');
  try {
    const bootstrap = await browser.newContext({ viewport: { width: 1440, height: 900 } });
    const bootPage = await bootstrap.newPage();
    attachConsole(bootPage, 'bootstrap');
    if (!(await login(bootPage))) throw new Error('bootstrap login failed');
    await bootstrap.storageState({ path: stateFile });
    await bootstrap.close();

    for (const width of WIDTHS) {
      const context = await browser.newContext({ viewport: { width, height: 900 }, storageState: stateFile });
      const page = await context.newPage();
      attachConsole(page, `${width}px`);
      await page.goto(BASE + '/dashboard', { waitUntil: 'domcontentloaded', timeout: 20000 });
      await page.waitForTimeout(800);
      if (page.url().includes('/login')) throw new Error('session cookie not applied at width ' + width);
      if (CULTURE) {
        await page.goto(BASE + `/culture?culture=${CULTURE}&returnUrl=/dashboard`, { waitUntil: 'domcontentloaded', timeout: 20000 });
        await page.waitForTimeout(800);
        // /culture silently coerces unsupported values to en; verify the override
        // actually applied so a typo cannot produce culture-named false evidence.
        const lang = await page.evaluate(() => document.documentElement.lang);
        if (String(lang).toLowerCase() !== CULTURE.toLowerCase()) {
          throw new Error(`culture ${CULTURE} did not apply (document.lang=${lang}) at width ${width}`);
        }
      }

      for (const p of PAGES) {
        await page.goto(BASE + p.path, { waitUntil: 'domcontentloaded', timeout: 20000 });
        await page.waitForTimeout(1500);
        const m = await overflow(page);
        const verdict = m.scrollWidth > m.innerWidth + 2 ? 'OVERFLOW' : 'OK';
        record('width', `${p.path}@${width}`, verdict, `scrollWidth=${m.scrollWidth} innerWidth=${m.innerWidth}`);
        if ((width === 1920 || width === 430) && !CULTURE) {
          try { await page.screenshot({ path: path.join(OUT, `${p.name}-${width}.png`) }); } catch { /* best effort */ }
        }
      }

      // Keyboard pass on the dashboard.
      await page.goto(BASE + '/dashboard', { waitUntil: 'domcontentloaded', timeout: 20000 });
      await page.waitForTimeout(1200);
      if (width === 1440) {
        let activated = false;
        let stops = 0;
        for (let i = 0; i < 30 && !activated; i++) {
          await page.keyboard.press('Tab');
          stops++;
          const focus = await page.evaluate(() => {
            const el = document.activeElement;
            return el ? { tag: el.tagName, text: (el.textContent || '').trim().slice(0, 40) } : null;
          });
          if (focus && focus.tag === 'A' && /tasks/i.test(focus.text)) {
            await page.keyboard.press('Enter');
            await page.waitForURL(/\/board/, { timeout: 15000 }).then(() => { activated = true; }).catch(() => {});
          }
        }
        record('keyboard', '/dashboard@1440', activated ? 'OK' : 'FAIL',
          activated ? `Tasks link focused after ${stops} Tabs and activated with Enter` : 'Tasks link not reachable/activatable by keyboard');
      } else if (width === 390) {
        let interactive = 0;
        for (let i = 0; i < 12; i++) {
          await page.keyboard.press('Tab');
          const focus = await page.evaluate(() => {
            const el = document.activeElement;
            if (!el || el === document.body) return null;
            const t = el.tagName;
            return (t === 'A' || t === 'BUTTON' || t === 'INPUT' || t === 'SELECT' || el.isContentEditable) ? t : null;
          });
          if (focus) interactive++;
        }
        record('keyboard', '/dashboard@390', interactive >= 3 ? 'OK' : 'FAIL',
          `${interactive} interactive focus stops in 12 Tabs`);
      }
      await context.close();
    }
  } finally {
    await browser.close();
    try { fs.unlinkSync(stateFile); } catch { /* best effort */ }
  }

  const widthRecords = results.filter((r) => r.kind === 'width').length;
  const expectedWidthRecords = WIDTHS.length * PAGES.length;
  const keyboardExpected = WIDTHS.includes(1440) || WIDTHS.includes(390);
  const keyboardRecords = results.filter((r) => r.kind === 'keyboard').length;
  if (widthRecords !== expectedWidthRecords || (keyboardExpected && keyboardRecords === 0)) {
    console.error(`COVERAGE GAP: width records ${widthRecords}/${expectedWidthRecords}, keyboard records ${keyboardRecords}${keyboardExpected ? ' (expected)' : ''}`);
    process.exit(2);
  }

  const report = results.map((r) => `${r.kind}\t${r.route}\t${r.verdict}\t${r.detail}`).join('\n');
  fs.writeFileSync(path.join(OUT, `report-${CULTURE || 'en'}.txt`), report + '\n');
  if (consoleErrors.length) {
    fs.writeFileSync(path.join(OUT, 'console-errors.txt'), consoleErrors.join('\n') + '\n');
    console.log(`CONSOLE ERRORS: ${consoleErrors.length}`);
  }
  const failed = results.some((r) => r.verdict === 'FAIL' || r.verdict === 'ERR' || r.verdict === 'OVERFLOW');
  console.log(failed || consoleErrors.length ? 'MATRIX FAILED' : 'MATRIX PASSED');
  process.exit(failed || consoleErrors.length ? 1 : 0);
}

main().catch((err) => {
  console.error('MATRIX ERROR: ' + (err && err.message ? err.message : err));
  process.exit(2);
});