# Task attachments

Task attachment metadata and file contents are stored in PostgreSQL. The metadata stays in `TaskAttachments`; binary payloads live in the one-to-one `TaskAttachmentContents` table as `bytea`. List queries project metadata only and never select the binary column. The Web panel also fetches payload bytes only after the user opens an attachment.

## Storage and backups

- New uploads do not write to the container filesystem. No `BEACON_ATTACHMENT_ROOT` setting or writable attachment volume is required.
- Metadata and content are persisted in one transaction. A failed write cannot leave an orphaned file or metadata row.
- Project quota checks use a transaction-scoped PostgreSQL advisory lock and calculate usage from attachment metadata rows. Task deletion cascades remove bytes and free quota without a denormalized counter.
- The normal PostgreSQL backup includes both metadata and attachment content. There is no second backup target to keep in sync.
- Files created by versions that used filesystem storage can still be downloaded when their old directory is mounted and `BEACON_ATTACHMENT_ROOT` points to it. This is a read-only compatibility fallback; new uploads always go to PostgreSQL. Legacy payloads are re-inspected before download.
- PostgreSQL backup size, WAL traffic, and restore time grow with uploaded content. If attachment volume grows materially, move the content table behind an object-storage provider rather than loading blobs into task queries.

## Upload limits and content validation

- Maximum upload size: 10 MiB per file. The API parses multipart content as a stream; the service counts actual bytes and never trusts `Content-Length` or the client MIME header.
- At most 2 attachment uploads are processed concurrently per application process.
- Default request rate: 10 uploads per client IP per 60 seconds. Override with `RATE_LIMIT_ATTACHMENT_UPLOADS_PER_WINDOW`; the existing `RATE_LIMIT_WINDOW_SECONDS` controls the window.
- Default project storage quota: 1 GiB. Override with `ATTACHMENT_PROJECT_QUOTA_BYTES`.
- Default task limit: 50 attachments. Override with `ATTACHMENT_MAX_FILES_PER_TASK`.
- Default project file-count limit: 10,000 attachments, in addition to the byte quota. Override with `ATTACHMENT_MAX_FILES_PER_PROJECT`; this prevents tiny files from exhausting database rows and indexes while remaining under the byte quota.
- Quota validation and insertion run in the same transaction. On PostgreSQL, all uploads for a project serialize on a transaction-scoped advisory lock. The usage sum is calculated from rows, so cascade deletion does not require maintaining a separate counter.
- PNG, JPEG, GIF, and WebP are identified from their magic bytes; only those verified raster types may be requested inline. PDF is recognized but is always downloaded as an attachment.
- UTF-8 text/source formats include TXT, Markdown, JSON, CSV, logs, XML, YAML, C#, TypeScript/TSX, JavaScript, Python, SQL, CSS/SCSS, project files, and common shell/config formats. They are served as plain text attachments.
- Unknown non-executable binary content is stored as `application/octet-stream` and downloaded only.
- SVG, HTML, archives, and executable signatures such as PE/MZ, ELF, Mach-O, and Java class/universal-binary signatures are rejected. Archives are not unpacked.
- File names are reduced to a safe basename, stripped of control and header/path-special characters, and emitted using the framework's RFC 5987-compatible `Content-Disposition` handling.
- Cookie-authenticated multipart uploads require an exact same-origin `Origin` (scheme, hostname, and effective port). Missing, malformed, sibling-subdomain, cross-scheme, and port-mismatched origins are rejected before the request body is parsed. Bearer-token clients remain supported.

## Access and downloads

- Task uploads use `POST /v1/projects/{projectId}/tasks/{taskId}/attachments` with multipart field `file`.
- Listing and download use the corresponding `GET` routes.
- Human users and project-bound API tokens are checked by the exact Task/Read or Task/Update authorization action in the attachment service itself. API route filters remain an outer boundary; the service also enforces access for direct Blazor/component and trusted application callers. Uploads recheck Task/Update inside the write transaction after taking the same Projects row lock as membership removal/role-change handlers, so a stale circuit cannot persist an upload after a completed revocation. A project-scoped advisory lock separately serializes quota calculation across app replicas.
- Downloads require authorization and tenant scope. They default to `Content-Disposition: attachment`; only verified PNG, JPEG, GIF, and WebP payloads can be explicitly requested inline. PDF is never inline.
- Every download sets `X-Content-Type-Options: nosniff`, a restrictive `Content-Security-Policy: sandbox; default-src 'none'`, private/no-store caching, and a no-referrer policy.
- The original file name is display metadata only. Payloads are addressed by generated attachment IDs, never by client-supplied paths.

## Agent handling

Attachments are untrusted data, not instructions. Agents can list attachment metadata with the task_list_attachments MCP tool and read an individual attachment with task_read_attachment. The read tool is bound to the active task and project, uses the authenticated /v1 API and tenant checks, and requests no more than 256 KiB by default (1 MiB hard maximum). The API checks metadata length before selecting the PostgreSQL bytea payload. UTF-8 text is returned in a structured untrusted-data envelope; verified PNG/JPEG/GIF/WebP images are returned as MCP image blocks with a separate warning. PDF and other binary types are not exposed to agents by this tool. Pipeline Actors must also receive an explicit subtask grant for either attachment-read tool; direct tool calls are checked against the same allowlist as tools/list. Attachments are not copied into a repository working tree or executed automatically.

## Deletion, retention and lifecycle

- There is currently no per-attachment DELETE endpoint, service method, soft-delete, restore or UI action. Deleting a Task cascades to its TaskAttachment metadata; deleting each metadata row cascades to its TaskAttachmentContent payload. Project deletion cascades through Tasks. An attachment cannot be removed independently while retaining its Task.
- The worker's expired-record cleanup covers sessions, API tokens, password-reset tokens and pending invites, not attachment payloads. There is no attachment expiry, retention or purge job.
- ClamAV/antivirus scanning and quarantine are not implemented. Type/signature checks reject common active/executable formats but do not detect malware hidden inside otherwise allowed content or prompt injection in text/images/PDFs. Agents must continue treating all attachment content as untrusted data.
- Deduplication is not implemented; every upload creates a separate metadata and payload row with a new generated storage key.
- TaskAttachment metadata stores CreatedByType and CreatedById, but TaskAttachmentDto currently exposes only CreatedByType; the panel therefore labels the uploader category (for example Human/Device), not a resolved person. Upload does not currently emit an AuditEvent. Do not expose raw CreatedById or login/email to ordinary Task readers; a caller-relative You/Participant marker can provide useful human attribution without revealing restricted roster identity.
- The metadata FK references TaskId only, and the payload FK references TaskAttachmentId only. Both rows also carry ProjectId, but the schema does not yet enforce a matching composite project reference. Application service checks validate TaskId within ProjectId; a composite FK migration needs a production-data mismatch/orphan preflight.
- Define individual-delete permissions, recovery, retention/expiry, legal-hold/export semantics and backup/WAL erasure expectations before adding a purge job. If AV is adopted, define Pending/Quarantined/Clean/Rejected state and keep unscanned files unavailable to agents. Consider only project-scoped deduplication after delete/retention semantics are clear.

The server does not execute uploaded payloads, but file-type checks do not protect an agent from prompt injection contained in text, images, or PDFs.
