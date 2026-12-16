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
  const projectId = psql(`SELECT "Id" FROM "Projects" WHERE "Name" = 'Accept-Project';`, true);
  const userId = psql(`SELECT "Id" FROM "Users" WHERE "Login" = '${LOGIN}';`, true);
  if (!projectId || !userId) throw new Error('acceptance fixtures missing (Accept-Project / acc-orgowner)');

  const sessionId = crypto.randomUUID();
  const deviceId = crypto.randomUUID();
  const partText = `MC-part-${runId}`;
  const typedText = `MC-typed-${runId}`;
  // Throwaway device token hash, same shape as the CI Chat seed; the raw token
  // is never persisted and the device is never used beyond FK integrity.
  const tokenHash = crypto.createHash('sha256')
    .update('bcd_' + crypto.randomBytes(24).toString('hex'))
    .digest('hex');

  const cleanup = () => {
    try {
      psql([
        `DELETE FROM "ChatParts" WHERE "SessionId" = '${sessionId}';`,
        `DELETE FROM "ChatSessions" WHERE "Id" = '${sessionId}';`,
        `DELETE FROM "DaemonDevices" WHERE "Id" = '${deviceId}';`,
      ].join('\n'));
    } catch (err) {
      console.error('CLEANUP FAILED: ' + err.message);
    }
  };

  let browser = null;
  try {
    browser = await chromium.launch();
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

    // Touch tap on the composer, keyboard typing, send via the mobile button.
    // MudTextField is not Immediate: the draft reaches the component on blur
    // (what a real device does when the software keyboard is dismissed), so the
    // script blurs before tapping Send.
    const composer = page.locator('.beacon-chat-message-input textarea');
    await composer.tap();
    await page.keyboard.type(typedText);
    await page.keyboard.press('Tab');
    await page.waitForTimeout(300);
    await page.locator('.beacon-chat-send-mobile').tap();
    await page.waitForSelector(`text=${typedText}`, { timeout: 15000 });
    record('touch-send', 'OK', 'composer tapped, text typed, blurred, sent part rendered');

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

    // Typing and sending must work while the keyboard is open.
    await composer.tap();
    await page.keyboard.type(typedText + '-2');
    await page.keyboard.press('Tab');
    await page.waitForTimeout(300);
    await page.locator('.beacon-chat-send-mobile').tap();
    await page.waitForSelector(`text=${typedText}-2`, { timeout: 15000 });
    record('keyboard-send', 'OK', 'send worked while the software keyboard was open');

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
    if (browser) await browser.close();
    cleanup();
  }

  const report = results.map((r) => `${r.name}\t${r.verdict}\t${r.detail}`).join('\n');
  fs.writeFileSync(path.join(OUT, 'report.txt'), report + '\n');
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