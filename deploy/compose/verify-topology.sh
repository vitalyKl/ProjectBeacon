#!/usr/bin/env bash
set -euo pipefail

COMPOSE_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$COMPOSE_DIR/../.." && pwd)"
ENV_FILE="$COMPOSE_DIR/.env"
RENDERED_CONFIG="$(mktemp)"
CREATED_ENV=0
cleanup() {
  if [[ "$CREATED_ENV" == "1" ]]; then
    rm -f "$ENV_FILE"
  fi
  rm -f "$RENDERED_CONFIG"
}
trap cleanup EXIT

if [[ -e "$ENV_FILE" ]]; then
  echo "Refusing to overwrite an existing $ENV_FILE." >&2
  exit 1
fi

cp "$COMPOSE_DIR/.env.example" "$ENV_FILE"
CREATED_ENV=1
# Interpolation-only placeholders; never printed or used to start containers.
export POSTGRES_PASSWORD="compose-superuser-placeholder"
export POSTGRES_APP_PASSWORD="compose-runtime-placeholder"
export OPS_AGENT_SHARED_SECRET="$(printf 'a%.0s' {1..64})"

docker compose --profile migrate -f "$COMPOSE_DIR/docker-compose.yml" config --format json > "$RENDERED_CONFIG"

python3 - "$RENDERED_CONFIG" "$ROOT_DIR/Dockerfile" "$ROOT_DIR/deploy/k8s/secret.yaml.example" "$ROOT_DIR/deploy/k8s/migrate-job.yaml" "$ROOT_DIR/deploy/k8s/web.yaml" "$COMPOSE_DIR/Caddyfile" "$ROOT_DIR/deploy/k8s/ingress.yaml" "$ROOT_DIR/deploy/k8s/control.yaml" <<'PY'
import json
import sys
from pathlib import Path

config_path, dockerfile_path, k8s_secret_path, k8s_migrate_path, k8s_web_path, caddyfile_path, k8s_ingress_path, k8s_control_path = sys.argv[1:]
config = json.loads(Path(config_path).read_text(encoding="utf-8"))
services = config.get("services", {})
networks = config.get("networks", {})

required = {"web", "control-plane", "worker", "ops-agent", "docker-log-proxy", "postgres", "caddy", "migrate"}
missing = sorted(required - services.keys())
if missing:
    raise SystemExit(f"::error::Compose is missing required services: {', '.join(missing)}")

internal = "beacon-alpha-internal"
ops_network = "beacon-alpha-ops-internal"
if ops_network not in networks or networks[ops_network].get("internal") is not True:
    raise SystemExit("::error::The OpsAgent/DockerLogProxy bridge must be marked internal.")

def attached(service_name: str) -> set[str]:
    return set(services[service_name].get("networks", {}))

ops_agent = services["ops-agent"]
if attached("ops-agent") != {internal, ops_network}:
    raise SystemExit("::error::OpsAgent must bridge only the application network and the isolated ops network.")
if attached("docker-log-proxy") != {ops_network}:
    raise SystemExit("::error::DockerLogProxy must be attached only to the isolated ops network.")
for name in ("web", "control-plane", "worker", "postgres", "caddy", "migrate"):
    if name in services and ops_network in attached(name):
        raise SystemExit(f"::error::{name} must not be attached to the Docker socket network.")

proxy = services["docker-log-proxy"]
for service_name, service in (("ops-agent", ops_agent), ("docker-log-proxy", proxy)):
    if service.get("ports"):
        raise SystemExit(f"::error::{service_name} must not publish a host port.")
    if service.get("read_only") is not True or service.get("privileged") is True:
        raise SystemExit(f"::error::{service_name} must use a read-only, non-privileged container.")
    if "ALL" not in service.get("cap_drop", []):
        raise SystemExit(f"::error::{service_name} must drop all Linux capabilities.")
    security_options = {
        str(option).split(":", 1)[0]
        for option in service.get("security_opt", [])
    }
    if "no-new-privileges" not in security_options:
        raise SystemExit(f"::error::{service_name} must enable no-new-privileges.")

if proxy.get("user") != "0:0":
    raise SystemExit("::error::DockerLogProxy must run as the socket-owning UID.")

socket_mounts = []
for service_name, service in services.items():
    for volume in service.get("volumes", []):
        if volume.get("target") == "/var/run/docker.sock":
            socket_mounts.append((service_name, volume))
if len(socket_mounts) != 1 or socket_mounts[0][0] != "docker-log-proxy":
    raise SystemExit("::error::Only DockerLogProxy may mount /var/run/docker.sock.")
if socket_mounts[0][1].get("read_only") is not True:
    raise SystemExit("::error::The Docker socket mount must be read-only.")
