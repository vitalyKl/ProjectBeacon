'use strict';

// Phase 7 state acceptance: empty / loading / error / queued / running / success / failed / offline.
// Seeds ST-* fixtures into the Accept-Org acceptance data (Accept-Project, account acc-orgowner),
// verifies each state renders on the real UI through the real login, then removes the fixtures.
//
// The pipeline-internal waiting state (unanswered pipeline form) is not seeded here: it requires an
// active pipeline session and is covered by the Application pipeline waiting-form tests and the
// Chat Playwright suite; this matrix records that fact instead of guessing a fixture.
//
// Verdicts: OK | NOT-CAPTURED (best-effort states) | FAIL | ERR (navigation/render failure).
// Exit code 0 only when every recorded verdict is OK or NOT-CAPTURED and there were no console errors.

const { chromium } = require('@playwright/test');
const { execFileSync } = require('child_process');
const path = require('path');
const fs = require('fs');
const crypto = require('crypto');

const BASE = process.env.BEACON_ACCEPT_BASE || 'http://localhost:5083';
const OUT = path.resolve(__dirname, '..', 'out', 'acceptance', 'states');
const PASSWORD = 'P15-e2e-pass-2026';
const LOGIN = 'acc-orgowner';

const results = [];
const consoleErrors = [];

function record(state, route, verdict, detail) {
  results.push({ state, route, verdict, detail: detail || '' });
  console.log(`STATE ${state} ${route} ${verdict}${detail ? ' - ' + detail : ''}`);
}

function psql(sql, raw) {
  return execFileSync(
    'docker',
    ['exec', '-i', 'beacon-postgres', 'psql', '-U', 'beacon', '-d', 'beacon',
      '-v', 'ON_ERROR_STOP=1', '--single-transaction', raw ? '-tA' : '-q'],
    { input: sql, encoding: 'utf8', maxBuffer: 16 * 1024 * 1024 },
  ).trim();
}

