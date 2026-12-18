#!/usr/bin/env bash
# Deploys a given image reference (digest or tag) to the VPS stack and rolls
# back automatically on failure. Never deploys on a schedule or by push —
# this script is invoked manually or by the protected release workflow.
#
# Usage:
#   ./upgrade.sh <image-reference>            # auto-rollback enabled
#   ./upgrade.sh <image-reference> --expected-git-sha <40-char-sha>
#   ./upgrade.sh <image-reference> --no-rollback
#
# <image-reference> is either repo@sha256:<digest> (preferred) or repo:<tag>.
# A registry reference is resolved to a digest first; the deploy always uses
# the digest. A reference that already exists as a local image (e.g. a
# locally built test image, no registry involved) is deployed as-is without
# a registry pull.
set -euo pipefail
cd "$(dirname "$0")"

REF=""
NO_ROLLBACK=0
EXPECTED_GIT_SHA=""
while [ "$#" -gt 0 ]; do
  case "$1" in
    --no-rollback)
      NO_ROLLBACK=1
      shift
      ;;
    --expected-git-sha)
      if [ "$#" -lt 2 ]; then
        echo "ERROR: --expected-git-sha requires a value." >&2
        exit 2
      fi
      EXPECTED_GIT_SHA="$2"
      shift 2
      ;;
    -*)
      echo "ERROR: unknown option: $1" >&2
      exit 2
      ;;
    *)
      if [ -n "$REF" ]; then
        echo "ERROR: only one image reference may be supplied." >&2
        exit 2
      fi
      REF="$1"
      shift
      ;;
  esac
done

if [ -z "$REF" ]; then
  echo "usage: $0 <image-reference> [--expected-git-sha <sha>] [--no-rollback]" >&2
  exit 2
fi
if [ -n "$EXPECTED_GIT_SHA" ] && ! [[ "$EXPECTED_GIT_SHA" =~ ^[a-f0-9]{40}$ ]]; then
  echo "ERROR: expected Git SHA must be 40 lowercase hexadecimal characters." >&2
  exit 2
fi

STATE_DIR=".state"
STATE_FILE="$STATE_DIR/last-known-good.txt"
OLD_REF=""
if [ -f "$STATE_FILE" ]; then
  OLD_REF="$(cat "$STATE_FILE")"
fi

DOMAIN="$(sed -n 's/^BEACON_DOMAIN=//p' .env)"
CONTROL_HOST="$(sed -n 's/^CONTROL_HOST=//p' .env)"
CONTROL_HOST="${CONTROL_HOST:-control.projectbeacon.tech}"
if [ -z "$DOMAIN" ]; then
  echo "ERROR: BEACON_DOMAIN is not set in .env." >&2
  exit 2
fi
# Base host for the health gate. 127.0.0.1 on the VPS; override when the
# script runs from a separate admin container (e.g. host.docker.internal).
HEALTH_HOST="${BEACON_HEALTH_HOST:-127.0.0.1}"
# curl --resolve accepts IP literals only; allow a resolvable hostname override.
HEALTH_IP="$HEALTH_HOST"
if ! printf '%s' "$HEALTH_HOST" | grep -Eq '^([0-9]{1,3}\.){3}[0-9]{1,3}$|^[0-9a-fA-F:]+$'; then
  HEALTH_IP="$(getent hosts "$HEALTH_HOST" | awk '{print $1; exit}')"
  if [ -z "$HEALTH_IP" ]; then
    echo "ERROR: cannot resolve health host '$HEALTH_HOST'." >&2
    exit 2
  fi
fi

