## Что меняется

<!-- Что было, почему это оказалось неверным, что стало. Если чинит issue — Fixes #N. -->

## Чем проверено

<!-- Тесты, замер, живой запуск. Если что-то не проверено — так и напишите. -->

## Перед отправкой

- [ ] `dotnet test`, `dotnet test gui/NetZapret.Gui.sln` и `dotnet test installer/NetZapret.Installer.sln -c Release -warnaserror` проходят
- [ ] обе части собираются с `-warnaserror` (так собирает CI)
- [ ] логика — в `src/`, а не в окне
- [ ] в изменениях нет ссылок на подписки, отдельных ключей, `config\subscriptions.json`, `config\subscriptions\`, `config\warp.json`, `config\netzapret.json` и содержимого `runtime\`
- [ ] правленые `.cmd` — ASCII и CRLF
