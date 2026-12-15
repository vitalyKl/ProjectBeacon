'use strict';

// Locale matrix for the main customer flows (audit step: visual/locale matrix).
//
// For each supported culture (en, ru, de, ja, zh) the script logs in once,
// switches the culture cookie through /culture, then visits the main pages and
// records: page text sample, whether the text differs from the en baseline
// (localization applied), and console errors. Screenshots:
// out/acceptance-locale/<culture>/<page>.png (gitignored).

const { chromium } = require('@playwright/test');
const path = require('path');
const fs = require('fs');
const crypto = require('crypto');

const BASE = process.env.BEACON_ACCEPT_BASE || 'http://localhost:5083';
const OUT = path.resolve(__dirname, '..', 'out', 'acceptance-locale');
const PASSWORD = 'P15-e2e-pass-2026';
const LOGIN = process.env.BEACON_ACCEPT_LOGIN || 'acc-orgowner';

const cultures = ['en', 'ru', 'de', 'ja', 'zh'];
// One localized string per culture that appears in the main shell nav on every
// page, taken from the compiled resx Overview/Tasks values. The Dashboard resx
// values are NOT used: they only render on the dashboard page itself, so they
// would report false token-miss on the other pages (cold-review round 2).
const cultureTokens = {
  en: 'Overview',
  ru: 'Обзор',
  de: 'Aufgaben',
  ja: '概要',
  zh: '概览',
};
const pages = [
  { path: '/dashboard', name: 'dashboard' },
  { path: '/board', name: 'board' },
  { path: '/settings', name: 'settings' },
  { path: '/organization', name: 'organization' },
  // Same page set as the a11y matrix (minus the dynamic task route): the
  // shell nav token check works on every MainLayout page, and localization
  // misses on secondary pages were exactly what this matrix should catch.
  { path: '/backlog', name: 'backlog' },
  { path: '/roadmap', name: 'roadmap' },
  { path: '/context', name: 'context' },
  { path: '/settings/workstations', name: 'workstations' },
  { path: '/settings/agents', name: 'agents' },
];

const results = [];
const failures = [];
let browser = null;

// Writes the report and derives the exit code from failures; called from a
// finally block so a mid-run crash cannot leave the previous run's artifact.
function writeReport() {
  const report = results.join('\n');
  fs.mkdirSync(OUT, { recursive: true });
  fs.writeFileSync(path.join(OUT, 'locale-matrix.md'), report, 'utf8');
  console.log(report);
  if (failures.length) {
    console.log('FAILURES: ' + failures.join('; '));
    process.exitCode = 1;
  }
}

async function main() {
  browser = await chromium.launch();
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
  const page = await ctx.newPage();
  const consoleErrors = [];
  page.on('console', (msg) => {
    if (msg.type() === 'error') consoleErrors.push(msg.text());
  });

  // Login once.
  await page.goto(BASE + '/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
  await page.waitForSelector('input[name="password"]', { timeout: 15000 });
  await page.fill('input[name="login"]', LOGIN);
  await page.fill('input[name="password"]', PASSWORD);
  const nav = page.waitForURL(/\/(dashboard|login\?error)/, { timeout: 25000 });
  const submit = page.locator('button[type="submit"]').first();
  if (await submit.count()) await submit.click();
  else await page.keyboard.press('Enter');
  await nav;
  // A failed login must not be scanned as if it were the authenticated pages.
  if (page.url().includes('login?error')) {
    results.push('LOGIN-ERROR login failed for ' + LOGIN + ' - authenticated pass skipped');
    failures.push('login failed for ' + LOGIN);
    throw new Error('login failed for ' + LOGIN);
  }

  const enText = {};
  for (const culture of cultures) {
    // Switch culture cookie; /culture redirects back to the return url.
    await page.goto(BASE + `/culture?culture=${culture}&returnUrl=/dashboard`, { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForTimeout(600);
    for (const p of pages) {
      try {
        await page.goto(BASE + p.path, { waitUntil: 'networkidle', timeout: 15000 });
      } catch {
        // networkidle may not settle with SignalR; continue with current DOM.
      }
      await page.waitForTimeout(900);
      const text = await page.evaluate(() => document.body ? document.body.innerText : '');
      const hash = crypto.createHash('sha1').update(text).digest('hex').slice(0, 10);
      let localized = 'baseline';
      if (culture === 'en') enText[p.name] = hash;
      else localized = hash === enText[p.name] ? 'SAME-AS-EN (not localized?)' : 'differs';
      // Deterministic evidence that the culture cookie reached the page:
      // the document lang attribute and one localized token. The hash diff
      // alone cannot distinguish localization from transient UI content.
      const lang = await page.evaluate(() => document.documentElement.lang);
      const langNote = lang === culture ? 'lang-ok' : `lang-mismatch(${lang})`;
      const token = cultureTokens[culture];
      const tokenNote = text.includes(token) ? 'token-ok' : 'token-miss';
      const finalPath = new URL(page.url()).pathname;
      const urlNote = finalPath === p.path ? '' : ` URL-MISMATCH(final=${finalPath})`;
      // Localization or navigation verdicts are failures, not just report lines.
      if (lang !== culture) failures.push(`${culture} ${p.name}: lang-mismatch(${lang})`);
      if (!text.includes(token)) failures.push(`${culture} ${p.name}: token-miss`);
      if (culture !== 'en' && hash === enText[p.name]) failures.push(`${culture} ${p.name}: text identical to en`);
      if (finalPath !== p.path) failures.push(`${culture} ${p.name}: scanned at unexpected url ${finalPath}`);
      const dir = path.join(OUT, culture);
      fs.mkdirSync(dir, { recursive: true });
      await page.screenshot({ path: path.join(dir, p.name + '.png'), fullPage: false });
      results.push(`${culture} ${p.name.padEnd(13)} hash=${hash} ${localized} ${langNote} ${tokenNote}${urlNote}`);
    }
  }

  results.push('');
  results.push('console errors captured: ' + consoleErrors.length);
  consoleErrors.slice(0, 10).forEach((e) => results.push('  console: ' + e.slice(0, 140)));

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