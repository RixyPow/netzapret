#!/usr/bin/env bash
# Загрузка Linux-движков и раскладка общих файлов Zapret (списки, Lua, блобы) в engines/.
# Использование:
#   ./tools/linux/setup-engines.sh              # скачать недостающие движки и обновить оверлеи
#   ./tools/linux/setup-engines.sh --check-only # только проверить окружение и наличие файлов
#   ./tools/linux/setup-engines.sh --force      # перекачать движки заново

set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
ENGINES_DIR="$REPO_ROOT/engines"

# Актуальные версии Linux-релизов (сверено по GitHub Releases 2027-01-02).
SINGBOX_TAG="${SINGBOX_TAG:-v1.14.10-extended-2.7.6}"
SINGBOX_VER="${SINGBOX_TAG#v}"
ZAPRET2_TAG="${ZAPRET2_TAG:-v1.0.9}"
DNSCRYPT_VER="${DNSCRYPT_VER:-2.1.22}"
TGPROXY_TAG="${TGPROXY_TAG:-v2.9.1}"

CHECK_ONLY=0
FORCE=0

for arg in "$@"; do
    case "$arg" in
        --check-only) CHECK_ONLY=1 ;;
        --force) FORCE=1 ;;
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

ARCH="$(uname -m)"
case "$ARCH" in
    x86_64|amd64)
        SB_ARCH="amd64"
        Z2_ARCH="linux-x86_64"
        DC_ARCH="linux_x86_64"
        TG_ARCH="x86_64-unknown-linux-musl"
        ;;
    aarch64|arm64)
        SB_ARCH="arm64"
        Z2_ARCH="linux-arm64"
        DC_ARCH="linux_arm64"
        TG_ARCH="aarch64-unknown-linux-musl"
        ;;
    *)
        echo "Неподдерживаемая архитектура: $ARCH (нужна x86_64 или aarch64)." >&2
        exit 1
        ;;
esac

echo "=== NetZapret Linux: проверка окружения ($ARCH) ==="
echo "Репозиторий: $REPO_ROOT"

check_cmd() {
    local name="$1"
    local required="$2"
    if command -v "$name" >/dev/null 2>&1; then
        echo "  [OK]   $name -> $(command -v "$name")"
    elif [ "$required" = "1" ]; then
        echo "  [FAIL] $name не найден"
        MISSING_REQUIRED=1
    else
        echo "  [WARN] $name не найден (необязательно)"
    fi
}

MISSING_REQUIRED=0
check_cmd dotnet 1
check_cmd nft 1
check_cmd curl 1
check_cmd tar 1
check_cmd ip 0

if command -v dotnet >/dev/null 2>&1; then
    DOTNET_VER="$(dotnet --version 2>/dev/null || true)"
    echo "  [INFO] dotnet SDK: ${DOTNET_VER:-неизвестно}"
    case "$DOTNET_VER" in
        10.*) ;;
        *)
            echo "  [WARN] Ожидается .NET 10 SDK (текущий: ${DOTNET_VER:-нет})."
            ;;
    esac
fi

if ldconfig -p 2>/dev/null | grep -qi libmsquic; then
    echo "  [OK]   libmsquic установлен (QUIC-пробы активны)"
else
    echo "  [WARN] libmsquic не найден — QUIC-пробы в BlockCheck будут пропущены (не мешает десинку и туннелю)"
fi

if [ "$CHECK_ONLY" = "1" ]; then
    echo ""
    echo "=== Проверка файлов в engines/ ==="
    for bin in \
        "$ENGINES_DIR/sing-box/sing-box" \
        "$ENGINES_DIR/zapret/exe/nfqws2" \
        "$ENGINES_DIR/dnscrypt/dnscrypt-proxy" \
        "$ENGINES_DIR/tg-ws-proxy/tg-ws-proxy"; do
        if [ -x "$bin" ]; then
            echo "  [OK]   $bin"
        else
            echo "  [MISS] $bin"
        fi
    done
    exit "$MISSING_REQUIRED"
fi

if [ "$MISSING_REQUIRED" = "1" ]; then
    echo "Установите недостающие обязательные инструменты и повторите запуск." >&2
    exit 1
