# ProjectBeacon — documentation pack for populating the Web app (English, v2)

Pack date: 8 Nov 2026. Verified against `main` at `5cae45b` (v0.7.5.2, merge of PR #77, 8 Nov 2026 19:35 UTC) by reading `AGENTS.md`, `SECURITY.md`, `README.md`, `docs/*`, `dotnet project docs/task-pipeline-local-agents.md`, the contract-audit status document, `ApiToken.cs`, and the commit history from 7–8 Nov. Build, tests and CI were not run.

This pack replaces the earlier Russian pack. Several statements in that pack were outdated; see "What changed" at the end.

## Contents

| File | Where it goes in the Web app |
|---|---|
| `beacon-en-01-overview.md` | Project description, glossary |
| `beacon-en-02-architecture.md` | Project context (architecture) |
| `beacon-en-03-workflows.md` | Project context (pipeline, commands, chat, attachments) |
| `beacon-en-04-security-and-tenancy.md` | Project context (security) |
| `beacon-en-05-adr-accepted.md` | Decisions with status Accepted (one record per ADR) |
| `beacon-en-06-adr-proposed.md` | Decisions with status Proposed |
| `beacon-en-07-constraints.md` | Constraints (one record per rule) |
| `beacon-en-08-roadmap-and-open-issues.md` | Roadmap and open issues |

## Instructions for the agent

1. First inspect which tools and fields the Web app and MCP actually expose for the project description, Decisions, Constraints, Context and Roadmap. Use the real fields. If field names differ from those used here (Context, Decision, Consequences, Status), map them by meaning and do not invent fields.
2. One ADR = one Decisions record. Every `## ADR-NNN` block in files 05 and 06 has Status, Context, Decision, Consequences and (where relevant) Alternatives. Copy the text as written; do not merge decisions.
3. ADRs in file 06 are Proposed: not accepted and not implemented. Never mark them Accepted.
4. Each rule in file 07 becomes one Constraints record.
5. Add nothing that is not in these files. If information is missing, say so in your final report instead of guessing.
6. Keep every "verify" and "as of <date>" note in the record that contains it.
7. Do not write secrets, tokens, passwords or connection strings into the Web app. None are in these files.
8. Language of the records: English. Keep technical names (`IAgentRuntime`, `RunPipelineSession`, `ExecuteUpdateAsync`, …) verbatim.
9. Source of truth for development rules is `AGENTS.md`, `SECURITY.md` and `docs/` in the repository. If a Web record conflicts with them, fix the record from the repository and report the conflict.
10. Treat a contract or interface described in the docs as a shipped feature only if the ADR status says Accepted and the Consequences say it is implemented. Several foundations (billing, entitlements, registration modes) are contracts only.
11. Finish with a report: what was created, what was skipped and why, which fields were mapped by meaning.

## What changed relative to the first (Russian) pack

Wrong or outdated before, corrected here:

- **Product model.** ProjectBeacon is a hosted multi-tenant SaaS operated by one operator. Customer self-hosting is out of scope; Docker Compose is local-development infrastructure only. Registration is invite-only. The earlier "personal org per self-registered user, user pays" billing proposal is superseded.
- **OpenCode is gone.** `NativeAgentRuntime` is the only supported chat and pipeline runtime; external-agent configuration command kinds are retired. The `opencode | native` switch no longer exists.
- **Planner wake, task workspace, agent profiles** are implemented (PR #75 merged 8 Nov), not proposed.
- **Pipeline** now has server-side preflight, `LastActivityAt`, `FailureReason`, automatic actor-failure handling and queue advancement (PR #78), 75-minute lease and a no-progress timeout.
- **Account access revocation (A0)** and the **append-only audit foundation (A1/A2)** are implemented; `IAdminGate` is database-backed. The operator UI is not.
- **Data protection key** is implemented (v2 AES-GCM, HKDF, `DATA_PROTECTION_KEY`).
- **Role guard** for `beacon_app` is implemented and fail-closed in Production.
- **Task attachments** (PostgreSQL storage) are a new shipped feature.
- **Native harness command policy** (`off`/`ask`/`auto`, worktree isolation, env allowlist) is documented in `SECURITY.md`.
- **Model role binding authorization** was implemented differently from the step 3.5 plan (human: Project Administer; API token: TaskWrite).
- **Step 3.5 progress file is stale** (all commits "not started") although the token schema (`ClientKind`, `DeviceId`, `CommandId`, `RevokedAt`) is in code.
- **Version** is 0.7.5.2; `README.md` still says 0.6.0.
