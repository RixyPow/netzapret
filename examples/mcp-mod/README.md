# NetZapret MCP — мод для ИИ-агентов

Официальный мод, добавляющий в NetZapret локальный **MCP-сервер** (Model Context Protocol, спецификация `2025-03-26`, Streamable HTTP + лёгкий `stdio`-мостик без прав администратора).

## Что умеет агент через этот мод

- **Разведка и диагностика:** состояние движков и нагрузка CPU/RAM, полная диагностика (`Doctor`), объяснение маршрута и DNS (`where`), каталог сервисов, пользовательские правила, маршруты программ, пресеты, рецепты десинка, слоты/образцы фейков, список серверов (без ключей), очищенные журналы (`supervisor`, `sing-box`, `winws2`, `tg-proxy`), журнал «Наблюдения» со сводкой по программам и снимок сети Windows.
- **Сетевые тесты и A/B/A:** проверка сайтов (`auto`/`direct`/`desync`/`tunnel`/по фиксированному IP + почерки поломок + ECH + QUIC), пакетная проверка до 20 сайтов, проверка DNS и роутера, замер зарубежных узлов видео YouTube и автонастройка, одиночная проверка сервера VPN через `health-in`, замер скорости, штатный автоподбор маршрута (`SiteFixer`), **атомарный A/B/A-тест** (`A1 → B → гарантированный откат к A → A2` с фиксацией IP).
- **Полное управление:** добавление/изменение/перестановка/удаление правил (`domain`, `process`, `ip`, `hostlist`, `ipset`), маршруты по программам (`add_program_route` / `update_program_route` с автопополнением доменов и адресов), собственные списки, **Game Filter**, ширина перехвата (`CaptureWidth`), подмены фейков (`FakeSwap`), пресеты, автонастройка YouTube, DNS / DNSCrypt / DNS роутера / DnsLeakGuard / **DNS адаптеров (`AdapterDns`)**, сервер VPN / WARP / Kill Switch / TlsFragment / Reality ML-KEM / пулы Selective Routing, локальный прокси, TG Proxy и запуск/остановка/перезапуск движков через `EngineControl`.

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

Сложите `mod.json`, `NetZapret.McpMod.dll`, `NetZapret.McpMod.deps.json` и `NetZapret.McpBridge.exe` (с его `.dll`/`.runtimeconfig.json`) в архив `mcp-1.0.0.nzmod` (или папку `mods\mcp\`). `NetZapret.ModApi.dll` в архив класть нельзя — её предоставляет сам `NetZapret.exe`.