fi

TMP_DIR="$(mktemp -d "${TMPDIR:-/tmp}/netzapret-engines.XXXXXX")"
trap 'rm -rf "$TMP_DIR"' EXIT

download() {
    local url="$1"
    local out="$2"
    echo "  -> Скачиваю $url"
    curl -fL --retry 3 --retry-delay 2 --connect-timeout 15 -o "$out" "$url"
}

mkdir -p \
    "$ENGINES_DIR/sing-box" \
    "$ENGINES_DIR/zapret/exe" \
    "$ENGINES_DIR/zapret/lists" \
    "$ENGINES_DIR/zapret/lua" \
    "$ENGINES_DIR/zapret/bin" \
    "$ENGINES_DIR/dnscrypt" \
    "$ENGINES_DIR/tg-ws-proxy"

echo ""
echo "=== 1/5 Раскладка общих файлов Zapret (vendor/zapret-gui + наши nz-*) ==="
VENDOR_ZAPRET="$REPO_ROOT/vendor/zapret-gui"
for sub in lists lua bin; do
    if [ -d "$VENDOR_ZAPRET/$sub" ]; then
        cp -rf "$VENDOR_ZAPRET/$sub/." "$ENGINES_DIR/zapret/$sub/"
    fi
done

if [ -d "$REPO_ROOT/config/lists" ]; then
    for f in "$REPO_ROOT/config/lists/"*.txt; do
        [ -f "$f" ] || continue
        cp -f "$f" "$ENGINES_DIR/zapret/lists/nz-$(basename "$f")"
    done
fi

if [ -d "$REPO_ROOT/config/blobs" ]; then
    for f in "$REPO_ROOT/config/blobs/"*.bin; do
        [ -f "$f" ] || continue
        cp -f "$f" "$ENGINES_DIR/zapret/bin/nz-$(basename "$f")"
    done
fi

if [ -d "$REPO_ROOT/config/lua" ]; then
    for f in "$REPO_ROOT/config/lua/"*.lua; do
        [ -f "$f" ] || continue
        cp -f "$f" "$ENGINES_DIR/zapret/lua/nz-$(basename "$f")"
    done
fi

if [ -d "$REPO_ROOT/config/dnscrypt" ]; then
    cp -f "$REPO_ROOT/config/dnscrypt/"* "$ENGINES_DIR/dnscrypt/" 2>/dev/null || true
fi
echo "  [OK] Оверлеи Zapret и списки dnscrypt обновлены."

echo ""
echo "=== 2/5 sing-box extended ($SINGBOX_TAG) ==="
SB_BIN="$ENGINES_DIR/sing-box/sing-box"
if [ "$FORCE" = "1" ] || [ ! -x "$SB_BIN" ]; then
    SB_ASSET="sing-box-${SINGBOX_VER}-linux-${SB_ARCH}.tar.gz"
    SB_URL="https://github.com/shtorm-7/sing-box-extended/releases/download/${SINGBOX_TAG}/${SB_ASSET}"
    download "$SB_URL" "$TMP_DIR/sing-box.tar.gz"
    mkdir -p "$TMP_DIR/sing-box"
    tar -xzf "$TMP_DIR/sing-box.tar.gz" -C "$TMP_DIR/sing-box"
    FOUND_SB="$(find "$TMP_DIR/sing-box" -type f -name sing-box | head -n 1)"
    if [ -z "$FOUND_SB" ]; then
        echo "  [FAIL] Файл sing-box не найден внутри архива." >&2
        exit 1
    fi
    cp -f "$FOUND_SB" "$SB_BIN"
    chmod +x "$SB_BIN"
    FOUND_SB_LIC="$(find "$TMP_DIR/sing-box" -type f -iname 'LICENSE*' | head -n 1 || true)"
    [ -n "$FOUND_SB_LIC" ] && cp -f "$FOUND_SB_LIC" "$ENGINES_DIR/sing-box/LICENSE"
fi
echo "  [OK] $SB_BIN ($("$SB_BIN" version | head -n 1))"

