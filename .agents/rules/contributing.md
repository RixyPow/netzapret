---
trigger: always_on
description: "Публичные правила репозитория NetZapret для ИИ-агентов"
---

# Правила работы над NetZapret (публичные)

Перед правками прочитай `CONTRIBUTING.md` и `.github/pull_request_template.md`.
Ниже — базовые правила репозитория, которые должны соблюдаться в любых PR.

## Архитектура и код

- **Логика — в библиотеках `src/`**, а не в окне (`gui/`) и не в `tools/nz/`.
  Окно остаётся тонкой оболочкой (привязки, диалоги, запуск процессов).
- **Комментарии — по-русски и объясняют почему**, а не что. У измеренного факта
  указывай дату замера.
- **Одна мысль — один PR и один коммит.** Не рефактори попутно нетронутые файлы
  и не переписывай комментарии с историей замеров внутри `presets/*.txt`.
- **Файлы `.cmd` — строго 7-bit ASCII и окончания строк CRLF** (с LF `cmd.exe`
  теряет метки и исполняет обрывки строк).
- **Списки — только из `config/lists/`, пресеты — только из `presets/`.**
- Не занимай имена методов `Window` (`Hide()`, `Show()` — предупреждение CS0108,
  падает в CI из-за `-warnaserror`).
- При любых правках мода из `mods/catalog.json` поднимай `version` в `mod.json`
  и обновляй запись в каталоге (иначе вкладка «Моды» не предложит обновление).

## Безопасность системы, сети и секретов

- **Системный DNS, реестр Windows, сетевые адаптеры и Windows Defender
  программа читает, но сама не меняет** (единственное исключение в коде — явный
  выбор пользователя в «Резолверах системы»). Защитник Windows исключается
  только по папке и никогда не отключается.
- **Не запускай `build.cmd`, не останавливай и не перезапускай живые процессы**
  (`NetZapret.exe`, `sing-box.exe`, `winws2.exe`, `dnscrypt-proxy.exe`,
  `tg-ws-proxy.exe`) без явного согласия пользователя: сброс TUN/WinDivert
  может оборвать сеть и текущую сессию.
- **Никогда не коммить, не печатай, не повторяй в ошибках и не вставляй в чат
  или PR секреты и личные файлы:** ссылки на подписки, ключи серверов
  (`vless://`, `vmess://`, `trojan://`, `hysteria2://`, `tuic://`, `ss://`,
  `happ://`, UUID, пароли, токены), а также `config/netzapret.json`,
  `config/subscriptions.json`, `config/subscriptions/`, `config/profiles/`, `config/warp.json`,
  `config/rules.user.yaml` (и резервные копии `config/*.bak*`),
  `config/dns.user.json`, `config/preset-order.json`, `config/lists/own/`,
  `config/mods.json`, `config/codeberg.token`, `runtime/`, `reports/`, `mods/`
  (кроме `catalog.json` и `README.md`), пользовательские темы в `themes/`.

## Проверка перед PR и коммиты

- Перед отправкой PR убедись, что проходят сборки и все три набора тестов —
  точно как в `.github/workflows/build.yml`:
  - `dotnet build NetZapret.sln -c Release -warnaserror`
  - `dotnet build gui/NetZapret.Gui/NetZapret.Gui.csproj -c Release -warnaserror`
  - `dotnet test NetZapret.sln -c Release --no-build`
  - `dotnet test gui/NetZapret.Gui.sln -c Release`
  - `dotnet test installer/NetZapret.Installer.sln -c Release -warnaserror`
- Не ослабляй и не удаляй проверки в тестах ради «зелёного» прогона. Если
  что-то не проверено вживую — прямо напиши об этом в описании PR.
- Сообщения коммитов — по-русски: заголовок одной строкой без точки, в теле —
  что было, почему это оказалось неверным, чем измерено и что стало. Если
  правка чинит issue — добавь `Fixes #N`.
