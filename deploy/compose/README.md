# Closed-alpha deploy: single Ubuntu VPS (Docker Compose)

Brings up **Customer Web and Control Plane as independent containers**, plus Worker, OpsAgent, DockerLogProxy, PostgreSQL and Caddy on one VPS.
No Kubernetes, no auto-deploy: every deployment is a manual run of `upgrade.sh` with an explicit
image reference. The local development stack (repo-root `docker-compose.yml`)
and the Kubernetes manifests (`deploy/k8s/`) are untouched and stay independent.

This guide is the single place with exact commands. It was written against the
current checkout; anything not executed is marked **(not verified)**.

## Topology

```
internet ── 22 / 80 / 443 ──► Caddy (TLS, Let's Encrypt)
                                   │  (only 80/443 published)
              beacon-alpha-internal (172.29.0.0/16)
                 ├─ web      :8080   (customer host only)
                 ├─ control-plane :8080 (operator host only; independent lifecycle)
                 ├─ worker          (read-only, caps dropped)
                 ├─ ops-agent :8080 (no host port, Docker socket or host mount)
                 ├─ postgres :5432  (internal only, no published ports)
                 └─ caddy
migrate — one-shot container of the same image (profile "migrate")

              beacon-alpha-ops-internal (172.30.0.0/16, internal: true)
                 ├─ ops-agent       (also attached to beacon-alpha-internal)
                 └─ docker-log-proxy :8081 (only service with Docker socket; no host port)
```

Note: the compose network is declared as `beacon-alpha-internal`, but Docker
names it `beacon-alpha_beacon-alpha-internal` (the project name is prefixed
even with an explicit `name:`). Use that name in `docker network inspect`
and `docker inspect` `.Networks` keys.

- **postgres** is reachable only from the internal network. Nothing publishes
  5432 to the host or the internet.
- **Caddy** terminates TLS and routes `BEACON_DOMAIN` to `web:8080` and
  `CONTROL_HOST` to `control-plane:8080`. Each upstream has an independent
  health check; Blazor Server WebSockets pass through without a stream timeout.
- **web** and **control-plane** run the same immutable image as separate
  processes/containers. Web accepts only `BEACON_DOMAIN`; Control Plane accepts
  only `CONTROL_HOST`. A restart or failed rollout of one does not restart the
  other. Shared dependencies (Postgres, Data Protection key ring and OpsAgent)
  remain common.
- **control-plane** serves only operator pages/API routes and has its own health
  and restart policy. It never runs schema migrations.
- **web** runs with `BEACON_MIGRATE_ON_START=false` and the fail-closed role
  guard (Production refuses to start when the app role bypasses RLS or cannot
  be verified).
- **worker** expires sessions/API tokens/reset tokens/invites every 30
  minutes and recovers stale workstation commands. It shares the image with
  web (`/app/worker/ProjectBeacon.Worker.dll`).
- PostgreSQL uses two independent credentials: `POSTGRES_PASSWORD` for the
  migration/superuser role (`beacon`) and `POSTGRES_APP_PASSWORD` for the
  RLS-bound runtime role (`beacon_runtime`). Generate them independently.
- Web, Control Plane and Worker receive only `ConnectionStrings__Default` for `beacon_runtime`.
  The one-shot migrator creates this dedicated role before the serving image
  is swapped. It deliberately leaves legacy `beacon_app` and its password
  untouched during rollout, so an old image can still recover on rollback.
  Compose clears migration credentials from all long-lived containers; only the
  short-lived `migrate` container receives both role connection strings.


## Independent application rollout

The `web` and `control-plane` containers use the same immutable image but
have separate processes, host modes, health checks and restart lifecycles.
Caddy routes the customer hostname only to Web and `CONTROL_HOST` only to
Control Plane. `BEACON_HOST_MODE` is enforced inside the application as a
second boundary, so an incorrectly routed host is rejected by the upstream.

`upgrade.sh` applies the migration first, then rolls out Control Plane and
waits for its health check while customer Web stays online. It next rolls out
customer Web while Control Plane stays online, and verifies both hosts before
recording the new last-known-good image. Rollback uses the same sequential
order. Shared Postgres or a shared database outage remains a dependency common
to both applications; this separation isolates process restarts and
application-level failures, not shared infrastructure failures.

## Prerequisites on the VPS

