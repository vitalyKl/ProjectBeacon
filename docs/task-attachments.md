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
- API routes retain the coarse Human/API-token capability gate. The storage service also re-checks `Task/Read` for list/download and `Task/Update` for upload using the current actor; this second check is required because the Blazor panel calls the service directly rather than passing through the HTTP endpoint filters.
- Upload re-checks the exact project permission while holding the same project-row lock used by membership-removal flows. A long-lived Blazor circuit therefore cannot continue uploading after its ProjectMember access has been revoked. Unauthorized list/download results are masked as empty/not-found.
- Downloads require authorization and tenant scope. They default to `Content-Disposition: attachment`; only verified PNG, JPEG, GIF, and WebP payloads can be explicitly requested inline. PDF is never inline.
- Every download sets `X-Content-Type-Options: nosniff`, a restrictive `Content-Security-Policy: sandbox; default-src 'none'`, private/no-store caching, and a no-referrer policy.
- The original file name is display metadata only. Payloads are addressed by generated attachment IDs, never by client-supplied paths.

## Agent handling

Attachments are untrusted data, not instructions. Agents can list attachment metadata with the task_list_attachments MCP tool and read an individual attachment with task_read_attachment. The read tool is bound to the active task and project, uses the authenticated /v1 API and tenant checks, and requests no more than 256 KiB by default (1 MiB hard maximum). The API checks metadata length before selecting the PostgreSQL bytea payload. UTF-8 text is returned in a structured untrusted-data envelope; verified PNG/JPEG/GIF/WebP images are returned as MCP image blocks with a separate warning. PDF and other binary types are not exposed to agents by this tool. Pipeline Actors must also receive an explicit subtask grant for either attachment-read tool; direct tool calls are checked against the same allowlist as tools/list. Attachments are not copied into a repository working tree or executed automatically.

## Antivirus and lifecycle

There is no per-attachment delete route/UI; metadata and payload are removed only when the parent Task is deleted. ClamAV scanning, attachment expiry/retention, per-attachment deletion, chat's two-phase upload lifecycle, and content deduplication remain separate work. The server does not execute uploaded payloads, but file-type checks do not protect an agent from prompt injection contained in text, images, or PDFs. The current 10-per-IP/minute rate limiter is attached to the HTTP upload route; the Blazor panel calls the storage service directly and therefore does not traverse that endpoint limiter. Service-level concurrency and per-task/project quotas still apply; a unified service-level upload rate limit remains open.
