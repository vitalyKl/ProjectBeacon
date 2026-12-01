# ProjectBeacon — ADRs: proposed decisions

Every record here is **Proposed**: not accepted and not implemented unless a note says otherwise. Basis: architecture and plan documents of 4–8 Nov 2026 checked against `main` on 8 Nov. Numbers, limits and names are starting values, not measurements.

---

## ADR-020. Route policy as data

**Status:** Proposed.
**Context:** Route gates, API-token capabilities and the authorization matrix document are three sources reconciled by hand; the matrix still has many `REVIEW REQUIRED` rows.
**Decision:** A `RoutePolicy` table in code (route → actor kind, capability, scope); the matrix document is generated from it and a test compares real endpoint metadata with the table.
**Consequences:** Admin-only routes become one row of data; future operator endpoints must be added there.

## ADR-021. Typed wire contracts and command payloads

**Status:** Proposed (priority P0 in the 7 Nov contract walk-through).
**Context:** Client and server exchange anonymous objects and string paths; command payloads are parsed by string keys in ~27 files; the command-token scope is parsed twice (token issuance and token authentication).
**Decision:** A shared `ProjectBeacon.Contracts` project with request/response DTOs and an `ApiRoutes` constant set; one record per command kind and a single `CommandPayloads.Parse/Serialize`; a command descriptor (delivery, project requirement, lane, payload and result types); one `CommandTokenScope.From(command)` used by both token paths; snapshot tests of serialized DTOs.
**Consequences:** Renaming a field breaks compilation instead of sending silent nulls. Also lays the base for a typed MCP client and a future local API.

## ADR-022. Operator console modules (UI)

**Status:** Proposed; the gate, revocation and audit foundation exist (ADR-016…018), the console itself does not.
**Context:** The operator needs user, organization, token, device, audit and system views, plus alpha onboarding.
**Decision:** A `/admin` section in the same Web host, handlers in `Application/Admin`, no REST `/v1/admin/*` in the first version. Every handler takes an `AdminActor` from `IAdminGate`. Cross-tenant reads go only through one reviewed `IAdminDbFactory` and its `IgnoreQueryFilters` uses are allowlisted. Mutations require elevation (password or TOTP within 10 minutes) and an audit event. The console shows metadata only: no impersonation, no passwords or tokens, no project content, and it cannot enqueue device commands. First acceptance milestone: an operator can create an organization, invite its owner, grant alpha access, inspect metadata and support the customer without editing the database.
**Consequences:** Extends the allowed uses of unscoped access (must be recorded in `SECURITY.md`); protection is application-level, not RLS.

## ADR-023. Error events and service heartbeats

**Status:** Proposed.
**Context:** Process logs exist only in stdout; the operator has no in-product error view.
**Decision:** A logger provider stores only `Warning+` events (excluding EF categories to avoid recursion), deduplicated by fingerprint, into `ErrorEvents` through a bounded channel with a loss counter and a per-minute new-fingerprint cap; `ServiceHeartbeats` for Web and Worker. A shared `LogRedactor` masks `bcn_/bcd_/bci_/bcr_` tokens, `Authorization` values, connection strings and emails. Lookup by `traceId`.
**Consequences:** Useful when the database is alive; not a replacement for full logs.

## ADR-024. Operator access to container logs through a restricted boundary

**Status:** Proposed; variant not chosen.
**Context:** Logs are in stdout of Kubernetes pods; the Web pod must not gain Kubernetes API rights, and `docker.sock` must never be mounted.
**Decision (recommended):** Structured events in the database always, plus either an external log stack (Loki/Grafana) or a separate ops agent with its own ServiceAccount limited to `get/list pods/log` in one namespace, no database or secrets access, and a NetworkPolicy allowing only the Web pods. Every log request is an audit event with bounded period (≤6 h), size and time; secrets are redacted before output.

## ADR-025. Commercial conversion: persistence, enforcement and provider adapter

**Status:** Proposed; contracts only (ADR-019).
**Decision:** Persist `OrganizationEntitlements`, `Plan`, `Subscription` (one effective per organization), append-only `BillingEvent`, `Invoice` and `PaymentMethodReference` (masked metadata only), all with `OrgId`, RLS, grants and PostgreSQL tests. Enforce entitlements first in warn-only mode, then block. Choose a provider only after product, commercial and legal decisions; the adapter adds a signed anonymous webhook (idempotent, size-limited, rate-limited) and reconciliation. Owner billing page and the one-action Alpha → Production conversion.
**Open owner decisions:** provider and legal entity, plans and limits, unpaid-access policy, retention periods.

## ADR-026. TOTP recovery codes and identity-verified reset

**Status:** Proposed.
**Context:** An operator-reset second factor is the easiest account-takeover path, especially for solo customers who have no second administrator.
**Decision:** One-time recovery codes shown once and stored hashed; a defined identity-verification procedure for lost codes (email confirmation, delay and notification); never reset TOTP without it.

## ADR-027. Guarded transition helper and typed activity JSON

**Status:** Proposed (P2).
**Context:** The compare-and-swap pattern is re-implemented in every handler; `ActivityJson` has no typed shape.
**Decision:** A `GuardedTransition.TryAsync` helper returning `Applied | AlreadyInTarget | Lost`; a versioned `ActivityV1` record with a single serializer; a single client `ClientOptions` source of configuration.
