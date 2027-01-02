#!/usr/bin/env bash
# Установка NetZapret в системную раскладку FHS:
#   /opt/netzapret           — бинарники, движки, пресеты, встроенные темы
#   /etc/netzapret           — базовые и пользовательские настройки (личные файлы не затираются)
#   /run/netzapret           — Unix-сокет netzapretd.sock и временные runtime-файлы
#   /var/log/netzapret       — журналы работы
#   /var/lib/netzapret/mods  — установленные моды
#
# Использование:
#   sudo ./install.sh                  # из распакованного архива NetZapret-linux-x64.tar.gz ИЛИ из корня git-репозитория
#   sudo ./install.sh --from-dir /path # установить готовые бинарники из указанного каталога (без dotnet SDK)

set -euo pipefail

if [ "$EUID" -ne 0 ]; then
    echo "Запустите от root: sudo $0" >&2
    exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
FROM_DIR=""

while [ "$#" -gt 0 ]; do
    case "$1" in
        --from-dir)
            if [ "$#" -lt 2 ] || [ -z "$2" ]; then
                echo "Ключу --from-dir требуется путь к каталогу с готовыми файлами." >&2
                exit 2
            fi
            FROM_DIR="$(cd "$2" && pwd)"
            shift 2
            ;;
        -h|--help)
            sed -n '2,12p' "$0"
            exit 0
            ;;
        *)
            echo "Неизвестный аргумент: $1" >&2
            exit 2
            ;;
    esac
done

INSTALL_DIR="/opt/netzapret"
CONFIG_DIR="/etc/netzapret"
LOGS_DIR="/var/log/netzapret"
MODS_DIR="/var/lib/netzapret/mods"

# Определяем режим: готовый релизный пакет (--from-dir или бинарники рядом со скриптом) либо сборка из исходников.
SOURCE_MODE=0
STAGE_DIR=""
if [ -n "$FROM_DIR" ]; then
    STAGE_DIR="$FROM_DIR"
elif [ -x "$SCRIPT_DIR/netzapretd" ] && [ -x "$SCRIPT_DIR/nz" ]; then
    STAGE_DIR="$SCRIPT_DIR"
else
    REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
    if [ ! -f "$REPO_ROOT/NetZapret.sln" ]; then
        echo "Не найдены ни готовые бинарники рядом со скриптом, ни NetZapret.sln в $REPO_ROOT." >&2
        exit 1
    fi
    SOURCE_MODE=1
    STAGE_DIR="$REPO_ROOT"
fi

if ! getent group netzapret >/dev/null 2>&1; then
    groupadd --system netzapret
    echo "Создана системная группа netzapret."
fi

# Если служба уже работала, мягко останавливаем перед заменой бинарников.
WAS_ACTIVE=0
if command -v systemctl >/dev/null 2>&1 && systemctl is-active --quiet netzapretd 2>/dev/null; then
    WAS_ACTIVE=1
    echo "Останавливаю работающую службу netzapretd перед обновлением..."
    systemctl stop netzapretd || true
fi

mkdir -p "$INSTALL_DIR" "$CONFIG_DIR" "$LOGS_DIR" "$MODS_DIR" "$INSTALL_DIR/mods" "$INSTALL_DIR/themes"

if [ "$SOURCE_MODE" = "1" ]; then
    echo "Публикация netzapretd, nz и NetZapret.App из исходников в $INSTALL_DIR..."
    dotnet publish "$STAGE_DIR/tools/netzapretd/netzapretd.csproj" -c Release -o "$INSTALL_DIR" --nologo -v minimal
    dotnet publish "$STAGE_DIR/tools/nz/nz.csproj" -c Release -o "$INSTALL_DIR" --nologo -v minimal
    dotnet publish "$STAGE_DIR/gui/NetZapret.App/NetZapret.App.csproj" -c Release -o "$INSTALL_DIR" --nologo -v minimal
