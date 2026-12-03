# Product functionality audit — implementation journal

## 2026-12-04 — baseline and documentation reconciliation

### Baseline

- Repository: vitalyKl/ProjectBeacon.
- Base branch/commit: main, 7cc2e3d032158930dfbc41a542d537efce4aac53.
- Product version: 0.7.6.0.
- Work branch: audit/product-functionality-ia-2026-12-04.
- Scope: current implemented capabilities, customer and operator UI, task/pipeline, workstation/agent runtime, MCP/CLI, Git/release delivery, SaaS and documentation drift.
- No application behavior, database schema, API contract, authorization policy or runtime code has been changed in this audit/documentation phase.

### Completed

- Added the full current functional inventory and target reorganization plan in product-functionality-audit-and-reorganization-plan-2026-12-04.md.
- Reworked dotnet project docs/features.md into a current behavior index across customer UI, tasks/pipeline, native runtime, project knowledge, delivery, SaaS and operator surfaces.
- Updated README navigation groups and clarified that Command Palette is route navigation rather than full-text project search.
- Updated SECURITY.md to describe NativeAgentRuntime rather than OpenCode as the workstation runtime.
- Replaced stale runtime and WorkstationCommandKind descriptions in dotnet project docs/mcp-host.md with the native runtime and current WorkstationCommandCatalog behavior. Retired legacy external-agent command kinds are documented as disabled.
- Updated the authoritative UI Design Migration Specification with actual desktop/mobile navigation, Control Plane separation and the remaining ChatDock overlap.
- Added a dated reconciliation note to the September UI/UX roadmap, preserving the original review as a historical snapshot.
- Marked the 8 November Import roadmap as a historical snapshot rather than a current backlog.
- Marked the 8 October master-roadmap execution state as historical.
- Updated stored-secret terminology in .env.example and deploy/README.md from OpenCode keys to provider connection API keys.

### Findings that informed the plan

- Chat and ChatDock share ChatPane; Dock still exposes a substantial subset of the full chat workflow.
- Project Settings contains distinct general, Git, Version, Proposal, folder/runtime, Git Sync, Members and Labels contexts.
- Agents combines user-level configuration, contextual/project MCP configuration and runtime operations; Workstations combines device lifecycle, settings, diagnostics, updates and command history.
- Proposal Inbox includes revision-bound proposals and legacy review records. Legacy review paths cannot be removed without explicit migration and history preservation.
- Customer Organization Management was not found as a dedicated Web route; operator services/Control Plane contain organization provisioning and lifecycle operations. Customer-level operations require API/permission verification before UI design.
- MainLayout's current Command Palette filters known navigation commands; it is not full-text search across project data.
- Dashboard, Reports, workstation diagnostics and Control Plane Operations have different responsibilities and should not become one monitoring page.

### Validation status

- Repository tree, current routes/components, selected domain/application contracts, command catalog and relevant documentation were inspected at the base commit.
- The documentation files were written to the audit branch and sequentially re-read during editing.
- CI, build, unit tests, PostgreSQL tests, browser tests and visual regression have **not** been run for this documentation-only branch.
- Browser verification at the agreed desktop/tablet/mobile widths remains open in the 3 December UI implementation journal.
- No screenshots baseline has yet been recorded.

### Next work

1. Complete route/permission inventory for customer roles, project roles, organization roles and operator roles.
2. Decide and record the exact primary-navigation map before touching Razor layouts.
3. Start Phase 1 with non-breaking Project Settings decomposition and Agents/Workstations scope separation. Keep current routes as compatibility entry points.
4. Implement ChatDock simplification only after a parity matrix proves that all full-chat features remain available in /chat.
5. Keep missing Organization Management, search, notifications and Delivery overview as explicit feature gaps; do not simulate missing backend capabilities in UI.
6. Run CI and browser validation on each implementation PR.
