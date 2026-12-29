#!/usr/bin/env bash
# Security behaviour checks against a built image, on a private throwaway Docker network.
# Touches only containers/volumes/networks named netipam-sectest*. Usage: scripts/security-check.sh IMAGE
set -uo pipefail
IMG="${1:?usage: scripts/security-check.sh IMAGE}"
N=netipam-sectest; NET=10.231.77; PORT=17095; B="http://127.0.0.1:$PORT"
TMP="$(mktemp -d)"; fails=0

cleanup() {
  docker rm -f $N $N-peer1 $N-peer2 $N-tls >/dev/null 2>&1
  docker volume rm $N-data >/dev/null 2>&1
  docker network rm $N >/dev/null 2>&1
  rm -rf "$TMP"
}
trap cleanup EXIT
cleanup; mkdir -p "$TMP"
check() { if [ "$2" = "$3" ]; then echo "ok   $1"; else echo "FAIL $1 (expected '$3', got '$2')"; fails=$((fails+1)); fi; }

docker network create --subnet $NET.0/24 $N >/dev/null
for i in 1 2; do docker run -d --name $N-peer$i --network $N --ip $NET.2$i alpine sleep 600 >/dev/null; done

# A self-signed HTTPS "controller".
openssl req -x509 -newkey rsa:2048 -nodes -days 1 -subj /CN=controller -keyout "$TMP/k.pem" -out "$TMP/c.pem" 2>/dev/null
chmod 644 "$TMP"/*.pem
PIN="$(openssl x509 -in "$TMP/c.pem" -outform der | sha256sum | cut -d' ' -f1)"
BAD="$(printf 0%.0s {1..64})"
docker run -d --name $N-tls --network $N --ip $NET.30 -v "$TMP":/c:ro node:22-alpine node -e \
  "const f=require('fs');require('https').createServer({key:f.readFileSync('/c/k.pem'),cert:f.readFileSync('/c/c.pem')},(q,r)=>{r.statusCode=401;r.end()}).listen(443)" >/dev/null

# A data volume left root-owned, as older images created it.
docker volume create $N-data >/dev/null
docker run --rm -v $N-data:/data alpine sh -c 'mkdir -p /data/keys && chown -R 0:0 /data && chmod 755 /data /data/keys'

start() {  # extra docker run arguments
  docker rm -f $N >/dev/null 2>&1
  docker run -d --name $N --network $N --ip $NET.10 -p 127.0.0.1:$PORT:7088 -v $N-data:/data \
    --security-opt no-new-privileges:true --cap-drop ALL \
    --cap-add CHOWN --cap-add DAC_OVERRIDE --cap-add FOWNER --cap-add SETGID --cap-add SETUID \
    -e Netipam__AutoMigrate=true "$@" "$IMG" >/dev/null
  for _ in $(seq 30); do curl -sf $B/health >/dev/null 2>&1 && return; sleep 1; done
  echo "FAIL app did not start"; docker logs $N 2>&1 | tail -20; exit 1
}
post() { curl -s -b "$TMP/jar" -c "$TMP/jar" -H 'Content-Type: application/json' -d "$2" "$B$1"; }
status() { curl -s -o /dev/null -w '%{http_code}' "$@"; }
login() { curl -s -D - -o /dev/null -H 'Content-Type: application/json' "$@" -d '{"username":"admin","password":"Passw0rdTest1"}' $B/api/auth/login; }

start
check "app process runs as uid 1654"      "$(docker exec $N awk '/^Uid:/{print $2}' /proc/1/status)" 1654
check "app process has no capabilities"   "$(docker exec $N awk '/^CapEff:/{print $2}' /proc/1/status)" 0000000000000000
check "no-new-privileges is set"          "$(docker exec $N awk '/^NoNewPrivs:/{print $2}' /proc/1/status)" 1
check "/data handed to the app user"      "$(docker exec $N stat -c %u /data)" 1654
check "key folder is owner-only"          "$(docker exec $N stat -c %a /data/keys)" 700
check "anonymous data request refused"    "$(status $B/api/devices)" 401
post /api/auth/setup '{"username":"admin","password":"Passw0rdTest1","confirmPassword":"Passw0rdTest1"}' >/dev/null
check "forwarded scheme ignored by default" "$(login -H 'X-Forwarded-Proto: https' | grep -ci '^set-cookie:.*; secure')" 0
post /api/auth/login '{"username":"admin","password":"Passw0rdTest1"}' >/dev/null

# Network scan as the unprivileged user.
post /api/subnets "{\"name\":\"sectest\",\"cidr\":\"$NET.0/24\"}" >/dev/null
sid="$(curl -s -b "$TMP/jar" $B/api/subnets | grep -oE '"id":[0-9]+' | head -1 | cut -d: -f2)"
job="$(post /api/scans "{\"subnetId\":$sid,\"profile\":\"quick\"}" | grep -oE '"id":"[^"]+"' | head -1 | cut -d'"' -f4)"
for _ in $(seq 90); do out="$(curl -s -b "$TMP/jar" $B/api/scans/$job)"; echo "$out" | grep -q '"state":"running"' || break; sleep 2; done
check "scan finds a peer host (.21)" "$(echo "$out" | grep -c "$NET.21\"")" 1
check "scan finds a peer host (.22)" "$(echo "$out" | grep -c "$NET.22\"")" 1

# Controller certificates: unpinned connects; a wrong pin is refused; the right pin connects.
probe() { post /api/settings/proxmox/test "{\"baseUrl\":\"https://$NET.30\",\"apiTokenId\":\"a@b!c\",\"apiTokenSecret\":\"s\"}"; }
check "unpinned self-signed certificate connects" "$(probe | grep -c 401)" 1
check "fingerprint is logged for pinning" "$(docker logs $N 2>&1 | grep -ci "$PIN" | grep -qv '^0$' && echo yes)" yes
start -e Proxmox__CertificateSha256=$BAD
post /api/auth/login '{"username":"admin","password":"Passw0rdTest1"}' >/dev/null
check "wrong pin refuses the connection" "$(probe | grep -c 401)" 0
start -e Proxmox__CertificateSha256=$PIN
post /api/auth/login '{"username":"admin","password":"Passw0rdTest1"}' >/dev/null
check "matching pin connects" "$(probe | grep -c 401)" 1

start -e Proxmox__CertificateSha256=,
post /api/auth/login '{"username":"admin","password":"Passw0rdTest1"}' >/dev/null
check "pin setting with no fingerprint refuses" "$(probe | grep -c 401)" 0

# Behind a trusted proxy.
start -e Netipam__TrustedProxies=$NET.0/24
check "trusted proxy: https gives a Secure cookie" "$(login -H 'X-Forwarded-Proto: https' | grep -ci '^set-cookie:.*; secure')" 1
bad() { status -H 'Content-Type: application/json' -H "X-Forwarded-For: $1" -d '{"username":"nobody","password":"x"}' $B/api/auth/login; }
for _ in $(seq 25); do last="$(bad 203.0.113.1)"; done
check "trusted proxy: one client is rate limited" "$last" 429
check "trusted proxy: another client is not"      "$(bad 203.0.113.2)" 401

# The entrypoint must not fall back to root on its own.
run_ep() {  # volume-setup command, then extra docker run arguments
  docker rm -f $N >/dev/null 2>&1; docker volume rm $N-data >/dev/null 2>&1; docker volume create $N-data >/dev/null
  docker run --rm -v $N-data:/data alpine sh -c "$1"; shift
  docker run -d --name $N -v $N-data:/data -e Netipam__AutoMigrate=true "$@" "$IMG" >/dev/null; sleep 6
}
state() { docker inspect -f '{{.State.Running}}' $N; }
NOCHOWN="--cap-drop ALL --cap-add SETUID --cap-add SETGID"
run_ep 'mkdir /data/keys' $NOCHOWN
check "stops when /data cannot be handed over" "$(state)" false
run_ep 'mkdir /data/keys' $NOCHOWN -e NETIPAM_ALLOW_ROOT=1
check "NETIPAM_ALLOW_ROOT=1 runs as root" "$(state):$(docker exec $N awk '/^Uid:/{print $2}' /proc/1/status 2>/dev/null)" true:0
run_ep 'mkdir /data/elsewhere && ln -s /data/elsewhere /data/keys'
check "stops when the key folder is a symlink" "$(state)" false

echo; [ "$fails" = 0 ] && echo "All checks passed." || echo "$fails check(s) failed."
exit $((fails > 0))
