# План переноса NetZapret на Linux и Avalonia (`v2.0`)

Архитектура, дорожная карта и текущий статус (актуализировано `2027-01-02`, база — `v1.15.2`).  
Цель — перевести **Windows и Linux на единую кодовую базу** в этом же репозитории, полностью уйти с WPF на **Avalonia 12** и выпускать обе платформы в рамках **одного GitHub Release** (с отдельными сборками `win-x64` и `linux-x64`).

Android остаётся на потом, но заложенный здесь фундамент (`.NET 10`, кроссплатформенный `src/`, `Avalonia 12`, `nfqws2`) общий и для него.

---

## 0. Текущий статус (2027-01-02)

| Этап | Что уже в `master` | Что осталось / не проверено вживую |
|---|---|---|
| **Этап 0 — `.NET 10`** | Решения, проекты, CI, `build.cmd`, `pack.cmd` и `nz-dev.ps1` переведены на `.NET 10 (LTS)`; боевая сборка `build\NetZapret.exe` и упаковка `pack.cmd` (`dist\NetZapret.zip`) работают на Windows, `Release -warnaserror` и все 4 набора тестов (`Core`, `Gui`, `App`, `Installer`) зелёные | — (завершён) |
| **Этап 1 — Кроссплатформенный `src/` + Linux CI** | Вынесены в `src/` `AppPaths` (70+ файлов), `SubscriptionBook`, `TunnelConfig`, `SupervisorHost`, `EngineControl`, `PendingChangesService`, `EngineProcess`/`IEngineProcess`, `PlatformServices`, `ModLoadContext`/`ModInstaller`/`ModsCatalog`; реализованы кроссплатформенные `PhysicalNetwork.BindSocket` (`SO_BINDTODEVICE`), `PowerResumeWatcher` (Linux D-Bus `PrepareForSleep`), `InstalledPrograms` (`.desktop` + Linux Steam), `LinuxConnectionSource` (Clash API + `/proc/net/tcp`), `ProcessSnapshot` (без зомби `Z`/`X`) и `Doctor` под Linux; джобы `windows-latest` и `ubuntu-latest` CI стабильно зелёные | Вынос оконного моста `ModRuntime` (переносится к этапу 5 вместе с `ModApi v2`) |
| **Этап 2 — Linux-слой, `netzapretd` и FHS-упаковка** | **Проверено вживую на Ubuntu 24.04 (ядро 7.0, 02.01.2027):** `setup-engines.sh`, `netzapretd --check-linux`, A/B-десинк `nfqws2` + `nftables` (62/62 профиля, YouTube/Discord/X/ntc.party: таймаут → `HTTP 200`), Полный Туннель `sing-box` TUN + FakeIP + `netzapret_killswitch`, Гибрид (`nfqws2` + `sing-box` + Split-DNS + `netzapret_dnsguard`), `resolvectl flush-caches`, непривилегированный `nz` ↔ `netzapretd`, `nz doctor` (`0` поломок), `nz watch` (без `root`), полная системная установка FHS (`sudo ./install.sh` → `systemctl start netzapretd` → не-root `nz` из `/tmp` → `ExecStopPost` → `uninstall.sh --purge`), скрипты `pack-linux.sh` и `nfpm.yaml`. Также замерено вживую, что апстримный `bol-van/zapret2 v1.0.9` `nfqws2` не поддерживает `--applist` — `Nfqws2CommandLine` безопасно вырезает пользовательские профили `--filter-applist` целиком, а `TunnelServerDesync` переводит на нативный `--filter-mark=0x20000000` | — (техчасть завершена; сборка `.deb`/`.rpm` через `nfpm` в CI — к этапу 6) |
| **Этап 3 — Каркас `gui/NetZapret.App` (Avalonia 12)** | Создан технический каркас `gui/NetZapret.App` (`net10.0`, Avalonia 12.2.2, MVVM, Skia `TunnelWaveControl`, `TrayIcon`, `SingleInstance` на Windows Mutex/Events и Linux `flock` + Unix-сокет `0600` с живой проверкой `--quit`), проверен вживую запуск на Windows (`nz-dev -Ui avalonia`) и на Ubuntu GNOME без `root` с подъёмом движков через Unix-сокет `netzapretd`; `tests/NetZapret.App.Tests` (12/12 на `Avalonia.Headless`) | Чистовая вёрстка нового дизайна `2.0` (безрамочная шапка, стекло `BackdropEffect`, поповер тем) и полный паритет экранов волн 1–3 |
| **Этапы 4–6** | Каркас волн 1–3 в навигации; готовы `pack-linux.sh`, `install.sh`, `uninstall.sh`, `netzapret.desktop`, `nfpm.yaml` | Перенос экранов волн 1–3 в новом дизайне, `ModApi v2`, отказ от WPF, выпуск `v2.0` (`win-x64` + `linux-x64`) |

