'use strict';

// Role-by-role direct-route acceptance for the customer pages listed in
// docs/customer-control-page-route-matrix-2026-12-13.md.
//
// Seeds (see docs/product-functionality-audit-journal.md, acceptance run):
//   Accept-Org (active): acc-orgowner (Org Owner + Project Owner),
//     acc-orgadmin (Org Admin + Project Admin), acc-member (Org Member + Project Member)
//   Accept-Suspended-Org (suspended): acc-suspended (Org Owner + Project Owner)
//   acc-sysadmin: IsAdmin platform account (Control Plane candidate)
// All acceptance accounts use the shared published test password from the
// p15/chat seed scripts (P15-e2e-pass-2026). No real secrets are involved.
//
// For every role the script logs in through the real UI form, then visits each
// route directly (full page load = direct-URL acceptance) and records:
//   ACCESS   final URL equals the requested route
//   REDIRECT final URL differs (app redirected; target recorded)
//   DENIED   page rendered an explicit access-denied/not-found state
//   ERR      navigation or render failure
// Screenshots are written to out/acceptance/<role>/<route>.png (gitignored).

const { chromium } = require('@playwright/test');
const path = require('path');
const fs = require('fs');

const BASE = process.env.BEACON_ACCEPT_BASE || 'http://localhost:5083';
const OUT = path.resolve(__dirname, '..', 'out', 'acceptance');
const PASSWORD = 'P15-e2e-pass-2026';
const TASK_ID = process.env.BEACON_ACCEPT_TASK_ID || '';
const SUSPENDED_TASK_ID = process.env.BEACON_ACCEPT_SUSPENDED_TASK_ID || '';

const customerRoutes = [
  { path: '/dashboard', name: 'dashboard' },
  { path: '/board', name: 'board' },
  { path: '/backlog', name: 'backlog' },
  { path: '/search', name: 'search' },
  { path: '/chat', name: 'chat' },
  { path: '/reports', name: 'reports' },
  { path: '/context', name: 'context' },
  { path: '/decisions', name: 'decisions' },
  { path: '/inbox', name: 'inbox' },
  { path: '/delivery', name: 'delivery' },
  { path: '/roadmap', name: 'roadmap' },
  { path: '/billing', name: 'billing' },
  { path: '/organization', name: 'organization' },
  { path: '/settings', name: 'settings' },
  { path: '/settings/agents', name: 'settings-agents' },
  { path: '/settings/workstations', name: 'settings-workstations' },
  { path: '/settings/connections', name: 'settings-connections' },
  { path: '/project/settings', name: 'project-settings' },
  { path: '/projects/new', name: 'projects-new' },
];

if (TASK_ID) customerRoutes.push({ path: '/task/' + TASK_ID, name: 'task-detail' });

const roles = [
  { login: 'acc-orgowner', label: 'Org Owner + Project Owner' },
  { login: 'acc-orgadmin', label: 'Org Admin + Project Admin' },
  { login: 'acc-member', label: 'Org Member + Project Member' },
  { login: 'acc-suspended', label: 'Owner of SUSPENDED org (lifecycle #549/#552 check)' },
];

async function login(page, login) {
  await page.goto(BASE + '/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
  await page.waitForSelector('input[name="password"]', { timeout: 15000 });
  await page.fill('input[name="login"]', login);
  await page.fill('input[name="password"]', PASSWORD);
  const nav = page.waitForURL(/\/(dashboard|login\?error)/, { timeout: 25000 });
  const submit = page.locator('button[type="submit"]').first();
  if (await submit.count()) await submit.click();
  else await page.keyboard.press('Enter');
  await nav;
  if (page.url().includes('error')) throw new Error('login failed for ' + login);
}

function classify(finalUrl, requestedPath, bodyText) {
  const cur = new URL(finalUrl);
  const requested = new URL(requestedPath, BASE).pathname;
  const text = (bodyText || '').toLowerCase();
  if (cur.pathname === requested) {
    // DENIED requires the application's actual denial/not-found copy. The
    // first cold-review regex (bare "permission") misfired on the /projects/new
    // creation hint; the second round's four-marker regex matched nothing in any
    // culture. These phrases come from the compiled resx denial copy
    // (UiOperationNotAllowed in five cultures, PageNotFound in en/ru/de/ja/zh)
    // and deliberately do not match the creation hint ("verifies your
    // permission again..."). The script runs in the default en culture, so the
    // non-en alternatives are best-effort coverage.
    if (/(don't have permission|do not have permission|недостаточно прав|keine berechtigung|権限がありません|您没有权限|page not found|страница не найдена|seite nicht gefunden|ページが見つかりません|页面未找到|\b403\b|\b404\b)/.test(text)) {
      return 'DENIED';
    }
    return 'ACCESS';
  }
  if (cur.pathname === '/login') return 'REDIRECT->/login';
  return 'REDIRECT->' + cur.pathname;
}

(async () => {
  const browser = await chromium.launch();
  const results = [];
  const failures = [];

  try {
  for (const role of roles) {
    const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
    const page = await ctx.newPage();
    results.push(`## ${role.login} — ${role.label}`);
    try {
      await login(page, role.login);
    } catch (e) {
      // One role's login anomaly must not discard the other roles' results,
      // but it must still fail the run's exit code.
      results.push(`ROLE-ERROR login failed: ${e.message}`);
      failures.push(role.login + ' login failed');
      results.push('');
      await ctx.close();
      continue;
    }
    for (const r of customerRoutes) {
      let outcome = 'ERR';
      let detail = '';
      try {
        try {
          await page.goto(BASE + r.path, { waitUntil: 'networkidle', timeout: 15000 });
        } catch {
          // networkidle may not settle with SignalR; continue with current DOM.
        }
        await page.waitForTimeout(800);
        const text = await page.evaluate(() => document.body ? document.body.innerText : '');
        outcome = classify(page.url(), r.path, text);
        const snippet = text.replace(/\s+/g, ' ').trim().slice(0, 160);
        detail = ` | ${snippet}`;
        const dir = path.join(OUT, role.login);
        fs.mkdirSync(dir, { recursive: true });
        await page.screenshot({ path: path.join(dir, r.name + '.png'), fullPage: true });
      } catch (e) {
        detail = ' | ' + e.message;
      }
      results.push(`${outcome.padEnd(22)} ${r.path}${detail}`);
    }
    results.push('');
    await ctx.close();
  }
  } finally {
    // The report is always written, even when a role or the browser failed mid-run.
    await browser.close();
    const report = results.join('\n');
    const reportFile = path.join(OUT, 'role-route-matrix.md');
    fs.mkdirSync(OUT, { recursive: true });
    fs.writeFileSync(reportFile, report, 'utf8');
    console.log(report);
    console.log('report written to ' + reportFile);
    if (failures.length) {
      console.log('FAILURES: ' + failures.join('; '));
      process.exitCode = 1;
    }
  }
})().catch((e) => {
  console.error(e);
  process.exit(1);
});