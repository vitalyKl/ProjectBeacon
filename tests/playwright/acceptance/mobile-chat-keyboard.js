'use strict';

// Phase 2 item 620 acceptance (mobile Chat, visual viewport, screen keyboard):
// runs the mobile Chat surface under a simulated mobile device — Playwright
// device emulation (touch, device user agent, device viewport) — and simulates
// the software keyboard through visualViewport resize events, the same technique
// the CI Chat suite uses. Native hardware execution remains a recommended
// spot-check; this simulation is the device coverage the item asks for.
//
// Seeds one throwaway chat session (device + session + part) into Accept-Project,
// verifies the mobile surface end to end, and removes the fixtures in finally.
// A cleanup failure is recorded as a FAIL verdict so leaked fixtures can never
// hide behind a passing matrix.
//
// Scope: the mobile composer/keyboard surface. Dispatching a prompt to a live
// daemon is out of scope (no daemon exists in the acceptance environment, and
// the CI Chat suite keeps its device offline on purpose); instead the script
// verifies the composer commit-on-blur contract and that the mobile send button
// reaches SendChatPromptHandler, which fails closed for a session without an
// external OpenCode session.
//
// Verdicts: OK | FAIL | ERR. Exit code 0 only when there is no FAIL/ERR and no
// console errors.

const { chromium, devices } = require('@playwright/test');
const { execFileSync } = require('child_process');
const path = require('path');
const fs = require('fs');
const crypto = require('crypto');

const BASE = process.env.BEACON_ACCEPT_BASE || 'http://localhost:5083';
const OUT = path.resolve(__dirname, '..', 'out', 'acceptance', 'mobile-chat');
const PASSWORD = 'P15-e2e-pass-2026';
const LOGIN = 'acc-orgowner';
const DEVICE = devices['iPhone 13'];
// Hardcoded handler message (ChatHandlers.SendChatPromptHandler) surfaced in the
// failure notification; the seeded session has no external OpenCode session.
const SEND_FAILURE = 'OpenCode session is not ready.';

const results = [];
const consoleErrors = [];

function record(name, verdict, detail) {
  results.push({ name, verdict, detail: detail || '' });
  console.log(`MC ${name} ${verdict}${detail ? ' - ' + detail : ''}`);
}

function psql(sql, raw) {
  return execFileSync(
    'docker',
    ['exec', '-i', 'beacon-postgres', 'psql', '-U', 'beacon', '-d', 'beacon',
      '-v', 'ON_ERROR_STOP=1', '--single-transaction', raw ? '-tA' : '-q'],
    { input: sql, encoding: 'utf8', maxBuffer: 16 * 1024 * 1024 },
  ).trim();
}

function attachConsole(page) {
  page.on('console', (msg) => {
    if (msg.type() === 'error') consoleErrors.push(msg.text());
  });
  page.on('pageerror', (err) => consoleErrors.push(err.message));
}

async function shot(page, name) {
  try {
    await page.screenshot({ path: path.join(OUT, name + '.png'), fullPage: false });
  } catch { /* screenshot must never fail the matrix */ }
}

