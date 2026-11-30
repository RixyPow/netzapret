#!/usr/bin/env bash
set -euo pipefail
export PATH=/usr/sbin:/usr/bin:/sbin:/bin
umask 022

usage() {
    printf 'Использование: sudo bash systemd/install.sh PROFILE_JSON\n' >&2
    printf 'Для сборки пакета: bash systemd/install.sh --destdir DIR PROFILE_JSON\n' >&2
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
[[ -n $root || $EUID -eq 0 ]] || fail "Для установки требуются права администратора."

profile=$(realpath -e -- "$1") || fail "Файл профиля не найден."
[[ -f $profile && -r $profile ]] || fail "Выберите читаемый файл профиля."
bundle=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd -P)
if [[ -z $root ]]; then
    # The administrator must place the verified distribution in a protected
    # directory before starting the installer. All following reads stay there.
    trusted=$bundle
    while :; do
        read -r owner mode < <(stat -c '%u %a' -- "$trusted")
        [[ $owner == 0 ]] && (( (8#$mode & 022) == 0 )) ||
            fail "Для установки требуется проверенный комплект в каталоге, доступном на запись только root."
        [[ $trusted != / ]] || break
        trusted=$(dirname -- "$trusted")
    done
    [[ -z $(find "$bundle" -mindepth 1 \
        \( ! -uid 0 -o -perm /022 -o \( ! -type d ! -type f \) \) -print -quit) ]] ||
        fail "Комплект должен принадлежать root и содержать только закрытые от записи файлы и каталоги."
fi

service="$bundle/service"
sing_box="$bundle/engines/sing-box/sing-box"
zapret="$bundle/engines/zapret2"
unit="$bundle/systemd/netzapret.service"

[[ -x $service/netzapret-linux && -x $sing_box && -x $zapret/nfqws2 &&
    -d $zapret/lua && -r $unit ]] || fail "Не хватает файлов в комплекте NetZapret для Linux."

lib_dir="$root/usr/libexec/netzapret"
config_dir="$root/etc/netzapret"
unit_path="$root/etc/systemd/system/netzapret.service"
for target in "$lib_dir" "$config_dir" "$unit_path"; do
    if [[ -n $root && $(realpath -m -- "$target") != "$root/"* ]]; then
        fail "Путь установки выходит за пределы --destdir."
    fi
    if [[ -e $target || -L $target ]]; then
        fail "Путь уже существует: $target. Существующая установка не изменена."
    fi
done

if [[ -z $root ]]; then
    [[ -d /run/systemd/system ]] || fail "Для установки нужен запущенный systemd."
    for tool in systemctl ip nft; do
        command -v "$tool" >/dev/null || fail "Требуется команда $tool."
    done
    load_state=$(systemctl show --property=LoadState --value netzapret.service) ||
        fail "Не удалось проверить существующую службу NetZapret."
    [[ $load_state == not-found ]] || fail "Служба netzapret.service уже существует."
fi

staging=()
installed=()
identities=()
reload_requested=0
cleanup() {
    local status=$? index target
    if (( status != 0 )); then
        # Remove only the objects moved from private staging by this invocation.
        for (( index=${#installed[@]}-1; index>=0; index-- )); do
            target=${installed[index]}
            if [[ $(stat -c '%d:%i' -- "$target" 2>/dev/null) == "${identities[index]}" ]]; then
                rm -rf -- "$target"
            fi
        done
        if (( reload_requested )); then
            systemctl daemon-reload >/dev/null 2>&1 || true
        fi
    fi
    for target in "${staging[@]}"; do
        rm -rf -- "$target"
    done
    return "$status"
}
trap cleanup EXIT
trap 'exit 130' INT
trap 'exit 143' TERM

# Check the same private copy that will be installed, so edits to the source
# profile during installation cannot bypass validation.
profile_stage=$(mktemp -d -- /tmp/netzapret-install.XXXXXX)
staging+=("$profile_stage")
install -m 0600 -- /dev/null "$profile_stage/profile.json"
head -c 33554433 -- "$profile" > "$profile_stage/profile.json"

# Stage executable files on the intended executable filesystem.
lib_parent=$(dirname -- "$lib_dir")
mkdir -p -- "$lib_parent"
lib_stage=$(mktemp -d -- "$lib_parent/.netzapret-runtime.XXXXXX")
staging+=("$lib_stage")
config_stage=$(mktemp -d -- /tmp/netzapret-config.XXXXXX)
staging+=("$config_stage")
cp -RP -- "$service/." "$lib_stage/"
install -m 0755 -- "$bundle/systemd/apply-profile.sh" "$lib_stage/apply-profile.sh"
cp -RP -- "$zapret/lua" "$lib_stage/"
if [[ -d $zapret/fake ]]; then
    cp -RP -- "$zapret/fake" "$lib_stage/"
fi
install -m 0755 -- "$sing_box" "$zapret/nfqws2" "$lib_stage/"
if [[ -n $(find "$lib_stage" ! -type d ! -type f -print -quit) ]]; then
    fail "Комплект содержит неподдерживаемый тип файла."
fi
if ! "$lib_stage/netzapret-linux" prepare-profile "$profile_stage/profile.json" \
    /usr/libexec/netzapret /etc/netzapret "$config_stage" "$lib_stage" >/dev/null 2>&1; then
    fail "Профиль не прошёл проверку. Выберите профиль Linux или конфигурацию sing-box."
fi

mkdir -p -- "$(dirname -- "$lib_dir")" "$(dirname -- "$config_dir")" "$(dirname -- "$unit_path")"
config_commit=$(mktemp -d -- "$(dirname -- "$config_dir")/.netzapret.XXXXXX")
staging+=("$config_commit")
unit_stage=$(mktemp -d -- "$(dirname -- "$unit_path")/.netzapret.XXXXXX")
staging+=("$unit_stage")

cp -RP -- "$config_stage/." "$config_commit/"
find "$lib_stage" -type d -exec chmod 0755 -- {} +
find "$lib_stage" -type f -exec chmod a-s,go-w -- {} +
install -m 0644 -- "$unit" "$unit_stage/netzapret.service"

publish() {
    local source=$1 destination=$2 identity
    identity=$(stat -c '%d:%i' -- "$source")
    installed+=("$destination")
    identities+=("$identity")
    mv -T --no-clobber -- "$source" "$destination"
    [[ ! -e $source ]] || fail "Путь уже существует: $destination."
}

publish "$lib_stage" "$lib_dir"
publish "$config_commit" "$config_dir"
publish "$unit_stage/netzapret.service" "$unit_path"

if [[ -z $root ]]; then
    reload_requested=1
    systemctl daemon-reload
    printf 'Служба NetZapret установлена. Теперь её можно запустить из окна.\n'
else
    printf 'Файлы NetZapret подготовлены в %s.\n' "$root"
fi
