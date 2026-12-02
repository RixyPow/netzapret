#!/usr/bin/env bash
set -euo pipefail

here=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd -P)
work=$(mktemp -d)
trap 'rm -rf -- "$work"' EXIT

bundle="$work/linux-x64"
mkdir -p -- "$bundle/systemd" "$bundle/service" "$bundle/engines/sing-box" "$bundle/engines/zapret2/lua"
cp -- "$here/install.sh" "$here/apply-profile.sh" "$here/netzapret.service" "$bundle/systemd/"
printf '{"Tunnel":{"Executable":"/usr/libexec/netzapret/sing-box","ConfigFile":"/etc/netzapret/sing-box.json"}}\n' > "$bundle/systemd/service.example.json"
cat > "$bundle/service/netzapret-linux" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
if [[ $1 == capabilities ]]; then
    printf "managed-profile-safe-v1\n"
    exit 0
fi
[[ $# -eq 6 && $1 == prepare-profile ]]
[[ $2 == /* && $3 == /* && $4 == /* && $5 == /* && $6 == /* ]]
"$6/sing-box" check -c "$2"
install -m 0600 "$2" "$5/sing-box.json"
printf '{"Tunnel":{"Executable":"%s/sing-box","ConfigFile":"%s/sing-box.json"}}\n' "$3" "$4" > "$5/service.json"
chmod 0600 "$5/service.json"
EOF
cat > "$bundle/engines/sing-box/sing-box" <<'EOF'
#!/usr/bin/env bash
set -euo pipefail
[[ $# -eq 3 && $1 == check && $2 == -c ]]
grep -Exq '"(good|changed)-profile"' "$3"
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
for executable in netzapret-linux sing-box nfqws2 apply-profile.sh; do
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
[[ ! -e "$work/bad/etc" && ! -e "$work/bad/usr/libexec/netzapret" ]]
[[ -z $(find "$work/bad/usr/libexec" -mindepth 1 -print -quit) ]]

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

printf '%s\n' '"changed-profile"' > "$work/changed.json"
initial_plan=$(cat "$work/ok/etc/netzapret/service.json")
if bash "$bundle/systemd/apply-profile.sh" --destdir "$work/ok" "$work/bad.json"; then
    echo "Invalid replacement profile accepted" >&2
    exit 1
fi
[[ $(cat "$work/ok/etc/netzapret/service.json") == "$initial_plan" ]]
[[ -z $(find "$work/ok/etc/netzapret" -maxdepth 1 -name 'managed.*' -print -quit) ]]

bash "$bundle/systemd/apply-profile.sh" --destdir "$work/ok" "$work/changed.json"
[[ $(stat -c '%a' "$work/ok/etc/netzapret/service.json") == 600 ]]
cmp -- "$work/profile with space.json" "$work/ok/etc/netzapret/sing-box.json"
replacement=$(find "$work/ok/etc/netzapret" -mindepth 1 -maxdepth 1 -type d -name 'managed.*' -print -quit)
[[ $(stat -c '%a' "$replacement") == 700 ]]
[[ $(stat -c '%a' "$replacement/sing-box.json") == 600 ]]
cmp -- "$work/changed.json" "$replacement/sing-box.json"
grep -Fq "/etc/netzapret/${replacement##*/}/sing-box.json" "$work/ok/etc/netzapret/service.json"

mkdir -- "$work/ok/etc/netzapret/managed.foreign"
printf 'untouched\n' > "$work/ok/etc/netzapret/managed.foreign/unrelated.txt"
"$work/ok/usr/libexec/netzapret/apply-profile.sh" --destdir "$work/ok" --stdin < "$work/profile with space.json"
[[ ! -e $replacement ]]
grep -qx untouched "$work/ok/etc/netzapret/managed.foreign/unrelated.txt"

cat > "$work/ok/usr/libexec/netzapret/netzapret-linux" <<'EOF'
#!/usr/bin/env bash
exit 2
EOF
retained_plan=$(cat "$work/ok/etc/netzapret/service.json")
if bash "$bundle/systemd/apply-profile.sh" --destdir "$work/ok" "$work/changed.json"; then
    echo "An obsolete validator was accepted" >&2
    exit 1
fi
[[ $(cat "$work/ok/etc/netzapret/service.json") == "$retained_plan" ]]

# A package installs a disabled system unit and the helper before the first profile.
mkdir -p "$work/pkg/etc/netzapret" "$work/pkg/usr/lib/systemd/system" "$work/pkg/usr/libexec"
chmod 0700 "$work/pkg/etc/netzapret"
cp -R "$work/ok/usr/libexec/netzapret" "$work/pkg/usr/libexec/"
install -m 0755 "$bundle/service/netzapret-linux" "$work/pkg/usr/libexec/netzapret/netzapret-linux"
install -m 0644 "$bundle/systemd/netzapret.service" "$work/pkg/usr/lib/systemd/system/"
"$work/pkg/usr/libexec/netzapret/apply-profile.sh" --destdir "$work/pkg" --stdin < "$work/changed.json"
test -f "$work/pkg/etc/netzapret/service.json"
grep -q 'ConditionPathExists=/etc/netzapret/service.json' "$work/pkg/usr/lib/systemd/system/netzapret.service"

echo "Linux installer smoke tests passed."