- Ubuntu 22.04/24.04, Docker Engine + Docker Compose v2.
- `curl`, `rclone` (only if off-host backups are used).
- Firewall (both the VPS provider panel and `ufw`): allow **22** (ideally from
  your IP only), **80**, **443**; deny everything else inbound. 5432 must not
  be reachable from outside the docker network.

## Initial install

1. Copy `deploy/compose/` to the VPS (e.g. `/opt/beacon/deploy/compose`). No
   build happens on the VPS — images come from GHCR.

2. Create the env file and generate secrets (never print or commit them):

   ```bash
   cd /opt/beacon/deploy/compose
   cp .env.example .env
   chmod 600 .env
   # generate values, e.g.:  openssl rand -base64 48
   # Generate POSTGRES_PASSWORD and POSTGRES_APP_PASSWORD independently:
   #   POSTGRES_PASSWORD="$(openssl rand -base64 48)"
   #   POSTGRES_APP_PASSWORD="$(openssl rand -base64 48)"
   # They must differ. On an existing VPS, keep the already-initialized
   # POSTGRES_PASSWORD unchanged: changing the environment variable does not
   # rotate the password stored in the existing Postgres volume. Generate a
   # new independent POSTGRES_APP_PASSWORD for beacon_runtime; the migrate
   # step creates that role and preserves legacy beacon_app for rollback.
   # Also generate JWT__Secret, DATA_PROTECTION_KEY, BOOTSTRAP_ADMIN_TOKEN,
   # ADMIN_RECOVERY_TOKEN and BEACON_WORKER_TOKEN.
   ```

   Keep `DATA_PROTECTION_WRITE_V2=true` (fresh install). Set
   `BEACON_DOMAIN` (your existing customer hostname), `CONTROL_HOST`
   (default `control.projectbeacon.tech`) and `ACME_EMAIL`. Both hostnames
   must resolve to this VPS. Caddy automatically obtains and renews a separate
   Let's Encrypt certificate for each hostname using HTTP-01; no second domain
   registration or manually managed certificate is required. For invite emails
   set `MAIL__Host` / `MAIL__From`.

   Keep `.env` on Unix line endings (LF). A CRLF file puts a hidden carriage
   return into `BEACON_WEB_IMAGE`, and `docker compose run` then rejects it
   as an invalid image reference.

3. DNS: point both hostnames to the VPS IP. For example, create an **A record**
   for `BEACON_DOMAIN` and an **A record** for `CONTROL_HOST` (or a CNAME for
   `CONTROL_HOST` to `BEACON_DOMAIN`). Verify both resolve to the VPS:

   ```bash
   dig +short "$BEACON_DOMAIN"
   dig +short "$CONTROL_HOST"
   ```

   Open ports 80/443 before Caddy starts: Caddy automatically obtains and renews
   certificates covering both site names. The existing
   registered domain remains the same; only a DNS record for the subdomain is added.
   If `CONTROL_HOST` is a CNAME, point it to `BEACON_DOMAIN`; otherwise use the
   same VPS IPv4/IPv6 address in both A/AAAA records.

4. Get an image reference. Images are published only by the release workflow
   on `v*` tags (`.github/workflows/release.yml`: tests → image → scan →
   deploy). Take the **digest** from the release's `scan` job output, or:

   ```bash
   docker buildx imagetools inspect ghcr.io/vitalykl/projectbeacon-web:vX.Y.Z
   # use the "Digest:" line as BEACON_WEB_IMAGE=repo@sha256:<digest>
   ```

   Registry login (a PAT with `read:packages`): `docker login ghcr.io`.

5. Start Postgres and run the one-shot migration:

   ```bash
   docker compose up -d postgres
   docker compose --profile migrate run --rm migrate
   ```

   A non-zero exit means fail-closed (role guard or migration error) — read
   the log and fix; do not start web over a failed migrate. Expected log
   lines: migrations applied, `Data key migration: migrated=0 remainingV1=0
   failed=0` on a fresh database.

