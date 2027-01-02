#!/usr/bin/env bash
# Удаление системной FHS-установки NetZapret на Linux.
#
# Использование:
#   sudo /opt/netzapret/uninstall.sh          # удалить программу и службу, сохранив настройки в /etc/netzapret
#   sudo /opt/netzapret/uninstall.sh --purge  # удалить также /etc/netzapret, /var/log/netzapret и /var/lib/netzapret

set -euo pipefail

if [ "$EUID" -ne 0 ]; then
    echo "Запустите от root: sudo $0" >&2
    exit 1
fi

PURGE=0
for arg in "$@"; do
    case "$arg" in
        --purge) PURGE=1 ;;
        -h|--help)
            sed -n '2,6p' "$0"
            exit 0
            ;;
        *)
            echo "Неизвестный аргумент: $arg" >&2
            exit 2
            ;;
    esac
done

echo "Останавливаю службу netzapretd..."
if command -v systemctl >/dev/null 2>&1; then
    systemctl disable --now netzapretd 2>/dev/null || true
fi

if [ -f /etc/systemd/system/netzapretd.service ]; then
    rm -f /etc/systemd/system/netzapretd.service
    command -v systemctl >/dev/null 2>&1 && systemctl daemon-reload || true
fi

# Страховочно снимаем таблицы nftables, чтобы сеть не оставалась заблокированной.
if command -v nft >/dev/null 2>&1; then
    nft delete table inet netzapret_desync 2>/dev/null || true
    nft delete table inet netzapret_killswitch 2>/dev/null || true
    nft delete table inet netzapret_dnsguard 2>/dev/null || true
fi

rm -f /usr/local/bin/nz /usr/local/bin/netzapret /usr/share/applications/netzapret.desktop
rm -rf /opt/netzapret /run/netzapret

if [ "$PURGE" = "1" ]; then
    echo "Удаляю настройки, журналы и моды (--purge)..."
    rm -rf /etc/netzapret /var/log/netzapret /var/lib/netzapret
else
    echo "Личные настройки сохранены в /etc/netzapret (для полного удаления запустите с --purge)."
fi

echo "NetZapret удалён."
