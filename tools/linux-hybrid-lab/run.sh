#!/usr/bin/env bash
set -Eeuo pipefail

if [[ $# != 3 ]]; then
    echo "Usage: $0 SING_BOX ZAPRET_DIRECTORY ARTIFACT_PARENT" >&2
    exit 2
fi

sing_box=$(realpath "$1")
zapret=$(realpath "$2")
lab=$(realpath "$(dirname "$0")")
artifacts=$(mktemp -d -- "$(realpath "$3")/netzapret-hybrid.XXXXXX")
echo "Artifacts: $artifacts"

repo=$(realpath "$lab/../..")
dotnet=$(realpath "$(command -v dotnet)")
service_project="$repo/src/NetZapret.Linux/NetZapret.Linux.csproj"
service_dll="$repo/src/NetZapret.Linux/bin/Release/net10.0/netzapret-linux.dll"
(
    cd "$repo"
    "$dotnet" run --project "$lab/Config/Config.csproj" --configuration Release -- "$artifacts/client.json" "$artifacts/strict-client.json"
    "$dotnet" build "$service_project" --configuration Release -warnaserror > "$artifacts/build.log"
)

unshare --user --map-root-user --net --pid --fork --kill-child=SIGKILL --mount-proc \
    bash -s -- "$sing_box" "$zapret" "$artifacts" "$lab" "$dotnet" "$service_dll" <<'LAB'
set -Eeuo pipefail
sing_box=$1
zapret=$2
artifacts=$3
lab=$4
dotnet=$5
service_dll=$6

peer=
gateway=
http=
dns=
desync=
vpn=
service=
queue_holder=
monitor=
cleanup() {
    local pid
    for pid in "$service" "$vpn" "$desync" "$queue_holder" "$monitor" "$dns" "$http" "$gateway" "$peer"; do
        if [[ -n $pid ]]; then kill -KILL "$pid" 2>/dev/null || true; fi
    done
    wait 2>/dev/null || true
}
trap cleanup EXIT

unshare --net sleep infinity &
peer=$!
for attempt in {1..40}; do
    if ! [[ /proc/self/ns/net -ef /proc/$peer/ns/net ]]; then break; fi
    sleep .05
done

peer_run() { nsenter --net --target "$peer" -- "$@"; }
ip link set lo up
ip link add lab-client type veth peer name lab-peer netns "$peer"
ip addr add 192.0.2.2/24 dev lab-client
ip addr add 2001:db8:1::2/64 dev lab-client nodad
ip link set lab-client addrgenmode none
ip link set lab-client up
peer_run ip link set lo up
peer_run ip addr add 192.0.2.1/24 dev lab-peer
peer_run ip addr add 192.0.2.9/24 dev lab-peer
peer_run ip addr add 2001:db8:1::1/64 dev lab-peer nodad
peer_run ip addr add 2001:db8:1::9/64 dev lab-peer nodad
peer_run ip link set lab-peer addrgenmode none
peer_run ip link set lab-peer up
peer_run ip addr add 198.51.100.1/32 dev lo
peer_run ip addr add 2001:db8:2::1/128 dev lo nodad
ip route add default via 192.0.2.1
ip -6 route add default via 2001:db8:1::1
client_mac=$(ip -j link show lab-client | python3 -c 'import json, sys; print(json.load(sys.stdin)[0]["address"])')
peer_mac=$(peer_run ip -j link show lab-peer | python3 -c 'import json, sys; print(json.load(sys.stdin)[0]["address"])')
# Use fixed neighbors so early IPv6 probes do not depend on DAD and NDP timing.
ip -6 neigh replace 2001:db8:1::1 lladdr "$peer_mac" nud permanent dev lab-client
ip -6 neigh replace 2001:db8:1::9 lladdr "$peer_mac" nud permanent dev lab-client
peer_run ip -6 neigh replace 2001:db8:1::2 lladdr "$client_mac" nud permanent dev lab-peer

snapshot() {
    ip -4 rule show
    ip -6 rule show
    ip -4 route show table all
    ip -6 route show table all | sed -E 's/expires [^ ]+ //g'
    nft list ruleset
    ip -br link show
}
snapshot > "$artifacts/before.txt"
sha256sum /etc/resolv.conf > "$artifacts/resolver.before"
mkdir "$artifacts/www"

cat > "$artifacts/peer.json" <<'JSON'
{
  "log": {"level": "debug"},
  "inbounds": [{"type":"socks", "listen":"192.0.2.1", "listen_port":1080}],
  "outbounds": [{"type":"direct"}]
}
JSON

peer_run "$sing_box" run -c "$artifacts/peer.json" > "$artifacts/peer.log" 2>&1 &
gateway=$!
peer_run python3 -m http.server 8080 --bind :: --directory "$artifacts/www" > "$artifacts/http.log" 2>&1 &
http=$!
peer_run python3 "$lab/dns.py" serve > "$artifacts/dns.log" 2>&1 &
dns=$!
echo "netzapret hybrid lab" > "$artifacts/www/probe.txt"
fetch() {
    curl --noproxy '*' --fail --silent --show-error --connect-timeout 1 --max-time 3 "$1" | grep -Fx 'netzapret hybrid lab'
}
for attempt in {1..20}; do
    if fetch http://192.0.2.1:8080/probe.txt >/dev/null 2>&1; then break; fi
    sleep .1
done
fetch http://192.0.2.1:8080/probe.txt >/dev/null
fetch 'http://[2001:db8:1::1]:8080/probe.txt' >/dev/null

python3 - "$sing_box" "$zapret" "$artifacts" <<'PY_PLAN'
import json
import sys
from pathlib import Path

sing_box, zapret, directory = sys.argv[1:]
root = Path(directory)
plan = {
    "Tunnel": {"Executable": sing_box, "ConfigFile": str(root / "client.json")},
    "Capture": {
        "Executable": zapret + "/binaries/linux-x86_64/nfqws2",
        "Arguments": [
            "--debug",
            "--lua-init=@" + zapret + "/lua/zapret-lib.lua",
            "--lua-init=@" + zapret + "/lua/zapret-antidpi.lua",
            "--filter-tcp=8080", "--filter-l7=http", "--payload=http_req",
            "--lua-desync=multisplit:pos=method+1",
        ],
        "OutputInterface": "lab-client",
        "Queue": 220,
        "Destinations": ["192.0.2.1", "2001:db8:1::1"],
        "TcpPorts": [8080],
    },
}
(root / "service.json").write_text(json.dumps(plan))
(root / "tunnel-only.json").write_text(json.dumps({"Tunnel": plan["Tunnel"]}))
(root / "desync-only.json").write_text(json.dumps({"Capture": plan["Capture"]}))
PY_PLAN

state="$artifacts/service-state"
plan="$artifacts/service.json"
capture_table=netzapret_capture

start_service() {
    service_log="$artifacts/$1.log"
    "$dotnet" "$service_dll" run "${2:-$plan}" "$state" > "$service_log" 2>&1 &
    service=$!
    for attempt in {1..100}; do
        if grep -qF 'NetZapret ready' "$service_log"; then
            read -r vpn desync < <(sed -nE 's/^NetZapret ready \(sing-box PID ([0-9]+|-), nfqws2 PID ([0-9]+|-)\)\.$/\1 \2/p' "$service_log")
            if [[ $vpn == - ]]; then vpn=; fi
            if [[ $desync == - ]]; then desync=; fi
            return
        fi
        if ! kill -0 "$service" 2>/dev/null; then break; fi
        sleep .1
    done
    cat "$service_log" >&2
    echo "Service failed to start" >&2
    return 1
}

verify_clean() {
    snapshot > "$artifacts/$1.txt"
    diff -u "$artifacts/before.txt" "$artifacts/$1.txt"
    sha256sum --check "$artifacts/resolver.before"
    fetch http://192.0.2.9:8080/probe.txt >/dev/null
}

start_service service
echo 'Direct IPv4'
fetch http://192.0.2.9:8080/probe.txt
echo 'Direct IPv6'
fetch 'http://[2001:db8:1::9]:8080/probe.txt'
test "$(nft list table inet "$capture_table" | grep -c 'counter packets 0 bytes 0')" -eq 2
split_parts() { grep -c 'multisplit: sending part 1' "$service_log" || true; }
check_split() {
    local before
    before=$(split_parts)
    fetch "$1"
    test "$(split_parts)" -gt "$before"
}

echo 'Desync IPv4'
check_split http://192.0.2.1:8080/probe.txt
echo 'Desync IPv6'
check_split 'http://[2001:db8:1::1]:8080/probe.txt'
nft list table inet "$capture_table" > "$artifacts/nft-before-tunnel.txt"
echo 'Tunnel IPv4'
fetch http://198.51.100.1:8080/probe.txt
echo 'Tunnel IPv6'
fetch 'http://[2001:db8:2::1]:8080/probe.txt'
grep -F '198.51.100.1:8080' "$artifacts/peer.log"
grep -F '[2001:db8:2::1]:8080' "$artifacts/peer.log"
echo 'DNS via TUN'
python3 "$lab/dns.py" query 198.51.100.1
grep -F 'hijack-dns' "$service_log"
grep -F 'inbound packet connection to 198.51.100.1:53' "$artifacts/peer.log"
nft list table inet "$capture_table" > "$artifacts/nft-during.txt"
diff -u "$artifacts/nft-before-tunnel.txt" "$artifacts/nft-during.txt"

echo 'Graceful service shutdown'
kill -TERM "$service"
wait "$service"
service=
vpn=
desync=
verify_clean after-graceful

echo 'Overlapping policy rule survives an orderly stop'
start_service service-live-overlap
ip -4 rule add pref 14122 from 203.0.113.53 lookup main
kill -TERM "$service"
if wait "$service"; then
    echo "Service accepted a foreign rule during cleanup" >&2
    exit 1
fi
service=
vpn=
desync=
ip -4 rule show pref 14122 | grep -F '203.0.113.53'
ip -4 rule delete pref 14122 from 203.0.113.53 lookup main
"$dotnet" "$service_dll" cleanup "$state"
verify_clean after-live-overlap

echo 'Unexpected engine exit'
start_service service-engine-crash
kill -KILL "$vpn"
if wait "$service"; then
    echo "Service reported success after the engine was killed" >&2
    exit 1
fi
grep -F 'sing-box завершился' "$service_log"
service=
vpn=
desync=
verify_clean after-engine-crash

echo 'Forced stop of service and children'
start_service service-crash
kill -KILL "$service" "$vpn" "$desync"
wait "$service" 2>/dev/null || true
service=
vpn=
desync=
snapshot > "$artifacts/before-external-cleanup.txt"

if unshare --net "$dotnet" "$service_dll" cleanup "$state" > "$artifacts/wrong-namespace.log" 2>&1; then
    echo "Cleanup accepted a foreign network namespace" >&2
    exit 1
fi
test -f "$state/nft-owner"
test -f "$state/route-lease.json"
snapshot > "$artifacts/after-wrong-namespace.txt"
diff -u "$artifacts/before-external-cleanup.txt" "$artifacts/after-wrong-namespace.txt"

# A new owner must not be deleted merely because its rule overlaps the old lease.
ip -4 rule add pref 14122 from 203.0.113.53 lookup main
if "$dotnet" "$service_dll" cleanup "$state" > "$artifacts/overlap.log" 2>&1; then
    echo "Cleanup accepted a foreign overlapping rule" >&2
    exit 1
fi
ip -4 rule show pref 14122 | grep -F '203.0.113.53'
ip -4 rule delete pref 14122 from 203.0.113.53 lookup main

"$dotnet" "$service_dll" cleanup "$state"
"$dotnet" "$service_dll" cleanup "$state"
verify_clean after-external-cleanup

echo 'Replacement nftables table is preserved on cleanup'
start_service service-replacement
nft delete table inet "$capture_table"
nft 'create table inet netzapret_capture { comment "replacement"; }'
kill -TERM "$service"
if wait "$service"; then
    echo "Cleanup accepted a replacement nftables table" >&2
    exit 1
fi
service=
vpn=
desync=
nft list table inet "$capture_table" | grep -F 'comment "replacement"'
nft delete table inet "$capture_table"
"$dotnet" "$service_dll" cleanup "$state"
verify_clean after-replacement

echo 'Occupied packet queue is rejected without installing rules'
"$zapret/binaries/linux-x86_64/nfqws2" --qnum=220 --pidfile="$artifacts/queue-holder.pid" > "$artifacts/queue-holder.log" 2>&1 &
queue_holder=$!
for attempt in {1..60}; do
    if [[ -s "$artifacts/queue-holder.pid" ]]; then break; fi
    kill -0 "$queue_holder"
    sleep .05
done
test -s "$artifacts/queue-holder.pid"
stdbuf -oL nft monitor tables > "$artifacts/occupied-queue-nft.log" 2>&1 &
monitor=$!
# The marker pair also ensures the nftables listener is active before the launch.
for attempt in {1..40}; do
    nft add table inet lab_monitor
    nft delete table inet lab_monitor
    if grep -qF 'lab_monitor' "$artifacts/occupied-queue-nft.log"; then break; fi
    sleep .05
done
grep -qF 'lab_monitor' "$artifacts/occupied-queue-nft.log"
if "$dotnet" "$service_dll" run "$plan" "$state" > "$artifacts/occupied-queue.log" 2>&1; then
    echo "Service accepted an occupied queue" >&2
    exit 1
fi
kill -TERM "$monitor"
wait "$monitor" 2>/dev/null || true
monitor=
kill -0 "$queue_holder"
kill -TERM "$queue_holder"
wait "$queue_holder"
queue_holder=
if grep -qF "$capture_table" "$artifacts/occupied-queue-nft.log"; then
    echo "The service installed nftables rules while another process owned NFQUEUE" >&2
    exit 1
fi
verify_clean after-occupied-queue

echo 'Tunnel-only mode'
start_service service-tunnel-only "$artifacts/tunnel-only.json"
test -n "$vpn" && test -z "$desync"
fetch http://198.51.100.1:8080/probe.txt
kill -TERM "$service"
wait "$service"
service=
vpn=
verify_clean after-tunnel-only

echo 'Desync-only mode'
start_service service-desync-only "$artifacts/desync-only.json"
test -z "$vpn" && test -n "$desync"
check_split http://192.0.2.1:8080/probe.txt
kill -TERM "$service"
wait "$service"
service=
desync=
verify_clean after-desync-only

echo 'Strict tunnel blocks direct IPv4 and IPv6 across a crash'
python3 - "$artifacts" <<'PY_GUARD'
import json
import sys
from pathlib import Path

root = Path(sys.argv[1])
(root / "guard-profile.json").write_text(json.dumps({
    "linuxProfileVersion": 1, "strictTunnel": True,
    "singBox": (root / "strict-client.json").read_text(), "desyncDomains": []
}))
PY_GUARD
guard_dir="$artifacts/strict"
mkdir -m 0700 "$guard_dir"
"$dotnet" "$service_dll" prepare-profile "$artifacts/guard-profile.json" "$(dirname "$sing_box")" "$guard_dir" "$guard_dir"
guard_plan="$guard_dir/service.json"
guard_table=netzapret_tunnel_guard
start_service service-guard "$guard_plan"
fetch http://198.51.100.1:8080/probe.txt
fetch 'http://[2001:db8:2::1]:8080/probe.txt'
must_block_direct() {
    local url
    for url in http://192.0.2.9:8080/probe.txt 'http://[2001:db8:1::9]:8080/probe.txt'; do
        if curl --noproxy '*' --max-time 1 --silent --fail "$url" >/dev/null; then
            echo "Unmarked traffic escaped the strict tunnel" >&2
            exit 1
        fi
    done
}
must_block_direct
kill -KILL "$vpn"
if wait "$service"; then
    echo "Unexpected success after sing-box crash" >&2
    exit 1
fi
vpn=
service=
"$dotnet" "$service_dll" cleanup "$state"
nft list table inet "$guard_table" > "$artifacts/guard-after-crash.txt"
must_block_direct
start_service service-guard-restart "$guard_plan"
fetch http://198.51.100.1:8080/probe.txt
kill -TERM "$service"
wait "$service"
service=
vpn=
if nft list table inet "$guard_table" >/dev/null 2>&1; then
    echo "Strict tunnel guard remains after deliberate stop" >&2
    exit 1
fi
verify_clean after-guard-stop

echo 'Occupied nftables table is preserved'
nft 'create table inet netzapret_capture { comment "foreign"; }'
snapshot > "$artifacts/foreign-before.txt"
if "$dotnet" "$service_dll" run "$plan" "$state" > "$artifacts/foreign.log" 2>&1; then
    echo "Service accepted an existing nftables table" >&2
    exit 1
fi
snapshot > "$artifacts/foreign-after.txt"
diff -u "$artifacts/foreign-before.txt" "$artifacts/foreign-after.txt"
nft delete table inet "$capture_table"

echo 'All Linux service scenarios restored the expected network state'
LAB