async function login(page, login, password) {
  await page.goto(BASE + '/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
  await page.waitForSelector('input[name="password"]', { timeout: 15000 });
  await page.fill('input[name="login"]', login);
  await page.fill('input[name="password"]', password);
  const nav = page.waitForURL(/\/(dashboard|login\?error)/, { timeout: 25000 });
  const submit = page.locator('button[type="submit"]').first();
  if (await submit.count()) await submit.click(); else await page.keyboard.press('Enter');
  await nav;
  return !page.url().includes('error');
}

function attachConsole(page, label) {
  page.on('console', (msg) => {
    if (msg.type() === 'error') consoleErrors.push(`${label}: ${msg.text()}`);
  });
  page.on('pageerror', (err) => consoleErrors.push(`${label}: ${err.message}`));
}

async function shot(page, name) {
  try {
    await page.screenshot({ path: path.join(OUT, name + '.png'), fullPage: false });
  } catch { /* screenshot must never fail the matrix */ }
}

async function main() {
  fs.mkdirSync(OUT, { recursive: true });
  const runId = `st-${Date.now()}-${crypto.randomBytes(3).toString('hex')}`;

  // --- Resolve acceptance fixture ids -----------------------------------------
  const projectId = psql(`SELECT "Id" FROM "Projects" WHERE "Name" = 'Accept-Project';`, true);
  const ownerId = psql(`SELECT "Id" FROM "Users" WHERE "Login" = '${LOGIN}';`, true);
  const taskId = (title) => psql(
    `SELECT "Id" FROM "Tasks" WHERE "ProjectId" = '${projectId}' AND "Title" = '${title}';`, true);
  const doneTaskId = taskId('Accept task done');
  const inProgressTaskId = taskId('Accept task in progress');
  if (!projectId || !ownerId || !doneTaskId || !inProgressTaskId) {
    throw new Error('Acceptance fixtures missing (Accept-Project / acc-orgowner / marker tasks). Run the acceptance seed first.');
  }

  // --- Seed ST-* fixtures ------------------------------------------------------
  const failedTaskId = crypto.randomUUID();
  const deviceId = crypto.randomUUID();
  const commandId = crypto.randomUUID();
  const deviceName = `ST-device-${runId}`;

  const cleanup = () => {
    try {
      psql([
        `DELETE FROM "WorkstationCommands" WHERE "Id" = '${commandId}';`,
        `DELETE FROM "DaemonDevices" WHERE "Id" = '${deviceId}';`,
        `DELETE FROM "Tasks" WHERE "Id" = '${failedTaskId}';`,
      ].join('\n'));
    } catch (err) {
      console.error('CLEANUP FAILED: ' + err.message);
    }
  };

  let browser = null;
  try {
    browser = await chromium.launch();
    // Seed only after the browser launched: cleanup is armed from here on, and a
    // launch failure can no longer leak fixture rows into the shared acceptance DB.
    psql([
      `INSERT INTO "Tasks" ("Id","Title","Description","Status","Priority","Type","SubStage","ProjectId","CreatedAt","ReviewNotes")
       VALUES ('${failedTaskId}', 'ST-failed-${runId}', 'State-matrix seeded failed task', 'Todo', 'Medium', 'Task', 'RequirementGathering', '${projectId}', now(), 'Failed: state-matrix seeded failure');`,
      `INSERT INTO "DaemonDevices" ("Id","Name","UserId","Fingerprint","TokenHash","TokenPrefix","LastHeartbeatAt","ProbeJson","WorkstationJson","CreatedAt")
       VALUES ('${deviceId}', '${deviceName}', '${ownerId}', 'st-fp-${runId}', 'st-hash-${runId}', 'bcd_st', NULL, '{}', '{}', now());`,
      `INSERT INTO "WorkstationCommands" ("Id","DeviceId","ProjectId","RequestedByUserId","Kind","Status","PayloadJson","CreatedAt","PendingSince","Version","Attempts")
       VALUES ('${commandId}', '${deviceId}', '${projectId}', '${ownerId}', 'Probe', 'Pending', '{}', now(), now(), 1, 0);`,
    ].join('\n'));
    const context = await browser.newContext({ viewport: { width: 1440, height: 900 } });
    const page = await context.newPage();
    attachConsole(page, 'main');

    if (!(await login(page, LOGIN, PASSWORD))) throw new Error('login failed for ' + LOGIN);

    // --- running: board card carries the running state ------------------------
    await page.goto(BASE + '/board', { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForSelector('text=Accept task in progress', { timeout: 15000 });
    // Card-scoped on purpose: the fixture's own card must carry is-running. A
    // page-level match would pass on any other InProgress card of the shared board.
    const runningCard = page.locator('.beacon-board-card.is-running', { hasText: 'Accept task in progress' });
    if (await runningCard.count()) {
      record('running', '/board', 'OK', 'fixture card carries is-running');
    } else {
      record('running', '/board', 'FAIL', 'fixture card lacks is-running');
    }
    await shot(page, 'board-running');

    // --- loading: early capture of the board loading indicator -------------------
    // The board loading bar (aria-label "Loading") renders only while _loading is
    // true, and OnInitializedAsync clears it before the first render, so it is
    // effectively unreachable. The pipeline track of InProgress cards (aria-label
    // "Pipeline") persists and must not be counted as a loading indicator.
    await page.goto(BASE + '/board', { waitUntil: 'commit', timeout: 20000 });
    let loadingCaptured = false;
    for (let i = 0; i < 10 && !loadingCaptured; i++) {
      if (await page.locator('[role="progressbar"][aria-label^="Loading"]').count()) loadingCaptured = true;
      else await page.waitForTimeout(100);
    }
    record('loading', '/board', loadingCaptured ? 'OK' : 'NOT-CAPTURED',
      loadingCaptured ? 'loading indicator observed during load'
        : 'board loading bar unreachable (_loading cleared before first render); only the persistent pipeline track exists');
    await shot(page, 'board-loading-attempt');

    // --- success: done task detail ---------------------------------------------
    await page.goto(BASE + `/task/${doneTaskId}`, { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForTimeout(1500);
    if (await page.locator('.beacon-state', { hasText: 'Done' }).count()) {
      record('success', `/task/${doneTaskId.slice(0, 8)}...`, 'OK', 'Done hero state rendered');
    } else {
      record('success', `/task/${doneTaskId.slice(0, 8)}...`, 'FAIL', 'no Done hero state');
    }
    await shot(page, 'task-done');

    // --- failed: seeded task shows the failure note ----------------------------
    await page.goto(BASE + `/task/${failedTaskId}`, { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForTimeout(1500);
    if (await page.getByText('Failed: state-matrix seeded failure').count()) {
      record('failed', `/task/${failedTaskId.slice(0, 8)}...`, 'OK', 'failure note rendered in review notes');
    } else {
      record('failed', `/task/${failedTaskId.slice(0, 8)}...`, 'FAIL', 'failure note not visible');
    }
    await shot(page, 'task-failed');

    // --- offline + queued: workstations page ------------------------------------
    await page.goto(BASE + '/settings/workstations', { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForSelector(`text=${deviceName}`, { timeout: 15000 });
    const offlineChip = page.locator('.mud-chip', { hasText: 'Not connected' });
    if (await offlineChip.count()) {
      record('offline', '/settings/workstations', 'OK', `device ${deviceName} renders Not connected`);
    } else {
      record('offline', '/settings/workstations', 'FAIL', 'no Not connected chip for seeded device');
    }
    await shot(page, 'workstations-offline');

    // Select the seeded device and open the Commands tab (queued command).
    // #runtime-device is MudSelect's hidden input; click its visible control instead.
    await page.locator('.mud-input-control', { has: page.locator('#runtime-device') }).first().click();
    await page.waitForSelector('[role="option"]', { timeout: 10000 });
    await page.locator('[role="option"]', { hasText: deviceName }).first().click();
    await page.waitForTimeout(1000);
    await page.locator('[role="tab"]', { hasText: 'Commands' }).first().click();
    await page.waitForTimeout(1500);
    if (await page.locator('.mud-table-row', { hasText: 'Queued' }).count()) {
      record('queued', '/settings/workstations', 'OK', 'Pending command rendered as Queued in Commands tab');
    } else {
      record('queued', '/settings/workstations', 'FAIL', 'no Queued command row');
    }
    await shot(page, 'workstations-queued');

    // --- empty: reports and search ---------------------------------------------
    await page.goto(BASE + '/reports', { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForTimeout(1200);
    if (await page.getByText('No reports yet.').count()) {
      record('empty', '/reports', 'OK', 'empty state rendered');
    } else {
      record('empty', '/reports', 'FAIL', 'empty state not rendered');
    }
    await shot(page, 'reports-empty');

    await page.goto(BASE + '/search?q=zzz-no-match-' + runId, { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForTimeout(1500);
    if (await page.getByText('No matches found.').count()) {
      record('empty', '/search', 'OK', 'no-results empty state rendered');
    } else {
      record('empty', '/search', 'FAIL', 'no-results empty state not rendered');
    }
    await shot(page, 'search-empty');

    // --- error: unknown task route ----------------------------------------------
    await page.goto(BASE + '/task/' + crypto.randomUUID(), { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForTimeout(1500);
    if (await page.getByText('Task not found').count()) {
      record('error', '/task/{unknown}', 'OK', 'task-not-found error state rendered');
    } else {
      record('error', '/task/{unknown}', 'FAIL', 'task-not-found error state missing');
    }
    await shot(page, 'task-not-found');
    await context.close();

    // --- error: failed login ------------------------------------------------------
    const anon = await browser.newContext({ viewport: { width: 1440, height: 900 } });
    const anonPage = await anon.newPage();
    attachConsole(anonPage, 'anon');
    await anonPage.goto(BASE + '/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
    await anonPage.waitForSelector('input[name="password"]', { timeout: 15000 });
    await anonPage.fill('input[name="login"]', LOGIN);
    await anonPage.fill('input[name="password"]', 'wrong-password-' + runId);
    const errNav = anonPage.waitForURL(/login\?error/, { timeout: 25000 }).catch(() => null);
    await anonPage.locator('button[type="submit"]').first().click();
    await errNav;
    if (anonPage.url().includes('login?error')) {
      record('error', '/login', 'OK', 'failed login shows the error state');
    } else {
      record('error', '/login', 'FAIL', 'failed login did not surface the error state');
    }
    await shot(anonPage, 'login-error');
    await anon.close();

    // --- waiting: recorded, not seeded ------------------------------------------
    record('waiting', '(pipeline form)', 'NOT-CAPTURED',
      'requires an active pipeline session; covered by Application pipeline waiting-form tests and the Chat Playwright suite');
  } finally {
    if (browser) await browser.close();
    cleanup();
  }

  const report = results.map((r) => `${r.state}\t${r.route}\t${r.verdict}\t${r.detail}`).join('\n');
  fs.writeFileSync(path.join(OUT, 'report.txt'), report + '\n');
  if (consoleErrors.length) {
    fs.writeFileSync(path.join(OUT, 'console-errors.txt'), consoleErrors.join('\n') + '\n');
    console.log(`CONSOLE ERRORS: ${consoleErrors.length}`);
  }
  const failed = results.some((r) => r.verdict === 'FAIL' || r.verdict === 'ERR');
  console.log(failed || consoleErrors.length ? 'MATRIX FAILED' : 'MATRIX PASSED');
  process.exit(failed || consoleErrors.length ? 1 : 0);
}

main().catch((err) => {
  console.error('MATRIX ERROR: ' + (err && err.message ? err.message : err));
  process.exit(2);
});