6. Provision the framework-scripts mount, then start the services:

   The compose stack bind-mounts `./fix/_framework` into web and control-plane
   (the 2026-12-18 incident hotfix: the v0.8.0.1 image publish omitted
   `wwwroot/_framework`, so the scripts are mounted until the image itself is
   fixed). Docker auto-creates a missing mount source as an EMPTY directory,
   which passes `/health` while serving blank pages and deadlocks
   `upgrade.sh` rollback — so the scripts must exist before the first start.
   Copy the twelve `_framework` files (`blazor.web.js`/`blazor.server.js` and
   their `.br`/`.gz`/`.map` variants) from a known-good server or from a
   `dotnet publish -c Release` output (`wwwroot/_framework`) of the matching
   runtime line. `upgrade.sh` refuses to run without them.

   ```bash
   mkdir -p fix/_framework
   # copy the twelve files into fix/_framework/ ...
   docker compose up -d web worker docker-log-proxy ops-agent caddy
   ```

7. Verify:

   ```bash
   curl -fsS "https://${BEACON_DOMAIN}/health"          # {"status":"healthy"}
   curl -fsS "https://${BEACON_DOMAIN}/v1/version"      # {"version":"X.Y.Z","gitSha":"..."}
   curl -sS -o /dev/null -w '%{http_code}\n' "https://${BEACON_DOMAIN}/_framework/blazor.web.js"   # 200 — blank-page gate
   curl -sSI "https://${CONTROL_HOST}/control/login"     # TLS + Control Plane route
   curl -sSI "https://${BEACON_DOMAIN}/control/login"    # 404 on customer host
   ```

   Then in a browser open `https://<CONTROL_HOST>/control/bootstrap` (enter
   `BOOTSTRAP_ADMIN_TOKEN`; the generated admin password is shown **once**),
   log in to the operator console at `https://<CONTROL_HOST>/control/login`. Configure
   `ADMIN_RECOVERY_TOKEN` as a different high-entropy secret before relying on
   `/control/recover`; recovery is fail-closed when it is missing and does not accept
   `BOOTSTRAP_ADMIN_TOKEN`.
   Then verify that `https://<BEACON_DOMAIN>/control/login` returns 404. Customer
   users continue to sign in at `https://<BEACON_DOMAIN>/login`. With
   `AUTH_LOCAL_INVITE_ONLY=true` (set in `.env.example`) registration requires
    an invite.

8. Record the deployed digest (first successful state) so upgrades can roll
   back:

   ```bash
   mkdir -p .state && echo "$BEACON_WEB_IMAGE" > .state/last-known-good.txt
   chmod 600 .state/last-known-good.txt
   ```

   (Subsequent `upgrade.sh` runs do this automatically.)

9. Backups: add the daily cron entry from `backup.sh` header.

## Updating (deploy a release tag or digest)

```bash
cd /opt/beacon/deploy/compose
./upgrade.sh ghcr.io/vitalykl/projectbeacon-web:v1.2.3
# or pin exactly what the release scan verified:
./upgrade.sh ghcr.io/vitalykl/projectbeacon-web@sha256:<digest>
```

The script: resolves the reference to a digest (a reference that already
exists as a local image is deployed as-is, no registry pull) → updates
`.env` → `docker compose pull` (registry refs only) → runs the **migrate
one-shot** (gate, `--no-deps`: a missing database fails it; bounded to
300s, so a corrupt image whose migrate never exits also fails and rolls
back) → swaps web, worker, OpsAgent and DockerLogProxy → waits for `/health`
AND `/_framework/blazor.web.js` to return 200 on both hosts (120s each) →
verifies each background service's live PID 1 assembly matches its own and
its restart counter stays stable → checks the deployed image's static web
assets manifest carries `_framework` entries (the image-side counterpart of
the asset gate while `./fix/_framework` is mounted) → prints `/v1/version` →
records the deployed reference in `.state/last-known-good.txt`. When the
script runs from a separate admin container instead of the VPS itself, set
`BEACON_HEALTH_HOST` (e.g. `host.docker.internal`).

On **any** failure it restores the previous digest from the state file,
restarts web+worker, and waits for health again. Pass `--no-rollback` to keep
the failed state in place for forensics. Note: while the `./fix/_framework`
mount exists, a rollback to an image with a different .NET major/minor serves
the mounted scripts (versioned to the image they were extracted from) to the
fallback image — keep a matching script set per runtime line, or remove the
mount once images ship their own framework assets. `release.yml` invokes this
same script over SSH from the release workflow's deploy job; this script
remains the only deploy path.

### Ring check after deploy (mandatory)

The web container is read-only and its only persistent authentication state is
the key ring in Postgres, so right after every deploy on the VPS verify that
the new container reads the existing ring and still accepts a live session:

