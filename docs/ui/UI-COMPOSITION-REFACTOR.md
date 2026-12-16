# UI composition refactor

## Scope and guardrails

This workstream audits and improves ProjectBeacon's application shell and non-task UI composition. Task screens, task detail components, task dialogs, task cards, task workflow logic, actor/planner behavior and task-related business logic are explicitly out of scope.

The work is split into reviewable increments. Each increment should avoid unrelated backend, SaaS, release-management and task changes.

## Work packages

### 1. Application shell and navigation
- [x] Make the main navigation expose Roadmap, Decisions, Reports and provider Connections without requiring the command palette.
- [x] Align the sidebar and command-palette groups; add a localized Planning group.
- [x] Add a mobile More menu so all non-task destinations remain reachable when the sidebar and command palette are hidden; keep five primary bottom-nav items.
- [x] Bound mobile More menu height and keep its active/focus states visible.
- [x] Allow local section-navigation labels to wrap on narrow screens without horizontal overflow.
- [x] Add the missing Billing page title to the main shell route map.
- [x] Remove the duplicate in-content title on Proposal Inbox.
- [x] Give Control Plane a responsive drawer navigation grouped by responsibility.
- [x] Ensure Control Plane pages render their own page heading.
- [x] Verify keyboard, narrow-screen and active-route behavior in a running browser. (2026-12-16: `tests/playwright/acceptance/responsive-matrix.js` against the current `main` build — Tasks nav link reached after 8 Tabs and activated with Enter at 1440 (active-route navigation to /board); 12 interactive focus stops in 12 Tabs at 390; zero console errors.)
- [x] Add Backlog to desktop navigation and include role-conditional Billing in the Command Palette.
- [x] Localize Billing shell labels and the Audit advanced-filter disclosure.
- [x] Stack workstation registration controls on narrow screens.
- [x] Compact the customer app bar at phone widths and ellipsize long page titles without increasing the fixed header height.
- [x] Wrap administrative, inbox, Project Settings and Roadmap action rows on narrow screens.
- [x] Run the full CI matrix on the initial mobile-navigation and viewport-sizing implementation (Linux, Windows and macOS); all lanes passed at head `1216ddda49cc388bb44695ee4d1df64523230d45`.
- [x] Run the full CI matrix on the final UI code head `01f48c534a350a5dfe2daf17c0cd7003c32d701e`; Linux, Windows and macOS passed, including all Web tests and formatting.
- [x] Add a shell render regression test for the mobile More menu and its Planning/Connections destinations.

### 2. Project settings information architecture
- [x] Separate project selection/listing from the selected project's configuration using a collapsed project list.
- [x] Introduce local navigation for General, Members, Labels, Git, Versioning, Proposal Policies and Runtime/Folder configuration.
- [x] Preserve current authorization and persistence behavior; no business handlers or persistence code were changed.

### 3. Agent configuration information architecture
- [x] Group user-scoped model/template/profile configuration separately from project-scoped configuration.
- [x] Clarify the split: Agents owns model/runtime status and model lifecycle actions; Workstations owns daemon-host configuration, probe, updates and command history. Add a direct Workstations link from Model Runtime.
- [x] Keep TaskKinds behavior unchanged and outside this workstream.

### 4. Workstation and account settings
- [x] Improve the selected workstation summary with online/offline state and last heartbeat; keep host controls and diagnostics in Workstations.
- [x] Separate workstation registration from the device list.
- [x] Move the default chat model out of Account and present the authenticator as Security rather than a Danger Zone action.

### 5. Long operational pages
- [x] Reduce initial filter density in Audit using basic and advanced filters.
- [x] Separate legacy review items from the primary Proposal Inbox workflow.
- [x] Add in-page navigation to Organization Details sections.
- [x] Collapse the Decision creation form to prioritize the existing decision list.
- [x] Add in-page navigation between Roadmap Releases and Milestones.

### 6. Visual and responsive verification
- [x] Verify 1920, 1440, 1280, 1024, 768, 430, 390 and 360 px widths. (2026-12-16: `responsive-matrix.js` — six main customer pages at all eight widths, `scrollWidth == innerWidth` everywhere, zero horizontal overflow; screenshots captured at 1920 and 430, the two widths the committed baseline lacked.)
- [x] Check long labels, dense tables, empty/loading/error states, keyboard focus and horizontal overflow in a running browser. (2026-12-16: German (longest of the five cultures) overflow pass at 430/360 clean; empty/loading/error states verified by `tests/playwright/acceptance/state-matrix.js`; keyboard focus stops covered above.)
- [x] Update the Inbox render test to assert the local action area; the page title is now intentionally owned by MainLayout.
- [x] Enlarge the sub-24px interactive targets on /settings/workstations (eight 22x21 icon buttons and two 15px-high inline links) to WCAG 2.2 target size. (Found 2026-12-16 by the a11y-tree audit; fixed 2026-12-16: numeric-field spin buttons get a 24px box via a page-scoped class that outranks MudBlazor's `min-width/min-height: unset` reset, dense numeric inputs grow to 48px so the arrow column fits, and the shell parent link plus the caption link become inline-flex boxes at least 24px high; the a11y-tree audit now reports `tap-targets<24px: 0` on the page.)

## Acceptance criteria

- No task UI or task execution behavior is changed.
- Every non-task destination is reachable through a visible, role-appropriate navigation path.
- Every page has one clear visible title and a stable content hierarchy.
- Responsive layouts do not hide the only route to a page or action.
- Existing authorization, commands, validation and persistence behavior is preserved.
- Each work package is independently reviewable and CI-clean before merge.
