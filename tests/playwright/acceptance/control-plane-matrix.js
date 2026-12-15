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
  // The waitForURL predicate also resolves on the error state; a failed
  // operator login must abort instead of recording every route as REDIRECT.
  if (new URL(page.url()).pathname.startsWith('/control/login')) {
    throw new Error('operator login failed for ' + LOGIN);
  }
}

(async () => {
  const browser = await chromium.launch();
  const results = [];
  const failures = [];
  fs.mkdirSync(OUT, { recursive: true });

  // Unauthenticated boundary check.
  {
    const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
    const page = await ctx.newPage();
    const resp = await page.goto(BASE + '/admin/audit', { waitUntil: 'domcontentloaded', timeout: 20000 });
    // The /admin/audit -> /control/login redirect is client-side (prerender:false
    // circuit -> AuthorizeRouteView -> RedirectTo), so wait for it explicitly
    // instead of sampling the URL after a fixed sleep; a fixed budget would fail
    // a healthy run whenever the circuit chain is slow (cold review round 3).
    await page.waitForURL((u) => u.pathname === '/control/login', { timeout: 15000 }).catch(() => {});
    const unauthFinal = new URL(page.url()).pathname;
    results.push(`UNAUTH /admin/audit -> status=${resp ? resp.status() : 'n/a'} final=${unauthFinal}`);
    // The most security-critical check: anonymous access to the audit log must
    // land on the control login, never on the audit page itself.
    if (unauthFinal !== '/control/login') failures.push('unauth /admin/audit final=' + unauthFinal);
    await ctx.close();
  }

  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
  const page = await ctx.newPage();
  let loginOk = true;
  try {
    await login(page);
    results.push(`LOGIN ${LOGIN} -> final=${new URL(page.url()).pathname}`);
  } catch (e) {
    // Record the failure and keep the UNAUTH evidence; every control route then
    // records REDIRECT->/control/login and fails the exit code below.
    results.push(`LOGIN-ERROR ${e.message}`);
    failures.push(e.message);
    loginOk = false;
  }

  if (loginOk) for (const r of controlRoutes) {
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
    if (verdict !== 'ACCESS') failures.push(r.path + ' -> ' + verdict);
    await page.screenshot({ path: path.join(OUT, r.name + '.png'), fullPage: true });
  }

  for (const r of negativeRoutes) {
    const resp = await page.goto(BASE + r.path, { waitUntil: 'domcontentloaded', timeout: 15000 }).catch(() => null);
    await page.waitForTimeout(300);
    const status = resp ? resp.status() : 0;
    const verdict = status === 404 ? 'NEGATIVE-OK' : 'NEGATIVE-FAIL status=' + status;
    results.push(`${verdict.padEnd(24)} ${r.path} (expected 404 on control host)`);
    if (status !== 404) failures.push('negative ' + r.path + ' status=' + status);
  }

  await browser.close();
  const report = results.join('\n');
  fs.writeFileSync(path.join(OUT, 'control-plane-matrix.md'), report, 'utf8');
  console.log(report);
  if (failures.length) {
    // The report is written either way; the exit code reflects a broken boundary.
    console.log('FAILURES: ' + failures.join('; '));
    process.exitCode = 1;
  }
})().catch((e) => {
  console.error(e);
  process.exit(1);
});