proxy_mounts = proxy.get("volumes", [])
if len(proxy_mounts) != 1 or proxy_mounts[0].get("target") != "/var/run/docker.sock":
    raise SystemExit("::error::DockerLogProxy may mount only the Docker Engine socket.")
if ops_agent.get("volumes"):
    raise SystemExit("::error::OpsAgent must not receive a host filesystem mount.")

# Long-lived containers must not inherit the superuser or migration credential.
for service_name in ("web", "control-plane", "worker"):
    environment = services[service_name].get("environment", {})
    for secret_name in ("POSTGRES_PASSWORD", "POSTGRES_APP_PASSWORD", "ConnectionStrings__Migration"):
        if environment.get(secret_name) != "":
            raise SystemExit(f"::error::{service_name} must not receive {secret_name}.")
    default_connection = environment.get("ConnectionStrings__Default", "")
    if "Username=beacon_runtime" not in default_connection or not default_connection.partition("Password=")[2]:
        raise SystemExit(f"::error::{service_name} must use a password-bearing beacon_runtime connection string.")

if services["web"].get("environment", {}).get("BEACON_HOST_MODE") != "customer":
    raise SystemExit("::error::The customer Web container must run in customer host mode.")
if services["web"].get("environment", {}).get("BEACON_CUSTOMER_HOST") != "beacon.example.com":
    raise SystemExit("::error::The customer Web container must be pinned to BEACON_DOMAIN.")
if services["control-plane"].get("environment", {}).get("BEACON_HOST_MODE") != "control":
    raise SystemExit("::error::The Control Plane container must run in control host mode.")
if services["control-plane"].get("environment", {}).get("CONTROL_HOST") != "control.projectbeacon.tech":
    raise SystemExit("::error::The Control Plane container must be pinned to CONTROL_HOST.")
if services["web"].get("image") != services["control-plane"].get("image"):
    raise SystemExit("::error::Customer Web and Control Plane must use the same immutable release image.")

migration_environment = services["migrate"].get("environment", {})
app_connection = migration_environment.get("ConnectionStrings__Default", "")
migration_connection = migration_environment.get("ConnectionStrings__Migration", "")
if "Username=beacon_runtime" not in app_connection or "Username=beacon" not in migration_connection:
    raise SystemExit("::error::The one-shot migrate container must receive beacon_runtime and migration connection strings.")
app_password = app_connection.partition("Password=")[2].split(";", 1)[0]
migration_password = migration_connection.partition("Password=")[2].split(";", 1)[0]
if not app_password or not migration_password or app_password == migration_password:
    raise SystemExit("::error::The app-role and migration-role passwords must be non-empty and different.")

proxy_environment = proxy.get("environment", {})
agent_environment = services["ops-agent"].get("environment", {})
if proxy_environment.get("ASPNETCORE_URLS") != "http://+:8081":
    raise SystemExit("::error::DockerLogProxy must listen on its private port 8081.")
if agent_environment.get("OPS_AGENT_DOCKER_PROXY_URL") != "http://docker-log-proxy:8081":
    raise SystemExit("::error::OpsAgent must target DockerLogProxy on the isolated network.")

caddy_text = Path(caddyfile_path).read_text(encoding="utf-8")
customer_start = caddy_text.find("{$BEACON_DOMAIN:")
control_start = caddy_text.find("{$CONTROL_HOST:")
if customer_start < 0 or control_start <= customer_start:
    raise SystemExit("::error::Caddy must declare separate customer and Control Plane site blocks.")
customer_block = caddy_text[customer_start:control_start]
control_block = caddy_text[control_start:]
if "reverse_proxy web:8080" not in customer_block:
    raise SystemExit("::error::BEACON_DOMAIN must reverse proxy to web:8080.")
if "reverse_proxy control-plane:8080" not in control_block:
    raise SystemExit("::error::CONTROL_HOST must reverse proxy to control-plane:8080.")

ingress_text = Path(k8s_ingress_path).read_text(encoding="utf-8")
if "- host: beacon.example.com" not in ingress_text or "- host: control.projectbeacon.tech" not in ingress_text:
    raise SystemExit("::error::Kubernetes Ingress must define both the customer and Control Plane hosts.")
customer_ingress = ingress_text.split("- host: beacon.example.com", 1)[1].split("- host: control.projectbeacon.tech", 1)[0]
control_ingress = ingress_text.split("- host: control.projectbeacon.tech", 1)[1]
if "name: beacon-web" not in customer_ingress or "name: beacon-control" not in control_ingress:
    raise SystemExit("::error::Kubernetes Ingress must route each hostname to its own Service.")

