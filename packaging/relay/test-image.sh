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
  docker run --pull never -d --name "$name" -p 127.0.0.1::8443 \
    --mount "type=volume,src=$name,dst=/data" \
    --mount "type=bind,src=$tmp/relay.pfx,dst=/certs/relay.pfx,readonly" \
    -e Access__Mode=Private -e Kestrel__Certificates__Default__Path=/certs/relay.pfx \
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
