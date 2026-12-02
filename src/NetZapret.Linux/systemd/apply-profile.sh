#!/usr/bin/env bash
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 077

usage() {
    printf 'Использование: sudo bash systemd/apply-profile.sh PROFILE_JSON\n' >&2
    printf 'Для сборки пакета: bash systemd/apply-profile.sh --destdir DIR PROFILE_JSON\n' >&2
    exit 2
}

fail() {
    printf '%s\n' "$*" >&2
    exit 1
}

if [[ -n ${PKEXEC_UID-} && ( $# -ne 1 || ${1-} != --stdin ) ]]; then
    fail "Для запуска через pkexec профиль передаётся через стандартный ввод."
fi

root=
if [[ ${1-} == --destdir ]]; then
    [[ $# -eq 3 && -d $2 ]] || usage
    root=$(realpath -e -- "$2")
    [[ $root != / ]] || fail "Каталог --destdir должен находиться вне корня системы."
    shift 2
fi
[[ $# -eq 1 && ( $1 == --stdin || $1 != --* ) ]] || usage
[[ -n $root || $EUID -eq 0 ]] || fail "Для изменения профиля требуются права администратора."

profile=
if [[ $1 != --stdin ]]; then
    profile=$(realpath -e -- "$1") || fail "Файл профиля не найден."
    [[ -f $profile && -r $profile ]] || fail "Выберите читаемый файл профиля."
fi

production_engine=/usr/libexec/netzapret
config_dir="$root/etc/netzapret"
engine_dir="$root$production_engine"
plan="$config_dir/service.json"
unit="$root/etc/systemd/system/netzapret.service"
if [[ ! -e $unit && ! -L $unit ]]; then
    unit="$root/usr/lib/systemd/system/netzapret.service"
fi
for target in "$config_dir" "$engine_dir" "$plan" "$unit"; do
    [[ ! -L $target ]] || fail "Путь установки не должен быть символьной ссылкой: $target."
    if [[ -n $root && $(realpath -m -- "$target") != "$root/"* ]]; then
        fail "Путь установки выходит за пределы --destdir."
    fi
done
[[ -d $config_dir && ( ! -e $plan || -f $plan ) && -f $unit && -x $engine_dir/netzapret-linux ]] ||
    fail "Сначала установите службу NetZapret."
if [[ -z $root ]]; then
    [[ $(stat -c '%u:%a' -- "$config_dir") == 0:700 ]] ||
        fail "Для обновления каталог /etc/netzapret должен принадлежать root и иметь права 0700."
fi

require_stopped() {
    if [[ -z $root ]]; then
        local state
        state=$(systemctl show --property=ActiveState --value netzapret.service) ||
            fail "Не удалось проверить статус службы NetZapret."
        [[ $state == inactive || $state == failed ]] || fail "Остановите службу перед заменой профиля."
    fi
}

require_stopped
exec {lock_fd}>"$config_dir/.profile.lock"
flock --nonblock "$lock_fd" || fail "Уже выполняется обновление профиля NetZapret."

# A service.json replacement is the only commit point. Both the prior plan and
# its files still work when preparation or the final state check fails.
source_dir=$(mktemp -d -- /tmp/netzapret-apply.XXXXXX)
prepared_dir=
committed=0
cleanup() {
    local status=$?
    if (( ! committed )) && [[ -n $prepared_dir ]]; then
        rm -rf -- "$prepared_dir"
    fi
    rm -rf -- "$source_dir"
    return "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
install -m 0600 -- /dev/null "$source_dir/profile.json"
if [[ -n $profile ]]; then
    head -c 33554433 -- "$profile" > "$source_dir/profile.json"
else
    head -c 33554433 > "$source_dir/profile.json"
fi
prepared_dir=$(mktemp -d -- "$config_dir/managed.XXXXXX")
runtime_dir="/etc/netzapret/${prepared_dir##*/}"
validator="$engine_dir/netzapret-linux"
[[ $("$validator" capabilities 2>/dev/null || true) == managed-profile-safe-v1 ]] ||
    fail "Обновите системный комплект NetZapret для безопасного импорта профиля."
if ! "$validator" prepare-profile "$source_dir/profile.json" \
    "$production_engine" "$runtime_dir" "$prepared_dir" "$engine_dir" >/dev/null 2>&1; then
    fail "Профиль не прошёл проверку. Существующая конфигурация сохранена."
fi
printf 'NetZapret managed profile v1\n' > "$prepared_dir/.netzapret-generated"
require_stopped
# Avoid a signal window after rename where the trap would remove the newly
# active settings. The previous profile remains in its private directory.
trap '' INT TERM
mv -T -- "$prepared_dir/service.json" "$plan"
committed=1
# Only old generations carrying our marker are eligible. Leave initial files
# and any unrelated entries intact.
for generation in "$config_dir"/managed.*; do
    [[ -d $generation && ! -L $generation && $generation != "$prepared_dir" &&
        -f $generation/.netzapret-generated && ! -L $generation/.netzapret-generated ]] || continue
    grep -qxF 'NetZapret managed profile v1' "$generation/.netzapret-generated" || continue
    for generated in sing-box.json desync.hosts .netzapret-generated; do
        if [[ -f $generation/$generated && ! -L $generation/$generated ]]; then
            unlink -- "$generation/$generated" || true
        fi
    done
    rmdir -- "$generation" 2>/dev/null || true
done
printf 'Профиль применён. Теперь можно запустить службу.\n'
