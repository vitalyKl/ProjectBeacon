# UI composition refactor — implementation journal

## 2026-12-03

### Completed
- Created branch `feat/ui-information-architecture-2026-12-03` from the current `main`.
- Audited the application shell, page heading contract, primary navigation and Control Plane composition.
- Added Roadmap, Decisions, Reports and provider Connections to the primary sidebar.
- Added the missing Billing page title route.
- Removed the duplicate Proposal Inbox in-content heading.
- Replaced the Control Plane's crowded horizontal link strip with a grouped responsive drawer.
- Made Control Plane page titles visible.
- Added responsive sizing for the Control Plane elevation and sign-out controls.
- Added a localized Planning navigation group and aligned Command Palette grouping with the sidebar.
- Added narrow-screen wrapping for local section navigation to avoid long-label horizontal overflow.
- Replaced the limited mobile bottom-nav destinations with five primary links and a localized More menu for the remaining non-task areas; the menu now adapts its scroll height to the available viewport and long bottom-nav labels cannot widen their slots.
- Added Backlog to the desktop sidebar and exposed Billing in the Command Palette only when the current actor can view billing; localized the Billing navigation/title label in all five supported UI locales.
- Localized the Audit advanced-filter label and stacked workstation registration inputs/actions on narrow screens.
- Wrapped action rows in Admin, Inbox, Project Settings and Roadmap for narrow viewports; Project Settings Save/Delete and Git Sync actions switch to a full-width vertical stack on phone widths.
- Added a compact MainLayout app bar at phone widths: reduced logo/action dimensions, removed unused spacer, and constrained long page titles to one ellipsized line with a full-title tooltip.
- Extended ShellChromeTests to assert the More control and Roadmap, Decisions, Reports and Connections destinations.
- Separated the project list from the selected project's settings and added anchor navigation for settings sections.
- Grouped Agent settings by user scope and project scope while leaving TaskKinds untouched.
- Removed the repeated runtime summary from Agent Overview; the dedicated Model Runtime area owns model state and model lifecycle actions, with a direct link to Workstations.
- Added a selected-workstation health summary (online/offline and last heartbeat). Workstations remains the owner of host settings, probe, daemon updates and command history.
- Updated the Inbox bUnit assertion to reflect that MainLayout owns the visible page title; the isolated Inbox component renders local actions only.
- Separated the Workstations device-registration form from the device list.
- Split the default chat-model preference from password/account settings and moved authenticator setup out of Danger Zone.
- Collapsed advanced Audit filters and legacy Proposal Inbox review items.
- Added section navigation to Organization Details.
- Collapsed the Decision creation form to keep existing decisions visible on initial page load.
- Added Releases/Milestones anchor navigation to Roadmap.

### Next (closed 2026-12-16)
- Validate the shell and all changed screens at desktop, tablet and mobile breakpoints in a running browser.
- Review keyboard navigation, active-route states, long translations and horizontal overflow.

### 2026-12-16 — Browser verification of the composition work (closed)
- Ran the responsive/keyboard acceptance matrix (`tests/playwright/acceptance/responsive-matrix.js`) against the current `main` build in the local acceptance environment (account `acc-orgowner`): six main customer pages at eight widths (1920, 1440, 1280, 1024, 768, 430, 390, 360) with zero horizontal overflow (`scrollWidth == innerWidth` on every page/width pair); screenshots captured at the two widths the committed screenshot baseline lacked (1920 and 430).
- Keyboard: at 1440 the Tasks nav link is reached after 8 Tabs and activated with Enter (active-route navigation to /board); at 390 twelve interactive focus stops in twelve Tabs. Zero console errors across the run.
- Long translations: the same overflow contract re-measured with the German culture (longest of the five supported locales) at 430/360 — clean; the locale matrix on the same build confirms all five cultures render localized tokens with no console errors.
- State surfaces in the same wave: `tests/playwright/acceptance/state-matrix.js` verified running/success/failed/queued/offline/empty/error states on the real UI; the pipeline-internal waiting state is covered by the Application pipeline waiting-form tests and the Chat Playwright suite and is recorded as not seeded here.
- Related current documents: [UI composition refactor work packages](UI-COMPOSITION-REFACTOR.md) and the [product functionality audit journal](../product-functionality-audit-journal.md).

### Validation and remaining work
- CI passed at the pre-follow-up head `656b615d95c3da5984764d8978cb12835cd5171a` on Linux, Windows and macOS, including all Web tests and formatting checks.
- Browser-level visual regression had not been run at that point; the 2026-12-16 closing section above records the completed verification: eight-width overflow pass, keyboard activation and focus-reachability pass, long-translation overflow pass and the state-surface matrix.
- The viewport-aware mobile More menu, bottom-nav labels and localized desktop/mobile navigation were covered by the successful CI run at `1216ddda49cc388bb44695ee4d1df64523230d45`.
- The `803248c` head passed Linux and macOS immediately; its first Windows attempt had one unrelated `CookieLoginHttpTests` teardown `NullReferenceException` in `WebTestFactory.Dispose`. The test source is unchanged from `main`; the Windows retry passed all tests and formatting.
- The `d9bd683` head passed the full CI matrix (Linux, Windows and macOS), including all Web tests and formatting.
- Final code head `01f48c534a350a5dfe2daf17c0cd7003c32d701e` passed the full GitHub Actions CI matrix on Linux, Windows and macOS: build, EF model-drift check, all seven test modules including Web, TRX guards and formatting.
