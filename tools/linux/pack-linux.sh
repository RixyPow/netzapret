#!/usr/bin/env bash
# Собирает переносимый архив dist/NetZapret-linux-x64.tar.gz (Linux-аналог pack.cmd).
#
# Использование:
#   ./tools/linux/pack-linux.sh                      # self-contained архив (не требует .NET SDK у пользователя)
#   ./tools/linux/pack-linux.sh --framework-dependent # компактная сборка под уже установленный .NET 10 runtime
#   ./tools/linux/pack-linux.sh --rid linux-arm64    # сборка под ARM64

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"

RID="linux-x64"
SELF_CONTAINED="true"

while [ "$#" -gt 0 ]; do
    case "$1" in
        --rid)
            RID="$2"
            shift 2
            ;;
        --framework-dependent)
            SELF_CONTAINED="false"
            shift
            ;;
        --self-contained)
            SELF_CONTAINED="true"
            shift
            ;;
        -h|--help)
            sed -n '2,8p' "$0"
            exit 0
            ;;
        *)
            echo "Неизвестный аргумент: $1" >&2
            exit 2
            ;;
    esac
done

DIST_DIR="$REPO_ROOT/dist"
STAGE_NAME="NetZapret-${RID}"
STAGE="$DIST_DIR/$STAGE_NAME"
ARCHIVE="$DIST_DIR/${STAGE_NAME}.tar.gz"

echo "=== Подготовка $STAGE ==="
rm -rf "$STAGE" "$ARCHIVE"
mkdir -p "$STAGE/config/lists" "$STAGE/engines" "$STAGE/presets" "$STAGE/themes" "$STAGE/mods" "$STAGE/licenses"

echo "=== Публикация netzapretd, nz и NetZapret.App ($RID, self-contained=$SELF_CONTAINED) ==="
PUBLISH_COMMON=(-c Release -r "$RID" --self-contained "$SELF_CONTAINED" -p:DebugType=none -p:DebugSymbols=false --nologo -v minimal)
dotnet publish "$REPO_ROOT/tools/netzapretd/netzapretd.csproj" "${PUBLISH_COMMON[@]}" -o "$STAGE"
dotnet publish "$REPO_ROOT/tools/nz/nz.csproj" "${PUBLISH_COMMON[@]}" -o "$STAGE"
dotnet publish "$REPO_ROOT/gui/NetZapret.App/NetZapret.App.csproj" "${PUBLISH_COMMON[@]}" -o "$STAGE"
rm -f "$STAGE/"*.pdb

echo "=== Копирование базовой конфигурации (без личных файлов и секретов) ==="
for f in rules.yaml netzapret.example.json addresses.yaml catalog.yaml catalog.zapret.yaml pin-solutions.yaml; do
    [ -f "$REPO_ROOT/config/$f" ] && cp -f "$REPO_ROOT/config/$f" "$STAGE/config/"
done
cp -f "$REPO_ROOT/config/lists/"*.txt "$STAGE/config/lists/"
[ -f "$REPO_ROOT/config/lists/README.md" ] && cp -f "$REPO_ROOT/config/lists/README.md" "$STAGE/config/lists/"
for d in blobs lua dnscrypt; do
    [ -d "$REPO_ROOT/config/$d" ] && cp -rf "$REPO_ROOT/config/$d" "$STAGE/config/"
done

echo "=== Копирование движков Linux, пресетов, тем и лицензий ==="
for req in "$REPO_ROOT/engines/sing-box/sing-box" "$REPO_ROOT/engines/zapret/exe/nfqws2"; do
    if [ ! -x "$req" ]; then
        echo "Обязательный Linux-движок не найден: $req" >&2
        echo "Сначала выполните: ./tools/linux/setup-engines.sh" >&2
        exit 1
    fi
done
cp -rf "$REPO_ROOT/engines/." "$STAGE/engines/"
rm -rf "$STAGE/engines/zapret/lists/user"

cp -f "$REPO_ROOT/presets/"*.txt "$STAGE/presets/"

for theme in dark light grey tinted violet ocean coffee rose cream; do
    if [ -f "$REPO_ROOT/themes/$theme/theme.json" ]; then
        mkdir -p "$STAGE/themes/$theme"
        cp -f "$REPO_ROOT/themes/$theme/theme.json" "$STAGE/themes/$theme/"
    fi
done
for theme in sloyka1 sloyka2 sloyka3 blissfield fish; do
    if [ -f "$REPO_ROOT/themes/$theme/theme.json" ]; then
        mkdir -p "$STAGE/themes/$theme"
        cp -f "$REPO_ROOT/themes/$theme/theme.json" "$STAGE/themes/$theme/"
        [ -f "$REPO_ROOT/themes/$theme/background.jpg" ] && cp -f "$REPO_ROOT/themes/$theme/background.jpg" "$STAGE/themes/$theme/"
    fi
done
[ -f "$REPO_ROOT/themes/README.md" ] && cp -f "$REPO_ROOT/themes/README.md" "$STAGE/themes/"

cp -f "$REPO_ROOT/mods/catalog.json" "$STAGE/mods/"
[ -f "$REPO_ROOT/mods/README.md" ] && cp -f "$REPO_ROOT/mods/README.md" "$STAGE/mods/"

cp -f "$REPO_ROOT/LICENSE" "$REPO_ROOT/PRIVACY.md" "$STAGE/"
[ -f "$REPO_ROOT/docs/THIRD-PARTY.md" ] && cp -f "$REPO_ROOT/docs/THIRD-PARTY.md" "$STAGE/"
[ -d "$REPO_ROOT/docs/licenses" ] && cp -rf "$REPO_ROOT/docs/licenses/." "$STAGE/licenses/"

install -m 0755 "$SCRIPT_DIR/install.sh" "$STAGE/install.sh"
install -m 0755 "$SCRIPT_DIR/uninstall.sh" "$STAGE/uninstall.sh"
install -m 0644 "$SCRIPT_DIR/netzapretd.service" "$STAGE/netzapretd.service"
install -m 0644 "$SCRIPT_DIR/netzapret.desktop" "$STAGE/netzapret.desktop"

# Последний рубеж защиты от утечки личных файлов и секретов (аналог pack.cmd).
for forbidden in \
    "$STAGE/config/netzapret.json" \
    "$STAGE/config/subscriptions.json" \
    "$STAGE/config/warp.json" \
    "$STAGE/config/rules.user.yaml" \
    "$STAGE/config/dns.user.json" \
    "$STAGE/config/preset-order.json" \
    "$STAGE/config/codeberg.token" \
    "$STAGE/config/mods.json" \
    "$STAGE/config/subscriptions" \
    "$STAGE/config/profiles" \
    "$STAGE/config/lists/own" \
    "$STAGE/runtime" \
    "$STAGE/reports" \
    "$STAGE/engines/zapret/lists/user"; do
    if [ -e "$forbidden" ]; then
        echo "Отказ в упаковке: в $STAGE попал личный файл или каталог: $forbidden" >&2
        exit 1
    fi
done

echo "=== Архивация $ARCHIVE ==="
tar -czf "$ARCHIVE" -C "$DIST_DIR" "$STAGE_NAME"

SIZE_MB="$(du -h "$ARCHIVE" | awk '{print $1}')"
SHA="$(sha256sum "$ARCHIVE" | awk '{print $1}')"
echo ""
echo "Готово: $ARCHIVE ($SIZE_MB)"
echo "SHA256: $SHA"
