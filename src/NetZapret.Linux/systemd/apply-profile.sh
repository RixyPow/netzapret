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

root=
if [[ ${1-} == --destdir ]]; then
    [[ $# -eq 3 && -d $2 ]] || usage
    root=$(realpath -e -- "$2")
    [[ $root != / ]] || fail "Каталог --destdir должен находиться вне корня системы."
    shift 2
fi
[[ $# -eq 1 && $1 != --* ]] || usage
[[ -n $root || $EUID -eq 0 ]] || fail "Для изменения профиля требуются права администратора."

profile=$(realpath -e -- "$1") || fail "Файл профиля не найден."
[[ -f $profile && -r $profile ]] || fail "Выберите читаемый файл профиля."

production_engine=/usr/libexec/netzapret
config_dir="$root/etc/netzapret"
engine_dir="$root$production_engine"
plan="$config_dir/service.json"
unit="$root/etc/systemd/system/netzapret.service"
for target in "$config_dir" "$engine_dir" "$plan" "$unit"; do
    [[ ! -L $target ]] || fail "Путь установки не должен быть символьной ссылкой: $target."
    if [[ -n $root && $(realpath -m -- "$target") != "$root/"* ]]; then
        fail "Путь установки выходит за пределы --destdir."
    fi
done
[[ -d $config_dir && -f $plan && -f $unit && -x $engine_dir/netzapret-linux ]] ||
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
validator_stage=
committed=0
cleanup() {
    local status=$?
    if (( ! committed )) && [[ -n $prepared_dir ]]; then
        rm -rf -- "$prepared_dir"
    fi
    if [[ -n $validator_stage ]]; then
        rm -rf -- "$validator_stage"
    fi
    rm -rf -- "$source_dir"
    return "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM
install -m 0600 -- /dev/null "$source_dir/profile.json"
head -c 33554433 -- "$profile" > "$source_dir/profile.json"
prepared_dir=$(mktemp -d -- "$config_dir/managed.XXXXXX")
runtime_dir="/etc/netzapret/${prepared_dir##*/}"
validator="$engine_dir/netzapret-linux"
modern=0
if [[ $("$validator" capabilities 2>/dev/null || true) == managed-profile-dns-v1 ]]; then
    modern=1
else
    # Older services can still read the plan when the optional DNS field is absent.
    bundle=$(cd -- "$(dirname -- "$0")/.." && pwd -P)
    [[ -x $bundle/service/netzapret-linux ]] || fail "Для обработки профиля нужен полный новый Linux-комплект."
    validator_stage=$(mktemp -d -- "$(dirname -- "$engine_dir")/.netzapret-validator.XXXXXX")
    cp -RP -- "$bundle/service/." "$validator_stage/"
    if [[ -n $(find "$validator_stage" ! -type d ! -type f -print -quit) ]]; then
        fail "Комплект содержит неподдерживаемый тип файла."
    fi
    validator="$validator_stage/netzapret-linux"
fi
if ! "$validator" prepare-profile "$source_dir/profile.json" \
    "$production_engine" "$runtime_dir" "$prepared_dir" "$engine_dir" >/dev/null 2>&1; then
    fail "Профиль не прошёл проверку. Существующая конфигурация сохранена."
fi
if (( ! modern )) && grep -Fq '"ManageSystemDns":true' "$prepared_dir/service.json"; then
    fail "Установленная служба не поддерживает системный DNS. Сохраните профиль с выключенным системным DNS или установите новую версию службы."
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