async function main() {
  fs.mkdirSync(OUT, { recursive: true });
  const runId = `mc-${Date.now()}-${crypto.randomBytes(3).toString('hex')}`;

  const sessionId = crypto.randomUUID();
  const deviceId = crypto.randomUUID();
  const partText = `MC-part-${runId}`;
  const typedText = `MC-typed-${runId}`;
  // Throwaway device token hash, same shape as the CI Chat seed; the raw token
  // is never persisted and the device is never used beyond FK integrity.
  const tokenHash = crypto.createHash('sha256')
    .update('bcd_' + crypto.randomBytes(24).toString('hex'))
    .digest('hex');

  let cleanupFailed = false;
  const cleanup = () => {
    try {
      psql([
        `DELETE FROM "ChatParts" WHERE "SessionId" = '${sessionId}';`,
        `DELETE FROM "ChatSessions" WHERE "Id" = '${sessionId}';`,
        `DELETE FROM "DaemonDevices" WHERE "Id" = '${deviceId}';`,
      ].join('\n'));
    } catch (err) {
      cleanupFailed = true;
      console.error('CLEANUP FAILED: ' + err.message);
    }
  };

  let browser = null;
  try {
    browser = await chromium.launch();
    // Fixture lookups sit inside the try as well: a throw before this point
    // would skip the finally and leave the previous run's report on disk.
    const projectId = psql(`SELECT "Id" FROM "Projects" WHERE "Name" = 'Accept-Project';`, true);
    const userId = psql(`SELECT "Id" FROM "Users" WHERE "Login" = '${LOGIN}';`, true);
    if (!projectId || !userId) throw new Error('acceptance fixtures missing (Accept-Project / acc-orgowner)');
    // Seed only after the browser launched so a launch failure cannot leak rows.
    psql([
      `INSERT INTO "DaemonDevices" ("Id","Name","UserId","Fingerprint","TokenHash","TokenPrefix","ProbeJson","WorkstationJson","DesiredWorkstationJson","DesiredRevision","AppliedRevision","CreatedAt")
       VALUES ('${deviceId}', 'mc-device-${runId}', '${userId}', 'mc-fp-${runId}', '${tokenHash}', 'bcd_', '{}', '{}', '{}', 0, 0, now());`,
      `INSERT INTO "ChatSessions" ("Id","ProjectId","DeviceId","ExternalSessionId","Title","LocalRoot","Status","CreatedAt")
       VALUES ('${sessionId}', '${projectId}', '${deviceId}', '', 'MC-device-${runId}', '/tmp/mc', 'Idle', now());`,
      `INSERT INTO "ChatParts" ("Id","SessionId","ProjectId","Role","Kind","Body","SortOrder","CreatedAt")
       VALUES ('${crypto.randomUUID()}', '${sessionId}', '${projectId}', 'assistant', 'text', '${partText}', 1, now());`,
    ].join('\n'));

    const context = await browser.newContext({ ...DEVICE });
    // Model the software keyboard before app boot: the chat page subscribes to
    // the mock visualViewport's resize events (same technique as the CI suite).
    await context.addInitScript(() => {
      if (window.location.pathname !== '/chat') return;
      const visualViewport = new EventTarget();
      visualViewport.width = window.innerWidth;
      visualViewport.height = window.innerHeight;
      visualViewport.scale = 1;
      visualViewport.offsetLeft = 0;
      visualViewport.offsetTop = 0;
      visualViewport.pageLeft = 0;
      visualViewport.pageTop = 0;
      Object.defineProperty(window, 'visualViewport', {
        configurable: true,
        value: visualViewport,
      });
      window.__beaconTestVisualViewport = visualViewport;
    });
    const page = await context.newPage();
    attachConsole(page);

    await page.goto(BASE + '/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.waitForSelector('input[name="password"]', { timeout: 15000 });
    await page.fill('input[name="login"]', LOGIN);
    await page.fill('input[name="password"]', PASSWORD);
    const nav = page.waitForURL(/\/(dashboard|login\?error)/, { timeout: 25000 });
    const submit = page.locator('button[type="submit"]').first();
    if (await submit.count()) await submit.click(); else await page.keyboard.press('Enter');
    await nav;
    if (page.url().includes('error')) throw new Error('login failed for ' + LOGIN);
    record('login', 'OK', 'mobile device context logged in');

    await page.goto(BASE + '/chat', { waitUntil: 'domcontentloaded', timeout: 20000 });
    const picker = page.locator('.beacon-chat-mobile-session-select');
    await picker.waitFor({ state: 'visible', timeout: 20000 });
    record('device-emulation', 'OK',
      `iPhone 13 emulation, viewport ${DEVICE.viewport.width}x${DEVICE.viewport.height}, touch=${DEVICE.hasTouch}`);

    await picker.selectOption(sessionId);
    await page.waitForSelector(`text=${partText}`, { timeout: 15000 });
    record('session-open', 'OK', 'seeded session opened on the emulated device, part rendered');

    // Touch interaction with the composer. MudTextField is not Immediate: the
    // draft reaches the component on blur (what a real device does when the
    // software keyboard is dismissed), and the send button tracks the committed
    // draft through Disabled.
    const composer = page.locator('.beacon-chat-message-input textarea');
    const sendBtn = page.locator('.beacon-chat-send-mobile');
    const initiallyDisabled = await sendBtn.isDisabled();
    await composer.tap();
    await page.keyboard.type(typedText);
    await page.waitForTimeout(200);
    const duringDisabled = await sendBtn.isDisabled();
    await page.keyboard.press('Tab');
    await page.waitForTimeout(300);
    const afterDisabled = await sendBtn.isDisabled();
    if (initiallyDisabled && duringDisabled && !afterDisabled) {
      record('composer-commit', 'OK',
        'draft uncommitted while typing, committed on blur, send button enabled');
    } else {
      record('composer-commit', 'FAIL',
        `initiallyDisabled=${initiallyDisabled} duringDisabled=${duringDisabled} afterDisabled=${afterDisabled}`);
    }

    // The mobile send button must reach the handler. The seeded session has no
    // external OpenCode session, so the prompt fails closed with the handler's
    // message — this proves the wiring without pretending a live daemon answers.
    await sendBtn.tap();
    try {
      await page.waitForSelector(`text=${SEND_FAILURE}`, { timeout: 15000 });
      record('touch-send-wired', 'OK',
        'mobile send button invoked SendChatPromptHandler; device-less session failed closed');
    } catch {
      record('touch-send-wired', 'FAIL', 'no failure notification after the mobile send tap');
    }

    // Software keyboard open: shrink the mock visual viewport and dispatch resize.
    // The height is taken from the live innerHeight, not from the mock's initial
    // value: during emulated navigation the init script can observe a transient
    // pre-emulation innerHeight, which would make the "reduced" viewport bogus.
    await page.evaluate(() => {
      const vv = window.__beaconTestVisualViewport;
      vv.height = window.innerHeight - 320;
      vv.dispatchEvent(new Event('resize'));
    });
    await page.waitForTimeout(600);
    const openGeo = await page.evaluate(() => {
      const rect = (sel) => {
        const el = document.querySelector(sel);
        return el ? el.getBoundingClientRect() : null;
      };
      return {
        vvHeight: window.visualViewport.height,
        innerHeight: window.innerHeight,
        controls: rect('.beacon-chat-controls'),
        composer: rect('.beacon-chat-message-input textarea'),
        docWidth: document.documentElement.scrollWidth,
        clientWidth: document.documentElement.clientWidth,
      };
    });
    await shot(page, 'mobile-chat-keyboard-open');
    if (openGeo.controls && openGeo.composer
      && openGeo.vvHeight < openGeo.innerHeight
      && openGeo.controls.bottom <= openGeo.vvHeight + 1
      && openGeo.composer.bottom <= openGeo.controls.bottom + 1) {
      record('keyboard-open', 'OK', `composer inside the reduced visual viewport (${Math.round(openGeo.vvHeight)}px)`);
    } else {
      record('keyboard-open', 'FAIL', JSON.stringify(openGeo));
    }

    // Typing and committing must stay reachable while the keyboard is open.
    // The phase-1 failure leaves the old draft in the composer, so the enabled
    // state alone would prove nothing: first clear it through a committed empty
    // blur (button must disable), then type (button must stay disabled while
    // the draft is uncommitted), then blur (button must enable).
    await composer.tap();
    await page.keyboard.press('Control+a');
    await page.keyboard.press('Delete');
    await page.keyboard.press('Tab');
    await page.waitForTimeout(300);
    const clearedDisabled = await sendBtn.isDisabled();
    await composer.tap();
    await page.keyboard.type('kb-2');
    await page.waitForTimeout(200);
    const uncommittedDisabled = await sendBtn.isDisabled();
    await page.keyboard.press('Tab');
    await page.waitForTimeout(300);
    const committedEnabled = !(await sendBtn.isDisabled());
    if (clearedDisabled && uncommittedDisabled && committedEnabled) {
      await sendBtn.tap();
      record('keyboard-send', 'OK',
        'commit-on-blur works under the open keyboard: empty clears, uncommitted stays disabled, blur enables');
    } else {
      record('keyboard-send', 'FAIL',
        `clearedDisabled=${clearedDisabled} uncommittedDisabled=${uncommittedDisabled} committedEnabled=${committedEnabled}`);
    }

    // Keyboard close restores the visual viewport and the composer layout.
    await page.evaluate(() => {
      const vv = window.__beaconTestVisualViewport;
      vv.height = window.innerHeight;
      vv.dispatchEvent(new Event('resize'));
    });
    await page.waitForTimeout(600);
    const closedGeo = await page.evaluate(() => {
      const el = document.querySelector('.beacon-chat-controls');
      return {
        vvHeight: window.visualViewport.height,
        innerHeight: window.innerHeight,
        controlsBottom: el ? el.getBoundingClientRect().bottom : null,
        docWidth: document.documentElement.scrollWidth,
        clientWidth: document.documentElement.clientWidth,
      };
    });
    if (closedGeo.controlsBottom !== null
      && closedGeo.vvHeight === closedGeo.innerHeight
      && closedGeo.controlsBottom <= closedGeo.vvHeight + 1) {
      record('keyboard-close', 'OK', 'composer restored with the full visual viewport');
    } else {
      record('keyboard-close', 'FAIL', JSON.stringify(closedGeo));
    }

    if (closedGeo.docWidth <= closedGeo.clientWidth) {
      record('no-overflow', 'OK', `scrollWidth=${closedGeo.docWidth} clientWidth=${closedGeo.clientWidth}`);
    } else {
      record('no-overflow', 'FAIL', `scrollWidth=${closedGeo.docWidth} clientWidth=${closedGeo.clientWidth}`);
    }
    await shot(page, 'mobile-chat-restored');
  } finally {
    // Close must never skip cleanup: a crashed browser process would otherwise
    // leak the seeded fixtures into the shared acceptance database.
    let closeFailed = false;
    try {
      if (browser) await browser.close();
    } catch (err) {
      closeFailed = true;
      console.error('BROWSER CLOSE FAILED: ' + err.message);
    }
    cleanup();
    record('cleanup', cleanupFailed || closeFailed ? 'FAIL' : 'OK',
      cleanupFailed ? 'fixture cleanup failed, seeded rows may persist'
        : closeFailed ? 'browser close failed; fixtures still cleaned'
        : 'seeded fixtures removed');
    // The report is written from finally so a mid-run exception can never leave
    // the previous run's artifact on disk (same guard as a11y-matrix).
    const report = results.map((r) => `${r.name}\t${r.verdict}\t${r.detail}`).join('\n');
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