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

unshare --user --map-root-user --net --pid --fork --kill-child=SIGKILL --mount-proc \
    bash -s -- "$sing_box" "$zapret" "$artifacts" "$lab" <<'LAB'
set -Eeuo pipefail
sing_box=$1
zapret=$2
artifacts=$3
lab=$4

peer=
gateway=
http=
dns=
desync=
vpn=
cleanup() {
    local pid
    for pid in "$vpn" "$desync" "$dns" "$http" "$gateway" "$peer"; do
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
ip link set lab-client up
peer_run ip link set lo up
peer_run ip addr add 192.0.2.1/24 dev lab-peer
peer_run ip addr add 192.0.2.9/24 dev lab-peer
peer_run ip addr add 2001:db8:1::1/64 dev lab-peer nodad
peer_run ip addr add 2001:db8:1::9/64 dev lab-peer nodad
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
wait_for_tun() {
    for attempt in {1..30}; do
        if ip link show nz-lab >/dev/null 2>&1; then return; fi
        kill -0 "$vpn"
        sleep .1
    done
    echo "TUN interface did not appear" >&2
    return 1
}

restore_lab_routes() {
    local family priority
    if ip link show nz-lab >/dev/null 2>&1; then ip link delete nz-lab; fi
    # This block is reserved in this fresh lab namespace. A system service
    # must verify ownership and collisions before using any rule range.
    for family in -4 -6; do
        for ((priority=14122; priority<=14132; ++priority)); do
            while ip "$family" rule delete priority "$priority" 2>/dev/null; do :; done
        done
        ip "$family" route flush table 4122 2>/dev/null || true
    done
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
cat > "$artifacts/client.json" <<'JSON'
{
  "log": {"level": "debug"},
  "inbounds": [{
    "type":"tun", "interface_name":"nz-lab", "address":["172.19.0.1/30","fdfe:dcba:9876::1/126"],
    "auto_route":true, "iproute2_table_index":4122, "iproute2_rule_index":14122,
    "route_address":["198.51.100.1/32","2001:db8:2::1/128"], "stack":"system"
  }],
  "outbounds": [{"type":"socks","tag":"vpn","server":"192.0.2.1","server_port":1080}],
  "route":{"auto_detect_interface":true, "final":"vpn"}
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

"$zapret/binaries/linux-x86_64/nfqws2" --qnum=220 --debug \
    --lua-init="@$zapret/lua/zapret-lib.lua" --lua-init="@$zapret/lua/zapret-antidpi.lua" \
    --filter-tcp=8080 --filter-l7=http --payload=http_req --lua-desync=multisplit:pos=method+1 \
    > "$artifacts/nfqws2.log" 2>&1 &
desync=$!
for attempt in {1..20}; do
    if grep -q 'setting copy_packet mode' "$artifacts/nfqws2.log"; then break; fi
    kill -0 "$desync"
    sleep .1
done
grep -q 'setting copy_packet mode' "$artifacts/nfqws2.log"

nft -f - <<'NFT'
table inet nz_lab {
    chain capture {
        type filter hook postrouting priority mangle; policy accept;
        oifname "lab-client" meta mark & 0x40000000 == 0 ip daddr 192.0.2.1 tcp dport 8080 counter queue num 220 bypass
        oifname "lab-client" meta mark & 0x40000000 == 0 ip6 daddr 2001:db8:1::1 tcp dport 8080 counter queue num 220 bypass
    }
}
NFT

"$sing_box" check -c "$artifacts/client.json"
"$sing_box" run -c "$artifacts/client.json" > "$artifacts/client.log" 2>&1 &
vpn=$!
wait_for_tun

echo 'Direct IPv4'
fetch http://192.0.2.9:8080/probe.txt
echo 'Direct IPv6'
fetch 'http://[2001:db8:1::9]:8080/probe.txt'
test "$(nft list table inet nz_lab | grep -c 'counter packets 0 bytes 0')" -eq 2
split_parts() { grep -c 'multisplit: sending part 1' "$artifacts/nfqws2.log" || true; }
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
nft list table inet nz_lab > "$artifacts/nft-before-tunnel.txt"
echo 'Tunnel IPv4'
fetch http://198.51.100.1:8080/probe.txt
echo 'Tunnel IPv6'
fetch 'http://[2001:db8:2::1]:8080/probe.txt'
grep -F '198.51.100.1:8080' "$artifacts/peer.log"
grep -F '[2001:db8:2::1]:8080' "$artifacts/peer.log"
echo 'DNS via TUN'
python3 "$lab/dns.py" query 198.51.100.1
grep -F 'outbound/socks[vpn]' "$artifacts/client.log" | grep -F '198.51.100.1:53'
nft list table inet nz_lab > "$artifacts/nft-during.txt"
diff -u "$artifacts/nft-before-tunnel.txt" "$artifacts/nft-during.txt"

echo 'Graceful shutdown'
kill -TERM "$vpn"
wait "$vpn"
vpn=
if ip link show nz-lab >/dev/null 2>&1; then
    ip -d link show nz-lab > "$artifacts/tun-after-term.txt"
fi
kill -TERM "$desync"
wait "$desync"
desync=
nft delete table inet nz_lab
snapshot > "$artifacts/after.txt"
if diff -u "$artifacts/before.txt" "$artifacts/after.txt" > "$artifacts/term.diff"; then
    echo 'No residual routes or rules after SIGTERM'
else
    echo 'Residual state after SIGTERM recorded in term.diff'
fi
restore_lab_routes
snapshot > "$artifacts/after-cleanup.txt"
diff -u "$artifacts/before.txt" "$artifacts/after-cleanup.txt"
sha256sum --check "$artifacts/resolver.before"

echo 'Forced sing-box stop'
"$sing_box" run -c "$artifacts/client.json" > "$artifacts/crash.log" 2>&1 &
vpn=$!
wait_for_tun
fetch http://198.51.100.1:8080/probe.txt
kill -KILL "$vpn"
wait "$vpn" 2>/dev/null || true
vpn=
snapshot > "$artifacts/after-crash.txt"
if diff -u "$artifacts/before.txt" "$artifacts/after-crash.txt" > "$artifacts/crash.diff"; then
    echo 'No residual routes or rules after SIGKILL'
else
    echo 'Residual state after SIGKILL recorded in crash.diff'
fi
restore_lab_routes
snapshot > "$artifacts/after-crash-cleanup.txt"
diff -u "$artifacts/before.txt" "$artifacts/after-crash-cleanup.txt"
sha256sum --check "$artifacts/resolver.before"
fetch http://192.0.2.9:8080/probe.txt
echo 'Clean network baseline restored after both stops'
LAB
