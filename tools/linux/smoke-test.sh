#!/usr/bin/env bash
# Безопасный предпрогон NetZapret на Linux без изменения живой сети и системного фаервола.
# Проверяет сборку, автотесты Core + Avalonia Headless, перевод пресета для nfqws2,
# синтаксис таблиц nftables (`nft -c -f -`) и живой обмен по Unix-сокету между netzapretd и nz.
#
# Использование:
#   ./tools/linux/smoke-test.sh              # полный безопасный прогон
#   ./tools/linux/smoke-test.sh --skip-tests # пропустить dotnet test (быстрая проверка движков и IPC)

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
SKIP_TESTS=0

for arg in "$@"; do
    case "$arg" in
        --skip-tests) SKIP_TESTS=1 ;;
        -h|--help)
            sed -n '2,8p' "$0"
            exit 0
            ;;
        *)
            echo "Неизвестный аргумент: $arg" >&2
            exit 2
            ;;
    esac
done

cd "$REPO_ROOT"

echo "=== [1/5] Проверка синтаксиса shell-скриптов ==="
for sh_file in "$REPO_ROOT/tools/linux/"*.sh; do
    bash -n "$sh_file"
    echo "  [OK] $(basename "$sh_file")"
done

echo ""
echo "=== [2/5] Сборка NetZapret.sln и gui/NetZapret.App.sln (Release -warnaserror) ==="
dotnet build "$REPO_ROOT/NetZapret.sln" -c Release -warnaserror --nologo -v minimal
dotnet build "$REPO_ROOT/gui/NetZapret.App.sln" -c Release -warnaserror --nologo -v minimal

if [ "$SKIP_TESTS" = "0" ]; then
    echo ""
    echo "=== [3/5] Прогон кроссплатформенных тестов Core + Avalonia Headless ==="
    dotnet test "$REPO_ROOT/NetZapret.sln" -c Release --no-build --nologo
    dotnet test "$REPO_ROOT/gui/NetZapret.App.sln" -c Release --no-build --nologo
else
    echo ""
    echo "=== [3/5] Прогон тестов пропущен (--skip-tests) ==="
fi

DAEMON_BIN="$REPO_ROOT/tools/netzapretd/bin/Release/net10.0/netzapretd"
NZ_BIN="$REPO_ROOT/tools/nz/bin/Release/net10.0/nz"

echo ""
echo "=== [4/5] Самопроверка Linux-слоя (движки, nfqws2 --dry-run, nft -c) ==="
if [ "$EUID" -ne 0 ] && command -v sudo >/dev/null 2>&1; then
    echo "  (Подсказка: для полной проверки ядром через nft -c можно запустить: sudo NETZAPRET_PORTABLE=1 NETZAPRET_PROGRAM_DIR=\"$REPO_ROOT\" \"$DAEMON_BIN\" --check-linux --portable)"
fi
NETZAPRET_PORTABLE=1 NETZAPRET_PROGRAM_DIR="$REPO_ROOT" "$DAEMON_BIN" --check-linux --portable

echo ""
echo "=== [5/5] Живой обмен по Unix Domain Socket (netzapretd <-> nz) без root ==="
SMOKE_SOCK="/tmp/netzapret-smoke-$$.sock"
SMOKE_LOG="/tmp/netzapret-smoke-$$.log"
DAEMON_PID=""

cleanup() {
    if [ -n "$DAEMON_PID" ] && kill -0 "$DAEMON_PID" 2>/dev/null; then
        kill -TERM "$DAEMON_PID" 2>/dev/null || true
        wait "$DAEMON_PID" 2>/dev/null || true
    fi
    rm -f "$SMOKE_SOCK" "$SMOKE_LOG"
}
trap cleanup EXIT

NETZAPRET_PORTABLE=1 NETZAPRET_PROGRAM_DIR="$REPO_ROOT" \
    "$DAEMON_BIN" --portable --socket "$SMOKE_SOCK" --socket-mode 0600 >"$SMOKE_LOG" 2>&1 &
DAEMON_PID=$!

for _ in $(seq 1 40); do
    if [ -S "$SMOKE_SOCK" ]; then
        break
    fi
    sleep 0.15
done

if [ ! -S "$SMOKE_SOCK" ]; then
    echo "  [FAIL] netzapretd не открыл Unix-сокет $SMOKE_SOCK:" >&2
    cat "$SMOKE_LOG" >&2 || true
    exit 1
fi

NETZAPRET_PORTABLE=1 NETZAPRET_PROGRAM_DIR="$REPO_ROOT" NETZAPRET_SOCKET="$SMOKE_SOCK" \
    "$NZ_BIN" daemon ping

NETZAPRET_PORTABLE=1 NETZAPRET_PROGRAM_DIR="$REPO_ROOT" NETZAPRET_SOCKET="$SMOKE_SOCK" \
    "$NZ_BIN" daemon stop

wait "$DAEMON_PID" || true
DAEMON_PID=""

if [ -e "$SMOKE_SOCK" ]; then
    echo "  [FAIL] Файл сокета $SMOKE_SOCK остался на диске после остановки демона." >&2
    exit 1
fi

echo "  [OK] Сокет закрыт и удалён чисто."
echo ""
echo "=== ВСЕ ПРОВЕРКИ SMOKE-TEST ПРОЙДЕНЫ ==="