# --- 0. Preflight: the compose stack mounts ./fix/_framework ----------------
# Incident hotfix 2026-12-18: the v0.8.0.1 image publish omitted
# wwwroot/_framework, so web/control-plane bind-mount publish-verified
# framework scripts instead. The mount is a hard dependency: when the source
# directory is missing or empty, Docker auto-creates it empty, /health stays
# green while every page renders blank, and the rollback deadlocks on the
# same empty mount (it shadows the fallback image's own scripts). Fail here,
# before any state is touched. Remove this check together with the compose
# mount once the image itself ships the framework assets.
if [ ! -s "fix/_framework/blazor.web.js" ]; then
  echo "ERROR: fix/_framework/blazor.web.js is missing or empty. The compose stack mounts ./fix/_framework into web/control-plane; without the scripts the deploy cannot serve pages or roll back safely. Provision the framework scripts first (see deploy/compose/README.md, 'Initial install')." >&2
  exit 2
fi

# --- 1. Make the image available and resolve its digest ---------------------
DEPLOY_REF=""
if docker image inspect "$REF" >/dev/null 2>&1; then
  echo "image $REF is already local; deploying it as-is (no registry pull)"
  DEPLOY_REF="$REF"
else
  DIGEST="$(docker buildx imagetools inspect "$REF" 2>/dev/null | sed -n 's/^Digest:[[:space:]]*//p' | head -n 1 || true)"
  if [ -z "$DIGEST" ]; then
    echo "ERROR: could not resolve $REF to a digest (registry lookup failed and no local image exists)." >&2
    exit 1
  fi
  echo "deploying $REF -> $DIGEST"
  DEPLOY_REF="$DIGEST"
fi
if [ -n "$OLD_REF" ]; then
  echo "last known good: $OLD_REF"
else
  echo "no previous state recorded; rollback will not be possible"
fi

wait_host_healthy() {
  local host="$1"
  local deadline=$((SECONDS + 120))
  while [ "$SECONDS" -lt "$deadline" ]; do
    # The 2026-12-18 incident: an image whose publish omitted wwwroot/_framework
    # passed /health while every browser rendered a blank page (blazor.web.js
    # 404'd). The gate must prove the Blazor client script is served, not just
    # that the process answers. While the compose stack mounts ./fix/_framework,
    # this curl is answered by the mounted host copy; the image-side check is
    # the manifest gate in step 5c. If a future runtime ever renames or removes
    # this script, update this check in the same change.
    if curl -fsSk --max-time 15 --resolve "$host:443:$HEALTH_IP" "https://$host/health" >/dev/null 2>&1 \
      && curl -fsSk --max-time 15 --resolve "$host:443:$HEALTH_IP" "https://$host/_framework/blazor.web.js" >/dev/null 2>&1; then
      return 0
    fi
    sleep 5
  done
  echo "ERROR: $host /health or /_framework/blazor.web.js did not return 200 within 120s." >&2
  return 1
}

wait_healthy() {
  wait_host_healthy "$DOMAIN"
}

wait_control_healthy() {
  wait_host_healthy "$CONTROL_HOST"
}

wait_all_healthy() {
  wait_healthy
  wait_control_healthy
}

FAILED=0
rollback() {
  if [ "$FAILED" = "1" ]; then
    return
  fi
  FAILED=1
  echo "Upgrade failed; stopping the new rollout." >&2
  # A timed-out or interrupted `compose run` can leave an orphaned one-shot
  # migrate container; remove it before the rollback health gate.
  docker rm -f "$(docker ps -aq --filter 'label=com.docker.compose.project=beacon-alpha' --filter name=migrate-run)" 2>/dev/null || true
  if [ "$NO_ROLLBACK" = "1" ]; then
    echo "--no-rollback set: leaving the stack as is. Investigate with: docker compose ps / logs." >&2
    exit 1
  fi
  if [ -z "$OLD_REF" ]; then
    echo "ERROR: no last-known-good reference recorded; cannot roll back automatically." >&2
    exit 1
  fi
  echo "Rolling back to $OLD_REF ..." >&2
  sed -i "s|^BEACON_WEB_IMAGE=.*|BEACON_WEB_IMAGE=$OLD_REF|" .env
  # Recover the two application processes sequentially so one remains online
  # while the other is replaced and checked.
  docker compose up -d control-plane || exit 1
  wait_control_healthy || exit 1
  docker compose up -d web worker docker-log-proxy ops-agent || exit 1
  wait_healthy || exit 1
  echo "Rollback complete: customer Web and Control Plane are back on $OLD_REF." >&2
  exit 1
}

