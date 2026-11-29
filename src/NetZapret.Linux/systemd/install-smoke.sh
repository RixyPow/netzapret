#!/usr/bin/env bash
set -euo pipefail

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

bundle="$work/linux-x64"
mkdir -p -- "$bundle/systemd" "$bundle/service" "$bundle/engines/sing-box" "$bundle/engines/zapret2/lua"
cp -- "$here/install.sh" "$here/netzapret.service" "$bundle/systemd/"
printf '{"Tunnel":{"Executable":"/usr/libexec/netzapret/sing-box","ConfigFile":"/etc/netzapret/sing-box.json"}}\n' > "$bundle/systemd/service.example.json"
cat > "$bundle/service/netzapret-linux" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
[[ $# -eq 3 && $1 == validate-tunnel ]]
[[ $2 == /* && $3 == /* ]]
"$2" check -c "$3"
EOF
cat > "$bundle/engines/sing-box/sing-box" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
[[ $# -eq 3 && $1 == check && $2 == -c ]]
grep -qx '"good-profile"' "$3"
if [[ -n ${NETZAPRET_TEST_COLLISION-} ]]; then
    mkdir -p -- "$NETZAPRET_TEST_COLLISION/etc/netzapret"
    printf '%s\n' late-marker > "$NETZAPRET_TEST_COLLISION/etc/netzapret/service.json"
fi
EOF
printf '%s\n' '#!/usr/bin/env bash' 'exit 1' > "$bundle/engines/zapret2/nfqws2"
chmod +x -- "$bundle/service/netzapret-linux" "$bundle/engines/sing-box/sing-box" "$bundle/engines/zapret2/nfqws2"
printf '%s\n' 'return {}' > "$bundle/engines/zapret2/lua/smoke.lua"
printf '%s\n' '"good-profile"' > "$work/profile with space.json"

run_install() {
    bash "$bundle/systemd/install.sh" --destdir "$1" "$2"
}

mkdir -- "$work/ok"
run_install "$work/ok" "$work/profile with space.json"
for executable in netzapret-linux sing-box nfqws2; do
    [[ -x "$work/ok/usr/libexec/netzapret/$executable" ]]
done
[[ -f "$work/ok/usr/libexec/netzapret/lua/smoke.lua" ]]
cmp -- "$work/profile with space.json" "$work/ok/etc/netzapret/sing-box.json"
cmp -- "$bundle/systemd/service.example.json" "$work/ok/etc/netzapret/service.json"
cmp -- "$here/netzapret.service" "$work/ok/etc/systemd/system/netzapret.service"
[[ $(stat -c '%a' "$work/ok/etc/netzapret/sing-box.json") == 600 ]]
[[ $(stat -c '%a' "$work/ok/etc/netzapret") == 700 ]]

mkdir -- "$work/bad"
printf '%s\n' '"bad-profile"' > "$work/bad.json"
if run_install "$work/bad" "$work/bad.json"; then
    echo "Invalid profile accepted" >&2
    exit 1
fi
[[ ! -e "$work/bad/etc" && ! -e "$work/bad/usr" ]]

mkdir -p -- "$work/existing/etc/netzapret"
printf '%s\n' marker > "$work/existing/etc/netzapret/service.json"
if run_install "$work/existing" "$work/profile with space.json"; then
    echo "Existing installation overwritten" >&2
    exit 1
fi
grep -qx marker "$work/existing/etc/netzapret/service.json"
[[ ! -e "$work/existing/usr" ]]

mkdir -- "$work/late"
if NETZAPRET_TEST_COLLISION="$work/late" run_install "$work/late" "$work/profile with space.json"; then
    echo "Concurrent installation overwritten" >&2
    exit 1
fi
grep -qx late-marker "$work/late/etc/netzapret/service.json"
[[ ! -e "$work/late/usr/libexec/netzapret" && ! -e "$work/late/etc/systemd/system/netzapret.service" ]]

mkdir -- "$work/escape" "$work/unrelated"
ln -s -- "$work/unrelated" "$work/escape/usr"
if run_install "$work/escape" "$work/profile with space.json"; then
    echo "Installation escaped its staging root" >&2
    exit 1
fi
[[ ! -e "$work/unrelated/libexec" ]]

echo "Linux installer smoke tests passed."