else
    echo "Копирую готовые бинарники из $STAGE_DIR в $INSTALL_DIR..."
    # Копируем содержимое готового пакета (кроме личных конфигов, если вдруг попали).
    for item in "$STAGE_DIR"/*; do
        base="$(basename "$item")"
        case "$base" in
            config|install.sh|netzapretd.service|netzapret.desktop|runtime|reports|logs)
                continue
                ;;
        esac
        cp -rf "$item" "$INSTALL_DIR/"
    done
fi

if [ "$SOURCE_MODE" = "1" ]; then
    if [ -d "$STAGE_DIR/engines" ]; then
        cp -rf "$STAGE_DIR/engines" "$INSTALL_DIR/"
    fi
    if [ -d "$STAGE_DIR/presets" ]; then
        cp -rf "$STAGE_DIR/presets" "$INSTALL_DIR/"
    fi

    # Только поставляемые темы (как в pack.cmd — личные темы из рабочей копии не попадают).
    for theme in dark light grey tinted violet ocean coffee rose cream; do
        if [ -f "$STAGE_DIR/themes/$theme/theme.json" ]; then
            mkdir -p "$INSTALL_DIR/themes/$theme"
            cp -f "$STAGE_DIR/themes/$theme/theme.json" "$INSTALL_DIR/themes/$theme/"
        fi
    done
    for theme in sloyka1 sloyka2 sloyka3 blissfield fish; do
        if [ -f "$STAGE_DIR/themes/$theme/theme.json" ]; then
            mkdir -p "$INSTALL_DIR/themes/$theme"
            cp -f "$STAGE_DIR/themes/$theme/theme.json" "$INSTALL_DIR/themes/$theme/"
            [ -f "$STAGE_DIR/themes/$theme/background.jpg" ] && cp -f "$STAGE_DIR/themes/$theme/background.jpg" "$INSTALL_DIR/themes/$theme/"
        fi
    done
    [ -f "$STAGE_DIR/themes/README.md" ] && cp -f "$STAGE_DIR/themes/README.md" "$INSTALL_DIR/themes/"

    [ -f "$STAGE_DIR/mods/catalog.json" ] && cp -f "$STAGE_DIR/mods/catalog.json" "$INSTALL_DIR/mods/"
    [ -f "$STAGE_DIR/mods/README.md" ] && cp -f "$STAGE_DIR/mods/README.md" "$INSTALL_DIR/mods/"
    [ -f "$STAGE_DIR/LICENSE" ] && cp -f "$STAGE_DIR/LICENSE" "$INSTALL_DIR/"
    [ -f "$STAGE_DIR/PRIVACY.md" ] && cp -f "$STAGE_DIR/PRIVACY.md" "$INSTALL_DIR/"
    [ -f "$STAGE_DIR/docs/THIRD-PARTY.md" ] && cp -f "$STAGE_DIR/docs/THIRD-PARTY.md" "$INSTALL_DIR/"
    if [ -d "$STAGE_DIR/docs/licenses" ]; then
        mkdir -p "$INSTALL_DIR/licenses"
        cp -rf "$STAGE_DIR/docs/licenses/." "$INSTALL_DIR/licenses/"
    fi
fi

# Гарантируем права на исполнение бинарников и движков.
for bin in \
    "$INSTALL_DIR/netzapretd" \
    "$INSTALL_DIR/nz" \
    "$INSTALL_DIR/NetZapret.App" \
    "$INSTALL_DIR/engines/sing-box/sing-box" \
    "$INSTALL_DIR/engines/zapret/exe/nfqws2" \
    "$INSTALL_DIR/engines/dnscrypt/dnscrypt-proxy" \
    "$INSTALL_DIR/engines/tg-ws-proxy/tg-ws-proxy"; do
    [ -f "$bin" ] && chmod 0755 "$bin"
done

# Базовые конфиги ставим в /etc/netzapret без перезаписи личных файлов пользователя.
CONFIG_SRC="$STAGE_DIR/config"
if [ -d "$CONFIG_SRC" ]; then
    for base_file in rules.yaml catalog.yaml catalog.zapret.yaml addresses.yaml pin-solutions.yaml netzapret.example.json; do
        if [ -f "$CONFIG_SRC/$base_file" ]; then
            cp -f "$CONFIG_SRC/$base_file" "$CONFIG_DIR/$base_file"
        fi
    done
    for base_dir in lists blobs lua dnscrypt; do
        if [ -d "$CONFIG_SRC/$base_dir" ]; then
            mkdir -p "$CONFIG_DIR/$base_dir"
            # Копируем заводские файлы в lists/, не трогая пользовательский lists/own/.
            if [ "$base_dir" = "lists" ]; then
                for f in "$CONFIG_SRC/lists/"*.txt "$CONFIG_SRC/lists/README.md"; do
                    [ -f "$f" ] && cp -f "$f" "$CONFIG_DIR/lists/"
                done
            else
                cp -rf "$CONFIG_SRC/$base_dir/." "$CONFIG_DIR/$base_dir/"
            fi
        fi
    done
fi

# Ставим uninstall.sh, .desktop и симлинки в /usr/local/bin.
UNINSTALL_SRC="$SCRIPT_DIR/uninstall.sh"
[ -f "$STAGE_DIR/uninstall.sh" ] && UNINSTALL_SRC="$STAGE_DIR/uninstall.sh"
if [ -f "$UNINSTALL_SRC" ]; then
    install -m 0755 "$UNINSTALL_SRC" "$INSTALL_DIR/uninstall.sh"
fi

DESKTOP_SRC="$SCRIPT_DIR/netzapret.desktop"
[ -f "$STAGE_DIR/netzapret.desktop" ] && DESKTOP_SRC="$STAGE_DIR/netzapret.desktop"
if [ -f "$DESKTOP_SRC" ] && [ -d /usr/share/applications ]; then
    install -m 0644 "$DESKTOP_SRC" /usr/share/applications/netzapret.desktop
fi

ln -sf "$INSTALL_DIR/nz" /usr/local/bin/nz
if [ -x "$INSTALL_DIR/NetZapret.App" ]; then
    ln -sf "$INSTALL_DIR/NetZapret.App" /usr/local/bin/netzapret
fi

# Настраиваем права каталогов: /opt/netzapret — 0755 (читаемо для nobody/netzapret),
# /etc/netzapret, /var/log/netzapret, /var/lib/netzapret/mods — группа netzapret с setgid.
chmod -R a+rX "$INSTALL_DIR"
chgrp -R netzapret "$CONFIG_DIR" "$LOGS_DIR" "$MODS_DIR"
chmod -R g+rwX "$CONFIG_DIR" "$LOGS_DIR" "$MODS_DIR"
chmod g+s "$CONFIG_DIR" "$LOGS_DIR" "$MODS_DIR"

UNIT_SRC="$SCRIPT_DIR/netzapretd.service"
[ -f "$STAGE_DIR/netzapretd.service" ] && UNIT_SRC="$STAGE_DIR/netzapretd.service"
install -m 0644 "$UNIT_SRC" /etc/systemd/system/netzapretd.service

if command -v systemctl >/dev/null 2>&1; then
    systemctl daemon-reload
    if [ "$WAS_ACTIVE" = "1" ]; then
        systemctl start netzapretd
    fi
fi

echo ""
echo "Установка завершена ($INSTALL_DIR)."
if [ -n "${SUDO_USER:-}" ]; then
    echo "Добавьте пользователя в группу netzapret (потом перелогиньтесь или выполните newgrp netzapret):"
    echo "  sudo usermod -aG netzapret $SUDO_USER"
fi
echo "Запуск службы:"
echo "  sudo systemctl enable --now netzapretd"
echo "Проверка:"
echo "  nz daemon ping"
echo "  nz doctor"
echo "Удаление:"
echo "  sudo $INSTALL_DIR/uninstall.sh"
