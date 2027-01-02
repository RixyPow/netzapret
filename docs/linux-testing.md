# Проверка NetZapret на Linux (`v2.0` preview)

Пошаговая инструкция для первого живого прогона на свежей Linux-ВМ (Ubuntu / Debian / Fedora / Arch / CachyOS).

---

## 0. Зависимости в Linux-ВМ

Установите `.NET 10 SDK`, `nftables`, `git`, `curl`, `tar` и (для окна Avalonia 12) базовые библиотеки X11/шрифтов:

### Ubuntu / Debian (24.04+)
```bash
sudo apt update
sudo apt install -y git curl tar nftables iproute2 fontconfig libice6 libsm6 libx11-6 libxext6
# .NET 10 SDK (через официальный скрипт Microsoft, если нет в apt):
curl -fsSL https://dot.net/v1/dotnet-install.sh | bash -s -- --channel 10.0
export PATH="$HOME/.dotnet:$PATH"
echo 'export PATH="$HOME/.dotnet:$PATH"' >> ~/.bashrc
```

### Fedora
```bash
sudo dnf install -y git curl tar nftables iproute fontconfig libICE libSM libX11 dotnet-sdk-10.0
```

### Arch / CachyOS
```bash
sudo pacman -S --needed git curl tar nftables iproute2 fontconfig libice libsm libx11 dotnet-sdk
```

> `libmsquic` нужен только для QUIC-проб в `nz check` / `nz youtube` — без него десинк, туннель, гибрид и интерфейс работают штатно.

---

## 1. Клонирование и загрузка движков

```bash
git clone https://github.com/RixyPow/netzapret.git
cd netzapret
chmod +x tools/linux/*.sh
./tools/linux/setup-engines.sh
```

Скрипт скачает официальные Linux-сборки (`sing-box-extended`, `nfqws2` из `bol-van/zapret2`, `dnscrypt-proxy`, `tg-ws-proxy-rs`) в `engines/` и разложит общие списки, Lua-модули и блобы (`vendor/zapret-gui` + `nz-*`).

---

## 2. Безопасный предпрогон без изменения сети (`smoke-test.sh`)

```bash
./tools/linux/smoke-test.sh
```

Проверяет без правки живого фаервола:
1. синтаксис всех `tools/linux/*.sh`;
2. сборку `NetZapret.sln` и `gui/NetZapret.App.sln` (`Release -warnaserror`);
3. все кроссплатформенные тесты `Core` + `Avalonia.Headless`;
4. `netzapretd --check-linux`: перевод пресета для `nfqws2`, `nfqws2 --dry-run`, `sing-box version` и проверку таблиц `nftables`;
5. живой обмен `netzapretd <-> nz` по Unix Domain Socket без `sudo`.

Чтобы проверить синтаксис всех трёх таблиц (`netzapret_desync`, `netzapret_killswitch`, `netzapret_dnsguard`) непосредственно ядром Linux через `nft -c -f -` (флаг `-c` ничего не применяет):
```bash
sudo env DOTNET_ROOT="$(dirname "$(readlink -f "$(command -v dotnet)")")" \
  NETZAPRET_PORTABLE=1 NETZAPRET_PROGRAM_DIR="$PWD" \
  tools/netzapretd/bin/Release/net10.0/netzapretd --check-linux --portable
```

---

## 3. Живой тест: «Десинк», «Туннель», «Гибрид» и Kill Switch

Откройте **два терминала** в корне `netzapret`.

### Терминал 1 — фоновый демон `netzapretd` (под `sudo`, с автоочисткой `nftables` при выходе)
```bash
./tools/linux/dev-run.sh daemon
```
> При нажатии `Ctrl+C` демон сам остановит движки, а `trap` дополнительно снимет все таблицы `netzapret_*` в `nftables`, чтобы сеть никогда не оставалась запертой.

### Терминал 2 — управление от обычного пользователя (БЕЗ `sudo`)
```bash
# Проверить связь с демоном по Unix-сокету
./tools/linux/dev-run.sh nz daemon ping

# Запустить движки (по умолчанию «Десинк» с Universal V15 Lite)
./tools/linux/dev-run.sh nz start
./tools/linux/dev-run.sh nz status

# Проверить таблицу nftables ядра и живые процессы
sudo nft list table inet netzapret_desync
ps -ef | grep -E 'nfqws2|sing-box|netzapretd'

# Проверить обход
./tools/linux/dev-run.sh nz check youtube.com discord.com

# Остановить движки и убедиться, что таблица nftables снята
./tools/linux/dev-run.sh nz stop
sudo nft list tables
```

### Как проверить «Туннель» / «Гибрид» / Kill Switch
1. Включите WARP или добавьте свою подписку в локальный (gitignored) `config/netzapret.json` / `config/subscriptions.json` (можно прямо через окно Avalonia ниже — переключением WARP или режима на «Главной»).
2. Выполните `./tools/linux/dev-run.sh nz restart` и проверьте:
   - `ip addr show netzapret0` — поднялся ли TUN;
   - `curl -s https://ifconfig.me` — изменился ли выходной IP (для «Туннеля»);
   - при включённом Kill Switch: `sudo nft list table inet netzapret_killswitch`.

---

## 4. Живой тест окна Avalonia 12 (`NetZapret.App`)

В Терминале 2 (**строго без `sudo`** — от обычного пользователя десктопной сессии Wayland/X11):
```bash
./tools/linux/dev-run.sh gui
```

Что проверить глазами:
- переключение разделов («Главная», «VPN», «Десинк», «Маршруты», «Диагностика», «Оформление»);
- переключение режимов «Десинк» / «Гибрид» / «Туннель» и кнопки «Запустить» / «Перезапустить» / «Остановить» (идут через `netzapretd` по Unix-сокету);
- тёмная / светлая / встроенные темы и плавная волна `TunnelWaveControl`;
- значок в трее (`StatusNotifierItem`) и сворачивание/разворачивание окна.

---

## 5. Проверка системного режима (`systemd` + FHS) — по желанию

После успешных dev-тестов можно проверить пакетную FHS-раскладку (`/opt/netzapret`, `/etc/netzapret`, `/run/netzapret`):
```bash
sudo ./tools/linux/install.sh
sudo usermod -aG netzapret "$USER"
# перелогиниться, затем:
sudo systemctl enable --now netzapretd
/opt/netzapret/nz daemon ping
```

---

## Аварийный сброс и сбор логов

Если что-то пошло не так или оборвалась сеть:
```bash
./tools/linux/dev-run.sh emergency-reset
```

Основные журналы для разбора (в переносном режиме):
- `runtime/supervisor.log` — общий журнал демона и супервизора;
- `runtime/nfqws2.log` — вывод `nfqws2`;
- `runtime/sing-box.log` — вывод `sing-box`;
- `runtime/winws2-args.txt` — снимок аргументов пресета (без IP серверов подписки).