control_manifest = Path(k8s_control_path).read_text(encoding="utf-8")
if "name: beacon-control" not in control_manifest or "name: BEACON_HOST_MODE" not in control_manifest or "value: control" not in control_manifest:
    raise SystemExit("::error::Kubernetes must define an independent Control Plane Deployment in control host mode.")
if "name: beacon-web" not in control_manifest:
    raise SystemExit("::error::The Control Plane Deployment must consume only the shared runtime Secret.")

control_documents = [part for part in control_manifest.split("---") if part.strip()]
control_deployment = next((part for part in control_documents if "kind: Deployment" in part), "")
control_pdb = next((part for part in control_documents if "kind: PodDisruptionBudget" in part), "")
if "  replicas: 2" not in control_deployment:
    raise SystemExit("::error::The Kubernetes Control Plane must run at least two replicas.")
if "preferredDuringSchedulingIgnoredDuringExecution" not in control_deployment or "topologyKey: kubernetes.io/hostname" not in control_deployment:
    raise SystemExit("::error::Control Plane pods must prefer separate Kubernetes nodes.")
if "minAvailable: 1" not in control_pdb or "kind: PodDisruptionBudget" not in control_pdb:
    raise SystemExit("::error::Control Plane must have a PDB keeping one replica available.")
control_readiness = control_deployment.split("readinessProbe:", 1)[1].split("livenessProbe:", 1)[0]
control_liveness = control_deployment.split("livenessProbe:", 1)[1]
if "path: /health" not in control_readiness:
    raise SystemExit("::error::Control Plane readiness must require database health.")
if "path: /health/live" not in control_liveness:
    raise SystemExit("::error::Control Plane liveness must not depend on database health.")

web_text = Path(k8s_web_path).read_text(encoding="utf-8")
if web_text.count("name: BEACON_HOST_MODE") != 2 or web_text.count("value: customer") != 2:
    raise SystemExit("::error::Both blue/green customer Web Deployments must be isolated in customer host mode.")
if web_text.count("path: /health/live") != 2:
    raise SystemExit("::error::Both blue/green customer Web Deployments must use process-only liveness probes.")

dockerfile = Path(dockerfile_path).read_text(encoding="utf-8")
if "dotnet publish ProjectBeacon.DockerLogProxy/ProjectBeacon.DockerLogProxy.csproj" not in dockerfile:
    raise SystemExit("::error::The production image does not publish the DockerLogProxy executable.")

# Keep Kubernetes runtime and migration credentials in separate Secret objects.
secret_text = Path(k8s_secret_path).read_text(encoding="utf-8")
secret_docs = [part for part in secret_text.split("---") if "kind: Secret" in part]
secret_by_name = {}
for document in secret_docs:
    secret_name = next((line.partition(":")[2].strip() for line in document.splitlines()
                        if line.startswith("  name:")), None)
    if secret_name:
        secret_by_name[secret_name] = document
if set(secret_by_name) != {"beacon-web", "beacon-migrate"}:
    raise SystemExit("::error::Kubernetes must define exactly beacon-web and beacon-migrate Secrets.")
web_secret = secret_by_name["beacon-web"]
migration_secret = secret_by_name["beacon-migrate"]
if "ConnectionStrings__Default:" not in web_secret or "Username=beacon_runtime" not in web_secret:
    raise SystemExit("::error::beacon-web must contain a beacon_runtime connection string.")
if "POSTGRES_PASSWORD:" in web_secret or "ConnectionStrings__Migration:" in web_secret:
    raise SystemExit("::error::beacon-web must not contain migration/superuser credentials.")
if "ConnectionStrings__Migration:" not in migration_secret or "Username=beacon" not in migration_secret:
    raise SystemExit("::error::beacon-migrate must contain the beacon superuser migration connection string.")
if "ConnectionStrings__Default:" in migration_secret or "POSTGRES_PASSWORD:" in migration_secret:
    raise SystemExit("::error::beacon-migrate must contain only the dedicated migration connection credential.")

migrate_manifest = Path(k8s_migrate_path).read_text(encoding="utf-8")
migrate_refs = [line.strip().partition(":")[2].strip() for line in migrate_manifest.splitlines()
                if line.startswith("                name:")]
if sorted(migrate_refs) != ["beacon-migrate", "beacon-web"]:
    raise SystemExit("::error::The Kubernetes migrate Job must mount both separate Secrets.")
web_manifest = Path(k8s_web_path).read_text(encoding="utf-8")
web_refs = [line.strip().partition(":")[2].strip() for line in web_manifest.splitlines()
            if line.startswith("                name:")]
if web_refs != ["beacon-web", "beacon-web"]:
    raise SystemExit("::error::Both blue/green Web Deployments must mount only beacon-web.")

print("OK: Docker socket topology and distinct Compose/Kubernetes database credential boundaries verified.")
PY
