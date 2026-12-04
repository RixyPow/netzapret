# AdBlock (DNS) — официальный мод NetZapret

Системный DNS-блокировщик рекламы и трекеров, работающий прямо внутри `sing-box`
без второго фонового процесса и с горячей перезагрузкой списков и исключений без
разрыва активной VPN-сессии.

## Как устроен

- Подключает через `RegisterSingBoxHook` два локальных бинарных `rule_set` (`.srs`):
  - `mod-adblock` (`mods\adblock\data\adblock.srs`) — заблокированные домены;
  - `mod-adblock-allow` (`mods\adblock\data\adblock-allow.srs`) — исключения для сайтов
    и встроенные `@@||...^` исключения фильтров.
- Вставляет в `dns.rules` (после `use-application-dns.net`, `pinned` и `bootstrap`,
  строго до `fakeip` и `WithoutAddressHints`) логическое правило:
  `mod-adblock && !mod-adblock-allow` → `predefined / NXDOMAIN` без фильтра по `query_type`
  (перехватывает `A`, `AAAA`, `HTTPS` и `SVCB`).
- Работает во всех режимах, где поднят `sing-box` (включая `DnsVia=Tunnel`,
  `DnsLeakGuard=true` и режим «Десинк» с DNS-движком `DnsOnly=true`).
- При добавлении или удалении исключения для сайта пересобирается только маленький
  `adblock-allow.srs`, и `sing-box` сам подхватывает его через файловый watcher за 1–2 с
  без перезапуска движков. Исключённые домены падают дальше в штатные правила DNS
  NetZapret, сохраняя и VPN-маршрутизацию (`fakeip`), и прямой/десинк-путь.

## Сборка

```powershell
dotnet build examples\adblock-mod\NetZapret.AdBlockMod.csproj -c Release
```

В архив `.nzmod` кладутся только `mod.json` и `NetZapret.AdBlockMod.dll`
(без `NetZapret.ModApi.dll`, `.pdb` и папки `data\`).
