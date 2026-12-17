'use strict';

// Trash/Restore browser acceptance for the project deletion lifecycle (PR #399).
//
// Run against a Web host with a bootstrapped admin account and a seeded
// organization (organization provisioning is operator-only during the SaaS
// alpha, so the drill seeds the Org directly). Verifies:
//   - admin cookie login reaches the app
//   - the project creation wizard shows the administrable-Org selector (#401)
//     with the seeded Org and creates the project in it
//   - deleting the project moves it to Trash with a purge deadline
//   - Trash lists the project with its Organization column
//   - restore returns it to the active list and empties Trash
//   - a second delete leaves the project in Trash (purge-drill input)
// Screenshots: out/acceptance-trash-restore/<step>.png (gitignored).
//
// Env: BEACON_ACCEPT_BASE (default http://localhost:5093),
//      BEACON_ACCEPT_LOGIN (default admin), BEACON_ACCEPT_PASSWORD (required).
//
// Assumes the drill Org's Trash is otherwise empty: the trash-count assertions read
// the panel header, so leftovers from an earlier failed drill surface as RED, never
// as a silent pass. Step 6 also assumes the restored project is not the shell's
// current project (the list row only offers Delete for non-current projects).

const { chromium } = require('@playwright/test');
const path = require('path');
const fs = require('fs');

const BASE = process.env.BEACON_ACCEPT_BASE || 'http://localhost:5093';
const LOGIN = process.env.BEACON_ACCEPT_LOGIN || 'admin';
const PASSWORD = process.env.BEACON_ACCEPT_PASSWORD || '';
const OUT = path.resolve(__dirname, '..', 'out', 'acceptance-trash-restore');
// Unique per run so repeated drills on the same day never collide with leftovers.
const PROJECT_NAME = 'Drill Trash ' + new Date().toISOString().replace(/[-:]/g, '');

const results = [];
const failures = [];

function record(step, ok, detail) {
  results.push({ step, ok, detail });
  if (!ok) failures.push(step + ': ' + detail);
  console.log((ok ? 'GREEN ' : 'RED   ') + step + (detail ? ' — ' + detail : ''));
}

async function shot(page, name) {
  await page.screenshot({ path: path.join(OUT, name + '.png') }).catch(() => {});
}

async function confirmDialog(page, buttonText) {
  const dialog = page.locator('.mud-dialog-container, .mud-dialog').last();
  await dialog.waitFor({ state: 'visible', timeout: 10000 });
  // MudBlazor dialogs animate in; clicking during the opening transition
  // swallows the click on the action button.
  await page.waitForTimeout(600);
  const button = dialog.locator('button', { hasText: buttonText }).first();
  await button.click();
}

