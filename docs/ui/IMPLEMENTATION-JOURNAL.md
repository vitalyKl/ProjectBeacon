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
- Separated the project list from the selected project's settings and added anchor navigation for settings sections.
- Grouped Agent settings by user scope and project scope while leaving TaskKinds untouched.
- Separated the Workstations device-registration form from the device list.
- Split the default chat-model preference from password/account settings and moved authenticator setup out of Danger Zone.
- Collapsed advanced Audit filters and legacy Proposal Inbox review items.
- Added section navigation to Organization Details.

### Next
- Validate the shell at desktop, tablet and mobile breakpoints in a running browser.
- Validate all changed screens at desktop, tablet and mobile breakpoints in a running browser.
- Clarify the relationship between Agent runtime diagnostics and Workstations.
- Finish the selected-workstation summary and any remaining navigation/accessibility refinements.

### Blockers
- Browser-level visual regression has not yet been run in this environment.
- CI is running for the current PR head; its final result has not yet been confirmed.
