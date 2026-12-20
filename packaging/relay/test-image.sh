#!/usr/bin/env bash
# Exercise only a loopback listener with a disposable certificate and volume.
set -euo pipefail
image=${1:?Provide a local Relay image tag or digest}
case "$(uname -m)" in
  x86_64) native=amd64 ;;
  aarch64|arm64) native=arm64 ;;
  *) echo "Unsupported runner architecture: $(uname -m)" >&2; exit 1 ;;
esac
arch=${2:-$native}
test "$native" = "$arch"
actual=$(docker image inspect "$image" --format '{{.Os}}/{{.Architecture}} {{.Config.User}}')
echo "Runner $native, image $actual"
test "$actual" = "linux/$arch app"
tmp=$(mktemp -d)
name="relay-check-$(openssl rand -hex 10)"
cleanup() {
  docker rm -f "$name" >/dev/null 2>&1 || true
  docker volume rm "$name" >/dev/null 2>&1 || true
  rm -rf -- "$tmp"
}
trap cleanup EXIT

export Kestrel__Certificates__Default__Password
Kestrel__Certificates__Default__Password=$(openssl rand -hex 24)
openssl req -newkey rsa:2048 -nodes -x509 -days 1 -subj /CN=localhost \
  -addext 'subjectAltName=IP:127.0.0.1,DNS:localhost' \
  -keyout "$tmp/key.pem" -out "$tmp/cert.pem" 2>/dev/null
openssl pkcs12 -export -inkey "$tmp/key.pem" -in "$tmp/cert.pem" \
  -out "$tmp/relay.pfx" -passout env:Kestrel__Certificates__Default__Password
# The parent directory stays private. Only the encrypted test PFX is mounted.
chmod 644 "$tmp/relay.pfx"
docker volume create "$name" >/dev/null
start_relay() {
  local mode=${1:-Private}
  docker run --pull never -d --name "$name" -p 127.0.0.1::8443 \
    --mount "type=volume,src=$name,dst=/data" \
    --mount "type=bind,src=$tmp/relay.pfx,dst=/certs/relay.pfx,readonly" \
    -e "Access__Mode=$mode" -e "Relay__MaxSessions=${2:-3}" -e Kestrel__Certificates__Default__Path=/certs/relay.pfx \
    -e Kestrel__Certificates__Default__Password "$image" >/dev/null
  url="https://$(docker port "$name" 8443/tcp)"
  if ! curl -fsS --retry 10 --retry-delay 1 --retry-all-errors --max-time 4 \
      --cacert "$tmp/cert.pem" "$url/healthz" | jq -e '.status == "ok"'; then
    docker logs --tail 30 "$name"
    exit 1
  fi
}
directory_id() {
  curl -fsS --max-time 5 --cacert "$tmp/cert.pem" "$url/v1/directory" |
    jq -er '.serverId | select(test("^[a-fA-F0-9-]{36}$"))'
}
start_relay
id=$(directory_id)
docker stop "$name" >/dev/null
docker rm "$name" >/dev/null
start_relay
test "$(directory_id)" = "$id"
echo 'PASS HTTPS health and directory identity across container recreation'

# Only the pre-publication test receives a load generator. Use a fresh loopback-only
# fixture with exactly three slots, so the fourth reservation must be rejected.
if [[ $# -eq 3 ]]; then
  docker rm -f "$name" >/dev/null
  docker volume rm "$name" >/dev/null
  docker volume create "$name" >/dev/null
  start_relay Public
  load_id=$(directory_id)
  openssl x509 -in "$tmp/cert.pem" -outform der -out "$tmp/relay.cer"
  python3 packaging/relay/measure.py "$arch" "$name" "$url" "$tmp/relay.cer" "$3"
  test "$(directory_id)" = "$load_id"

  # Restore the standard session limit on a clean volume without relaxing rate limits.
  docker rm -f "$name" >/dev/null
  docker volume rm "$name" >/dev/null
  docker volume create "$name" >/dev/null
  start_relay Public 128
  load_id=$(directory_id)
  python3 packaging/relay/capacity.py "$arch" "$name" "$url" "$tmp/relay.cer" "$3"
  test "$(directory_id)" = "$load_id"
fi
