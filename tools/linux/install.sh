#!/usr/bin/env bash
# Установка NetZapret в системную раскладку FHS (/opt/netzapret, /etc/netzapret, /run/netzapret, /var/log/netzapret)
# и регистрация systemd-службы netzapretd (для проверки системного режима после dev-тестов).
#
# Использование: sudo ./tools/linux/install.sh

set -euo pipefail

if [ "$EUID" -ne 0 ]; then
    echo "Запустите от root: sudo $0" >&2
    exit 1
fi

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
INSTALL_DIR="/opt/netzapret"
CONFIG_DIR="/etc/netzapret"
LOGS_DIR="/var/log/netzapret"
MODS_DIR="/var/lib/netzapret/mods"

if ! getent group netzapret >/dev/null 2>&1; then
    groupadd --system netzapret
    echo "Создана системная группа netzapret."
fi

mkdir -p "$INSTALL_DIR" "$CONFIG_DIR" "$LOGS_DIR" "$MODS_DIR"

echo "Публикация netzapretd, nz и NetZapret.App в $INSTALL_DIR..."
dotnet publish "$REPO_ROOT/tools/netzapretd/netzapretd.csproj" -c Release -o "$INSTALL_DIR" --nologo -v minimal
dotnet publish "$REPO_ROOT/tools/nz/nz.csproj" -c Release -o "$INSTALL_DIR" --nologo -v minimal
dotnet publish "$REPO_ROOT/gui/NetZapret.App/NetZapret.App.csproj" -c Release -o "$INSTALL_DIR" --nologo -v minimal

if [ -d "$REPO_ROOT/engines" ]; then
    cp -rf "$REPO_ROOT/engines" "$INSTALL_DIR/"
fi
cp -rf "$REPO_ROOT/presets" "$INSTALL_DIR/"

# Базовые конфиги ставим в /etc/netzapret без перезаписи личных файлов пользователя.
for base_file in rules.yaml catalog.yaml addresses.yaml pin-solutions.yaml; do
    if [ -f "$REPO_ROOT/config/$base_file" ]; then
        cp -f "$REPO_ROOT/config/$base_file" "$CONFIG_DIR/$base_file"
    fi
done
for base_dir in lists blobs lua dnscrypt; do
    if [ -d "$REPO_ROOT/config/$base_dir" ]; then
        cp -rf "$REPO_ROOT/config/$base_dir" "$CONFIG_DIR/"
    fi
done

chgrp -R netzapret "$CONFIG_DIR" "$LOGS_DIR" "$MODS_DIR"
chmod -R g+rwX "$CONFIG_DIR" "$LOGS_DIR" "$MODS_DIR"

install -m 0644 "$SCRIPT_DIR/netzapretd.service" /etc/systemd/system/netzapretd.service
systemctl daemon-reload

echo ""
echo "Установка завершена."
if [ -n "${SUDO_USER:-}" ]; then
    echo "Добавьте своего пользователя в группу netzapret (потом перелогиньтесь):"
    echo "  sudo usermod -aG netzapret $SUDO_USER"
fi
echo "Запуск службы:"
echo "  sudo systemctl enable --now netzapretd"
echo "Проверка статуса:"
echo "  /opt/netzapret/nz daemon ping"
echo "  /opt/netzapret/nz status"
