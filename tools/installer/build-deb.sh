#!/usr/bin/env bash
set -euo pipefail

if [[ $# != 3 || $2 != [0-9]* || ! $2 =~ ^[0-9A-Za-z.+~-]+$ ]]; then
    printf 'Usage: %s LINUX_X64_BUILD DEB_VERSION OUTPUT.deb\n' "$0" >&2
    exit 2
fi
input=$(realpath -e -- "$1")
version=$2
output=$(realpath -m -- "$3")
repo=$(cd -- "$(dirname -- "$0")/../.." && pwd -P)
scripts="$repo/src/NetZapret.Linux/systemd"
stage=$(mktemp -d)
trap 'rm -rf -- "$stage"' EXIT
chmod 0755 "$stage"

for bin in desktop/NetZapret.Desktop service/netzapret-linux engines/sing-box/sing-box engines/zapret2/nfqws2 \
    desktop/engines/tg-ws-proxy/tg-ws-proxy; do
    [[ -x $input/$bin ]] || { printf 'Missing executable %s\n' "$input/$bin" >&2; exit 1; }
done

install -d -m 0755 "$stage/DEBIAN" "$stage/usr/bin" "$stage/opt/netzapret/desktop" \
    "$stage/usr/libexec/netzapret" "$stage/usr/lib/systemd/system" \
    "$stage/usr/share/applications" "$stage/usr/share/doc/netzapret" "$stage/usr/share/pixmaps"
install -d -m 0700 "$stage/etc/netzapret"
cp -R -- "$input/desktop/." "$stage/opt/netzapret/desktop/"
cp -R -- "$input/service/." "$stage/usr/libexec/netzapret/"
cp -R -- "$input/engines/zapret2/lua" "$stage/usr/libexec/netzapret/"
if [[ -d $input/engines/zapret2/fake ]]; then
    cp -R -- "$input/engines/zapret2/fake" "$stage/usr/libexec/netzapret/"
fi
cp -R -- "$input/licenses/." "$stage/usr/share/doc/netzapret/"
install -m 0755 -- "$input/engines/sing-box/sing-box" "$input/engines/zapret2/nfqws2" \
    "$scripts/apply-profile.sh" "$stage/usr/libexec/netzapret/"
install -m 0644 "$scripts/netzapret.service" "$stage/usr/lib/systemd/system/"
install -m 0644 "$input/BUILD" "$stage/usr/share/doc/netzapret/BUILD"
install -m 0644 "$repo/gui/NetZapret.Gui/Assets/app.ico" "$stage/usr/share/pixmaps/netzapret.ico"
install -m 0644 "$repo/tools/installer/netzapret.desktop" "$stage/usr/share/applications/"
install -m 0755 "$repo/tools/installer/"{postinst,prerm,postrm} "$stage/DEBIAN/"
ln -s /opt/netzapret/desktop/NetZapret.Desktop "$stage/usr/bin/netzapret"
chmod -R go-w,a-s -- "$stage"
installed_size=$(du -sk -- "$stage" | cut -f1)

cat > "$stage/DEBIAN/control" <<CONTROL
Package: netzapret
Version: $version
Section: net
Priority: optional
Architecture: amd64
Maintainer: NetZapret fork <HikariRisser@users.noreply.github.com>
Homepage: https://github.com/HikariRisser/netzapret
Installed-Size: $installed_size
Depends: bash, ca-certificates, default-dbus-system-bus | dbus-system-bus, fontconfig, fonts-dejavu-core, iproute2, libc6 (>= 2.34), libdbus-1-3, libfontconfig1, libgcc-s1, libgl1, libgssapi-krb5-2, libice6, libicu78 | libicu77 | libicu76 | libicu74 | libicu72, libsm6, libssl3t64 | libssl3, libstdc++6, libx11-6, libxcb1, libxcursor1, libxext6, libxfixes3, libxi6, libxkbcommon0, libxkbcommon-x11-0, libxrandr2, libxrender1, nftables, pkexec | policykit-1, polkitd, systemd (>= 252), systemd-resolved, tzdata, util-linux, zlib1g
Recommends: xwayland
Description: NetZapret desktop and managed network engines
 NetZapret desktop with sing-box, Zapret 2, Telegram proxy, and the .NET
 runtime. Configure a profile in the desktop app before starting the service.
CONTROL

dpkg-deb --root-owner-group --threads-max=2 -Zxz --build "$stage" "$output"
