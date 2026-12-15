'use strict';

// Control Plane direct-route acceptance for the operator host boundary.
//
// Run against an app started with CONTROL_HOST=localhost (combined mode makes
// localhost the control host). Verifies:
//   - unauthenticated /admin/audit redirects to /control/login
//   - operator login (persisted OperatorRole account) reaches the control pages
//   - each allowlisted Control Plane route renders for the operator role
//   - customer routes 404 on the control host (host boundary negative check)
// Screenshots: out/acceptance-control/<route>.png (gitignored).

const { chromium } = require('@playwright/test');
const path = require('path');
const fs = require('fs');

const BASE = process.env.BEACON_ACCEPT_BASE || 'http://localhost:5083';
const OUT = path.resolve(__dirname, '..', 'out', 'acceptance-control');
const PASSWORD = 'P15-e2e-pass-2026';
const LOGIN = process.env.BEACON_ACCEPT_OPERATOR || 'acc-sysadmin';

const controlRoutes = [
  { path: '/admin/audit', name: 'audit' },
  { path: '/admin/organizations', name: 'organizations' },
  { path: '/admin/operators', name: 'operators' },
  { path: '/admin/operations', name: 'operations' },
  { path: '/admin/billing/plans', name: 'billing-plans' },
  { path: '/admin/billing/invoices', name: 'billing-invoices' },
  { path: '/admin/email', name: 'email' },
  { path: '/control/security', name: 'security' },
];

const negativeRoutes = [
  { path: '/dashboard', name: 'customer-dashboard' },
  { path: '/board', name: 'customer-board' },
];

async function login(page) {
  await page.goto(BASE + '/control/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
  await page.waitForSelector('input[name="password"]', { timeout: 15000 });
  await page.fill('input[name="login"]', LOGIN);
  await page.fill('input[name="password"]', PASSWORD);
  const nav = page.waitForURL((u) => !u.pathname.startsWith('/control/login') || u.href.includes('error'), { timeout: 25000 });
  const submit = page.locator('button[type="submit"]').first();
  if (await submit.count()) await submit.click();
  else await page.keyboard.press('Enter');
  await nav;
}

(async () => {
  const browser = await chromium.launch();
  const results = [];
  fs.mkdirSync(OUT, { recursive: true });

  // Unauthenticated boundary check.
  {
    const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
    const page = await ctx.newPage();
    const resp = await page.goto(BASE + '/admin/audit', { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForTimeout(500);
    results.push(`UNAUTH /admin/audit -> status=${resp ? resp.status() : 'n/a'} final=${new URL(page.url()).pathname}`);
    await ctx.close();
  }

  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
  const page = await ctx.newPage();
  await login(page);
  results.push(`LOGIN ${LOGIN} -> final=${new URL(page.url()).pathname}`);

  for (const r of controlRoutes) {
    let resp = null;
    try {
      resp = await page.goto(BASE + r.path, { waitUntil: 'networkidle', timeout: 15000 });
    } catch {
      // networkidle may not settle; continue with current DOM.
    }
    await page.waitForTimeout(800);
    const status = resp ? resp.status() : 0;
    const finalPath = new URL(page.url()).pathname;
    const text = await page.evaluate(() => document.body ? document.body.innerText : '');
    const verdict = status === 200 && finalPath === r.path ? 'ACCESS'
      : status === 404 ? 'NOT_FOUND'
      : finalPath !== r.path ? 'REDIRECT->' + finalPath
      : 'UNEXPECTED status=' + status;
    const snippet = text.replace(/\s+/g, ' ').trim().slice(0, 120);
    results.push(`${verdict.padEnd(24)} ${r.path} | ${snippet}`);
    await page.screenshot({ path: path.join(OUT, r.name + '.png'), fullPage: true });
  }

  for (const r of negativeRoutes) {
    const resp = await page.goto(BASE + r.path, { waitUntil: 'domcontentloaded', timeout: 15000 }).catch(() => null);
    await page.waitForTimeout(300);
    results.push(`NEGATIVE ${r.path} -> status=${resp ? resp.status() : 'n/a'} (expected 404 on control host)`);
  }

  await browser.close();
  const report = results.join('\n');
  fs.writeFileSync(path.join(OUT, 'control-plane-matrix.md'), report, 'utf8');
  console.log(report);
})().catch((e) => {
  console.error(e);
  process.exit(1);
});