-- Read-only preflight for the composite tenant-reference constraints added by
-- 20261211100000_AddCompositeTaskAttachmentProjectReferences.
-- Run with a database role allowed to read all tenant rows. The transaction-local
-- setting enables the repository's FORCE RLS tenant_unscoped policies for this
-- diagnostic transaction only; ROLLBACK guarantees no data changes.

BEGIN;
SET LOCAL app.tenant_unscoped = 'true';

SELECT
    attachment."Id" AS "AttachmentId",
    attachment."ProjectId" AS "AttachmentProjectId",
    attachment."TaskId",
    task."ProjectId" AS "TaskProjectId"
FROM "TaskAttachments" AS attachment
LEFT JOIN "Tasks" AS task
    ON task."Id" = attachment."TaskId"
   AND task."ProjectId" = attachment."ProjectId"
WHERE task."Id" IS NULL
ORDER BY attachment."ProjectId", attachment."Id"
LIMIT 200;

SELECT
    payload."Id" AS "PayloadId",
    payload."ProjectId" AS "PayloadProjectId",
    payload."TaskAttachmentId",
    attachment."ProjectId" AS "AttachmentProjectId"
FROM "TaskAttachmentContents" AS payload
LEFT JOIN "TaskAttachments" AS attachment
    ON attachment."Id" = payload."TaskAttachmentId"
   AND attachment."ProjectId" = payload."ProjectId"
WHERE attachment."Id" IS NULL
ORDER BY payload."ProjectId", payload."Id"
LIMIT 200;

SELECT COUNT(*) AS "TaskAttachmentProjectMismatches"
FROM "TaskAttachments" AS attachment
LEFT JOIN "Tasks" AS task
    ON task."Id" = attachment."TaskId"
   AND task."ProjectId" = attachment."ProjectId"
WHERE task."Id" IS NULL;

SELECT COUNT(*) AS "TaskAttachmentContentProjectMismatches"
FROM "TaskAttachmentContents" AS payload
LEFT JOIN "TaskAttachments" AS attachment
    ON attachment."Id" = payload."TaskAttachmentId"
   AND attachment."ProjectId" = payload."ProjectId"
WHERE attachment."Id" IS NULL;

ROLLBACK;
