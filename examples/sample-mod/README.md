# Пример мода для NetZapret (`sample-mod`)

Готовый шаблон мода, показывающий все основные возможности `NetZapret.ModApi`:

- собственная вкладка с векторной SVG-иконкой, вставленная **между встроенными
  разделами** (после «Маршрутов»);
- индикатор-точка на вкладке (`SetTabBadge`);
- кнопка-действие в боковом меню (`RegisterRailButton`);
- плитка быстрого действия на «Главной» (`RegisterHomeAction`);
- пункт в контекстном меню значка в трее (`RegisterTrayItem`);
- задача в поиске `Ctrl+K` (`RegisterSearchTask`);
- проверка в разделе «Диагностика» (`RegisterDoctorCheck`);
- хук `sing-box` (`RegisterSingBoxHook`) и хук `winws2` в супервизоре (`ISupervisorMod`);
- интерфейс через фабрику `ModUi` и хранение данных в `mods\sample-mod\data\settings.json`.

## Как собрать и проверить локально

1. Соберите проект мода:
   ```powershell
   dotnet build examples\sample-mod\SampleMod.csproj -c Release
   ```
2. Упакуйте содержимое выходной папки (`mod.json` и `SampleMod.dll`) в архив
   `sample-mod-1.0.0.nzmod` (обычный ZIP):
   ```powershell
   Compress-Archive -Path examples\sample-mod\bin\Release\net8.0-windows\mod.json, examples\sample-mod\bin\Release\net8.0-windows\SampleMod.dll -DestinationPath sample-mod-1.0.0.zip -Force
   Move-Item -Force sample-mod-1.0.0.zip sample-mod-1.0.0.nzmod
   ```
3. Откройте NetZapret → раздел **«Моды»** → **«Установить из файла…»** (или
   перетащите `.nzmod` в окно) и включите мод.

## Как добавить одобренный мод в официальный каталог

1. Посчитайте контрольную сумму архива:
   ```powershell
   (Get-FileHash sample-mod-1.0.0.nzmod -Algorithm SHA256).Hash.ToLowerInvariant()
   ```
2. Загрузите архив `.nzmod` в релиз GitHub (по HTTPS).
3. Добавьте запись в `mods/catalog.json` (формат описан в `mods/README.md`) с
   точным `sha256`, размером и ссылкой `sourceUrl` на исходный код.

## Доступные ресурсы и фабрика `ModUi`

Чтобы не настраивать стили вручную, используйте методы `ModUi`:
`PageScroll`, `Title`, `Caption`, `Mono`, `Icon`, `Card`, `PrimaryButton`,
`GhostButton`, `DangerButton`, `IconButton`, `Switch`, `Badge`, `TextBox`, `Row`.

При ручной сборке элементов WPF доступны ресурсы текущей темы через
`SetResourceReference` / `{DynamicResource ...}`:

- **Кисти:** `Backdrop`, `Surface`, `Raised`, `Border`, `CardEdge`, `Text`,
  `Muted`, `Faint`, `Accent`, `AccentFill`, `OnAccent`, `Warn`, `Danger`.
- **Стили:** `Title`, `Caption`, `Mono`, `Primary`, `Ghost`, `Destructive`,
  `IconGhost`, `Switch`, `PageScroll`.