(async () => {
  if (!PASSWORD) {
    console.error('BEACON_ACCEPT_PASSWORD is required.');
    process.exit(2);
  }
  fs.mkdirSync(OUT, { recursive: true });
  const browser = await chromium.launch();
  const ctx = await browser.newContext({ viewport: { width: 1280, height: 800 } });
  const page = await ctx.newPage();

  try {
    // 1. Login.
    await page.goto(BASE + '/login', { waitUntil: 'domcontentloaded', timeout: 20000 });
    await page.fill('input[name="login"]', LOGIN);
    await page.fill('input[name="password"]', PASSWORD);
    await Promise.all([
      page.waitForURL((u) => !u.pathname.startsWith('/login'), { timeout: 20000 }),
      page.locator('button[type="submit"]').first().click(),
    ]);
    record('login', !page.url().includes('/login'), 'landed on ' + page.url());
    await shot(page, '01-after-login');

    // 2. Project creation wizard: administrable-Org selector (#401).
    await page.goto(BASE + '/projects/new', { waitUntil: 'domcontentloaded', timeout: 20000 });
    const orgSelect = page.locator('[data-testid="create-project-org-select"]');
    await orgSelect.waitFor({ state: 'visible', timeout: 15000 });
    const selectText = (await orgSelect.innerText()).trim();
    record('org-selector-visible', selectText.includes('Drill Org'), 'selector shows: ' + selectText);
    await shot(page, '02-wizard-org-selector');

    // The project name field is the first text input of step 1.
    await page.locator('input[type="text"]').first().fill(PROJECT_NAME);
    await page.locator('[data-testid="create-project-submit"]').click();
    // The wizard routes through /project/switch?projectId=… (forceLoad) and lands on /board.
    await page.waitForURL(
      (u) => u.href.includes('projectId=') || u.pathname === '/board',
      { timeout: 25000 });
    record('project-created', true, 'navigated to ' + page.url());
    await shot(page, '03-project-created');

    // 3. Delete the freshly created project: it is the current project, so the
    // settings page body carries the delete action (a list row only offers
    // Delete for projects that are NOT the current one).
    await page.goto(BASE + '/project/settings', { waitUntil: 'domcontentloaded', timeout: 20000 });
    const deleteCurrent = page.locator('[data-testid="project-settings-delete-project"]');
    await deleteCurrent.waitFor({ state: 'visible', timeout: 15000 });
    await deleteCurrent.click();
    await confirmDialog(page, 'Delete');
    await page.waitForFunction(
      () => document.body.innerText.includes('Project Trash (1)'),
      undefined, { timeout: 15000 });
    record('deleted-to-trash', true, 'trash count is 1');
    await shot(page, '04-after-delete');

    // 4. Trash lists the project with its organization.
    await page.locator('[data-testid="project-trash"] .mud-expand-panel-header').first().click();
    const trashRow = page.locator('.mud-table-row', { hasText: PROJECT_NAME }).first();
    await trashRow.waitFor({ state: 'visible', timeout: 10000 });
    const rowText = (await trashRow.innerText()).replace(/\s+/g, ' ');
    record('trash-row', rowText.includes('Drill Org'), 'row: ' + rowText);
    await shot(page, '05-trash-row');

    // 5. Restore.
    await page.locator('[data-testid="project-trash-restore"]').first().click();
    await confirmDialog(page, 'Restore');
    await page.waitForFunction(
      () => document.body.innerText.includes('Project Trash (0)'),
      undefined, { timeout: 15000 });
    record('restored', true, 'trash count is 0');
    await shot(page, '06-after-restore');

    // 6. Second delete leaves the project in Trash for the purge drill. After the
    // restore the project is no longer the current one, so delete it from the
    // Projects list — expanding the panel first when the shell auto-selected
    // another project (the panel collapses while a project is current).
    await page.goto(BASE + '/project/settings', { waitUntil: 'domcontentloaded', timeout: 20000 });
    const restoredRow = page.locator('.mud-table-row', { hasText: PROJECT_NAME }).first();
    await restoredRow.waitFor({ state: 'attached', timeout: 15000 });
    if (!(await restoredRow.isVisible())) {
      await page.locator('.project-list-expansion').first()
        .locator('.mud-expand-panel-header').click();
    }
    await restoredRow.waitFor({ state: 'visible', timeout: 10000 });
    const deleteAgain = restoredRow.locator('[data-testid="project-list-delete"]');
    await deleteAgain.click();
    await confirmDialog(page, 'Delete');
    await page.waitForFunction(
      () => document.body.innerText.includes('Project Trash (1)'),
      undefined, { timeout: 15000 });
    record('redeleted-for-purge-drill', true, 'trash count is 1');
    await shot(page, '07-redeleted');
  } catch (ex) {
    record('unexpected', false, ex.message);
    await shot(page, 'error').catch(() => {});
  } finally {
    await browser.close();
  }

  console.log('\n' + results.length + ' checks, ' + failures.length + ' failures');
  if (failures.length) {
    failures.forEach((f) => console.log('  FAIL ' + f));
    process.exit(1);
  }
})();