1. Log in at `https://<BEACON_DOMAIN>/login` in a browser.
2. Devtools → Application → Cookies: copy the value of the `BeaconAuth` cookie.
3. Restart web:

   ```bash
   docker compose restart web
   ```

4. Call the API with that same cookie:

   ```bash
   curl -fsS -H "Cookie: BeaconAuth=<copied value>" https://<BEACON_DOMAIN>/v1/auth/me
   ```

   `200` with the user's JSON means the ring survived the deploy. A `401`
   means the container read a different database or a different
   `DATA_PROTECTION_KEY` — treat it as a deploy failure and stop before anyone
   logs in again (a freshly seeded ring has just invalidated every session
   once).

### Rollback without upgrade.sh

```bash
sed -i "s|^BEACON_WEB_IMAGE=.*|BEACON_WEB_IMAGE=<old-digest>|" .env
docker compose up -d web worker docker-log-proxy ops-agent
curl -fsS https://beacon.example.com/health
```

### Schema changes

Migrations are applied **forward-only** by the one-shot migrate (same contract
as the k8s migrate Job). Breaking schema changes must follow expand/contract
across two releases (see `deploy/README.md`). For an emergency schema
rollback, generate the down SQL from the source checkout and apply it as the
superuser:

```bash
dotnet ef migrations script --idempotent --from <older-migration> --to <newer-migration> \
  --project ProjectBeacon.Infrastructure --startup-project ProjectBeacon.Infrastructure
```

(never verified against the VPS database; test the script on a copy first).

## Backup and restore

- `./backup.sh` — `pg_dump` (plain) → gzip → `$BACKUP_DIR` (default
  `/var/backups/beacon`), verifies the archive, keeps 14 newest local copies,
  and optionally copies to an off-host rclone remote (`RCLONE_REMOTE=
  s3:bucket/path` in `.env`; rclone config lives outside this file).
- Restore (downtime required):

  ```bash
  ./restore.sh /var/backups/beacon/beacon-20261017-031500.sql.gz
  # or: ./restore.sh   (newest backup)
  ```

  The script stops web+worker, drops and recreates the `beacon` database,
  streams the dump in as `beacon`, runs the migrate one-shot to align the
  schema with the current image (the dump contains `__EFMigrationsHistory`,
  so only pending migrations apply), then starts the stack and gates on
  `/health`. Verify a known row afterwards (e.g. the admin user in `/Users`
  admin screen). The dump includes the sealed key ring
  (`DataProtectionKeys`), so a restore also restores sessions.

## Data Protection key ring

The ASP.NET Data Protection key ring that protects both the customer
`BeaconAuth` and operator `BeaconControlAuth` cookies lives in the shared Postgres database (`DataProtectionKeys` table), not in a
container file system — the containers are read-only, so a file-based ring
would not survive a re-deploy. Each row is sealed with key material derived
from `DATA_PROTECTION_KEY` (AES-GCM); rows sealed before a key change stay
readable via `DATA_PROTECTION_LEGACY_KEY`. On start, `web` seeds the ring if
it is empty and refuses to serve when the ring is unreadable with the
configured key material (fail-closed).

- **Shared key.** `web` and `worker` both receive `DATA_PROTECTION_KEY` from
  the same `.env` and share the same database; every host that reads the ring
  must use the same value. A divergent key makes the ring unreadable and web
  refuses to start.
- **Rotating `DATA_PROTECTION_KEY`.** Replacing the value without also
  providing the old key as `DATA_PROTECTION_LEGACY_KEY` orphans the sealed
  ring: web fails closed, and a start on a fresh (empty) ring issues new keys
  that invalidate every session — a one-time logout of everyone. To rotate
  without a logout, set `DATA_PROTECTION_KEY=<new>` and
  `DATA_PROTECTION_LEGACY_KEY=<old>` in `.env` and restart; keep the legacy
  key for as long as the pre-rotation ring keys must stay readable.
- **Database loss = ring loss.** The ring has no copy outside Postgres.
  `backup.sh` includes it, so `restore.sh` restores sessions with the data; a
  fresh database without ring rows gets a freshly seeded ring and logs
  everyone out once.