trap rollback ERR

# --- 2. Point the stack at the new reference and pull (registry refs only) --
sed -i "s|^BEACON_WEB_IMAGE=.*|BEACON_WEB_IMAGE=$DEPLOY_REF|" .env
if [ "$DEPLOY_REF" != "$REF" ]; then
  docker compose pull
fi

# --- 3. Migrate first (fail-closed gate) --------------------------------------
# --no-deps: postgres availability is owned by the operator; a missing
# database must fail this gate, not be silently started by a dependency.
# Bounded: a corrupt image whose migrate entrypoint never exits must not
# stall the upgrade forever (timeout -> rollback).
timeout 300 docker compose --profile migrate run --rm --no-deps migrate
echo "Migration pass OK."

# --- 4. Roll out the Control Plane first --------------------------------------
# Customer Web remains on its current image and serves traffic during this restart.
docker compose up -d control-plane
wait_control_healthy
echo "Control Plane rollout is healthy; customer Web has not been restarted."

# --- 5. Roll out customer Web and background services -------------------------
# Control Plane remains available while customer Web is recreated.
docker compose up -d web worker docker-log-proxy ops-agent
wait_healthy
echo "Customer Web rollout is healthy; Control Plane has not been restarted."

wait_all_healthy

# --- 5b. Prove each background service runs its own assembly -------------------
# The image sets ENTRYPOINT ["dotnet","ProjectBeacon.Web.dll"]. A compose
# `command:` is APPENDED to the entrypoint, so a service that only overrides
# `command:` silently runs the Web app with stray arguments instead of its own
# assembly (2026-12-18: worker, ops-agent and docker-log-proxy all ran Web —
# the worker's background processing was dead and the ops services crash-looped
# on the new image's startup database validation). Check the live PID 1
# command line, not the compose configuration.
verify_service_assembly() {
  local svc="$1" dll="$2"
  local cid cmdline
  cid="$(docker compose ps -q "$svc")"
  if [ -z "$cid" ]; then
    echo "ERROR: service $svc has no container." >&2
    false
  fi
  cmdline="$(docker exec "$cid" sh -c 'tr "\0" " " < /proc/1/cmdline' 2>/dev/null || true)"
  case "$cmdline" in
    *"$dll"*) ;;
    *)
      echo "ERROR: $svc PID 1 is not running $dll (got: '$cmdline')." >&2
      false
      ;;
  esac
  case "$cmdline" in
    *ProjectBeacon.Web.dll*)
      echo "ERROR: $svc PID 1 is running the Web app instead of $dll (got: '$cmdline')." >&2
      false
      ;;
  esac
  # Liveness and restart stability are gated in step 5b-bis: a crash-looping
  # service shows a correct command line during its brief running windows,
  # so the command line alone is never trusted.
}
verify_service_assembly worker /app/worker/ProjectBeacon.Worker.dll
verify_service_assembly ops-agent /app/ops-agent/ProjectBeacon.OpsAgent.dll
verify_service_assembly docker-log-proxy /app/docker-log-proxy/ProjectBeacon.DockerLogProxy.dll
echo "Service assembly gate OK: worker, ops-agent and docker-log-proxy run their own assemblies."

# --- 5b-bis. Liveness + restart-stability window for the background services --
# Two complementary checks over one fixed 15s window:
# - State.Status == running at every sample: a container that crashes at
#   startup (the 2026-12-18 shape) never stays running, whatever its
#   restart back-off has grown to.
# - RestartCount unchanged across the whole window: any crash loop whose
#   period (Up window + back-off) is <= 15s increments its counter at least
#   once inside the window. This closes the band where the Up window is
#   long enough to survive discrete status samples while the back-off is
#   still short. A loop whose period exceeds 15s (a service that crashes
#   more than 15s after start) is outside any short gate's reach.
# The docker calls are timeout-wrapped so a hung daemon fails closed
# instead of stalling the deploy.
liveness_deadline=$((SECONDS + 15))
counters_before=""
for svc in worker ops-agent docker-log-proxy; do
  cid="$(timeout 10 docker compose ps -q "$svc")"
  if ! r="$(timeout 10 docker inspect -f '{{.RestartCount}}' "$cid" 2>/dev/null)"; then
    echo "ERROR: cannot read the restart count of $svc." >&2
    false
  fi
  counters_before="$counters_before $svc:$r"
