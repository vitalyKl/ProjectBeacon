'use strict';

const { test, expect } = require('@playwright/test');
const { seedChat, cleanupChat, seedExtraPart } = require('./seed');

// P2 streaming acceptance (Web side):
//  1. The chat page renders a seeded session and its parts over a live circuit.
//  2. A part written directly to the database (no in-process ChatEventSignal can
//     fire for a raw SQL row) appears in the UI without a reload within the 5 s
//     safety-net window.
//  3. The SSE endpoint GET /v1/chat/sessions/{id}/events delivers its `ready`
//     event to a real browser (cookie auth, same origin).
//
// The in-process signal path and the SSE `changed` event are covered by
// API.Tests (ChatEventsHttpTests); exercising them here would require a live
// workstation device, which this suite does not provision.

let fx;

test.beforeAll(() => {
  fx = seedChat();
});

test.afterAll(() => {
  cleanupChat(fx);
});

async function login(page, loginName, password) {
  await page.goto('/login');
  await page.fill('input[name="login"]', loginName);
  await page.fill('input[name="password"]', password);
  await Promise.all([
    page.waitForURL(/\/dashboard(?:[?/]|$)/),
    page.click('form[action="/v1/auth/cookie-login"] button[type="submit"]'),
  ]);
}

test('chat page renders the seeded session; a DB-inserted part appears without a reload', async ({ page }) => {
  let docLoads = 0;
  page.on('request', (req) => {
    if (req.resourceType() === 'document') docLoads += 1;
  });

  await login(page, fx.login, fx.password);
  await page.goto('/chat');

  // The session list belongs to the user's current project (the single seeded
  // membership, so the project is unambiguous).
  const sessionItem = page.locator('div.beacon-session-item', { hasText: fx.sessionTitle }).first();
  await expect(sessionItem).toBeVisible({ timeout: 20000 });
  await sessionItem.locator('div.beacon-session-main').click();

  await expect(page.getByText(fx.partOneText)).toBeVisible({ timeout: 20000 });

  // Insert a part straight into the database. A raw SQL row cannot fire the
  // in-process ChatEventSignal, so the UI must converge via the 5 s safety-net
  // poll, without any reload.
  const loadsBeforeInsert = docLoads;
  const t0 = Date.now();
  seedExtraPart(fx, 2);
  await expect(page.getByText(fx.partTwoText)).toBeVisible({ timeout: 15000 });
  const elapsed = Date.now() - t0;
  console.log(`[chat-e2e] part two rendered ${elapsed} ms after DB insert (safety net = 5000 ms)`);
  expect(elapsed, 'safety net must converge well inside 15 s').toBeLessThan(15000);
  expect(docLoads, 'no full document reload is allowed while the part appears').toBe(loadsBeforeInsert);
});


test('mobile chat keeps the transcript scrollable and the composer reachable', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await login(page, fx.login, fx.password);
  await page.goto('/chat');

  const sessionPicker = page.locator('.beacon-chat-mobile-session-select');
  await expect(sessionPicker).toBeVisible({ timeout: 20000 });
  await expect(sessionPicker).toHaveValue(fx.sessionId);
  await expect(page.locator('.beacon-chat-sessions')).toBeHidden();
  await expect(page.locator('.beacon-mobile-nav')).toBeHidden();
  await expect(page.locator('.beacon-chat-send-mobile')).toBeVisible();
  await expect(page.locator('.beacon-chat-send-desktop')).toBeHidden();

  const pane = await page.locator('.beacon-chat-pane').boundingBox();
  const transcript = await page.locator('.beacon-chat-log').boundingBox();
  const controls = await page.locator('.beacon-chat-controls').boundingBox();
  expect(pane, 'chat pane must occupy the remaining phone viewport').not.toBeNull();
  expect(transcript, 'transcript must retain its own scroll area').not.toBeNull();
  expect(controls, 'composer controls must remain visible').not.toBeNull();
  expect(transcript.height, 'messages must have meaningful scroll space').toBeGreaterThan(100);
  expect(controls.y + controls.height, 'composer must stay inside the chat pane')
    .toBeLessThanOrEqual(pane.y + pane.height + 1);

  const dimensions = await page.evaluate(() => ({
    viewportWidth: document.documentElement.clientWidth,
    documentWidth: document.documentElement.scrollWidth,
  }));
  expect(dimensions.documentWidth, 'mobile chat must not create horizontal page scrolling')
    .toBeLessThanOrEqual(dimensions.viewportWidth);

  await sessionPicker.selectOption(fx.sessionId);
  await expect(page.getByText(fx.partOneText)).toBeVisible();
});