echo ""
echo "=== 3/5 nfqws2 (bol-van/zapret2 $ZAPRET2_TAG) ==="
NFQ_BIN="$ENGINES_DIR/zapret/exe/nfqws2"
if [ "$FORCE" = "1" ] || [ ! -x "$NFQ_BIN" ]; then
    Z2_URL="https://github.com/bol-van/zapret2/releases/download/${ZAPRET2_TAG}/zapret2-${ZAPRET2_TAG}.tar.gz"
    download "$Z2_URL" "$TMP_DIR/zapret2.tar.gz"
    mkdir -p "$TMP_DIR/zapret2"
    tar -xzf "$TMP_DIR/zapret2.tar.gz" -C "$TMP_DIR/zapret2"
    FOUND_NFQ="$(find "$TMP_DIR/zapret2" -type f -path "*/binaries/${Z2_ARCH}/nfqws2" | head -n 1)"
    if [ -z "$FOUND_NFQ" ]; then
        echo "  [FAIL] Файл binaries/${Z2_ARCH}/nfqws2 не найден в архиве zapret2." >&2
        exit 1
    fi
    cp -f "$FOUND_NFQ" "$NFQ_BIN"
    chmod +x "$NFQ_BIN"
fi
echo "  [OK] $NFQ_BIN"

echo ""
echo "=== 4/5 dnscrypt-proxy ($DNSCRYPT_VER, опционально) ==="
DC_BIN="$ENGINES_DIR/dnscrypt/dnscrypt-proxy"
if [ "$FORCE" = "1" ] || [ ! -x "$DC_BIN" ]; then
    DC_URL="https://github.com/DNSCrypt/dnscrypt-proxy/releases/download/${DNSCRYPT_VER}/dnscrypt-proxy-${DC_ARCH}-${DNSCRYPT_VER}.tar.gz"
    if download "$DC_URL" "$TMP_DIR/dnscrypt.tar.gz"; then
        mkdir -p "$TMP_DIR/dnscrypt"
        tar -xzf "$TMP_DIR/dnscrypt.tar.gz" -C "$TMP_DIR/dnscrypt"
        FOUND_DC="$(find "$TMP_DIR/dnscrypt" -type f -name dnscrypt-proxy | head -n 1)"
        if [ -n "$FOUND_DC" ]; then
            cp -f "$FOUND_DC" "$DC_BIN"
            chmod +x "$DC_BIN"
            echo "  [OK] $DC_BIN"
        fi
    else
        echo "  [WARN] Не удалось скачать dnscrypt-proxy (необязательно для базового теста)."
    fi
else
    echo "  [OK] $DC_BIN (уже установлен)"
fi

echo ""
echo "=== 5/5 tg-ws-proxy ($TGPROXY_TAG, опционально) ==="
TG_BIN="$ENGINES_DIR/tg-ws-proxy/tg-ws-proxy"
if [ "$FORCE" = "1" ] || [ ! -x "$TG_BIN" ]; then
    TG_URL="https://github.com/valnesfjord/tg-ws-proxy-rs/releases/download/${TGPROXY_TAG}/tg-ws-proxy-${TG_ARCH}.tar.gz"
    if download "$TG_URL" "$TMP_DIR/tg-ws-proxy.tar.gz"; then
        mkdir -p "$TMP_DIR/tg-ws-proxy"
        tar -xzf "$TMP_DIR/tg-ws-proxy.tar.gz" -C "$TMP_DIR/tg-ws-proxy"
        FOUND_TG="$(find "$TMP_DIR/tg-ws-proxy" -type f -name tg-ws-proxy | head -n 1)"
        if [ -n "$FOUND_TG" ]; then
            cp -f "$FOUND_TG" "$TG_BIN"
            chmod +x "$TG_BIN"
            echo "  [OK] $TG_BIN"
        fi
    else
        echo "  [WARN] Не удалось скачать tg-ws-proxy (необязательно для базового теста)."
    fi
else
    echo "  [OK] $TG_BIN (уже установлен)"
fi

echo ""
echo "Готово! Движки лежат в $ENGINES_DIR."
echo "Следующий шаг: ./tools/linux/smoke-test.sh"