---

## 1. Ключевые решения

| Вопрос | Решение | Почему так |
|---|---|---|
| Репозиторий и релиз | Один репозиторий, одна ветка `master`, один GitHub Release (`win-x64` + `linux-x64`) | Единый код и синхронные версии; общий архив на обе ОС не нужен (разные бинарники `.NET` и всех 4 движков раздули бы архив вдвое) |
| Версия .NET | **`.NET 10 (LTS)`** | Поддержка `.NET 8` и `.NET 9` закончилась 10.11.2026; `.NET 10` поддерживается до ноября 2028, даёт DATAS GC, нормальную работу генераторов Avalonia 12 и единый SDK с веткой `android` |
| Интерфейс | **Полный переход на `Avalonia 12`** (старый WPF удаляется после паритета) | Поддерживать два разных GUI (WPF + Avalonia) параллельно нежизнеспособно — каждая фича и тема делались бы дважды |
| Как вести разработку | **Без долгоживущей оторванной ветки** — подготовка и `gui/NetZapret.App` в `master` рядом с `gui/NetZapret.Gui` | Урок ветки `android`: за 2 месяца `master` ушёл вперёд на 752 коммита. Параллельный проект в `master` оставляет Windows-выпуски рабочими на каждом шаге |
| Привилегии | Windows — портативный запуск с UAC (как сейчас); Linux — **`systemd`-демон `netzapretd`** + непривилегированный GUI/CLI по Unix-сокету | На Linux нельзя запускать GUI под `root` (ломаются Wayland, трей, `xdg-open`, темы, права на файлы), а на Windows важно сохранить портативность «распаковал ZIP и запустил» |
| Десинк на Linux | **`nfqws2` + `nftables` + `--filter-mark`** | Замерено вживую `02.01.2027`: апстримный `bol-van/zapret2 v1.0.9` (`nfqws2`) на Linux не поддерживает `--applist` (расширение Windows-форка `winws2`), поэтому пользовательские профили по процессам в `nfqws2` безопасно пропускаются, `TunnelServerDesync` работает через `--filter-mark=0x20000000` (метка `sing-box`), а правила программ для VPN выполняются нативно в `sing-box`. Пресеты, Lua-модули, блобы и списки — общие с Windows |
| Моды | **`ModApi v2`** на `net10.0` + Avalonia-контролы (`ModUi` v2) | Текущий `ModApi v1` собран с `UseWPF=true`. При переезде переводим контракт на v2 и пересобираем официальные моды (`AdBlock`, `MCP`, `Collector`, `Bench`, `SampleMod`) |
| Видеофоны | **Временно откладываем** (статичный постер + матовое стекло) | В Avalonia нет встроенного видеоплеера; не тянем `LibVLCSharp`/`ffmpeg` на первом релизе |
| База Linux | `x86_64`, **`systemd` + `nftables`**, раздельные пути `AppPaths` (`ProgramDirectory`/`ConfigDirectory`/`RuntimeDirectory`/`LogsDirectory`) | Покрывает ~95 % десктопного Linux (Ubuntu, Debian, Fedora, Arch, Mint, CachyOS, SteamOS); раздельные пути сразу открывают упаковку в `.deb` / `.rpm` / AUR |

