# Руководство по разработке модов для NetZapret

Моды позволяют расширять NetZapret без правки исходного кода программы: добавлять
темы оформления, пресеты и Lua-модули для `winws2`, правила маршрутизации, новые
разделы и кнопки в окне, проверки в «Диагностике», правки конфига `sing-box`,
фоновые службы в супервизоре и **полноценные собственные транспортные протоколы**,
работающие как родной выход туннеля.

Рабочий шаблон проекта лежит в [`examples/sample-mod/`](../examples/sample-mod/).

---

## Содержание

1. [Архитектура и жизненный цикл](#1-архитектура-и-жизненный-цикл)
2. [Быстрый старт: первый мод](#2-быстрый-старт-первый-мод)
3. [Контентные моды без C#](#3-контентные-моды-без-c)
4. [Интерфейс окна (`IMod` и `ModUi`)](#4-интерфейс-окна-imod-и-modui)
5. [Сеть, движки и собственные протоколы](#5-сеть-движки-и-собственные-протоколы)
6. [Безопасность, целостность и секреты](#6-безопасность-целостность-и-секреты)
7. [Отладка, упаковка и публикация в каталог](#7-отладка-упаковка-и-публикация-в-каталог)

---

## 1. Архитектура и жизненный цикл

NetZapret работает в **двух процессах**, и моды учитывают это разделение:

| Процесс | За что отвечает | Какие интерфейсы мода загружает |
|---|---|---|
| `NetZapret.exe` (окно) | Интерфейс WPF, трей, вкладки, сборка `runtime\singbox.json`, диагностика | `IMod` |
| `NetZapret.exe --supervisor` (фоновый супервизор) | Запуск и контроль `sing-box`, `winws2`, служб модов, WFP Kill Switch | `ISupervisorMod` (если в `mod.json` указано `"runInSupervisor": true`) + декларативные службы из `RegisterSupervisorService` |

Что важно учитывать при проектировании мода:

- **Окно может закрываться в трей и открываться заново.** Сам мод при этом
  остаётся загруженным в `ModRuntime`, а хост автоматически подставляет его
  вкладки, кнопки и пункты трея в каждое новое окно. `CreateView` вкладки
  вызывается заново при каждом открытии раздела.
- **Изоляция зависимостей.** Каждый мод загружается в отдельный
  `AssemblyLoadContext` (`ModLoadContext`). Контракт `NetZapret.ModApi` и
  системные сборки WPF всегда берутся из хоста — класть `NetZapret.ModApi.dll`
  в архив мода **нельзя**.
- **Выгрузка `.dll` в .NET.** Если пользователь обновил или удалил уже
  загруженный `.dll`-мод, файл на диске заменяется при следующем запуске окна
  (отложенная установка/удаление). Папка `mods\<id>\data\` при обновлении
  всегда сохраняется.
- **Безопасный режим.** Ключ `NetZapret.exe --no-mods` отключает загрузку всех
  модов. Если прошлый запуск программы аварийно оборвался во время `Initialize`
  мода, предохранитель `ModCrashGuard` автоматически включит безопасный режим
  при следующем старте и покажет имя проблемного мода.
- **Изоляция ошибок.** Все вызовы мода из хоста обёрнуты в `try/catch`: сбой
  одного мода записывается в журнал и отображается на его карточке, но не роняет
  окно и не ломает сборку конфигов.

---

## 2. Быстрый старт: первый мод

### Структура папки мода

Готовый мод — папка `mods\<id>\` (или архив `.nzmod` / `.zip` с тем же
содержимым в корне либо внутри одной общей папки):

```text
my-mod/
├── mod.json            # обязательный манифест (UTF-8, до 64 КБ)
├── MyMod.dll           # входная сборка C# (если мод с кодом)
├── helper.exe          # необязательные вспомогательные файлы/бинарники
├── themes/             # необязательные темы оформления
├── presets/            # необязательные пресеты winws2 (*.txt)
├── rules.yaml          # необязательные правила маршрутизации
├── lists/              # необязательные списки доменов и подсетей
├── blobs/              # необязательные бинарные (*.bin) и hex (*.hex) подделки
├── lua/                # необязательные Lua-модули для winws2
└── data/               # создаётся хостом для личных настроек мода (НЕ класть в архив!)
```

### Формат `mod.json`

```json
{
  "id": "my-mod",
  "name": "Мой мод",
  "version": "1.0.0",
  "author": "Имя автора",
  "description": "Краткое описание того, что делает мод.",
  "apiVersion": 1,
  "entry": "MyMod.dll",
  "runInSupervisor": false,
  "homepage": "https://github.com/user/my-mod"
}
```

Правила полей:

- `id` — строчные латинские буквы, цифры и дефис (`a-z`, `0-9`, `-`), длина от 2
  до 48 символов, начинается и заканчивается буквой или цифрой. Должен совпадать
  с именем папки в `mods\`.
- `name`, `version`, `author` — обязательные непустые строки.
- `description` — до 2000 символов.
- `apiVersion` — версия контракта `NetZapret.ModApi` (текущая: `1`).
- `entry` — относительный путь к входной `.dll` внутри папки мода. Для чисто
  контентного мода поле можно опустить.
- `runInSupervisor` — `true`, если сборка реализует `ISupervisorMod` и должна
  подключаться внутри `NetZapret.exe --supervisor`.
- `homepage` — необязательная ссылка `https://` или `http://`.

### Файл проекта `.csproj`

Начиная с `v2.0` (подготовка в `master`) NetZapret переведён на **.NET 10 (LTS)**, а
WPF-хост `NetZapret.Gui` работает под **Windows x64 (`net10.0-windows`, WPF)**.
Если мод должен загружаться и на прошлых выпусках `1.15.x` под `.NET 8`, собирайте
архив с `TargetFramework=net8.0-windows` и `LangVersion=12` (хост `.NET 10` штатно
грузит `net8.0-windows`-сборки; пример — `examples/bench-mod/Pack.props`):

```xml
<Project Sdk="Microsoft.NET.Sdk">

  <PropertyGroup>
    <TargetFramework>net10.0-windows</TargetFramework>
    <PlatformTarget>x64</PlatformTarget>
    <UseWPF>true</UseWPF>
    <Nullable>enable</Nullable>
    <ImplicitUsings>enable</ImplicitUsings>
    <EnableDynamicLoading>true</EnableDynamicLoading>
  </PropertyGroup>

  <ItemGroup>
    <!--
      Private=false и ExcludeAssets=runtime обязательны: NetZapret.ModApi.dll
      всегда предоставляет сам NetZapret.exe.
    -->
    <Reference Include="NetZapret.ModApi">
      <HintPath>путь\к\NetZapret.ModApi.dll</HintPath>
      <Private>false</Private>
      <ExcludeAssets>runtime</ExcludeAssets>
    </Reference>
  </ItemGroup>

  <ItemGroup>
    <None Include="mod.json" CopyToOutputDirectory="PreserveNewest" />
  </ItemGroup>

</Project>
```

> **Совет:** если ваш проект собирается внутри клона репозитория NetZapret,
> вместо `<Reference>` используйте `<ProjectReference Include="..\..\src\NetZapret.ModApi\NetZapret.ModApi.csproj" Private="false" ExcludeAssets="runtime" />`.

### Минимальный класс мода

Класс должен быть `public`, неабстрактным, реализовывать `IMod` (и/или
`ISupervisorMod`) и иметь открытый конструктор без параметров:

```csharp
using System.Windows;
using System.Windows.Controls;
using NetZapret.ModApi;

namespace MyMod;

public sealed class MyModEntry : IMod
{
    public void Initialize(IModContext context)
    {
        context.RegisterTab(new ModTab(
            Id: "main",
            Title: "Мой мод",
            Glyph: "\uEA86",
            CreateView: () =>
            {
                var panel = new StackPanel();
                panel.Children.Add(ModUi.Title("Мой мод"));
                panel.Children.Add(ModUi.Card(ModUi.Caption(
                    $"Запущен на NetZapret {context.HostVersion}.")));
                return ModUi.PageScroll(panel);
            }));

        context.Log("мод успешно запущен");
    }
}
```

---

## 3. Контентные моды без C#

Если вам не нужен исполняемый код на C#, просто опустите `entry` в `mod.json` и
разложите нужные папки рядом с манифестом:

### Темы оформления (`themes\<имя>\theme.json`)

- Каждая подпапка с `theme.json` (до 512 КБ) автоматически появляется в разделе
  «Оформление».
- Фоновые изображения и ассеты храните рядом с `theme.json` внутри той же папки
  темы (пути наружу папки темы и символические ссылки отклоняются).

### Пресеты `winws2` (`presets\*.txt`)

- Каждый `.txt` появляется в списке пресетов на вкладке «Десинк».
- В аргументах пресетов модов **запрещены** опасные флаги `winws2`:
  `--debug`, `--pidfile`, `--daemon`, `--uid`, `--gid`, `--user`, `--writeable`,
  `--chroot`. Пресет с любым из них автоматически отклоняется при проверке.
- Списки, блобы и Lua-модули, поставляемые этим же модом, синхронизируются в
  рабочие папки Zapret с префиксом `mod-<id>-`. Например, файл
  `mods\my-mod\lists\sites.txt` доступен пресету как `lists\mod-my-mod-sites.txt`.

### Списки, подделки и Lua (`lists\`, `blobs\`, `lua\`)

- `lists\*` — списки доменов и IP-подсетей; копируются как `lists\mod-<id>-<имя>`.
- `blobs\*.bin` и `blobs\*.hex` — файлы подделок пакетов; копируются в папку
  блобов как `mod-<id>-<имя>`.
- `lua\*.lua` — модули Lua для `winws2`; копируются как `lua\mod-<id>-<имя>`.
- При выключении или удалении мода все синхронизированные файлы `mod-<id>-*`
  удаляются автоматически.

### Правила маршрутизации (`rules.yaml`)

- Формат совпадает с `config\rules.yaml`.
- Приоритет: **пользовательские `config\rules.user.yaml` → правила активных модов → базовые правила NetZapret**.
  Пользователь всегда может переопределить правило мода (в том числе выключить
  его через `mode: off`).
- Относительные пути к спискам (`lists/...`) внутри `rules.yaml` мода
  разрешаются относительно папки самого мода (выход за пределы папки через `..`
  заблокирован).

---

## 4. Интерфейс окна (`IMod` и `ModUi`)

### Размещение вкладок (`RegisterTab` и `ModTabPlacement`)

Вкладку можно поставить **в любое место бокового меню**, включая позиции прямо
между встроенными разделами:

```csharp
context.RegisterTab(new ModTab(
    Id: "panel",
    Title: "Мой протокол",
    Glyph: "\uE945",
    CreateView: () => BuildPage(context))
{
    Icon = ModIcon.FromGeometry("M12,2 L4,5.5 V11.2 C4,16.5 7.4,21.2 12,22.5 C16.6,21.2 20,16.5 20,11.2 V5.5 Z"),
    Placement = new ModTabPlacement(
        AnchorSection: "vpn",
        Position: ModTabPosition.After),
    Tooltip = "Настройка и статус протокола",
});
```

Полный ключ вкладки мода имеет вид `mod:<id-мода>:<id-вкладки>` (например,
`mod:my-mod:panel`) — его можно передавать в `context.OpenSection(...)` и
использовать как `AnchorSection` для соседней вкладки.

**Встроенные ключи разделов для `AnchorSection`:**

| Ключ | Раздел | Ключ | Раздел |
|---|---|---|---|
| `status` | Главная | `dns` | DNS |
| `vpn` | VPN | `hosts` | Пины (hosts) |
| `desync` | Десинк | `watch` | Наблюдение |
| `routes` | Маршруты | `doctor` | Диагностика |
| `tgproxy` | Прокси Telegram | `look` | Оформление |
| `check` | Проверка блокировок | `mods` | Моды |
| `speed` | Замер скорости | `more` | Ещё |

Если `Placement` не задан (`null`) или `AnchorSection` равен `null`, вкладка
попадает в отдельную группу внизу меню (`GroupTitle`, по умолчанию
«Вкладки модов»), с сортировкой по `Order`.

### Иконки (`ModIcon`) и точка-индикатор (`SetTabBadge`)

- `ModIcon.FromGlyph("\uEA86")` — символ из шрифта `Segoe Fluent Icons` / `Segoe MDL2 Assets`.
- `ModIcon.FromGeometry("M...")` — векторный SVG/XAML-путь (`StreamGeometry`);
  автоматически перекрашивается под цвет текста/акцента текущей темы.
- `ModIcon.FromImageFile(Path.Combine(context.Mod.Directory, "icon.png"))` — PNG/ICO
  файл из папки мода (загружается с `BitmapCacheOption.OnLoad`, не блокируя файл).
- `context.SetTabBadge("panel", true)` — включает или выключает акцентную
  точку-индикатор на вкладке мода (удобно, когда требуется внимание пользователя).

### Остальные точки расширения окна

- **`RegisterRailButton(ModRailButton)`** — кнопка-действие в боковом меню без
  отдельной страницы (поддерживает тот же `ModTabPlacement`).
- **`RegisterHomeAction(ModHomeAction)`** — плитка быстрого действия на вкладке
  «Главная».
- **`RegisterTrayItem(ModTrayItem)`** — пункт в контекстном меню значка в трее
  (поддерживает `Icon` и `IsDanger = true`).
- **`RegisterSearchTask(ModSearchTask)`** — команда в быстром поиске `Ctrl+K`
  (вкладки модов индексируются в `Ctrl+K` автоматически).
- **`RegisterDoctorCheck(sectionTitle, () => items)`** — отдельная карточка
  проверок на вкладке «Диагностика» с уровнями `ModDoctorLevel.Ok`, `Warn`, `Bad`.
- **`IMod.CreateSettingsView()`** — компактная панель настроек, открываемая
  кнопкой «Настройки» на карточке мода во вкладке «Моды».

### Фабрика элементов `ModUi` и работа с темами

Все элементы из `ModUi` привязаны к динамическим ресурсам NetZapret через
`SetResourceReference`, поэтому автоматически перекрашиваются при смене темы
(светлая, тёмная и любые пользовательские темы):

- Текст: `ModUi.Title`, `ModUi.SectionHeading`, `ModUi.Caption`, `ModUi.Mono`, `ModUi.Info`.
- Контейнеры: `ModUi.PageScroll`, `ModUi.Card`, `ModUi.RowLine`, `ModUi.Expander`, `ModUi.SegmentGroup`, `ModUi.Row(title, rightControl, subtitle, info)`.
- Кнопки: `ModUi.PrimaryButton`, `ModUi.GhostButton`, `ModUi.DangerButton`,
  `ModUi.IconButton`, `ModUi.Button(text, onClick, kind, icon, tooltip)`.
- Ввод и статусы: `ModUi.Switch`, `ModUi.SwitchWithLabel`, `ModUi.TextBox`, `ModUi.TextBoxWithHint`,
  `ModUi.PasswordBox` (для ссылок, ключей и паролей), `ModUi.ComboBox`, `ModUi.Badge`, `ModUi.SetBadge`, `ModUi.ProgressBar`, `ModUi.Icon`.

**Правила оформления, чтобы страница мода выглядела как родная:**

1. **Не зашивайте цвета (`Brushes.Black`, `#FFFFFF`) в код.** Используйте
   `SetResourceReference` с ключами темы NetZapret:
   - фоны: `Chrome` (фон страницы), `Surface` (карточка), `Raised` (вложенная плашка);
   - текст и статусы: `Text`, `Muted`, `Accent`, `OnAccent`, `Warn`, `Danger`;
   - рамки: `CardEdge`, `Border`.
2. **Толщина рамок:** в NetZapret карточки используют `BorderThickness = 2`,
   бейджи и кнопки `1.5`, без промежуточных полупикселей (`1` может мылиться
   на дробном масштабе DPI). `ModUi.Card` и `ModUi.Badge` соблюдают это сами.
3. **Подписка на смену темы и таймеры:** если вы подписались на
   `context.ThemeChanged` или завели `DispatcherTimer` / `CancellationTokenSource`
   внутри страницы вкладки — **обязательно отписывайтесь и останавливайте их в
   событии `Unloaded` страницы**, чтобы не копить утечки при переключении вкладок.

---

## 5. Сеть, движки и собственные протоколы

Моды могут влиять на реальную сетевую работу шестью способами:

1. **Собственная схема ключей на вкладке «VPN» (`RegisterProtocol` + `ISupervisorMod`)** — *рекомендуемый способ для протоколов*.
2. **Постоянный выход туннеля (`RegisterTunnelExit` + `ISupervisorMod`)** — для отдельных локальных шлюзов вне «Отдельных ключей».
3. **Пользовательский DNS-резолвер на вкладке «DNS» (`RegisterDnsResolver`)** — локальные DNS-прокси и внешние серверы DoH / DoT / DoQ / DoH3.
4. **Правка JSON-конфига `sing-box`** (`RegisterSingBoxHook`).
5. **Правка командной строки `winws2`** (`ISupervisorMod.ConfigureWinws`).
6. **Фоновые процессы и задачи в супервизоре** (`CreateServices`, `RegisterSupervisorService` / `UnregisterSupervisorService`, `RunBackgroundAsync`).

### Рекомендуемый рецепт: свой протокол как «Отдельные ключи» на вкладке «VPN» (`RegisterProtocol`)

Главное преимущество `RegisterProtocol` перед `RegisterTunnelExit` — **никакого
второго параллельного VPN в фоне**: пользователь добавляет ключи `myproto://...`
на вкладке «VPN» («+ Добавить», `Ctrl+V`, QR, файл) наравне с VLESS/WireGuard,
а ваш клиентский процесс (`myproto.exe`) поднимается **только** если ключ выбран
пользователем, указан в правиле/пуле маршрутов или включён в автоподбор.

#### Шаг 1. Зарегистрировать схему в `IMod.Initialize`

```csharp
context.RegisterProtocol(new ModProtocolHandler
{
    Scheme = "myproto",            // строчные латинские буквы, не встроенная схема
    DisplayName = "MyProto",       // колонка протокола на вкладке «VPN»
    ParseKey = rawUri =>
    {
        if (!TryParseMyProto(rawUri, out var p, out var err))
            return (null, err);    // без секретов в тексте ошибки!

        return (new ModParsedKey
        {
            Name = p.Name,                          // имя из #Фрагмента
            ProtocolName = "MyProto",
            TransportLabel = "Reality · Edge",      // плашка транспорта на карточке
            DisplayAddress = $"{p.Host}:{p.Port}",  // адрес в строке (не 127.0.0.1)
            LocalHost = "127.0.0.1",
            LocalPort = _settings.SocksPort,        // при нескольких активных ключах хост сдвинет порт сам
            LocalUsername = _settings.SocksUser,
            LocalPassword = _settings.SocksPass,
            BypassProcessNames = ["myproto.exe"],   // мимо TUN и DNS-перехвата
            BypassHosts = [p.Host, p.EdgeHost],     // IP/CIDR + домены (идут в DirectBypassIps / DirectBypassDomains)
        }, null);
    },
    // По умолчанию false: ключ не запускает клиент, пока пользователь сам его не выберет.
    IncludeInAutoPick = () => _settings.IncludeInAutoPick,
    // Вызывается перед каждым запуском движков. Пустой список = выбран другой VPN / WARP / «Десинк».
    OnPrepareActiveKeys = activeKeys => WriteActiveClientsJson(context.Mod.DataDirectory, activeKeys),
});
```

Дополнительно мод может добавлять ключи со своей страницы настроек через
`context.AddVpnKey(rawUri, out var msg)` и читать список своих ключей через
`context.GetVpnKeys("myproto")`. Из соображений безопасности оба метода работают
**строго со схемами, зарегистрированными этим же модом** — прочитать VLESS- или
Trojan-ключи пользователя мод не может.

#### Шаг 2. В `ISupervisorMod.CreateServices` запускать клиент только для активных ключей

Укажите `"runInSupervisor": true` в `mod.json` и реализуйте `ISupervisorMod`:

```csharp
public sealed class MyProtocolMod : IMod, ISupervisorMod
{
    public IReadOnlyList<ModProcessServiceSpec> CreateServices(ISupervisorModContext context)
    {
        // Читаем список, который OnPrepareActiveKeys записал перед стартом движков.
        var active = LoadActiveClientsJson(context.Mod.DataDirectory);
        if (active.Count == 0)
            return []; // выбран другой VPN / WARP / «Десинк» — клиент не поднимается!

        return active.Select(entry => new ModProcessServiceSpec
        {
            Name = entry.ServiceName,                 // "client", "client-2", ...
            ExecutablePath = "myproto.exe",           // относительно папки мода
            WorkingDirectory = context.Mod.DataDirectory,
            // Секреты только в файле конфига внутри data\, НЕ в аргументах!
            Arguments = ["client", "--config", entry.ConfigPath],
            ReadyTcpPort = entry.LocalPort,
            ReadyTimeoutSeconds = 20,
            // ВАЖНО: StartBeforeEngines = false (см. примечание про DnsGuard ниже!)
            StartBeforeEngines = false,
            AllowThroughKillSwitch = true,            // пропуск через WFP Kill Switch
        }).ToList();
    }
}
```

> **Почему для клиентов с доменным адресом сервера нужен `StartBeforeEngines = false`:**
> Супервизор включает защиту от утечки DNS (`DnsGuard`, блокирующую UDP/53 службы
> `Dnscache`) **до** запуска сервисов. Если ваш клиент стартует до `sing-box`
> (`StartBeforeEngines = true`) и пытается разрешить доменное имя VPS через системный
> DNS, он упрётся в собственный `DnsGuard` и провисит до таймаута `ReadyTimeoutSeconds`,
> пока не поднимется `sing-box`. При `StartBeforeEngines = false` сначала за ~1 с
> стартует `sing-box` (поднимает `netzapret0` и прямой резолв всех доменов из
> `BypassHosts` / `DirectBypassDomains`), и сразу за ним ваш клиент подключается
> с первой попытки за секунду. `StartBeforeEngines = true` имеет смысл только если
> клиент ходит строго по IP или использует собственный встроенный DoH без системного DNS.

### Альтернатива: постоянный выход туннеля (`RegisterTunnelExit`)

Если ваш мод поднимает не список ключей, а единственный постоянный локальный
SOCKS5-шлюз (вне папки «Отдельные ключи»), используйте `RegisterTunnelExit`:

```csharp
context.RegisterTunnelExit(() =>
{
    if (!_settings.Enabled || !_settings.HasValidProfile)
        return null; // null означает «выход сейчас выключен»

    return new ModTunnelExit
    {
        Tag = "myproto",                 // уникальный тег outbound в sing-box
        Name = "MyProto (EU)",           // читаемое имя в UI и журнале
        Host = "127.0.0.1",              // локальный SOCKS5-клиент мода
        Port = _settings.SocksPort,      // например 10820
        Username = _settings.SocksUser,  // рекомендуем случайные учётные данные
        Password = _settings.SocksPass,
        PreferByDefault = _settings.PreferByDefault,
        // Критично от петли маршрутизации!
        BypassProcessNames = ["myproto.exe"],
        BypassHosts = [_profile.ServerHost, _profile.RelayHost],
    };
});
```

Что NetZapret делает автоматически при сборке `runtime\singbox.json` (и для
активных ключей `RegisterProtocol`, и для `RegisterTunnelExit`):

- Считает, что у пользователя **есть выход туннеля** (`HasTunnelExit == true`),
  поэтому режимы «Гибрид» и «Всё через VPN» работают даже без подписки и WARP.
- Добавляет в `outbounds` исходящий `type: "socks"`, `version: "5"` с тегом `Tag`,
  учётными данными и защитой от конфликта портов с `Clash API` / `health-in`.
- Вставляет правило `process_name -> direct` для всех `BypassProcessNames` **раньше
  `hijack-dns`**, чтобы ни TCP/UDP, ни DNS-запросы клиентского процесса не
  зациклились в TUN.
- Разделяет `BypassHosts` на IP/подсети и домены:
  - внешние IP/CIDR попадают в `tun.route_exclude_address` и в раннее правило
    `ip_cidr -> direct` (loopback `127.0.0.0/8` в `route_exclude_address`
    не добавляется);
  - домены попадают в `DirectBypassDomains` — разрешаются мимо FakeIP и идут
    строго напрямую во всех режимах, включая «Только туннель без исключений».
- Зарезервированные теги (`direct`, `block`, `dns-out`, `auto`, `auto-latency`,
  `proxy-exit`, `dns-path`, `warp`) и встроенные схемы URI (`vless`, `trojan`,
  `wireguard`, `http`, `https` и т. д.) хост отклоняет.

**Важные правила для клиентского процесса собственного протокола:**

- **Выключайте собственные TUN и системный прокси** внутри вашего клиента
  (`tun: false`, `sys_proxy: false`): перехват трафика и маршруты ведёт
  `sing-box` NetZapret, два TUN-адаптера мешают друг другу.
- **Выключайте встроенный обход RU-сегмента** в клиенте, если его дублирует
  NetZapret (`bypass_ru: false`), иначе правила вкладки «Маршруты» не смогут
  пустить выбранные домены через туннель.
- **Выставляйте `AllowThroughKillSwitch = true`**, иначе при включённом
  Kill Switch (WFP) клиентский процесс мода не сможет достучаться до своего
  внешнего сервера.
- После изменения настроек в UI вызовите `context.OfferEnginesRestart("причина")`,
  чтобы пользователь мог применить правки одним нажатием.

### Пользовательский DNS-резолвер (`RegisterDnsResolver`)

Мод может добавить на вкладку «DNS» (в раздел **«От модов»**) собственный
резолвер — как локальный DNS-прокси (например, `SmartDNS`, `AdGuardHome`,
свою обёртку `dnscrypt-proxy` на `127.0.0.1:53531`), так и внешний сервер
по протоколам `udp`, `tcp`, `https` (DoH), `tls` (DoT), `quic` (DoQ) или
`h3` (DoH3).

```csharp
context.RegisterDnsResolver(new ModDnsResolver
{
    Id = "smartdns",
    Name = "SmartDNS локальный",
    Note = "свой кэш, фильтрация",
    Type = "udp",                // udp | tcp | https | tls | quic | h3
    Host = "127.0.0.1",          // localhost нормализуется в 127.0.0.1
    Port = 53531,
    BypassProcessNames = ["smartdns.exe"],
    BypassHosts = ["9.9.9.9", "dns.quad9.net"],
    // Вызывается перед каждым запуском движков и при выключении мода.
    // Если выбран другой резолвер (или «Десинк» без DNS-движка) — приходит null.
    OnPrepareActive = active =>
    {
        if (active is not null)
        {
            context.RegisterSupervisorService(new ModProcessServiceSpec
            {
                Name = "smartdns",
                ExecutablePath = "smartdns.exe",
                WorkingDirectory = context.Mod.DataDirectory,
                Arguments = ["-c", Path.Combine(context.Mod.DataDirectory, "smartdns.conf")],
                StartBeforeEngines = true,      // поднять до sing-box (как dnscrypt-proxy)
                AllowThroughKillSwitch = true,  // пропустить через WFP Kill Switch и DnsLeakGuard
            });
        }
        else
        {
            context.UnregisterSupervisorService("smartdns");
        }
    },
});
```

Как это работает в NetZapret:

- При выборе резолвера мода на вкладке «DNS» в «Десинке» автоматически
  поднимается DNS-движок `sing-box` без VPN-выхода (`NeedsDnsEngine`), а в
  «Гибриде» и «Туннеле» `remote` DNS переключается на резолвер мода.
- Для локального DNS-прокси на `127.0.0.1` / `::1` (`IsLoopback`) путь через
  туннель и автопереключение `dns-path` отключаются (как для встроенного
  `dnscrypt-proxy`), а `BypassProcessNames` и `BypassHosts` идут напрямую
  до `hijack-dns`, чтобы демон мода не зацикливался в TUN.
- Для внешних серверов (`https`/`tls`/`quic`/`h3` по внешнему IP или домену)
  полностью работает выбор пути DNS («авто» / «напрямую» / «через туннель»).
- Если мод выключен или удалён, NetZapret автоматически и безопасно откатывается
  на обычный `DnsServer` без потери сети.

### Правка конфига `sing-box` (`RegisterSingBoxHook`)

Подходит для добавления правил маршрутизации, кастомных DNS-записей, исходящих
или тонкой настройки `runtime\singbox.json`:

```csharp
context.RegisterSingBoxHook(hook =>
{
    if (hook.DnsOnly)
        return;

    if (hook.Config["route"]?["rules"] is JsonArray rules)
    {
        rules.Add(new JsonObject
        {
            ["domain_suffix"] = new JsonArray { "example.internal" },
            ["outbound"] = "direct",
        });
    }

    hook.Log($"добавлено правило для режима {hook.Mode}");
});
```

Если хук выбросит исключение, NetZapret откатит только правки этого мода и
завершит сборку конфига.

> **Важно про `System.Text.Json`:** если вы сами сериализуете `JsonObject` /
> `JsonArray` в своём коде через `ToJsonString(options)`, обязательно передавайте
> `TypeInfoResolver = new DefaultJsonTypeInfoResolver()` и
> `Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping` — иначе `JsonArray { "..." }`
> при выключенной рефлексии бросит `InvalidOperationException`. В самом
> `ModRuntime.ApplySingBoxHooks` хост уже использует эти настройки.

### Правка аргументов `winws2` (`ISupervisorMod.ConfigureWinws`)

```csharp
public void ConfigureWinws(ISupervisorModContext context, WinwsHookContext winws)
{
    winws.Arguments.Add("--new");
    winws.Arguments.Add("--filter-tcp=443");
    winws.Arguments.Add("--hostlist-domains=example.test");
    winws.Arguments.Add("--lua-desync=fake:blob=fake_default_tls:tcp_md5");
}
```

Все аргументы, добавленные в `ConfigureWinws`, проверяются на запрещённые
опасные флаги (`--debug`, `--pidfile`, `--daemon`, `--uid`, `--gid`, `--user`,
`--writeable`, `--chroot`).

### Фоновые процессы и `RunBackgroundAsync`

- **Декларативная служба без `ISupervisorMod`:** если моду нужно просто запустить
  внешний бинарник вместе с движками без динамической логики в супервизоре, можно
  вызвать `context.RegisterSupervisorService(spec)` (и снять его при необходимости
  через `context.UnregisterSupervisorService(name)`, например внутри
  `OnPrepareActive` / `OnPrepareActiveKeys`).
  Хост запишет защищённый SHA-256 список служб и передаст его супервизору.
- **Фоновый цикл в C#:** метод `ISupervisorMod.RunBackgroundAsync(ctx, ct)`
  работает всё время, пока запущены движки, и получает отмену `ct` при их
  остановке.
- Вывод `stdout`/`stderr` каждой службы мода пишется в `runtime\mod-<id>-<имя>.log`
  в кодировке UTF-8, а сам процесс включается в `ProcessJob` супервизора и
  гарантированно завершается при остановке движков или аварийном выходе.

---

## 6. Безопасность, целостность и секреты

NetZapret защищает пользователя от подмены файлов и утечки ключей на уровне
загрузчика модов. Знание этих правил сэкономит часы отладки:

### Контроль целостности (`IntegritySha256`)

- NetZapret вычисляет единый `SHA-256` **по всем файлам внутри `mods\<id>\`,
  кроме подпапки `data\`** (учитываются относительные пути и содержимое каждого
  файла: `.dll`, `.exe`, `mod.json`, пресеты, Lua, списки и т. д.).
- **Никогда не пишите изменяемые файлы в корень `mods\<id>\`!** Любая запись
  вне `mods\<id>\data\` изменит `IntegritySha256`, и при следующем запуске
  доверие к моду будет автоматически сброшено (а супервизор откажется его
  загружать).
- Все настройки, сгенерированные конфиги, кэши и телеметрию храните строго в
  `context.Mod.DataDirectory` (`mods\<id>\data\`). Эта же папка сохраняется при
  обновлении мода поверх старой версии.

### Подтверждение доверия (`RequiresTrustConfirmation`)

Перед включением стороннего (не из официального каталога) мода пользователь
видит окно подтверждения, если мод содержит **хотя бы одно** из следующего:

- сборку `.dll` (`entry`);
- Lua-модули (`lua\*.lua`) — `winws2` поддерживает системные вызовы Lua;
- пресеты (`presets\*.txt`);
- правила маршрутизации (`rules.yaml`).

Чистые темы оформления (`themes\`) и списки/блобы без кода включаются без
дополнительного предупреждения (но при подмене файлов мода из каталога
предупреждение всё равно сработает).

### Ограничения архивов и путей

Установщик и загрузчик отклоняют:

- выход за пределы папки (`..`), абсолютные пути, двоеточия (`:` / NTFS ADS),
  зарезервированные имена Windows (`CON`, `PRN`, `AUX`, `NUL`, `COM1`..`LPT9`);
- символические ссылки и точки повторного анализа NTFS (`ReparsePoint` / junction);
- сетевые UNC-пути (`\\server\share`) для `ExecutablePath` и `WorkingDirectory`;
- манифесты `mod.json` крупнее 64 КБ, `theme.json` крупнее 512 КБ и архивы с
  более чем 2048 записями;
- загрузку из каталога по незащищённому `http://` или с понижением `https://` → `http://`.

### Работа с секретами

1. **Никогда не передавайте ключи, пароли и ссылки подписок в `Arguments`**
   внешнего процесса — командная строка видна другим программам в системе и
   может попасть в диагностику. Пишите конфиг с секретом в `data\client.json`
   и передавайте в аргументах только путь к этому файлу.
2. **Не печатайте секреты в `context.Log(...)` и в тексты исключений.** Хост
   прогоняет логи через `LogSecrets.Scrub`, но сам мод обязан не отдавать сырые
   ключи при разборе ссылок или ошибок.
3. **Маскируйте поля ввода секретов в UI** с помощью `ModUi.PasswordBox`.
4. **Защищайте локальный SOCKS5-порт учётными данными** (случайные логин/пароль
   в `data\settings.json`), чтобы посторонние программы на `127.0.0.1` не могли
   пользоваться вашим выходом без ведома пользователя.

---

## 7. Отладка, упаковка и публикация в каталог

### Упаковка `.nzmod`

Архив `.nzmod` — это обычный ZIP-архив (расширение `.nzmod` удобно для
перетаскивания прямо на вкладку «Моды»). В корне архива должны лежать
`mod.json`, ваша `.dll` (без `NetZapret.ModApi.dll`!) и дополнительные ресурсы
вроде бинарников, тем или пресетов:

```powershell
# Пример упаковки папки stage\ в my-mod-1.0.0.nzmod
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory(".\stage", ".\my-mod-1.0.0.nzmod", "Optimal", $false)
(Get-FileHash ".\my-mod-1.0.0.nzmod" -Algorithm SHA256).Hash.ToLowerInvariant()
```

### Где смотреть логи при отладке

- `runtime\supervisor.log` — общий журнал окна и фонового супервизора:
  - строки окна начинаются с `[HH:mm:ss]` (`моды`, `[<id-мода>]` — загрузка,
    установка, отключение, регистрация ключей/выходов, ошибки вкладок и хуков `sing-box`);
  - строки супервизора начинаются с `YYYY-MM-DD HH:mm:ss` — порядок запуска
    служб модов (`до sing-box` / после), исключения WFP Kill Switch и ошибки `ISupervisorMod`.
- `runtime\mod-<id>-<имя>.log` — `stdout`/`stderr` каждого фонового процесса мода
  (плюс отметки старта, готовности порта и остановки).
- `runtime\singbox.json` — итоговый конфиг `sing-box` после `RegisterProtocol` /
  `RegisterTunnelExit` и `RegisterSingBoxHook` (проверяется командой
  `sing-box.exe check -c runtime\singbox.json`).
- **Отчёт поддержки (`netzapret-report-*.zip`)** автоматически включает `mods.txt`
  (список модов, доверие, ошибки, отложенные обновления/удаления), выжимку
  `sing-box` (процессы мимо TUN и порты локальных выходов в `network.txt`) и
  журналы `mods/mod-*.log` (плюс `.1.log`) с автоматической очисткой секретов.
- Вкладка «Моды» показывает ошибку последнего запуска прямо на карточке мода.
- **Блокировки файлов при обновлении и удалении:** сборки `.dll` и `.pdb` модов
  загружаются из памяти (`LoadFromStream`), поэтому ни окно, ни супервизор не
  держат файловую блокировку на `.dll` на диске. Если внешний `.exe` мода занят
  работающим обходом, удаление и обновление атомарно откладываются без
  повреждения `mod.json` и `data\` и завершаются после остановки движков по
  кнопке «Обновить» (или при следующем старте).
- Если мод мешает старту окна — запустите `NetZapret.exe --no-mods` и отключите
  или переустановите его.

### Публикация в `mods/catalog.json`

Чтобы мод появился во встроенном каталоге, приложите архив релиза по `https://`
и точный 64-значный `sha256` файла в нижнем регистре:

```json
{
  "id": "my-mod",
  "name": "Мой мод",
  "author": "Имя автора",
  "trust": "approved",
  "version": "1.0.0",
  "apiVersion": 1,
  "description": "Краткое описание мода.",
  "downloadUrl": "https://github.com/user/my-mod/releases/download/v1.0.0/my-mod-1.0.0.nzmod",
  "size": 12345,
  "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "sourceUrl": "https://github.com/user/my-mod"
}
```

### Чеклист перед выпуском мода

- [ ] Сборка выполнена в `Release` под `x64`, в архиве нет `NetZapret.ModApi.dll`,
      `.pdb` и временной папки `data\`.
- [ ] Все изменяемые файлы мод пишет строго в `context.Mod.DataDirectory`.
- [ ] Интерфейс проверен в светлой и тёмной темах, нет зашитых цветов и утечек
      таймеров/подписок при уходе со вкладки (`Unloaded`).
- [ ] Секреты не попадают в аргументы запуска процессов, сообщения об ошибках и
      журналы.
- [ ] Если мод добавляет транспортный протокол: предпочтительно используется
      `RegisterProtocol` (чтобы не запускать второй параллельный VPN); выставлены
      `StartBeforeEngines = false` (если клиент резолвит домен сервера через системный
      DNS под `DnsGuard`), `AllowThroughKillSwitch = true`, `BypassProcessNames` и
      `BypassHosts`, а внутри клиента отключены собственные `tun` и системный прокси.
- [ ] Проверена чистая установка из `.nzmod`, включение с подтверждением, работа
      после перезапуска и обновление поверх старой версии (с сохранением `data\`).