- **Recovery: reset a wedged ring.** If web fails closed because the ring is
  unreadable with the configured key material (wrong `DATA_PROTECTION_KEY`,
  tampered rows) and neither the old key nor the old rows can be restored,
  reset the ring:

  ```bash
  docker compose stop web
  docker compose exec postgres psql -U beacon -d beacon -c 'TRUNCATE "DataProtectionKeys"'
  docker compose up -d web
  ```

  On start web seeds a fresh ring: every session is invalidated once. The
  effect is the same as the database-loss case above — no application data is
  touched, only the sealed authentication state is reset.

## Diagnostics

| Symptom | Check |
|---|---|
| `/health` 503 | DB unreachable from web: `docker compose logs postgres`, `docker compose exec postgres pg_isready -U beacon -d beacon` |
| Pages render blank white and `/_framework/blazor.web.js` 404s | The `./fix/_framework` mount is missing/empty, or the image publish omitted the framework scripts: `ls -la fix/_framework`, then `docker exec beacon-alpha-web sh -c 'grep -c _framework /app/ProjectBeacon.Web.staticwebassets.endpoints.json'` (0 = the image publish is broken; non-zero but still 404 = the mount is the problem) |
| web container crash-loops with role-guard message | `ConnectionStrings__Default` points at a privileged role or the DB is down — fix the connection, never disable the guard |
| Caddy 502/503 | Upstream health (`health_uri /health`) failed: Caddy answers 503 "no upstreams available" once it marks web down. Check web container state and `docker compose logs web` |
| Log: "Failed to determine the https port for redirect" | Expected: web binds `http://8080` only, so the app-level redirect cannot build a URL; Caddy does the HTTP→HTTPS 308 instead. No action needed |
| No certificate / site down on 443 | DNS not propagated, or 80/443 not open (ACME HTTP-01): `docker compose logs caddy` |
| Secure cookies / HTTPS redirect missing | `FORWARDEDHEADERS__KNOWNIPNETWORKS__0` must equal the docker subnet (172.29.0.0/16); check `docker inspect --format '{{range $n, $i := .Networks}}{{$n}}: {{$i.IPAddress}}{{end}}' beacon-alpha-caddy` (prints `beacon-alpha_beacon-alpha-internal: 172.29.0.x`) |
| Rate limits hit by everyone at once | Check FORWARDEDHEADERS__KNOWNIPNETWORKS__0 first: anonymous requests use trusted client-IP buckets; authenticated auth and upload requests also have independent per-user buckets, but an incorrect trust list collapses the IP bucket to Caddy's address |
| Invite emails not sent | `MAIL__Host`/`MAIL__From` unset or SMTP auth failing: `docker compose logs web` |
| Container logs unavailable | `docker compose logs ops-agent docker-log-proxy`; verify both services are up and the Docker socket bind mount exists |
| Worker not cleaning expired records | `docker compose logs worker` — role guard or connection failure; the first tick is up to 30 min after start |

`docker compose ps` — container states; `docker compose logs -f web worker caddy`
— logs. `/v1/version` reports the running image's version and `gitSha`.

## Security notes

- Secrets live only in `deploy/compose/.env` (chmod 600, git-ignored) and in
  Postgres. Nothing secret is in this directory's committed files.
- The app connects as `beacon_runtime` (`NOSUPERUSER NOBYPASSRLS`) with FORCE RLS
  policies; migrations run as `beacon` (superuser) only during the one-shot
  migrate. Production hosts refuse to start otherwise (fail-closed).
- Containers run read-only, `cap_drop: ALL`, `no-new-privileges`, with `/tmp`
  as the only writable container filesystem. web/worker/migrate/OpsAgent run as the
  non-root `app` image user. DockerLogProxy is the only service with the Docker Engine
  socket bind-mounted read-only; it runs root because the host socket is root-owned,
  has no published port, and is attached only to the internal ops network. The socket
  is a privileged resource: keep the proxy image pinned, its signed endpoint allowlist
  narrow, and its network limited to OpsAgent. Caddy runs as root with only
  `cap_add: NET_BIND_SERVICE` (required to bind 80/443 — everything else stays dropped).
- The initial-admin bootstrap endpoint is exposed only on `CONTROL_HOST` and
  works only until the first admin exists (then 409). `BOOTSTRAP_ADMIN_TOKEN` and
  `ADMIN_RECOVERY_TOKEN` are independent secrets: bootstrap cannot authorize recovery,
  and recovery remains unavailable when its own secret is unset. Generate and rotate
  both separately. They stay in `.env`; keep `.env` out of backups unless encrypted.
