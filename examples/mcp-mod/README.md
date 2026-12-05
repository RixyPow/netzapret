# NetZapret MCP — мод для ИИ-агентов

Официальный мод, добавляющий в NetZapret локальный **MCP-сервер** (Model Context Protocol, спецификация `2025-03-26`, Streamable HTTP + лёгкий `stdio`-мостик без прав администратора).

## Что умеет агент через этот мод

- **Разведка и диагностика:** состояние движков и нагрузка CPU/RAM, полная диагностика (`Doctor`), объяснение маршрута и DNS (`where`), каталог сервисов, пользовательские правила, маршруты программ, пресеты (**разбор секций, поиск секции для домена `matchHost` и сухая проверка `winws2 --dry-run`** через `inspect_preset`), рецепты десинка, слоты/образцы фейков, пины и файл `hosts` (плюс просмотр и откат бекапов `restore_hosts_backup`), состояние TG Proxy (без секретов), список установленных модов, **действия активных модов** (`list_mod_actions` — например, проверка доменов в AdBlock (DNS)), **живое состояние туннеля Clash API** (`get_live_tunnel` без залпов к серверам), список серверов (без ключей), свои DNS (`manage_custom_dns`), очищенные журналы (`supervisor`, `sing-box`, `winws2`, `tg-proxy`), журнал «Наблюдения» со сводкой по программам, снимок сети Windows и **сборка архива поддержки** (`create_support_report`).
- **Сетевые тесты и A/B/A:** проверка сайтов (`auto`/`direct`/`desync`/`tunnel`/по фиксированному IP + почерки поломок + ECH + QUIC), пакетная проверка до 20 сайтов, **полный блокчек по каталогу сервисов** (`run_blockcheck`), проверка и подбор пинов (`check_and_refresh_pins`), проверка DNS и роутера, замер зарубежных узлов видео YouTube и автонастройка, одиночная проверка сервера VPN через `health-in`, замер скорости, штатный автоподбор маршрута (`SiteFixer`, включая привязку к списку сервиса и режим Telegram), **проверка обновлений и каталога модов** (`check_updates`), **живой захват «Наблюдения» (ETW)** (`control_watch` / `capture_watch`) и **атомарный A/B/A-тест** (`A1 → B → гарантированный откат к A → A2` с фиксацией IP).
- **Полное управление:** добавление/изменение/перестановка/удаление правил (`domain`, `process`, `ip`, `hostlist`, `ipset` + **особые маршруты `service-pin` / `relay-pin` / `tg-proxy`**), маршруты по программам (`add_program_route` / `update_program_route` с автопополнением доменов и адресов), собственные списки, **экспорт и импорт пакетов маршрутов `RouteBundle`** (`manage_route_bundles`), **пины и правка `hosts`** (`manage_hosts_pins` и `restore_hosts_backup`), **свои DNS-резолверы и DoH-посредники** (`manage_custom_dns`), **копирование/переименование пресетов**, **Game Filter**, ширина перехвата (`CaptureWidth`), подмены фейков (`FakeSwap`), пресеты, автонастройка YouTube, DNS / DNSCrypt / DNS роутера / DnsLeakGuard / **DNS адаптеров (`AdapterDns`)**, сервер VPN (**мгновенное переключение на лету через `select_live_server`** без перезапуска движков) / WARP / Kill Switch / TlsFragment / Reality ML-KEM / пулы Selective Routing, локальный прокси, **полное управление TG Proxy** (`control_tg_proxy`), **включение/выключение и установка модов из каталога** (`set_mod_enabled`, `check_updates(action="install_mod")`), **вызов действий активных модов** (`invoke_mod_action` — например, `adblock:allow_domain` без перезапуска VPN) и запуск/остановка/перезапуск движков через `EngineControl`.

## Безопасность

- По умолчанию сервер **выключен** и слушает строго `127.0.0.1`.
- Авторизация по случайному Bearer-токену + проверка заголовков `Host` и `Origin` (защита от CSRF и DNS rebinding).
- **Секреты не попадают в мод:** ссылки подписок, ключи VPN (`vless://`, пароли, UUID), секрет Clash API и прокси Telegram фильтруются хостом до `ModApi`.
- Три независимых тумблера прав на вкладке **«MCP (ИИ)»**: чтение и диагностика / тесты сети и A/B/A / управление и правки.
- **Защита автоотката:** при рискованных правках и перезапуске движков взводится таймер (по умолчанию 90 с) — если агент потеряет сеть и не подтвердит изменения, NetZapret сам вернёт прежние настройки.

## Сборка `.nzmod`

```powershell
dotnet build examples\mcp-mod\NetZapret.McpMod.csproj -c Release
dotnet build examples\mcp-mod\bridge\NetZapret.McpBridge.csproj -c Release
```

Сложите `mod.json`, `NetZapret.McpMod.dll`, `NetZapret.McpMod.deps.json` и `NetZapret.McpBridge.exe` (с его `.dll`/`.runtimeconfig.json`) в архив `mcp-1.1.0.nzmod` (или папку `mods\mcp\`). `NetZapret.ModApi.dll` в архив класть нельзя — её предоставляет сам `NetZapret.exe`.
