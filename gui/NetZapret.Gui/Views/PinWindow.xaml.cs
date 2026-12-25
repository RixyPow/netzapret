using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Media;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>Откуда взять адрес для пина.</summary>
/// <remarks>
/// Подпись и доступность меняются: пункт посредника появляется со «спрашиваю…»
/// и получает ответ, когда тот придёт (<see cref="Live"/>).
/// </remarks>
public sealed class SourceRow(string id, string name, string note, bool live = false, bool enabled = true)
    : INotifyPropertyChanged
{
    private string _note = note;
    private bool _enabled = enabled;

    public string Id { get; } = id;
    public string Name { get; } = name;

    /// <summary>Пункт живого посредника: подпись — ровно две строки, чтобы ответ не двигал список.</summary>
    public bool Live { get; } = live;

    public string Note
    {
        get => _note;
        set { _note = value; PropertyChanged?.Invoke(this, new(nameof(Note))); }
    }

    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; PropertyChanged?.Invoke(this, new(nameof(Enabled))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Одна проверка кандидата в таблице автоподбора — и выбор для пина.</summary>
/// <remarks>
/// Адрес <c>null</c> — строка «не прибивать это имя»: подбор решает за
/// человека, но последнее слово за ним, и оставить имя как есть тоже выбор.
/// </remarks>
public sealed class CheckLine(string host, string? address, string source, string detail, string time, Brush brush, bool selectable, string brushKey = "Muted")
    : INotifyPropertyChanged
{
    private bool _selected;
    private Brush _brush = brush;

    public string Host { get; } = host;
    public string? Address { get; } = address;
    public string Shown => Address ?? "—";
    public string Source { get; } = source;

    /// <summary>Ключ посредника, отдавшего адрес сейчас (<see cref="PinCandidate.Via"/>); <c>null</c> — не посредник.</summary>
    public string? Via { get; init; }

    public string Detail { get; set; } = detail;
    public string Time { get; } = time;
    public string BrushKey { get; } = brushKey;

    public Brush Brush
    {
        get => _brush;
        private set
        {
            if (ReferenceEquals(_brush, value))
                return;

            _brush = value;
            PropertyChanged?.Invoke(this, new(nameof(Brush)));
        }
    }

    internal void RefreshTheme(Func<string, Brush> find) => Brush = find(BrushKey);

    public bool Selectable { get; } = selectable;

    public bool IsSelected
    {
        get => _selected;
        set
        {
            _selected = value;
            PropertyChanged?.Invoke(this, new(nameof(IsSelected)));
            PropertyChanged?.Invoke(this, new(nameof(Mark)));
        }
    }

    public string Mark => _selected ? "✓" : string.Empty;

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Имя и проверки его кандидатов; заголовок меняется, когда подбор решил.</summary>
public sealed class CheckBlock : INotifyPropertyChanged
{
    private string _title;
    private Brush _titleBrush;
    private string _titleBrushKey;

    public CheckBlock(string host, Brush brush, string titleBrushKey = "Muted")
    {
        Host = host;
        _title = host + " — проверяю…";
        _titleBrush = brush;
        _titleBrushKey = titleBrushKey;
    }

    public string Host { get; }

    public ObservableCollection<CheckLine> Lines { get; } = [];

    public string Title
    {
        get => _title;
        set { _title = value; PropertyChanged?.Invoke(this, new(nameof(Title))); }
    }

    public Brush TitleBrush
    {
        get => _titleBrush;
        set { _titleBrush = value; PropertyChanged?.Invoke(this, new(nameof(TitleBrush))); }
    }

    internal void SetTitleBrush(string key, Func<string, Brush> find)
    {
        _titleBrushKey = key;
        TitleBrush = find(key);
    }

    internal void RefreshTheme(Func<string, Brush> find)
    {
        foreach (var line in Lines)
            line.RefreshTheme(find);

        TitleBrush = find(_titleBrushKey);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>Что выбрано в окне адреса: имя — адрес, профиль посредника и откуда адрес.</summary>
/// <param name="Source">Чей пин — пишется в <c>pin:</c> особого маршрута: имя посредника, если он один.</param>
public sealed record PinPick(
    IReadOnlyDictionary<string, string> Hosts,
    IReadOnlyDictionary<string, string>? Via,
    string Source);

/// <summary>
/// Подбор адреса для пина посредника — шаг окна пути.
/// </summary>
/// <remarks>
/// <para>
/// До 13.11 это было отдельное окно «Пин в hosts» со своим выбором пути
/// («Куда направить»), открывавшееся булавкой на карточке, — второе окно
/// на тот же вопрос, что и окно пути; владелец 13.11 счёл два окна на одно
/// лишним. Теперь путь выбирается только в окне
/// пути (<see cref="PathWindow"/>), «Пин посредника» — один из его путей,
/// а это окно лишь подбирает адрес и ничего не пишет: hosts и правило
/// записывает «Готово» окна пути (<c>RoutePins</c>).
/// </para>
/// <para>
/// Пин и маршрут по-прежнему вместе: пин посредника работает только
/// «напрямую» — иначе доменное правило сработает поверх прибитого адреса.
/// Особый маршрут так и пишется: relay-pin — режим direct.
/// </para>
/// </remarks>
public partial class PinWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    /// <summary>
    /// Что прибиваем и куда пишем маршрут.
    /// </summary>
    /// <remarks>
    /// Заведено, когда в окно пришли свои домены. Прежде оно знало ровно
    /// одну цель — часть сервиса из каталога, — и всё в нём было написано
    /// через <c>ServicePart.List</c>: путь к файлу списка. У своего домена
    /// файла нет, зона у него одна и та, что человек вписал.
    ///
    /// Различие собрано здесь, а не россыпью проверок «если домен» по всему
    /// окну: таких мест вышло бы шесть, и каждое пришлось бы держать
    /// в согласии с остальными.
    /// </remarks>
    private sealed record PinTarget
    {
        /// <summary>Заголовок окна: «Discord · Голос» либо сам домен.</summary>
        public required string Title { get; init; }

        /// <summary>Короткое имя для записок в hosts и сообщений.</summary>
        public required string Short { get; init; }

        /// <summary>Откуда взят состав — строкой для подписи.</summary>
        public required string Source { get; init; }

        /// <summary>Имена, считающиеся принадлежащими цели.</summary>
        public IReadOnlyList<string> Zones { get; set; } = [];

        /// <summary>Отложенное чтение зон с диска в фоне, чтобы не блокировать конструктор окна.</summary>
        public Func<IReadOnlyList<string>>? LoadZones { get; init; }

        /// <summary>Каким правилом записывается маршрут.</summary>
        public required MatchKind Match { get; init; }

        /// <summary>Значение правила: путь к списку либо домен.</summary>
        public required string Value { get; init; }

        /// <summary>Задано подсетями — прибивать нечего.</summary>
        public required bool ByAddress { get; init; }

        /// <summary>Куда идёт сейчас; читается при показе, а не при создании.</summary>
        public required Func<string> Current { get; init; }
    }

    private readonly PinTarget _target;

    private ZapretCatalog? _catalog;

    /// <summary>Есть ли в сети IPv6; спрашивается раз за окно, при первом выборе набора.</summary>
    private bool? _ipV6;
    private IReadOnlyList<string> _catalogServices = [];
    private IReadOnlyList<OwnCatalogEntry> _mine = [];

    /// <summary>Записи <see cref="_mine"/>, пришедшие из снимка каталога, — по ссылке, а не по имени.</summary>
    private IReadOnlySet<OwnCatalogEntry> _fromSnapshot = new HashSet<OwnCatalogEntry>();

    /// <summary>Выбранный адрес; <c>null</c> — окно закрыли без выбора.</summary>
    public PinPick? Chosen { get; private set; }

    public PinWindow(ServiceDefinition service, ServicePart part)
        : this(new PinTarget
        {
            Title = $"{service.Name} · {part.Name}",
            Short = part.Name,
            Source = $"Список: {part.List}",
            LoadZones = () => HostListReader.Read(part.List, ZapretPaths.Discover()?.Root, out _)
                .Select(d => d.TrimStart('*', '.'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList(),
            Match = part.ByAddress ? MatchKind.IpSet : MatchKind.HostList,
            Value = part.List,
            ByAddress = part.ByAddress,
            Current = () => Describe(service, part),
        })
    {
    }

    /// <summary>
    /// Пин своего домена.
    /// </summary>
    /// <remarks>
    /// <para>
    /// С 26.09 свой домен — файл списка (<see cref="OwnLists"/>): значение —
    /// путь к нему, зоны — его строки, правило — hostlist, как у части
    /// сервиса. Поддомены зоны покрывают сами: <see cref="Covers"/> считает
    /// <c>cdn.example.com</c> принадлежащим <c>example.com</c>.
    /// </para>
    /// <para>
    /// Прежний вид — голое правило <c>*.example.com</c> — ещё понимается:
    /// в список его переводит открытие «Маршрутов», а до того ключ мог
    /// прийти и старым. Показывается имя без звёздочки: человек вводил
    /// <c>example.com</c>.
    /// </para>
    /// </remarks>
    public PinWindow(string rule, IReadOnlyList<string> zones)
        : this(new PinTarget
        {
            Title = OwnLists.IsOwn(rule) ? OwnLists.NameOf(rule) : rule.TrimStart('*', '.'),
            Short = OwnLists.IsOwn(rule) ? OwnLists.NameOf(rule) : rule.TrimStart('*', '.'),
            Source = "Свой домен",
            Zones = zones,
            Match = OwnLists.IsOwn(rule) ? MatchKind.HostList : MatchKind.Domain,
            Value = rule,
            ByAddress = false,
            Current = () => Describe(rule),
        })
    {
    }

    private PinWindow(PinTarget target)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        _target = target;

        ServiceName.Text = target.Title;

        Loaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;
            _ = FillAsync();
        };
        Closed += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            // Только отмена без Dispose у _life: фоновые продолжения после await
            // могут проверять _life.Token, и Dispose бросил бы ObjectDisposedException.
            CancelSafely(Interlocked.Exchange(ref _nowCancel, null));
            CancelSafely(_life);
        };
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded || _life.IsCancellationRequested)
            return;

        Brush Find(string key) => (Brush)FindResource(key);
        foreach (var block in _blocks)
            block.RefreshTheme(Find);
    }

    /// <summary>
    /// Жизнь окна: закрыли — пробы бросаются и ничего не пишется.
    /// </summary>
    /// <remarks>
    /// Рамка у окна обычная, и крестик с Alt+F4 работают и посреди пробы, когда
    /// само окно погашено. Окно пути читает <see cref="Chosen"/> сразу после
    /// закрытия; пин, записанный позже, остался бы в hosts без перечитки раздела
    /// и без предложения перезапуска.
    /// </remarks>
    private readonly CancellationTokenSource _life = new();

    /// <summary>Куда идёт часть сервиса — теми же словами, что в списке маршрутов.</summary>
    private static string Describe(ServiceDefinition service, ServicePart part)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var root = ZapretPaths.Discover()?.Root;

            var engine = RuleSetLoader.LoadFor(settings);

            RuleSetExpander.Expand(engine.RuleSet, root);

            return ServiceRouting.Describe(service, engine, root, UserRulesFile.Load())
                .FirstOrDefault(p => p.Part.List == part.List)?.DescribeMode()
                ?? "неизвестно";
        }
        catch (Exception ex)
        {
            return "правила не читаются: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Куда идёт свой домен — по его собственному правилу.
    /// </summary>
    /// <remarks>
    /// Через <c>ServiceRouting</c> не пойдёшь: тот описывает части каталога,
    /// а своего домена в каталоге нет. Правило у него одно и читается прямо.
    /// </remarks>
    private static string Describe(string domain)
    {
        try
        {
            var entry = UserRulesFile.Load().Entries.FirstOrDefault(e =>
                e.Match is MatchKind.Domain or MatchKind.HostList
                && string.Equals(e.Value, domain, StringComparison.OrdinalIgnoreCase));

            return entry?.Mode switch
            {
                RoutingMode.Direct => "напрямую",
                RoutingMode.Desync => "десинк",
                RoutingMode.Proxy => "через VPN",
                _ => "правила нет",
            };
        }
        catch (Exception ex)
        {
            return "правила не читаются: " + ex.GetBaseException().Message;
        }
    }

    private async Task FillAsync()
    {
        ServiceState.Text = "Читаю правила и каталоги…";
        Sources.Visibility = Visibility.Collapsed;

        var token = _life.Token;

        try
        {
            var prepared = await Task.Run(() =>
            {
                var zones = _target.LoadZones is { } load ? load() : _target.Zones;
                var current = _target.Current();

                if (_target.ByAddress)
                    return (zones, current, Own: (OwnCatalog?)null, Mine: (IReadOnlyList<OwnCatalogEntry>)[], FromSnapshot: (IReadOnlySet<OwnCatalogEntry>)new HashSet<OwnCatalogEntry>(), SnapshotDate: (string?)null, Catalog: (ZapretCatalog?)null, CatalogServices: (IReadOnlyList<string>)[], ProfileRows: (IReadOnlyList<SourceRow>)[]);

                var own = OwnCatalog.Load();
                var mine = own.For(zones);
                var (fromSnapshot, snapshotDate) = Snapshot(own);
                var catalog = ZapretCatalog.Discover();

                static bool CoversZones(IReadOnlyList<string> z, string name) =>
                    z.Any(zone => string.Equals(zone, name, StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase));

                var catalogServices = catalog?.NamesByService()
                    .Where(pair => pair.Value.Any(n => CoversZones(zones, n)))
                    .Select(pair => pair.Key)
                    .ToList() ?? [];

                var profileRows = new List<SourceRow>();
                if (catalog is not null && catalogServices.Count > 0)
                {
                    foreach (var profile in catalog.Profiles())
                    {
                        int covered = catalog.Answers(catalogServices, profile.Id).Count(a => CoversZones(zones, a.Key));
                        if (covered > 0)
                        {
                            profileRows.Add(new SourceRow(
                                "set:" + profile.Id,
                                profile.Name,
                                $"Каталог Zapret GUI: адреса зашиты в каталог, не спрошены сейчас; покрывает имён: {covered}. "
                                + "Живёт ровно столько, сколько живёт узел за ним."));
                        }
                    }
                }

                return (zones, current, Own: (OwnCatalog?)own, Mine: (IReadOnlyList<OwnCatalogEntry>)mine, FromSnapshot: fromSnapshot, SnapshotDate: snapshotDate, Catalog: catalog, CatalogServices: (IReadOnlyList<string>)catalogServices, ProfileRows: (IReadOnlyList<SourceRow>)profileRows);
            }, token);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            _target.Zones = prepared.zones;

            ServiceState.Text = $"Сейчас: {prepared.current} · имён: {_target.Zones.Count}"
                + (_target.Zones.Count > 0 ? $" ({_target.Zones[0]})" : string.Empty);

            if (_target.ByAddress)
            {
                Status.Text = "Часть задана подсетями, а hosts понимает только имена — "
                    + "прибивать нечего.";

                Sources.Visibility = Visibility.Collapsed;
                return;
            }

            ShowSources(prepared.Own!, prepared.Mine, prepared.FromSnapshot, prepared.SnapshotDate,
                prepared.Catalog, prepared.CatalogServices, prepared.ProfileRows);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded && !token.IsCancellationRequested)
                Status.Text = "Не удалось прочитать источники: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Покрывает ли какая-нибудь зона сервиса это имя.
    /// </summary>
    /// <remarks>
    /// По зоне, а не по точному совпадению: списки хранят <c>openai.com</c>,
    /// каталог — <c>api.openai.com</c> и ещё три десятка поддоменов. При точном
    /// сравнении не совпало бы ни одно имя, и окно ответило бы «в каталоге нет
    /// адресов» на сервисе, который каталог покрывает целиком.
    /// </remarks>
    private bool Covers(string name) =>
        _target.Zones.Any(zone => string.Equals(zone, name, StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase));

    /// <summary>Показывает источники адреса, уже собранные в фоне.</summary>
    private void ShowSources(
        OwnCatalog own,
        IReadOnlyList<OwnCatalogEntry> mineEntries,
        IReadOnlySet<OwnCatalogEntry> fromSnapshot,
        string? snapshotDate,
        ZapretCatalog? catalog,
        IReadOnlyList<string> catalogServices,
        IReadOnlyList<SourceRow> profileRows)
    {
        foreach (var problem in own.Problems)
            Status.Text = "Каталог NetZapret: " + problem;

        _mine = mineEntries;
        _fromSnapshot = fromSnapshot;
        _catalog = catalog;
        _catalogServices = catalogServices;

        var main = _target.Zones.Select(z => z.TrimStart('*', '.')).FirstOrDefault(z => z.Length > 0);

        // Пункты посредников — сразу, со «спрашиваю…»: ответ приходит за секунды,
        // а окно не должно их ждать. Ответ меняет только подпись, место под неё
        // постоянное (SourceRow.Live) — список не скачет.
        var now = main is null
            ? []
            : IntermediaryDns.Servers.Select(server => new SourceRow(
                "now:" + server.Key,
                server.Own ? $"{server.Name} (свой) — сейчас" : server.Name + " — сейчас",
                $"Спрашиваю по DoH, что он отдаёт {main}…",
                live: true,
                enabled: false)).ToList();

        var rows = new List<SourceRow>
        {
            // Первой — подбор: он проверяет всех остальных сам и отвечает
            // на вопрос, который прежде задавался человеку, — какой из
            // источников сейчас жив и не отказывает по стране.
            new("auto",
                "Подобрать автоматически",
                "Проверит настоящий адрес, свой каталог и посредников живым запросом и возьмёт "
                + "для каждого имени того, кто отвечает и не отказывает по стране; настоящий — первым."),
        };

        // Живые ответы — выше всего, что записано заранее: снимок о посреднике
        // врёт тем больше, чем он старше (у Zapret DNS в снимке 01.11 прежний
        // адрес сервера, а сам он с того дня отдаёт другой).
        rows.AddRange(now);

        rows.Add(new("honest",
            "Спросить честный резолвер сейчас",
            "Настоящий адрес по DoH, взятый сейчас на этой машине; каждый проверяется рукопожатием."));

        var mine = _mine.Select((entry, index) => (entry, id: "own:" + index)).ToList();

        // Свой каталог: сперва записи, чей адрес спрашивается сейчас, — они такие же
        // живые, как честный резолвер; за ними — с адресом, вписанным в каталог.
        rows.AddRange(mine
            .Where(x => !_fromSnapshot.Contains(x.entry) && x.entry.Resolve)
            .Select(x => new SourceRow(x.id, x.entry.Name, "Каталог NetZapret, адрес спрашивается сейчас.")));

        rows.AddRange(mine
            .Where(x => !_fromSnapshot.Contains(x.entry) && !x.entry.Resolve)
            .Select(x => new SourceRow(x.id, x.entry.Name,
                $"Каталог NetZapret, адрес задан в каталоге, не спрошен сейчас: {string.Join(", ", x.entry.Addresses)}.")));

        rows.AddRange(profileRows);

        // Снимок каталога Zapret (catalog.zapret.yaml) — последним и с датой. Записи
        // посредников, которых окно спрашивает живьём, не показываются, когда живые
        // пункты есть (у цели без зон их нет — тогда снимок остаётся): живой пункт
        // выше говорит о том же посреднике правду на сегодня, а снимок — на день
        // съёмки. «Claude — Zapret DNS» в снимке 01.11 — 83.217.211.149, прежний
        // адрес сервера: прибитый из снимка, он вёл бы в никуда. Сам снимок руками
        // не правится — его пересобирает «nz catalog» по слову владельца.
        rows.AddRange(mine
            .Where(x => _fromSnapshot.Contains(x.entry) && !(now.Count > 0 && AskedLive(x.entry.Name)))
            .Select(x => new SourceRow(x.id, x.entry.Name,
                (snapshotDate is null ? "Снимок каталога" : $"Снимок каталога, адреса от {snapshotDate}")
                + $", не спрошены сейчас: {string.Join(", ", x.entry.Addresses.Take(4))}"
                + (x.entry.Addresses.Count > 4 ? " и ещё…" : "."))));

        if (rows.Count == 1 && _catalog is null)
        {
            Status.Text = "Каталог адресов Zapret не найден — остаётся честный резолвер.";
        }

        SourceList.ItemsSource = rows;

        Checks.Visibility = Visibility.Collapsed;
        Sources.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Collapsed;

        var nextNow = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _nowCancel, nextNow));
        _now.Clear();

        if (main is not null)
            _ = FillNowAsync(now, main, nextNow);
        else
        {
            Interlocked.CompareExchange(ref _nowCancel, null, nextNow);
            nextNow.Dispose();
        }
    }

    /// <summary>
    /// Как спросить посредника о имени; тест окна подставляет сюда готовые ответы.
    /// </summary>
    internal Func<Intermediary, string, CancellationToken, Task<RelayNow>> AskNow { get; set; } = IntermediaryDns.NowAsync;

    /// <summary>Ответы посредников последнего открытия шага — по ключу посредника.</summary>
    private readonly Dictionary<string, RelayNow> _now = new(StringComparer.Ordinal);

    private CancellationTokenSource? _nowCancel;

    /// <summary>Спрашивает посредников разом и пишет ответ в подпись каждого пункта.</summary>
    private async Task FillNowAsync(IReadOnlyList<SourceRow> rows, string main, CancellationTokenSource ownCts)
    {
        var cancellationToken = ownCts.Token;
        try
        {
            await Task.WhenAll(rows.Select(async row =>
            {
                if (IntermediaryDns.ByKey(row.Id[4..]) is not { } server)
                    return;

                RelayNow now;

                try
                {
                    now = await AskNow(server, main, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    now = new RelayNow(server, main, RelayVerdict.Silent, []);
                }

                // Человек ушёл назад, закрыл окно или открыл шаг заново — ответ уже не к этому списку.
                if (cancellationToken.IsCancellationRequested || _life.IsCancellationRequested || !IsLoaded)
                    return;

                _now[server.Key] = now;
                row.Note = NowNote(now);
                row.Enabled = Pinnable(now);
            }));
        }
        finally
        {
            Interlocked.CompareExchange(ref _nowCancel, null, ownCts);
            ownCts.Dispose();
        }
    }

    /// <summary>
    /// Можно ли прибить по этому ответу: посредник подтверждён или не опровергнут.
    /// </summary>
    /// <remarks>
    /// «Не подтверждено» — тоже выбор: посредник держит часть сервисов на своих
    /// узлах, не на тех, что отдаёт контрольным именам ИИ, и без этого пункта
    /// у такого сервиса выбора не осталось бы вовсе — снимок о том же посреднике
    /// скрыт. Решает проба на главном имени перед записью.
    /// </remarks>
    private static bool Pinnable(RelayNow now) => now.Verdict is RelayVerdict.Relays or RelayVerdict.Unconfirmed;

    /// <summary>Подпись пункта посредника по его ответу — не длиннее двух строк.</summary>
    internal static string NowNote(RelayNow now) => now.Verdict switch
    {
        RelayVerdict.Relays =>
            $"Отдаёт {now.Name} сейчас: {string.Join(", ", now.Addresses)}"
            + (now.ByRelayCheck ? " — посредник по relay.check" : " — посредник по контрольным именам")
            + ". Имена сервиса встанут на этот адрес после пробы.",
        RelayVerdict.Unconfirmed =>
            $"Отдаёт {now.Name} сейчас: {string.Join(", ", now.Addresses)}. "
            + "Посредник ли это, по ответу не понять — решит проба перед записью.",
        RelayVerdict.NotProxied =>
            $"Этот сервис не проксирует: на {now.Name} отдаёт настоящий адрес {now.Addresses[0]}.",
        RelayVerdict.Refuses =>
            $"Этот сервис не проксирует: на {now.Name} отдаёт пустой ответ или 0.0.0.0.",
        RelayVerdict.Unanswered =>
            $"Сервер отвечает, но ответ о {now.Name} не дошёл — откройте шаг заново позже.",
        _ => $"Не отвечает по DoH — ни по имени {now.Server.DohName}, ни по запасным адресам.",
    };

    /// <summary>Запись снимка о посреднике, которого окно спрашивает живьём («… — Zapret DNS»).</summary>
    private static bool AskedLive(string name) =>
        IntermediaryDns.Servers.Any(s => name.EndsWith(" — " + s.Name, StringComparison.Ordinal));

    /// <summary>Записи снимка каталога среди прочитанных и дата съёмки из его шапки.</summary>
    /// <remarks>
    /// Свой каталог и снимок читаются за один проход (<see cref="OwnCatalog.Load"/>):
    /// <see cref="OwnCatalog.SnapshotStart"/> и <see cref="OwnCatalog.SnapshotDate"/>
    /// уже вычислены при чтении, повторно парсить YAML и перечитывать файл не нужно.
    /// </remarks>
    private static (IReadOnlySet<OwnCatalogEntry> Entries, string? Date) Snapshot(OwnCatalog own)
    {
        if (own.SnapshotStart >= own.Services.Count)
            return (new HashSet<OwnCatalogEntry>(), own.SnapshotDate);

        var entries = own.Services
            .Skip(own.SnapshotStart)
            .ToHashSet(new ByReference());

        return (entries, own.SnapshotDate);
    }

    /// <summary>Записи — по ссылке: у record равенство по полям-спискам — тоже по ссылке, но на списки.</summary>
    private sealed class ByReference : IEqualityComparer<OwnCatalogEntry>
    {
        public bool Equals(OwnCatalogEntry? x, OwnCatalogEntry? y) => ReferenceEquals(x, y);

        public int GetHashCode(OwnCatalogEntry obj) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    /// <summary>Назад к источникам — от таблицы автоподбора или после неудачи.</summary>
    /// <remarks>Ответы посредников остаются при пунктах: второй залп DoH ни к чему.</remarks>
    private void OnBack(object sender, RoutedEventArgs e)
    {
        Checks.Visibility = Visibility.Collapsed;
        Sources.Visibility = Visibility.Visible;
        BackButton.Visibility = Visibility.Collapsed;
        PinChosenButton.Visibility = Visibility.Collapsed;
    }

    private async void OnSource(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string id } || _life.IsCancellationRequested || !IsLoaded)
            return;

        IsEnabled = false;
        Status.Text = "Спрашиваю адреса и проверяю каждый…";
        _autoReport = null;

        try
        {
            // Подбор не прибивает сам: он показывает проверку и отмечает
            // лучших, а прибивает кнопка — после того, как человек посмотрел
            // и, может быть, выбрал иначе. Просьба владельца 23.09.
            if (id == "auto")
            {
                await AutoAsync();

                if (!IsLoaded || _life.IsCancellationRequested)
                    return;

                bool any = _blocks.Any(b => b.Lines.Any(l => l.IsSelected && l.Address is not null));

                Status.Text = _autoReport
                    + (any
                        ? "\n\nВыбранные отмечены ✓ — щелчок по строке выбирает другой адрес. "
                          + "Берёт «Выбрать отмеченное»."
                        : string.Empty);

                PinChosenButton.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
                BackButton.Visibility = Visibility.Visible;
                return;
            }

            if (id.StartsWith("now:", StringComparison.Ordinal))
            {
                // Не вышло — список остаётся открытым: ответы посредников при нём, и
                // можно выбрать другой пункт без нового залпа DoH ко всем шести.
                await PinNowAsync(id[4..]);
                return;
            }

            var answers = await AnswersAsync(id);

            if (!IsLoaded || _life.IsCancellationRequested)
                return;

            if (answers.Count == 0)
            {
                // Молчание всех адресов — тоже ответ. Так ведёт себя сервис,
                // закрытый по самому адресу: честное имя разрешается, а до
                // адреса из России не достучаться. Пин тут бессилен по
                // существу — он задаёт адрес, а не дорогу к нему.
                Status.Text = id.StartsWith("set:", StringComparison.Ordinal)
                    ? "Этот набор не покрывает ни одного имени сервиса."
                    : "Ни один адрес не ответил. Похоже, сервис закрыт по самому адресу, "
                      + "а не по имени: пин тут не поможет — нужен туннель либо набор "
                      + "с чужим прокси.";

                OnBack(sender, e);
                return;
            }

            Pin(answers, Source(id));
        }
        catch (OperationCanceledException) when (_life.IsCancellationRequested)
        {
            // Окно закрыли посреди пробы — писать некуда и нечего.
        }
        catch (Exception ex)
        {
            if (IsLoaded && !_life.IsCancellationRequested)
            {
                Status.Text = "Не удалось подобрать: " + ex.GetBaseException().Message;
                OnBack(sender, e);
            }
        }
        finally
        {
            if (IsLoaded && !_life.IsCancellationRequested)
                IsEnabled = true;
        }
    }

    /// <summary>Прибивает выбранное в таблице автоподбора.</summary>
    private void OnPinChosen(object sender, RoutedEventArgs e)
    {
        var answers = _blocks
            .Select(b => b.Lines.FirstOrDefault(l => l.IsSelected))
            .Where(l => l?.Address is not null)
            .ToDictionary(l => l!.Host, l => l!.Address!, StringComparer.OrdinalIgnoreCase);

        // Профиль пина — посредник, отдавший выбранный адрес: по нему автозамена
        // спрашивает о пине того, кто его отдал (HostsEditor.ViaMark).
        var via = _blocks
            .Select(b => b.Lines.FirstOrDefault(l => l.IsSelected))
            .Where(l => l?.Address is not null && l.Via is not null)
            .ToDictionary(l => l!.Host, l => l!.Via!, StringComparer.OrdinalIgnoreCase);

        if (answers.Count == 0)
        {
            Status.Text = "Ни для одного имени не выбран адрес — прибивать нечего.";
            return;
        }

        Pin(answers, "автоподбор", via);
    }

    /// <summary>Выбор в таблице сменился — заголовок блока говорит о новом.</summary>
    private void OnPickChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CheckLine line })
            return;

        var block = _blocks.FirstOrDefault(b => b.Host == line.Host);

        if (block is null)
            return;

        block.Title = line.Address is null
            ? $"{line.Host} — не прибивать"
            : $"{line.Host} → {line.Address}  ·  {line.Source}";

        block.SetTitleBrush(line.Address is null ? "Muted" : line.BrushKey, key => (Brush)FindResource(key));
    }

    /// <summary>
    /// Отдаёт выбранное окну пути и закрывается — ничего не пишет.
    /// </summary>
    /// <remarks>
    /// Один посредник на все имена — его имя и есть «чей пин» (<c>pin:</c> в файле
    /// маршрутов): по нему пин поставит и загрузка файла на другой машине.
    /// </remarks>
    private void Pin(Dictionary<string, string> answers, string source, IReadOnlyDictionary<string, string>? via = null)
    {
        if (_life.IsCancellationRequested)
            return;

        var relays = via?.Values.Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];

        var label = relays is [var only] && via!.Count == answers.Count && IntermediaryDns.ByKey(only) is { } relay
            ? relay.Name
            : source;

        Chosen = new PinPick(answers, via, label);
        DialogResult = true;
    }

    private string Source(string id) =>
        id == "auto" ? "автоподбор"
        : id == "honest" ? "честный резолвер"
        : id.StartsWith("own:", StringComparison.Ordinal) ? _mine[int.Parse(id[4..])].Name
        : id.StartsWith("now:", StringComparison.Ordinal) ? (IntermediaryDns.ByKey(id[4..])?.Name ?? id[4..]) + ", сейчас"
        : "набор " + id[4..];

    private async Task<Dictionary<string, string>> AnswersAsync(string id)
    {
        if (id.StartsWith("set:", StringComparison.Ordinal))
        {
            // Без IPv6 в сети — первый IPv4 вместо первого по приоритету
            // (ZapretCatalog.Answers): пин на IPv6 без IPv6 мёртв.
            _ipV6 ??= await HostsEditor.HasIpV6Async(_life.Token);

            return _catalog!.Answers(_catalogServices, id[4..], _ipV6.Value)
                .Where(pair => Covers(pair.Key))
                .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        }

        if (id.StartsWith("own:", StringComparison.Ordinal))
        {
            var entry = _mine[int.Parse(id[4..])];
            var names = entry.Names.Select(n => n.TrimStart('*', '.')).ToList();

            return entry.Resolve
                ? await HonestAsync(names)
                : names.ToDictionary(n => n, _ => entry.Addresses[0], StringComparer.OrdinalIgnoreCase);
        }

        return await HonestAsync(ServiceNames());
    }

    /// <summary>Имена сервиса для пина: зоны и имена каталога Zapret внутри них.</summary>
    private List<string> ServiceNames()
    {
        var known = _catalog?.Answers(_catalogServices, null).Keys.Where(Covers).ToList() ?? [];

        return known.Concat(_target.Zones.Select(z => z.TrimStart('*', '.')))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// Прибивает имена сервиса к посреднику, которого выбрали пунктом «— сейчас».
    /// </summary>
    /// <remarks>
    /// Адрес сперва пробуется на главном имени (PinPicker.ProbeAsync: рукопожатие
    /// с проверкой сертификата и главная страница), как любой кандидат автоподбора:
    /// посредник отдаёт адрес и тогда, когда сам прокси за ним молчит, — так
    /// стояли мёртвые .67 и .88 GeoHide. Всем именам — один адрес (решение 10.10:
    /// одному сайту — одни пины), с профилем этого посредника: по нему автозамена
    /// потом спрашивает о пине того, кто его отдал (HostsEditor.ViaMark).
    /// </remarks>
    private async Task<bool> PinNowAsync(string key)
    {
        if (!_now.TryGetValue(key, out var now) || !Pinnable(now))
        {
            Status.Text = "Ответ этого посредника ещё не пришёл либо адреса посредника в нём нет.";
            return false;
        }

        string? chosen = null;
        var failed = new List<string>();

        foreach (var address in now.Addresses)
        {
            Status.Text = $"Пробую {address} на {now.Name}…";

            var probe = await PinPicker.ProbeAsync(
                new PinCandidate(address, PinSource.Catalog, $"{now.Server.Name}, сейчас", key),
                now.Name,
                _life.Token);

            if (probe.Usable)
            {
                chosen = address;
                break;
            }

            failed.Add($"{address} — {probe.Detail}");
        }

        if (chosen is null)
        {
            Status.Text = $"{now.Server.Name} отдаёт {now.Name} адрес посредника, но проба не прошла: "
                + string.Join("; ", failed) + ". Пин не записан.";
            return false;
        }

        var names = ServiceNames();

        Pin(names.ToDictionary(n => n, _ => chosen, StringComparer.OrdinalIgnoreCase),
            Source("now:" + key),
            names.ToDictionary(n => n, _ => key, StringComparer.OrdinalIgnoreCase));

        return true;
    }

    /// <summary>Что сказал последний автоподбор — дописывается к итогу закрепления.</summary>
    private string? _autoReport;

    /// <summary>
    /// Подбирает адрес каждому имени сервиса (PinPicker).
    /// </summary>
    /// <remarks>
    /// Имена те же, что у прочих источников: зоны сервиса и имена каталога
    /// внутри них. Подробности по каждому имени — в журнал: в окне место
    /// только главному.
    /// </remarks>
    private async Task AutoAsync()
    {
        var life = _life.Token;

        var (own, zones, names) = await Task.Run(() =>
        {
            var loaded = OwnCatalog.Load();
            var z = _target.Zones.Select(n => n.TrimStart('*', '.')).Where(n => n.Length > 0).ToList();

            // К голой зоне — её www: hosts зон не знает, и прибитое голое имя
            // www не покрывает, а сайты сплошь переадресуют именно туда. Прочие
            // переадресации подбор находит сам.
            //
            // И имена из кэша DNS под теми же зонами: открытый и не загрузившийся
            // сайт оставляет там всё, что ему было нужно, — sso, api, static, —
            // а из списка сервиса этого не видно (DnsCache).
            var cached = DnsCache.Under(DnsCache.Names(), z);

            // И имена своего каталога под этими зонами: там записано то, что сайту
            // нужно заведомо, — у crunchyroll sso и beta-api, без которых страница
            // встаёт пустой, а браузер до них и не доходит.
            var listed = DnsCache.Under(loaded.Services.SelectMany(s => s.Names), z);

            var all = (_catalog?.NamesByService().Values.SelectMany(v => v).Where(Covers) ?? [])
                .Concat(z)
                .Concat(z.Where(item => item.Count(c => c == '.') == 1).Select(item => "www." + item))
                .Concat(cached)
                .Concat(listed)
                .Select(n => n.TrimStart('*', '.'))
                .Where(n => n.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            return (loaded, z, all);
        }, life);

        var blocks = new Dictionary<string, CheckBlock>(StringComparer.OrdinalIgnoreCase);

        _blocks = [];
        CheckList.ItemsSource = _blocks;
        Checks.Visibility = Visibility.Visible;
        Sources.Visibility = Visibility.Collapsed;
        PinChosenButton.Visibility = Visibility.Collapsed;

        if (names.Count == 0)
        {
            _autoReport = "У этой части нет имён для подбора.";
            return;
        }

        CheckBlock Block(string host)
        {
            if (!blocks.TryGetValue(host, out var block))
            {
                block = new CheckBlock(host, (Brush)FindResource("Muted"));
                blocks[host] = block;
                _blocks.Add(block);
            }

            return block;
        }

        foreach (var name in names)
            Block(name);

        // Счёт растёт на ходу: переадресации добавляют имена, которых
        // в начале не было.
        var progress = new Progress<int>(n =>
        {
            if (!life.IsCancellationRequested)
                Status.Text = $"Подбираю адрес: готово {n} из {Math.Max(n, blocks.Count)}…";
        });

        var probes = new Progress<(string Host, PinProbe Probe)>(p =>
        {
            if (!life.IsCancellationRequested)
                Block(p.Host).Lines.Add(Line(p.Host, p.Probe));
        });

        // Что посредники отдают этим именам сейчас. Снимок каталога стареет:
        // 28.09 он знал у XBOX DNS только мёртвые .195 и .204, а живые .201
        // и .203 владелец нашёл в чужом GUI (IntermediaryDns).
        //
        // Только для главного имени: прочие имена пробуются лишь на лучших
        // адресах главного (PinPicker.PickAsync), и ответы посредников им
        // ни к чему, а вопрос пяти серверам на каждое из 48 имён Claude —
        // 240 запросов.
        var main = zones.FirstOrDefault() ?? names[0];

        Status.Text = "Спрашиваю у посредников (Comss, Zapret DNS, GeoHide, WLRUS, Dagami, DNS-AI, AstraCat), какие адреса они отдают сейчас…";
        var live = await IntermediaryDns.AskManyAsync([main], life);

        // Посредники — из живого каталога Zapret, где он стоит, и из снимка,
        // который едет с программой: без Zapret остался бы только второй.
        var picks = await PinPicker.PickAsync(
            names,
            host => [.. own.PinCandidates(host), .. live.TryGetValue(host, out var now) ? now : [], .. _catalog?.AnswersFor(host) ?? []],
            [.. _catalog?.Intermediaries() ?? [], .. own.Intermediaries],
            progress,
            life,
            probes,
            main);

        if (life.IsCancellationRequested)
            return;

        // Итог: выбранный подбором — первым и отмеченным, остальные —
        // в порядке, в каком подбор их оценил, последней — «не прибивать».
        // Выбрать можно любого, и отказавших с молчащими тоже (см. Line).
        foreach (var pick in picks)
        {
            var block = Block(pick.Host);

            block.Lines.Clear();

            if (pick.Chosen is { } best)
                block.Lines.Add(Line(pick.Host, best));

            foreach (var probe in pick.Rejected)
                block.Lines.Add(Line(pick.Host, probe));

            var skip = new CheckLine(pick.Host, null, string.Empty, "не прибивать это имя", string.Empty,
                (Brush)FindResource("Muted"), selectable: true);

            block.Lines.Add(skip);

            // Отметка ставится после наполнения: переключатель, отмеченный
            // до появления в дереве, группы ещё не знает.
            (pick.Chosen is null ? skip : block.Lines[0]).IsSelected = true;

            block.Title = pick.Chosen is { } chosen
                ? $"{pick.Host} → {chosen.Candidate.Address}  ·  {chosen.Candidate.Label}"
                : $"{pick.Host} — рабочего адреса нет, не прибивать";

            block.SetTitleBrush(pick.Chosen is null ? "Danger" : block.Lines[0].BrushKey, key => (Brush)FindResource(key));
        }

        var engines = await Task.Run(Engines);

        foreach (var pick in picks)
        {
            Journal.Write("пин", pick.Chosen is { } chosen
                ? $"{pick.Host}: {chosen.Candidate.Address} ({chosen.Candidate.Label}, {chosen.Detail}); "
                  + $"отвергнуто {pick.Rejected.Count}"
                : $"{pick.Host}: адрес не подобран, проверено {pick.Rejected.Count} — {PinPicker.Rejections(pick)}"
                  + (engines is not null ? $"; движки {engines}" : string.Empty));
        }

        _autoReport = PinPicker.Summarize(picks, _target.Zones.FirstOrDefault()?.TrimStart('*', '.'));
    }

    /// <summary>Подняты ли движки — для журнала; <c>null</c> — не прочиталось.</summary>
    /// <remarks>
    /// Пробы идут через них, если они подняты: имя, уведённое в VPN, пробуется
    /// с зарубежного выхода. 26.09 я списал неудачный подбор на движки —
    /// а журнал показал, что во второй раз они были остановлены. С этой
    /// пометкой такая догадка проверяется по строке, а не по памяти.
    /// </remarks>
    private static string? Engines()
    {
        try
        {
            var state = NetZapret.Supervisor.SupervisorState.Load(NetZapret.Supervisor.SupervisorState.DefaultPath);
            return state is not null && state.IsSupervisorAlive() ? "подняты" : "не подняты";
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Блоки таблицы проверки — по одному на имя.</summary>
    private ObservableCollection<CheckBlock> _blocks = [];

    /// <summary>Строка таблицы проверки: цвет по исходу, выбрать можно любого.</summary>
    /// <remarks>
    /// Любого — и молчащего тоже (владелец 28.09): посредник XBOX DNS
    /// пропадает и возвращается, 87.228.47.204 в тот день то соединялся
    /// за 12 мс, то молчал 10 с, и проверка в неудачную минуту не должна
    /// запрещать его прибить. Цвет и подпись говорят, что он не ответил.
    /// </remarks>
    private CheckLine Line(string host, PinProbe probe)
    {
        var key = probe.Verdict switch
        {
            PinVerdict.Works => "Accent",
            PinVerdict.Challenge => "Warn",
            PinVerdict.Refused => "Danger",
            _ => "Muted",
        };
        return new CheckLine(
            host,
            probe.Candidate.Address,
            probe.Candidate.Label,
            probe.Detail,
            $"{probe.Elapsed.TotalMilliseconds:0} мс",
            (Brush)FindResource(key),
            selectable: true,
            brushKey: key)
        {
            Via = probe.Candidate.Via,
        };
    }

    private static readonly HttpClient HonestHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>
    /// Спрашивает адрес у честного резолвера и проверяет каждый ответ.
    /// </summary>
    /// <remarks>
    /// Проверяется каждый кандидат, а не берётся первый. У сети доставки
    /// шардов десятки, отвечают не все, и какой достанется — зависит от того,
    /// кого спросили: у <c>image.tmdb.org</c> один резолвер отдавал петлю,
    /// другой — шард, отдающий постер.
    /// </remarks>
    private async Task<Dictionary<string, string>> HonestAsync(IReadOnlyList<string> names)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var life = _life.Token;

        using var slots = new SemaphoreSlim(6);

        int done = 0;

        var work = names.Select(name => Task.Run(async () =>
        {
            await slots.WaitAsync(life).ConfigureAwait(false);

            try
            {
                var candidates = await DohResolver.CandidatesAsync(name, HonestHttp, life).ConfigureAwait(false);

                if (candidates.Count == 0)
                    return;

                var checks = candidates
                    .Select(async a => (Address: a, Works: await DohResolver.ServesAsync(a, name, life).ConfigureAwait(false)))
                    .ToList();

                var outcomes = await Task.WhenAll(checks).ConfigureAwait(false);
                var working = outcomes.FirstOrDefault(o => o.Works).Address;

                lock (found)
                {
                    if (working is not null)
                        found[name] = working;
                }
            }
            catch (OperationCanceledException) when (life.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Имя без ответа просто не попадёт в пин.
            }
            finally
            {
                slots.Release();

                int at = Interlocked.Increment(ref done);

                if (!life.IsCancellationRequested)
                {
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (!life.IsCancellationRequested)
                            Status.Text = $"Спрошено {at} из {names.Count}…";
                    });
                }
            }
        }, life));

        await Task.WhenAll(work).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        life.ThrowIfCancellationRequested();

        return found;
    }

    private void OnToggleAddRelay(object sender, RoutedEventArgs e)
    {
        bool open = AddRelayCard.Visibility != Visibility.Visible;
        AddRelayCard.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        RelayStatus.Visibility = Visibility.Collapsed;

        if (open)
        {
            Motion.Reveal(AddRelayCard, dy: -6, ms: 160);
            RelayDohBox.Focus();
        }
    }

    private async void OnAddRelay(object sender, RoutedEventArgs e)
    {
        var token = _life.Token;
        RelayStatus.Visibility = Visibility.Visible;
        RelaySaveButton.IsEnabled = false;
        RelayStatus.Text = "Проверяю посредника по DoH…";

        try
        {
            var (provider, problem) = await CustomDns.BuildIntermediaryAsync(
                RelayNameBox.Text, RelayDohBox.Text, RelayAddressBox.Text, token);

            if (token.IsCancellationRequested || !IsLoaded)
                return;

            if (provider is null)
            {
                RelayStatus.Text = problem;
                return;
            }

            var row = (await DnsSurvey.SurveyAllAsync([provider], cancellationToken: token)).Single();

            if (token.IsCancellationRequested || !IsLoaded)
                return;

            if (row.DohMs is null)
            {
                var why = string.IsNullOrWhiteSpace(row.DohFailure) ? "нет ответа" : row.DohFailure;
                RelayStatus.Text = $"{provider.Name} ({provider.TlsName}) не ответил по DoH: {why}. Не добавлен.";
                return;
            }

            CustomDns.Save(provider);
            ResolverVerdicts.Remember([row], DateTime.Now);

            RelayNameBox.Clear();
            RelayAddressBox.Clear();
            RelayDohBox.Clear();
            AddRelayCard.Visibility = Visibility.Collapsed;
            Status.Text = $"Добавлен свой посредник «{provider.Name}» (DoH {row.DohMs:0} мс). Спрашиваю его сейчас…";

            await FillAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded && !token.IsCancellationRequested)
                RelayStatus.Text = "Проверка не удалась: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (IsLoaded)
                RelaySaveButton.IsEnabled = true;
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
