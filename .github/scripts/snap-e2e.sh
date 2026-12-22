#!/usr/bin/env bash
# End to end for local-service #62, on a throwaway CI runner only (it installs snaps and creates accounts).
# Installs the root-running snap built from the last commit before the fix, upgrades it to this build, and checks
# that the daemon now runs as vardyparty, keeps its TLS identity, and stores a VPN profile only that account can read.
# Usage: snap-e2e.sh <old.snap> <new.snap>
set -euo pipefail

OLD_SNAP="$1"
NEW_SNAP="$2"
UNIT="snap.vardyparty-local-service.service.service"
STATE=/var/lib/vardyparty-local-service
KEYS=/var/lib/vardyparty-local-service-key

fail() { echo "FAIL: $*" >&2; exit 1; }

diagnose() {
  echo "--- diagnostics ---"
  sudo journalctl -u "$UNIT" --no-pager | tail -80 || true
  sudo ss -ltnp || true
}
trap 'status=$?; [[ $status -eq 0 ]] || diagnose' EXIT

main_pid() { systemctl show -p MainPID --value "$UNIT"; }

ports() { sudo ss -ltnpH | grep "pid=$(main_pid)," | awk '{print $4}' | sed 's/.*://' | sort -un; }

# Sets HTTP_PORT once /health answers. With "https" as the first argument, waits for the HTTPS listener (HTTPS_PORT) too.
wait_for_health() {
  HTTP_PORT=""; HTTPS_PORT=""
  for _ in $(seq 1 90); do
    for port in $(ports); do
      if curl -fsS --max-time 3 "http://127.0.0.1:$port/health" >/dev/null 2>&1; then HTTP_PORT=$port; fi
      if curl -fsSk --max-time 3 "https://127.0.0.1:$port/health" >/dev/null 2>&1; then HTTPS_PORT=$port; fi
    done
    if [[ -n "$HTTP_PORT" && ( "${1:-}" != https || -n "$HTTPS_PORT" ) ]]; then return 0; fi
    sleep 2
  done
  for port in $(ports); do curl -vk --max-time 10 "https://127.0.0.1:$port/health" || true; done
  fail "the service did not answer /health (${1:-http}; http=${HTTP_PORT:-none} https=${HTTPS_PORT:-none})"
}

fingerprint() {
  openssl s_client -connect "127.0.0.1:$HTTPS_PORT" </dev/null 2>/dev/null | openssl x509 -noout -fingerprint -sha256
}

echo "=== install the root-running snap ==="
sudo snap install --classic --dangerous "$OLD_SNAP"
wait_for_health https
[[ "$(ps -o uid= -p "$(main_pid)" | tr -d ' ')" == 0 ]] || fail "the old snap was expected to run as root"
BEFORE="$(fingerprint)"
echo "old TLS identity: $BEFORE"
echo "--- where the root daemon keeps its state ---"
sudo cat "/proc/$(main_pid)/environ" | tr '\0' '\n' | grep -E '^(HOME|XDG_|SNAP_(DATA|COMMON|USER_DATA|USER_COMMON))' || true
sudo readlink "/proc/$(main_pid)/cwd" || true
sudo find / \( -path /proc -o -path /sys -o -path /snap \) -prune -o \( -name 'host-share*' -o -name 'tls-*' -o -name '*.pfx*' -o -name 'key-*.xml' -o -path '*VardyParty.LocalService*' \) -print 2>/dev/null | head -40

echo "=== upgrade ==="
sudo snap install --classic --dangerous "$NEW_SNAP"
sleep 5
wait_for_health https
SERVICE_UID="$(id -u vardyparty)" || fail "no vardyparty account"
[[ "$SERVICE_UID" != 0 ]] || fail "vardyparty is root"
[[ "$(ps -o uid= -p "$(main_pid)" | tr -d ' ')" == "$SERVICE_UID" ]] || fail "the daemon does not run as vardyparty"
AFTER="$(fingerprint)"
[[ "$BEFORE" == "$AFTER" ]] || fail "the TLS identity changed across the upgrade: $AFTER"
for directory in "$STATE" "$KEYS"; do
  [[ "$(sudo stat -c '%U %a' "$directory")" == "vardyparty 700" ]] || fail "$directory is $(sudo stat -c '%U %a' "$directory")"
done

echo "=== the browser installs as the service account ==="
for _ in $(seq 1 180); do
  curl -fsS "http://127.0.0.1:$HTTP_PORT/health" | grep -q '"browserReady":true' && break
  sleep 5
done
curl -fsS "http://127.0.0.1:$HTTP_PORT/health" | tee /dev/stderr | grep -q '"browserReady":true' || fail "browserReady never became true"

echo "=== store a VPN profile (loopback auth bypass on this runner only) ==="
sudo mkdir -p "/etc/systemd/system/$UNIT.d"
printf '[Service]\nEnvironment=VARDYPARTY_LOOPBACK_AUTH_BYPASS=1\n' | sudo tee "/etc/systemd/system/$UNIT.d/ci.conf" >/dev/null
sudo systemctl daemon-reload
sudo systemctl restart "$UNIT"
sleep 3
wait_for_health
KEY="$(head -c 32 /dev/zero | base64)"
PEER="$(head -c 32 /dev/zero | tr '\0' '\1' | base64)"
CONF="$(printf '[Interface]\n# Device: Blue Heron\nPrivateKey = %s\nAddress = 10.64.0.2/32\nDNS = 100.64.0.0\n\n[Peer]\nPublicKey = %s\nAllowedIPs = 0.0.0.0/0,::0/0\nEndpoint = 192.0.2.10:51820\n' "$KEY" "$PEER")"
jq -n --arg conf "$CONF" '{conf: $conf}' | curl -fsS -X PUT -H 'Content-Type: application/json' --data-binary @- "http://127.0.0.1:$HTTP_PORT/vpn/profile" \
  || fail "the profile was refused"
echo
for file in "$STATE/vpn-profile.dat" "$KEYS/vpn.key"; do
  [[ "$(sudo stat -c '%U %a' "$file")" == "vardyparty 600" ]] || fail "$file is $(sudo stat -c '%U %a' "$file")"
done
sudo -u nobody cat "$STATE/vpn-profile.dat" >/dev/null 2>&1 && fail "another account can read the profile"

echo "=== restart keeps the profile ==="
sudo systemctl restart "$UNIT"
sleep 3
wait_for_health
curl -fsS "http://127.0.0.1:$HTTP_PORT/vpn" | tee /dev/stderr | grep -qi 'blue heron' || fail "the stored profile is not reported after a restart"

echo "PASS"