test('mobile chat composer follows visual viewport resize when the software keyboard opens', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await page.addInitScript(() => {
    // Desktop Chromium does not open a native software keyboard. Model the browser's
    // visualViewport resize event while leaving the layout viewport unchanged.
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

  await login(page, fx.login, fx.password);
  await page.goto('/chat');

  const sessionPicker = page.locator('.beacon-chat-mobile-session-select');
  await sessionPicker.selectOption(fx.sessionId);

  // The keyboard must reduce the chat workspace without stealing the page scroll
  // from a long transcript. A single short seed message cannot prove this.
  const scrollTail = `MOBILE-KEYBOARD-SCROLL-END ${fx.runId}`;
  const longTranscript = Array.from(
    { length: 80 },
    (_, index) => `mobile-scroll-line-${index} ${"content ".repeat(18)}`,
  ).join('\n\n') + `\n\n${scrollTail}`;
  seedExtraPart(fx, 3, longTranscript);
  await expect(page.getByText(scrollTail)).toBeVisible({ timeout: 20000 });

  const transcript = page.locator('.beacon-chat-log');
  await transcript.evaluate(element => {
    element.scrollTop = element.scrollHeight;
  });
  await expect.poll(() => transcript.evaluate(element => element.scrollTop))
    .toBeGreaterThan(0);
  expect(await page.evaluate(() => window.scrollY), 'transcript scrolling must not scroll the document')
    .toBe(0);

  const composer = page.locator('.beacon-chat-message-input textarea');
  await expect(composer).toBeVisible({ timeout: 20000 });
  await composer.focus();
  await expect.poll(() => page.evaluate(() => window.scrollY))
    .toBe(0);

  const initialHeight = await page.evaluate(() =>
    getComputedStyle(document.documentElement)
      .getPropertyValue('--beacon-visual-viewport-height').trim());
  expect(initialHeight).toBe('844px');

  await page.evaluate(() => {
    window.__beaconTestVisualViewport.height = 430;
    window.__beaconTestVisualViewport.dispatchEvent(new Event('resize'));
  });

  await expect.poll(() => page.evaluate(() =>
    getComputedStyle(document.documentElement)
      .getPropertyValue('--beacon-visual-viewport-height').trim()))
    .toBe('430px');

  const geometry = await page.evaluate(() => {
    const rect = (selector) => {
      const element = document.querySelector(selector);
      if (!element) return null;
      const box = element.getBoundingClientRect();
      return { top: box.top, bottom: box.bottom, height: box.height };
    };
    return {
      visualHeight: window.visualViewport.height,
      layoutHeight: document.documentElement.clientHeight,
      viewportWidth: document.documentElement.clientWidth,
      documentWidth: document.documentElement.scrollWidth,
      main: rect('.mud-main-content:has(.beacon-chat-page)'),
      pane: rect('.beacon-chat-pane'),
      transcript: rect('.beacon-chat-log'),
      controls: rect('.beacon-chat-controls'),
      composer: rect('.beacon-chat-message-input textarea'),
    };
  });

  expect(geometry.visualHeight).toBe(430);
  expect(geometry.layoutHeight).toBeGreaterThan(geometry.visualHeight);
  expect(await page.evaluate(() => window.scrollY), 'opening the virtual keyboard must not move the document')
    .toBe(0);
  expect(geometry.main.height).toBeCloseTo(430, 0);
  expect(geometry.transcript.height, 'transcript keeps a scrollable region above the composer').toBeGreaterThan(0);
  expect(geometry.controls.bottom, 'composer controls remain inside the resized chat pane')
    .toBeLessThanOrEqual(geometry.pane.bottom + 1);
  expect(geometry.transcript.bottom, 'transcript ends before the composer controls')
    .toBeLessThanOrEqual(geometry.controls.top + 1);
  expect(geometry.composer.bottom, 'message input remains inside the controls')
    .toBeLessThanOrEqual(geometry.controls.bottom + 1);
  expect(geometry.documentWidth, 'keyboard resize must not introduce horizontal page overflow')
    .toBeLessThanOrEqual(geometry.viewportWidth);

  // Closing the software keyboard must restore the full visual viewport and composer layout.
  await page.evaluate(() => {
    window.__beaconTestVisualViewport.height = 844;
    window.__beaconTestVisualViewport.dispatchEvent(new Event('resize'));
  });
  await expect.poll(() => page.evaluate(() =>
    getComputedStyle(document.documentElement)
      .getPropertyValue('--beacon-visual-viewport-height').trim()))
    .toBe('844px');

  expect(await page.evaluate(() => window.scrollY), 'closing the virtual keyboard must preserve the page scroll position')
    .toBe(0);
  const restored = await page.locator('.beacon-chat-pane').boundingBox();
  const restoredControls = await page.locator('.beacon-chat-controls').boundingBox();
  expect(restored).not.toBeNull();
  expect(restoredControls).not.toBeNull();
  expect(restoredControls.y + restoredControls.height)
    .toBeLessThanOrEqual(restored.y + restored.height + 1);
});

test('SSE events endpoint delivers the ready event from a real browser', async ({ page }) => {
  await login(page, fx.login, fx.password);
  await page.goto('/chat');

  const evt = await page.evaluate(
    (sessionId) =>
      new Promise((resolve, reject) => {
        const es = new EventSource(`/v1/chat/sessions/${sessionId}/events`);
        const timer = setTimeout(() => {
          es.close();
          reject(new Error('no ready event within 10 s'));
        }, 10000);
        es.addEventListener('ready', (e) => {
          clearTimeout(timer);
          es.close();
          resolve(JSON.parse(e.data));
        });
      }),
    fx.sessionId,
  );

  expect(evt.sessionId, 'ready must carry the session id').toBe(fx.sessionId);
  expect(evt.status, 'ready must carry the session status').toBe('Idle');
  console.log(`[chat-e2e] SSE ready event: sessionId=${evt.sessionId} status=${evt.status}`);
});

// P3 mobile acceptance (ui-ux review roadmap): on small viewports the dock must become a
// bottom sheet / near-full-screen panel, not a fixed 360px desktop-style box.
test('dock becomes a bottom sheet on mobile viewports', async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await login(page, fx.login, fx.password);
  await page.goto('/dashboard');

  const fab = page.locator('.beacon-chat-fab');
  await expect(fab).toBeVisible({ timeout: 20000 });
  await fab.click();

  const dock = page.locator('.beacon-chat-dock');
  await expect(dock).toBeVisible({ timeout: 20000 });
  const box = await dock.boundingBox();
  const viewport = page.viewportSize();
  const mobileNav = await page.locator('.beacon-mobile-nav').boundingBox();

  // The dock is a bottom sheet above the persistent mobile navigation, not over it.
  expect(box.x, 'sheet starts at the left edge').toBe(0);
  expect(box.width, 'sheet spans the full viewport width').toBeCloseTo(viewport.width, 0);
  expect(mobileNav, 'mobile navigation remains visible below the sheet').not.toBeNull();
  expect(box.y + box.height, 'sheet ends 5 px above the mobile navigation')
    .toBeCloseTo(mobileNav.y - 5, 0);
  // At this width the sheet is bounded, not a full-screen panel.
  expect(box.height, 'sheet is bounded, not full-screen').toBeLessThan(viewport.height * 0.9);

  // QuickAccess renders its compact composer with a distinct class from full Chat.
  const quickComposer = dock.locator('.beacon-chat-quick-compose textarea');
  await expect(quickComposer).toBeVisible();
});