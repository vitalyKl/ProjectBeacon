# UI composition refactor

## Scope and guardrails

This workstream audits and improves ProjectBeacon's application shell and non-task UI composition. Task screens, task detail components, task dialogs, task cards, task workflow logic, actor/planner behavior and task-related business logic are explicitly out of scope.

The work is split into reviewable increments. Each increment should avoid unrelated backend, SaaS, release-management and task changes.

## Work packages

### 1. Application shell and navigation
- [x] Make the main navigation expose Roadmap, Decisions, Reports and provider Connections without requiring the command palette.
- [x] Add the missing Billing page title to the main shell route map.
- [x] Remove the duplicate in-content title on Proposal Inbox.
- [x] Give Control Plane a responsive drawer navigation grouped by responsibility.
- [x] Ensure Control Plane pages render their own page heading.
- [ ] Verify keyboard, narrow-screen and active-route behavior in a running browser.

### 2. Project settings information architecture
- [ ] Separate project selection/listing from the selected project's configuration.
- [ ] Introduce local navigation for General, Members, Labels, Git, Versioning, Proposal Policies and Runtime/Folder configuration.
- [ ] Preserve current authorization and persistence behavior; do not rewrite business logic.

### 3. Agent configuration information architecture
- [ ] Separate user-scoped model/template/profile configuration from project-scoped configuration.
- [ ] Clarify the relationship between runtime diagnostics and workstation management.
- [ ] Keep TaskKinds behavior unchanged and outside this workstream.

### 4. Workstation and account settings
- [ ] Improve the selected workstation summary and separate device registration from workstation configuration.
- [ ] Re-group general preferences, AI defaults, account, security and organization export.

### 5. Long operational pages
- [ ] Reduce initial filter density in Audit using basic and advanced filters.
- [ ] Separate legacy review items from the primary Proposal Inbox workflow.
- [ ] Reorganize Organization Details into an overview and focused sections.

### 6. Visual and responsive verification
- [ ] Verify 1920, 1440, 1280, 1024, 768, 430, 390 and 360 px widths.
- [ ] Check long labels, dense tables, empty/loading/error states, keyboard focus and horizontal overflow.
- [ ] Add/adjust regression coverage for every structural change where practical.

## Acceptance criteria

- No task UI or task execution behavior is changed.
- Every non-task destination is reachable through a visible, role-appropriate navigation path.
- Every page has one clear visible title and a stable content hierarchy.
- Responsive layouts do not hide the only route to a page or action.
- Existing authorization, commands, validation and persistence behavior is preserved.
- Each work package is independently reviewable and CI-clean before merge.