done
while [ "$SECONDS" -lt "$liveness_deadline" ]; do
  for svc in worker ops-agent docker-log-proxy; do
    cid="$(timeout 10 docker compose ps -q "$svc")"
    status="$(timeout 10 docker inspect -f '{{.State.Status}}' "$cid" 2>/dev/null || echo missing)"
    if [ "$status" != "running" ]; then
      echo "ERROR: $svc is not running (State.Status=$status); a crash-looping service fails this gate." >&2
      false
    fi
  done
  sleep 3
done
counters_after=""
for svc in worker ops-agent docker-log-proxy; do
  cid="$(timeout 10 docker compose ps -q "$svc")"
  if ! r="$(timeout 10 docker inspect -f '{{.RestartCount}}' "$cid" 2>/dev/null)"; then
    echo "ERROR: cannot re-read the restart count of $svc." >&2
    false
  fi
  counters_after="$counters_after $svc:$r"
done
if [ "$counters_before" != "$counters_after" ]; then
  echo "ERROR: a background service restarted during the liveness window ($counters_before ->$counters_after); no background service may restart for a deploy to record success." >&2
  false
fi
echo "Background-service liveness window OK: worker, ops-agent and docker-log-proxy stayed running with stable restart counters for 15s."

# --- 5c. Prove the deployed image itself ships the framework assets ----------
# While the compose stack mounts ./fix/_framework, the asset gate above is
# answered by the mounted host copy for ANY image and cannot fail on an image
# regression. The publish-time endpoints manifest is an image file the mount
# does not shadow: an image whose publish omitted the framework static web
# assets carries a manifest with no _framework entries (the 2026-12-18
# regression shape). Remove this gate together with the compose mount once
# the image itself ships the framework assets.
web_cid="$(docker compose ps -q web)"
if [ -z "$web_cid" ]; then
  echo "ERROR: no web container to inspect for framework assets." >&2
  false
fi
framework_entries="$(docker exec "$web_cid" sh -c 'grep -o _framework /app/ProjectBeacon.Web.staticwebassets.endpoints.json 2>/dev/null | wc -l' 2>/dev/null || echo 0)"
if [ "${framework_entries:-0}" -le 0 ]; then
  echo "ERROR: the deployed image's static web assets manifest carries no _framework entries; the image publish omitted the Blazor framework scripts and the compose mount is masking it. Fix the image before deploying again." >&2
  false
fi
echo "Image framework-asset gate OK: the deployed manifest carries $framework_entries _framework references."

VERSION_JSON="$(curl -fsSk --max-time 15 --resolve "$DOMAIN:443:$HEALTH_IP" "https://$DOMAIN/v1/version")"
echo "Customer Web running: $VERSION_JSON"
if [ -n "$EXPECTED_GIT_SHA" ]; then
  if ! printf '%s' "$VERSION_JSON" | grep -Eq "\"gitSha\"[[:space:]]*:[[:space:]]*\"${EXPECTED_GIT_SHA}\""; then
    echo "ERROR: customer Web Git SHA does not match expected release $EXPECTED_GIT_SHA." >&2
    false
  fi
fi

# Control Plane exposes only its exact allowlisted operator routes. Its independent
# /health response is the deployment readiness gate; customer APIs stay unavailable
# on CONTROL_HOST by design.

# --- 6. Record success --------------------------------------------------------
mkdir -p "$STATE_DIR"
echo "$DEPLOY_REF" > "$STATE_FILE"
trap - ERR
echo "Upgrade complete. State updated to $DEPLOY_REF."