---

## 2. Текущее состояние кода и масштаб работ

### Что уже хорошо
- **Ядро в `src/` (~145 тыс. строк C#)** — парсеры подписок, компилятор `sing-box`, правила маршрутизации, автоподбор/почерки (`BlockCheck`, `SiteFixer`, `YoutubeTuner`, `DiscordTuner`, `PinPicker`), каталоги, пресеты и Lua-модули — в основе кроссплатформенные.
- **Все 4 внешних движка есть нативно под Linux:** `sing-box` (форк extended — на Linux дополнительно умеет `auto_redirect`, `route_address_set` и `default_mark`), `nfqws2`, `tg-ws-proxy-rs`, `dnscrypt-proxy`. Для QUIC-проб (`System.Net.Quic`) используется системный/приложенный `libmsquic`.
- **Наработки в ветке `android`:** уже написаны и покрыты тестами `Nfqws2CommandLine.cs` (786 строк), `NfqueueFirewall.cs` (537 строк) и прототип мультитаргетинга проектов `src/` (вынесенный там ранний `EngineConfigBuilder.cs` на 548 строк уже заменён прямым переносом актуального `TunnelConfig.cs` в `NetZapret.Supervisor`). Модули `nfqws2`/`nftables` переносим и актуализируем под текущий `master` на этапе 2.

### Главные сложности
1. **WPF-окно без MVVM (`gui/NetZapret.Gui`):** 57 `.xaml`-файлов (~18,4 тыс. строк) и 157 `.cs`-файлов (~89 тыс. строк, из них ~53 тыс. строк code-behind в 54 `.xaml.cs`). Внутри: 284 создания WPF-контролов в C#, 254 `SetResourceReference`, 195 `<Trigger>`/`<DataTrigger>`, 155 `ControlTemplate`, 82 WPF-анимации и 200+ глифов `Segoe Fluent Icons` (которого нет на Linux и нельзя класть в дистрибутив). Переписать «автозаменой» это нельзя — нужен полноценный перенос на стили/контролы Avalonia и чистый слой состояния/ViewModel.
2. **Часть бизнес-логики всё ещё внутри `gui/NetZapret.Gui`:** не-UI часть `ModRuntime.cs` и оконный мост модов остаются в WPF-проекте до этапа 5 (`TunnelConfig.cs`, `SupervisorHost.cs`, `EngineControl.cs`, `PendingChangesService.cs`, `SubscriptionBook.cs` и `AppPaths.cs` уже вынесены в `src/`).
3. **Платформенные швы в `src/`:** базовые контракты (`PlatformServices` + `NetZapret.Platform.Linux`) и кроссплатформенные ветки `net10.0` уже добавлены; остаётся живая отладка на Linux (включая D-Bus пробуждение, `SO_BINDTODEVICE` и наблюдение через Clash API / `SOCK_DIAG`).

---

## 3. Замена платформенного слоя (Windows → Linux)

| Подсистема | Windows (`NetZapret.Platform.Windows`) | Linux (`NetZapret.Platform.Linux`) |
|---|---|---|
| **Десинк** | `winws2.exe` + `WinDivertDriver` (`--wf-*`) | `nfqws2` + менеджер таблицы `nftables` (`inet netzapret`, `queue num N bypass`, защита от петли по `fwmark`, развязка с TUN, отдельные правила для `nz_first2` и `ProbePorts`) |
| **Десинк по программам** | `winws2 --applist` (`WinDivert SOCKET`) | В апстримном `nfqws2 v1.0.9` `--applist` отсутствует (замерено `02.01.2027`): профили по процессам безопасно пропускаются с предупреждением в `Doctor`, `TunnelServerDesync` переводится на `--filter-mark=0x20000000`; маршруты программ в VPN работают нативно в `sing-box` |
| **Туннель (`sing-box`)** | `sing-box.exe`, `tun` (`auto_route`, `strict_route: false`) | `sing-box`, `tun` (`auto_route`, `routing_mark` / `default_mark`, поддержка `route_address_set`) |
| **Kill Switch и защита DNS** | WFP (`fwpuclnt.dll`, динамическая сессия) | Таблица `nftables` + обязательная очистка в `systemd` `ExecStopPost` (чтобы `SIGKILL` не оставил сеть запертой) |
| **Сокеты мимо TUN** | `IP_UNICAST_IF` / `IPV6_UNICAST_IF` | `SO_BINDTODEVICE` (`CAP_NET_RAW`) или `SO_MARK` + `ip rule` |
| **`hosts` и системный DNS** | `System32\drivers\etc\hosts`, реестр, `netsh.exe`, `dnsapi.dll` | `/etc/hosts`; поддержка `systemd-resolved` (`resolvectl`), `NetworkManager` (`nmcli`) и `/etc/resolv.conf` |
| **Наблюдение** | `NetZapret.Etw` (`TraceEvent` + `iphlpapi.dll`) | Реализация `IConnectionEventSource` через Clash API `sing-box` + `/proc/net/*` / netlink `SOCK_DIAG` (дальше при необходимости `eBPF`) |
| **Процессы, нагрузка, остановка** | `CreateToolhelp32Snapshot`, `GetProcessTimes`, Job Objects, `AttachConsole` + Ctrl+C | `/proc/<pid>/{comm,exe,cmdline,stat,io}`, cgroup `systemd` (`KillMode=control-group`) / `PR_SET_PDEATHSIG`, `SIGTERM`/`SIGINT` |
| **Замок и один экземпляр** | `FileShare`, `Local\` Mutex/EventWaitHandle | Явный `flock` / Unix domain socket (у `FileShare` в .NET на Linux другая семантика) |
| **Выход из сна** | `powrprof.dll` (`PowerRegisterSuspendResumeNotification`) | D-Bus `org.freedesktop.login1` (`PrepareForSleep`) + запасной детектор скачка часов |
| **HWID подписок** | `MachineGuid` из реестра, BIOS | `/etc/machine-id`, `x-device-os: Linux`, `/sys/class/dmi/id/product_name` |
| **Автозапуск и права** | `schtasks` (`AutostartTask`) + UAC манифест | `systemd`-служба `netzapretd` + группа `netzapret` / `polkit` |
| **Программы и диагностика** | Реестр Uninstall, Defender/HVCI, Vanguard, `wevtutil` | `.desktop`-файлы (`/usr/share/applications`, Flatpak, Steam), `journalctl`, проверка `nftables`/`systemd`/чужих `nfqws` |
| **Пути** | `InstallRoot == DataRoot == RuntimeRoot` (портативная папка) | Раздельно под FHS: бинарники (`/opt/netzapret` или `/usr/lib/netzapret`), конфиги (`/etc/netzapret`), состояние/сокет (`/var/lib/netzapret`, `/run/netzapret`) |
| **Трей** | WinForms `NotifyIcon` + кастомный WPF-попап | Avalonia `TrayIcon` (`StatusNotifierItem` на Linux; на Wayland без кастомного позиционирования попапа по координатам курсора) |

---

## 4. Поэтапный план работ

### Этап 0 — Переезд базы на `.NET 10 (LTS)`
**Задача:** обновить рантайм и SDK без изменения поведения программы.
- Установить `.NET 10 SDK`, обновить `global.json`, `Directory.Build.props`, `.github/workflows/build.yml`, пакеты и 8 жёстких ссылок на `net8.0-windows` (`build.cmd`, `tools/dev/nz-dev.ps1`, `tools/nz/nz.csproj`, `NetZapret.McpBridge.csproj`, `ModsRuntimeTests.cs` и др.).
- `installer/` (`.NET Framework 4.8`) остаётся независимым.
- Проверить совместимость существующих модов `ModApi v1` (хост `.NET 10` штатно грузит `net8.0-windows`-сборки).
- **Готово, когда:** проходят `Release -warnaserror`, все тесты (`Core`, `Gui`, `Installer`, `nz`), `pack.cmd` проверен вживую (`msquic.dll` / QUIC, `ClrMD`, `ETW`, размер и память в покое).

### Этап 1 — Кроссплатформенное ядро `src/` + Linux CI
**Задача:** отделить всю прикладную логику от WPF и Windows API.
- Вынести из `gui/NetZapret.Gui` в `src/`: `TunnelConfig`, `SupervisorHost`, `EngineControl`, `PendingChangesService`, `SubscriptionBook`, `ModLoadContext`, не-UI часть `ModRuntime`.
- Ввести `AppPaths` (`ProgramDirectory`, `ConfigDirectory`, `RuntimeDirectory`, `LogsDirectory`), на Windows по умолчанию совпадающие с переносной раскладкой, и перевести на них все пути библиотек `src/`.
- Выделить платформенные интерфейсы (`IPlatformNetwork`, `IPlatformFirewall`, `IPlatformDns`, `IPlatformProcess`, `IPlatformSystem`, `IPlatformAutostart`) и вынести Windows-код в `NetZapret.Platform.Windows`.
- Перевести `src/NetZapret.{Core,Proxy,Zapret,Subscriptions,Supervisor}` и `tools/nz` на чистый `net10.0` (сняв ограничение `GuardAgainstNonX64` со всего, кроме WFP).
- Добавить в `.github/workflows/build.yml` джобу **`ubuntu-latest`**: сборка и прогон кроссплатформенных тестов на Linux.
- **Готово, когда:** обе джобы CI (`windows-latest` и `ubuntu-latest`) зелёные, WPF-окно на Windows работает без регрессий.

### Этап 2 — Linux-демон `netzapretd` и CLI `nz` (рабочий MVP без GUI)
**Задача:** полностью отладить сеть, десинк, туннель и права на Linux до написания интерфейса.
- Забрать из `android` и обновить под текущий `master` модули `Nfqws2CommandLine` и `NfqueueFirewall`, реализовать десктопный бэкенд **`nftables`** с поддержкой всех актуальных фич (`Universal V15`, `WinwsOptimizer`, `YoutubeAddon`/`nz_first2`, `DiscordAddon`, `RecipeTrial` по `ProbePorts`, нативный `--applist`).
- Реализовать `NetZapret.Platform.Linux`: `sing-box`, `nfqws2`, `tg-ws-proxy`, `dnscrypt-proxy`, Kill Switch и защита DNS на `nftables`, `/etc/hosts`, `systemd-resolved`/`NetworkManager`, `/proc`, `SIGTERM`, `flock`, `/etc/machine-id`, D-Bus пробуждение.
- Сделать службу **`netzapretd`** (`systemd` unit с `ExecStopPost` для гарантированного снятия `nftables`) и IPC-сервер по **Unix domain socket**; научить `nz` общаться с демоном от обычного пользователя.
- **Готово, когда:** в Linux-ВМ (Ubuntu / Fedora / Arch) вживую работают «Десинк», «Туннель», «Гибрид», Kill Switch и команды `nz status / start / stop / check / fix / doctor`.

### Этап 3 — Каркас нового окна `gui/NetZapret.App` (Avalonia 12)
**Задача:** собрать фундамент общего десктопного окна рядом с `gui/NetZapret.Gui` прямо в `master`.
- Создать `gui/NetZapret.App` (`net10.0`, `Avalonia 12`) и `tests/NetZapret.App.Tests` (`Avalonia.Headless`).
- Заложить слой ViewModel (уйти от монолитного code-behind).
- Перенести визуальный фундамент: палитры и `ThemeLoader`, встроенный `Manrope`, замену `Segoe Fluent Icons` на открытый шрифт иконок (`FluentSystemIcons` MIT или SVG-геометрии), `Styles.axaml` / `ControlTheme`, `Glass` (GPU backdrop blur Avalonia 12 / Skia), `Motion` и `TunnelWave` на Skia (с опорой на `probe/avalonia-home`), `TrayIcon`, единый экземпляр.
- Расширить **`tools/dev/nz-dev.cmd`** (`nz-dev.ps1`) переключателем цели сборки (**WPF / Avalonia**), чтобы безопасно тестировать новое окно на реальной Windows-сети под защитой сторожа и с откатом на Prod.
- **Готово, когда:** окно с навигацией, темами, треем и подключением к супервизору одинаково открывается на Windows и Linux.

### Этап 4 — Перенос экранов в `gui/NetZapret.App` (3 волнами)
- **Волна 1 (ежедневная работа):** главное окно + колокольчик уведомлений, «Главная», «VPN» (подписки, пулы, настройки туннеля), «Десинк» (пресеты, YT/Discord автонастройки), «Маршруты» (добавление, рецепты, папки/профили), `PendingChangesBar`, онбординг.
- **Волна 2 (диагностика и сеть):** «Проверка блокировок» + `SiteFix`, «DNS» + обзор резолверов, «Файл hosts» + пины, «Замер скорости», «TG Proxy», «Диагностика» + отправка отчётов, «Логи».
- **Волна 3 (дополнительные разделы):** «Наблюдение» (ETW на Windows / Clash API + netlink на Linux), «Оформление» + редактор тем (без видеофона), «Моды», «Ещё», окно обновлений.

### Этап 5 — `ModApi v2` и пересборка официальных модов
- Сделать кроссплатформенный `NetZapret.ModApi` v2 (`net10.0`, `AssemblyVersion 2.0.0.0`) с Avalonia-контролами (`ModUi` v2).
- Перенести и пересобрать `AdBlock`, `MCP`, `Collector`, `Bench`, `SampleMod`, обновить `docs/mods-guide.md` и `mods/catalog.json`.

### Этап 6 — Переключение Windows на Avalonia, упаковка Linux и выпуск `v2.0`
- Довести паритет на Windows (живые прогоны через `nz-dev.cmd` + `Avalonia.Headless`-тесты) и Linux (ВМ + открытая бета в комьюнити).
- Переключить `pack.cmd` на `gui/NetZapret.App`, удалить старый `gui/NetZapret.Gui` и `NetZapret.Gui.sln`.
- Добавить Linux-упаковку в CI: `tar.gz` + `install.sh` (`systemd`-юнит, группа `netzapret`, `.desktop`, `libmsquic`, движки) + при желании `.deb` / `.rpm` через `nfpm` (и `PKGBUILD` для AUR).
- Выпустить единый GitHub Release `v2.0.0` с ассетами `win-x64` и `linux-x64`.

---

## 5. Что стоит обсудить / покритиковать на ревью

1. **Протокол IPC `netzapretd` ↔ клиент (Unix socket):** JSON-RPC поверх Unix domain socket (или HTTP/JSON по Unix socket, как у Docker) — насколько удобно будет и для `nz`, и для GUI, и для сторонних Linux-утилит/форков?
2. **Пути на Linux (FHS vs портативная папка):** оставлять ли поддержку портативного режима на Linux (например, для dev-запусков из репозитория `NETZAPRET_PORTABLE=1`), а при установке пакетом/скриптом переходить на `/opt/netzapret` + `/etc/netzapret` + `/var/lib/netzapret`?
3. **`tools/dev/nz-dev.cmd` на время перехода:** как лучше поддержать выбор между старым `gui/NetZapret.Gui` (WPF) и новым `gui/NetZapret.App` (Avalonia) в `nz-dev.ps1` (например, ключ `-Ui wpf|avalonia`), не ломая привычный цикл проверки PR?
4. **Пакеты и файрвол в Linux-форках:** достаточно ли в базовом релизе `nftables` + `tar.gz`/`install.sh` + `nfpm` (`.deb`/`.rpm`), и нужен ли сразу интерфейс под `iptables`-фолбэк для старых систем / нестандартных дистрибутивов?
5. **Иконки вместо `Segoe Fluent Icons`:** единый встроенный шрифт (`FluentSystemIcons` под MIT) или SVG-геометрии `PathIcon` в ресурсах Avalonia?
