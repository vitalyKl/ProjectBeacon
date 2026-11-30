#!/bin/sh
set -eu
# Usage: switch.sh <blue|green> <image> [namespace]
# <image> is a tag or digest reference, e.g. ghcr.io/org/projectbeacon-web:v1.2.3
# or ghcr.io/org/projectbeacon-web@sha256:<digest> (the release pipeline passes
# the digest verified by the scan job).
COLOR=${1:?color blue or green}
IMAGE=${2:?image tag or digest reference}
NS=${3:-beacon}

if [ "$COLOR" != "blue" ] && [ "$COLOR" != "green" ]; then
  echo "color must be blue or green" >&2
  exit 2
fi

if [ "$COLOR" = "blue" ]; then
  IDLE=green
else
  IDLE=blue
fi

echo "migrate $IMAGE"
kubectl -n "$NS" delete job beacon-migrate --ignore-not-found
sed "s|image: ghcr.io/OWNER/projectbeacon-web:__PINNED_TAG__|image: ${IMAGE}|" "$(dirname "$0")/migrate-job.yaml" \
  | kubectl apply -f -
kubectl -n "$NS" wait --for=condition=complete job/beacon-migrate --timeout=180s

# Keep the operator panel available independently: replace its pod with maxUnavailable=0
# and require its readiness before moving the customer Web Service.
echo "rollout independent Control Plane"
kubectl -n "$NS" set image deployment/beacon-control "control=$IMAGE"
kubectl -n "$NS" rollout status deployment/beacon-control --timeout=180s

echo "rollout $COLOR"
kubectl -n "$NS" set image "deployment/beacon-web-${COLOR}" "web=${IMAGE}"
kubectl -n "$NS" scale "deployment/beacon-web-${COLOR}" --replicas=1
kubectl -n "$NS" rollout status "deployment/beacon-web-${COLOR}" --timeout=180s

echo "switch service -> $COLOR"
kubectl -n "$NS" patch service beacon-web -p "{\"spec\":{\"selector\":{\"app\":\"beacon-web\",\"color\":\"${COLOR}\"}}}"

echo "scale down $IDLE"
kubectl -n "$NS" scale "deployment/beacon-web-${IDLE}" --replicas=0
echo "active color: $COLOR"