- Do not point `BEACON_TEST_DATABASE_URL` or any tooling at this database.

## Local verification (performed, on Docker Desktop)

The full stack was exercised end-to-end locally with a test Caddy override
(internal TLS for `beacon.test` instead of public ACME):

- fresh database: migrate one-shot OK (28 migrations, roles `beacon`
  superuser / `beacon_runtime` NOSUPERUSER NOBYPASSRLS, FORCE RLS on); web+worker
  + Caddy up; `https /health` 200; `/v1/version` correct.
- auth: bootstrap (200 once, 409 afterwards) → cookie-login 302 + Secure
  `BeaconAuth` cookie → `/v1/auth/me` and `/dashboard` 200; wrong password
  redirects without a cookie; rate limit returns 429 after 5 auth requests
  per 60s per client.
- forwarded headers: from the internal subnet (172.29.0.0/16) X-Forwarded-For
  is honored (IP rate-limit buckets partition by it); client-side XFF spoofing
  through Caddy does NOT partition; Caddy itself issues the HTTP→HTTPS 308.
  Authenticated auth/read and attachment-upload requests also get an independent
  per-user bucket; anonymous auth requests remain protected by the IP bucket.
- role guard: web pointed at the superuser role exits non-zero (fail-closed)
  with a precise diagnostic.
- postgres down: Caddy answers 503 ("no upstreams available"), web stays up
  without crash-looping; healthy again after postgres restart.
- `backup.sh`: archive written and gzip-verified; `restore.sh`: DB
  drop/recreate + dump + migrate + health gate; admin login still works
  after restore.
- `upgrade.sh`: success path (v1→v2, state file recorded, version printed);
  DB-down failure (migrate gate fails, rollback restores health); broken
  image (migrate OK, web dead → 120s health-gate timeout → auto-rollback);
  hung migrate (300s bounded gate → rollback, orphaned one-shot container
  removed).

## What is NOT verified in this environment

- No real Contabo VPS run: DNS, public Let's Encrypt issuance (the local
  test used `tls internal`), provider firewall, restricted OpsAgent/DockerLogProxy
  service startup against the host Docker socket, and rclone off-host copy were not executed.
- UI flows were verified with HTTP requests (curl), not in a browser.
- The 30-minute worker cleanup tick was not observed live (service start and
  role-guard pass were verified; the first tick is deferred).
- Schema rollback via `migrations script` is documented only; test it on a
  database copy before relying on it.
- The key-ring behaviors (shared key across hosts, rotation, restore) were
  verified by the API/Web test suites, not on this compose stack.
- The mandatory **ring check after deploy** (restart web → the same
  `BeaconAuth` cookie is still accepted by `/v1/auth/me`) has not yet been
  performed on the VPS; run it right after the first deploy there.

## Restricted container logs

Set `OPS_AGENT_SHARED_SECRET` in `.env` to a freshly generated 32-byte hexadecimal secret:

```sh
openssl rand -hex 32
```

The Control Plane Web host signs requests to the private `ops-agent`. The agent signs a second request to `docker-log-proxy` on the separate `beacon-alpha-ops-internal` network. Only `docker-log-proxy` mounts `/var/run/docker.sock`; it exposes a single HMAC-authenticated GET endpoint and returns normalized log frames for the allowlisted Compose services `web`, `control-plane`, `worker` and `migrate` in project `beacon-alpha`. The proxy has no published port. OpsAgent has no Docker socket or host filesystem mount. Worker and migration containers receive an empty `OPS_AGENT_SHARED_SECRET`.

Container log access is available in Control Plane **Operations** only to operators with both `OperationsRead` and `ContainerLogsRead`. Successful reads append `platform.container_logs.read` to the platform audit journal before the response is returned. PostgreSQL, Caddy and arbitrary container logs are not exposed. Log lines may contain customer data or secrets; use the viewer only for incident response.

The Compose file assumes Docker's default socket path `/var/run/docker.sock` and Compose project name `beacon-alpha`. If the socket location changes, update both the `DOCKER_SOCKET_PATH` value and the Docker socket bind-mount source in Compose. If the Compose project name changes, update `DOCKER_LOG_PROXY_COMPOSE_PROJECT` and the Compose project/network settings together.
