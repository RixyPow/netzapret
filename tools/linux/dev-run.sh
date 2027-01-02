#!/usr/bin/env bash
# Помощник живого тестирования NetZapret на Linux из рабочей копии (переносной режим).
#
# Использование:
#   ./tools/linux/dev-run.sh daemon          # собрать и запустить netzapretd под sudo с автоочисткой nftables при выходе
#   ./tools/linux/dev-run.sh gui             # запустить окно Avalonia 12 от обычного пользователя (без sudo!)
#   ./tools/linux/dev-run.sh nz <команда...> # запустить собранный nz (например: dev-run.sh nz start / status / check youtube.com / stop)
#   ./tools/linux/dev-run.sh emergency-reset # аварийно снять все таблицы nftables NetZapret и остановить движки

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
CMD="${1:-daemon}"
shift || true

DAEMON_BIN="$REPO_ROOT/tools/netzapretd/bin/Release/net10.0/netzapretd"
NZ_BIN="$REPO_ROOT/tools/nz/bin/Release/net10.0/nz"
APP_BIN="$REPO_ROOT/gui/NetZapret.App/bin/Release/net10.0/NetZapret.App"
SOCKET_PATH="$REPO_ROOT/runtime/netzapretd.sock"

emergency_nft_cleanup() {
    if command -v nft >/dev/null 2>&1; then
        sudo nft delete table inet netzapret_desync 2>/dev/null || true
        sudo nft delete table inet netzapret_killswitch 2>/dev/null || true
        sudo nft delete table inet netzapret_dnsguard 2>/dev/null || true
    fi
}

ensure_built() {
    local target="$1"
    if [ ! -x "$target" ]; then
        echo "Собираю NetZapret.sln (Release)..."
        dotnet build "$REPO_ROOT/NetZapret.sln" -c Release --nologo -v minimal
    fi
}

case "$CMD" in
    daemon)
        echo "=== Сборка NetZapret.sln (Release) ==="
        dotnet build "$REPO_ROOT/NetZapret.sln" -c Release --nologo -v minimal

        if [ ! -x "$REPO_ROOT/engines/sing-box/sing-box" ] && [ ! -x "$REPO_ROOT/engines/zapret/exe/nfqws2" ]; then
            echo "В engines/ нет движков. Сначала выполните: ./tools/linux/setup-engines.sh" >&2
            exit 1
        fi

        mkdir -p "$REPO_ROOT/runtime" "$REPO_ROOT/logs"
        USER_GROUP="$(id -gn)"
        DOTNET_ROOT_VAL="${DOTNET_ROOT:-$(dirname "$(readlink -f "$(command -v dotnet)")")}"

        cleanup_daemon() {
            echo ""
            echo "=== Остановка netzapretd и страховочная очистка таблиц nftables ==="
            emergency_nft_cleanup
            echo "Таблицы netzapret_desync / netzapret_killswitch / netzapret_dnsguard сняты."
        }
        trap cleanup_daemon EXIT

        echo "=== Запуск netzapretd (portable) под sudo ==="
        echo "Сокет: $SOCKET_PATH (группа: $USER_GROUP, права: 0660)"
        echo "В другом терминале БЕЗ sudo запускайте:"
        echo "  ./tools/linux/dev-run.sh nz status"
        echo "  ./tools/linux/dev-run.sh nz start"
        echo "  ./tools/linux/dev-run.sh gui"
        echo "Для остановки нажмите Ctrl+C."
        echo ""

        # Меняем группу сокета сразу после его появления, чтобы обычный пользователь
        # (nz и NetZapret.App без sudo) мог подключаться к сокету с правами 0660.
        (
            for _ in $(seq 1 60); do
                if [ -S "$SOCKET_PATH" ]; then
                    sudo chgrp "$USER_GROUP" "$SOCKET_PATH" 2>/dev/null || true
                    sudo chmod 0660 "$SOCKET_PATH" 2>/dev/null || true
                    break
                fi
                sleep 0.2
            done
        ) &
        CHGRP_PID=$!

        set +e
        sudo env \
            DOTNET_ROOT="$DOTNET_ROOT_VAL" \
            NETZAPRET_PORTABLE=1 \
            NETZAPRET_PROGRAM_DIR="$REPO_ROOT" \
            NETZAPRET_SOCKET="$SOCKET_PATH" \
            "$DAEMON_BIN" --portable --socket "$SOCKET_PATH" --socket-mode 0660 "$@"
        RC=$?
        set -e

        kill "$CHGRP_PID" 2>/dev/null || true
        wait "$CHGRP_PID" 2>/dev/null || true
        exit "$RC"
        ;;

    gui)
        if [ "$EUID" -eq 0 ]; then
            echo "Не запускайте графическое окно NetZapret.App под root/sudo — Wayland/X11 и трей работают от обычного пользователя." >&2
            exit 1
        fi
        if [ ! -x "$APP_BIN" ]; then
            echo "Собираю gui/NetZapret.App.sln (Release)..."
            dotnet build "$REPO_ROOT/gui/NetZapret.App.sln" -c Release --nologo -v minimal
        fi
        cd "$REPO_ROOT"
        exec env \
            NETZAPRET_PORTABLE=1 \
            NETZAPRET_PROGRAM_DIR="$REPO_ROOT" \
            NETZAPRET_SOCKET="$SOCKET_PATH" \
            "$APP_BIN" "$@"
        ;;

    nz)
        ensure_built "$NZ_BIN"
        cd "$REPO_ROOT"
        exec env \
            NETZAPRET_PORTABLE=1 \
            NETZAPRET_PROGRAM_DIR="$REPO_ROOT" \
            NETZAPRET_SOCKET="$SOCKET_PATH" \
            "$NZ_BIN" "$@"
        ;;

    emergency-reset)
        echo "Снимаю все таблицы nftables NetZapret и останавливаю движки..."
        if [ -x "$NZ_BIN" ] && [ -S "$SOCKET_PATH" ]; then
            NETZAPRET_PORTABLE=1 NETZAPRET_PROGRAM_DIR="$REPO_ROOT" NETZAPRET_SOCKET="$SOCKET_PATH" \
                "$NZ_BIN" stop --no-wait 2>/dev/null || true
        fi
        sudo pkill -TERM -x nfqws2 2>/dev/null || true
        sudo pkill -TERM -x sing-box 2>/dev/null || true
        emergency_nft_cleanup
        echo "Готово: таблицы nftables сняты."
        ;;

    -h|--help)
        sed -n '2,8p' "$0"
        ;;

    *)
        echo "Неизвестная команда: $CMD (ожидается daemon | gui | nz | emergency-reset)." >&2
        exit 2
        ;;
esac
