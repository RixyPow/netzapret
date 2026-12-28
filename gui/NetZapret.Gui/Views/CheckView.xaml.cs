using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using NetZapret.Core;
using NetZapret.Core.Diagnostics;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>
/// Строка одной проверенной цели — и всё, что панель справа о ней покажет.
/// </summary>
/// <remarks>
/// Классом, а не записью: значок сайта, ход подбора маршрута и пробы другим
/// путём приходят после того, как строка уже на экране.
/// </remarks>
public sealed class CheckRow : INotifyPropertyChanged
{
    public required TargetReport Report { get; init; }

    public required string Host { get; init; }

    /// <summary>Сервис из справочника; у своего имени — само имя.</summary>
    public required string Title { get; init; }

    public string Letter => Title.Length > 0 ? char.ToUpperInvariant(Title[0]).ToString() : "?";

    /// <summary>Пометка «чз» — замер шёл через туннель; для файла отчёта.</summary>
    public required string Mark { get; init; }

    public required Visibility MarkShown { get; init; }

    public required string Tcp { get; init; }

    /// <summary>Версия, на которой сошлись, либо причина отказа.</summary>
    public required string Tls { get; init; }

    public required string Http { get; init; }

    public required string Data { get; init; }

    public required string Verdict { get; init; }

    public required string Why { get; init; }

    public required Visibility WhyShown { get; init; }

    /// <summary>Чем имя выведено из-под десинка, какая секция его берёт; пусто — ничего.</summary>
    public required string Bypass { get; init; }

    /// <summary>Предупреждение для панели: имя вне десинка, подмена DNS, замер мимо туннеля.</summary>
    public required string Warning { get; init; }

    public Visibility WarningShown => Warning.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Какая секция пресета взяла бы имя — справка для «Подробностей».</summary>
    public required string Section { get; init; }

    /// <summary>Чем лечится — отдельной строкой панели; пусто — лечить нечего.</summary>
    public required string Remedy { get; init; }

    public Visibility RemedyShown => Remedy.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Кнопок в ряду: «Подобрать маршрут» есть только у того, что лечится.</summary>
    public int ActionColumns => Actionable ? 2 : 1;

    /// <summary>
    /// Есть ли по этой строке что делать.
    /// </summary>
    /// <remarks>
    /// Берётся у самого отчёта, а не выводится из текста вердикта. Прежде
    /// итог отбирал строки сравнением со словами «доступен» и «нет адреса
    /// у имени», и стоило появиться третьему виду, по которому лечить нечего,
    /// как он попал в раздел «что с этим делать». Так «сторона не даёт наш
    /// TLS» и оказалось среди дел: браузер умеет больше версий, чем наша
    /// проба, и человеку там делать нечего.
    /// </remarks>
    public required bool Actionable { get; init; }

    public Visibility ActionShown => Actionable ? Visibility.Visible : Visibility.Collapsed;

    public Reach Reach => Report.Reach;

    public required string Status { get; init; }

    /// <summary>Ключи кистей для живого обновления при смене темы.</summary>
    public string StatusKey { get; init; } = "Faint";
    public string LatencyKey { get; init; } = "Text";
    public string RouteKey { get; init; } = "Muted";

    private Brush _statusInk = Brushes.Gray;
    private Brush _statusWordInk = Brushes.Gray;
    private Brush _statusTint = Brushes.Transparent;
    private Brush _latencyInk = Brushes.Gray;
    private Brush _routeInk = Brushes.Gray;

    /// <summary>Цвет точки ступени.</summary>
    public required Brush StatusInk { get => _statusInk; init => _statusInk = value; }

    /// <summary>Цвет слова: у «доступен» — обычный текст, иначе 98 зелёных строк из 124 — шум.</summary>
    public required Brush StatusWordInk { get => _statusWordInk; init => _statusWordInk = value; }

    /// <summary>Подложка полосы статуса в панели — цвет ступени, прозрачный.</summary>
    public required Brush StatusTint { get => _statusTint; init => _statusTint = value; }

    public string Headline => Brief is { Length: > 0 } brief && brief != "—" ? $"{Status} · {brief}" : Status;

    public required string Latency { get; init; }

    public required Brush LatencyInk { get => _latencyInk; init => _latencyInk = value; }

    public required string Route { get; init; }

    public required string RouteGlyph { get; init; }

    public required Brush RouteInk { get => _routeInk; init => _routeInk = value; }

    public void RefreshTheme(Func<string, Brush> find, Func<Brush, Brush> tint)
    {
        var dot = find(StatusKey);
        _statusInk = dot;
        _statusWordInk = Report.Reach == Reach.Open ? find("Text") : dot;
        _statusTint = tint(dot);
        _latencyInk = find(LatencyKey);
        _routeInk = find(RouteKey);

        Changed(nameof(StatusInk));
        Changed(nameof(StatusWordInk));
        Changed(nameof(StatusTint));
        Changed(nameof(LatencyInk));
        Changed(nameof(RouteInk));
    }

    public required string RouteTip { get; init; }

    public required string Network { get; init; }

    public required string Brief { get; init; }

    /// <summary>Что выяснилось — фразой для панели.</summary>
    public required string Explain { get; init; }

    public DateTime Checked { get; init; } = DateTime.Now;

    private BitmapSource? _icon;

    public BitmapSource? Icon
    {
        get => _icon;
        set { _icon = value; Changed(); }
    }

    /// <summary>Пробы другим путём — пережидают уход с вкладки вместе со строкой.</summary>
    public ObservableCollection<DotLine> Paths { get; init; } = [];

    /// <summary>Ход подбора маршрута.</summary>
    public ObservableCollection<DotLine> FixLines { get; init; } = [];

    /// <summary>Итог проверки сторонних ресурсов страницы (если запускалась для этой строки).</summary>
    public PageResourcesReport? Resources { get; set; }

    private string? _fixSummary;
    private Brush? _fixInk;
    private bool _revealShown;

    public string? FixSummary
    {
        get => _fixSummary;
        set { _fixSummary = value; Changed(); Changed(nameof(FixShown)); }
    }

    public Brush? FixInk
    {
        get => _fixInk;
        set { _fixInk = value; Changed(); }
    }

    public Visibility FixShown => FixLines.Count > 0 || FixSummary is not null ? Visibility.Visible : Visibility.Collapsed;

    public Visibility RevealShown => _revealShown ? Visibility.Visible : Visibility.Collapsed;

    public void ShowReveal()
    {
        _revealShown = true;
        Changed(nameof(RevealShown));
    }

    public void FixMoved() => Changed(nameof(FixShown));

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Точка, слово и пояснение: стадия замера, проба другим путём, шаг подбора.</summary>
public sealed record DotLine(string Name, string Value, Brush Ink)
{
    public Visibility NameShown => Name.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Строка «Подробностей» в панели.</summary>
public sealed record DetailLine(string Label, string Value);

/// <summary>
/// Раздел итога в панели — карточкой: точка цвета, заголовок, данные, совет.
/// </summary>
/// <remarks>
/// До 08.11 раздел был заголовком и абзацем мелким серым текстом, а итог
/// по видам — одним абзацем «вид: число — имена. Лечится: …» на все виды
/// разом; владелец попросил структуру и меньше текста. Теперь у карточки
/// части: <see cref="Pairs"/> (обстановка замера), <see cref="Body"/> —
/// данные (имена, строки), <see cref="Note"/> — вывод цветом раздела,
/// <see cref="Cure"/> — «Что делать», <see cref="Tip"/> — пояснение в «i».
/// В файл отчёта идёт всё, вместе с пояснением (<see cref="ReportText"/>).
/// </remarks>
public sealed record SectionRow(string Title, string Body, Brush Color)
{
    /// <summary>Сколько имён — справа от заголовка; пусто — не показывается.</summary>
    public string Count { get; init; } = string.Empty;

    public IReadOnlyList<DetailLine> Pairs { get; init; } = [];

    public string Note { get; init; } = string.Empty;

    public string Cure { get; init; } = string.Empty;

    public string Tip { get; init; } = string.Empty;

    /// <summary>Текст для файла отчёта вместо собранного из частей.</summary>
    public string? Report { get; init; }

    public Visibility CountShown => Shown(Count);
    public Visibility PairsShown => Pairs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility BodyShown => Shown(Body);
    public Visibility NoteShown => Shown(Note);
    public Visibility CureShown => Shown(Cure);
    public Visibility TipShown => Shown(Tip);

    /// <summary>Раздел целиком — для файла отчёта.</summary>
    public string ReportText
    {
        get
        {
            if (Report is not null)
            {
                if (string.Equals(Report, Title, StringComparison.Ordinal)
                    || Report.StartsWith(Title + "\n", StringComparison.Ordinal)
                    || Report.StartsWith(Title + "\r\n", StringComparison.Ordinal))
                {
                    return Report;
                }

                return $"{Title}\n{Report}";
            }

            var parts = new List<string> { Count.Length > 0 ? $"{Title}: {Count}" : Title };
            parts.AddRange(Pairs.Select(p => $"{p.Label}: {p.Value}"));

            foreach (var part in new[] { Body, Note, Cure.Length > 0 ? $"Что делать: {Cure}" : string.Empty, Tip })
            {
                if (part.Length > 0)
                    parts.Add(part);
            }

            return string.Join("\n", parts);
        }
    }

    private static Visibility Shown(string text) => text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>
/// Проверка блокировок: что закрыто и чем лечится.
/// </summary>
/// <remarks>
/// <para>
/// Главное, что отличает нас от клиента VPN, и потому показано целиком —
/// таблицей с колонками, а не зелёной галочкой. Каждое утверждение здесь
/// выводится из замера, который виден рядом.
/// </para>
/// <para>
/// Считает <see cref="BlockCheck"/> из библиотеки, тот же, что у консоли.
/// Расходится только показ: там строки печатаются по мере готовности,
/// здесь заполняется таблица.
/// </para>
/// </remarks>
public partial class CheckView : UserControl
{
    /// <summary>Сколько проб держать в воздухе.</summary>
    /// <remarks>
    /// <para>
    /// Было четыре: при восьми проверка топила сама себя — последняя проба
    /// каждой цели тянула до четверти мегабайта, и восемь таких закачек разом
    /// съедали полосу, в которой соседи ждали ответа свои четыре секунды.
    /// Так было до 20.09, пока проба просила страницы без сжатия.
    /// </para>
    /// <para>
    /// Со сжатием (ReadBodyAsync) страницы мелкие, и время уходит не на полосу,
    /// а на ожидание молчащих. Замер 19.10 у владельца, 166 имён тем же кодом,
    /// движки подняты: по четыре — 82 с, по восемь — 48 и 43 с; вердикты по
    /// закрытым те же 14 имён во всех трёх прогонах, разошлись лишь
    /// cdn.bsky.app (его CDN и так чередует адреса) и botstop.com («сторона
    /// не даёт наш TLS», в итог не идёт).
    /// </para>
    /// <para>
    /// 18.12 (прогоны 00:04 и 00:52, 207 имён): 8 слотов одновременно с фоновыми
    /// пробами YouTube (14 задач), Discord и Telegram роняли TLS на первых
    /// доменах и давали TCP 0/30 на узлах видео (поодиночке 3/3 и 30/30).
    /// Фоновые пробы разведены после основного прогона, а параллельность снижена до 6.
    /// </para>
    /// </remarks>
    private const int Parallelism = 6;

    /// <summary>
    /// Строки и ход проверки живут дольше самого раздела.
    /// </summary>
    /// <remarks>
    /// Раздел пересоздаётся при каждом переходе по меню — иначе он показывал бы
    /// снимок прошлого захода. Но проверка идёт минуты, и обрывать её оттого,
    /// что человек заглянул в журнал, значит выбросить всю работу и заставить
    /// начать заново. Поэтому набранное и признак «идёт» общие, а раздел
    /// к ним подключается.
    /// </remarks>
    private static readonly ObservableCollection<CheckRow> Collected = [];

    /// <summary>
    /// Имена без адреса — их в таблице не показываем.
    /// </summary>
    /// <remarks>
    /// Считаются отдельно и называются под таблицей: пропустить строку молча
    /// хуже, чем показать бесполезную. Человек должен видеть, что имя
    /// проверялось и почему о нём нечего сказать.
    /// </remarks>
    private static readonly List<string> _markers = [];

    /// <summary>
    /// Сами отчёты, а не строки таблицы.
    /// </summary>
    /// <remarks>
    /// Строка таблицы несёт вердикт словами, и разбирать её обратно, чтобы
    /// узнать вид блокировки, значило бы сверять текст — ровно то, на чём
    /// итог уже однажды разошёлся с консолью. Разделы, которым нужен вид,
    /// берут его у отчёта.
    /// </remarks>
    private static readonly List<TargetReport> _reports = [];

    /// <summary>Длина журнала движка на начало прогона.</summary>
    private static long _logMark;

    /// <summary>Обстановка замера: через что ходим и куда выходим.</summary>
    private static SectionRow? _setupRow;

    /// <summary>Она же, но всегда чем-то заполненная — для показа.</summary>
    private SectionRow _setup => _setupRow ?? new SectionRow(
        "Обстановка не выяснена",
        "Через что шёл замер, узнать не удалось.",
        (Brush)FindResource("Muted"));

    /// <summary>Состояние туннеля на момент прогона.</summary>
    private static TunnelState _tunnel = TunnelState.Unknown;

    /// <summary>
    /// Секции действующего пресета, разобранные один раз на прогон.
    /// </summary>
    /// <remarks>
    /// Собираются заранее, а не на каждую строку: сборка открывает каждый
    /// список, на который ссылается пресет, а их дюжина на дюжину файлов.
    /// Делать это по сто двадцать раз значило бы прочитать одно и то же
    /// полторы тысячи раз за прогон.
    /// </remarks>
    private static PresetZones? _zones;

    /// <summary>Свои рецепты — winws2 ставит их раньше секций пресета (OwnDesyncLists.Lookup).</summary>
    private static Func<string, PresetMatch?>? _own;

    private static CancellationTokenSource? _work;
    private static bool _running;

    /// <summary>
    /// Раздел, что сейчас на экране; прогон пишет в него, а не в себя.
    /// </summary>
    /// <remarks>
    /// Уход на другую вкладку пересоздаёт раздел, а прогон живёт дальше
    /// и продолжал обновлять тот экземпляр, что его начал, — уже невидимый.
    /// Строки таблицы общие и доходили, а строка состояния и кнопки — нет:
    /// 23.09 после «Прервать» раздел навсегда остался на «Прерываю — жду…»
    /// с обеими кнопками выключенными, хотя прогон давно закончился.
    /// </remarks>
    private static CheckView? _shown;

    /// <summary>Работали ли движки, когда начинался замер на экране.</summary>
    private static bool _measuredWithEngines;

    private CheckView View => _shown ?? this;
    private static IReadOnlyList<SectionRow> _sections = [];
    // В покое строка пуста: сколько идёт проверка, сказано в пустой таблице.
    private static string _status = string.Empty;

    /// <summary>Цель точечной проверки; <c>null</c> — проверяется весь справочник.</summary>
    private static CheckTarget? _target;

    /// <summary>Полная глубина: по два имени с каждой части вместо одного.</summary>
    private static bool _deep;

    /// <summary>Отбор плиткой; <c>null</c> — все.</summary>
    private static Reach? _filter;

    /// <summary>Отбор поиском.</summary>
    private static string _query = string.Empty;

    /// <summary>Строка, что открыта в панели; переживает уход с вкладки.</summary>
    private static CheckRow? _selected;

    /// <summary>Настройки на начало прогона — путь имени по правилам.</summary>
    private static AppSettings? _settings;

    /// <summary>Чья сеть у адреса (колонка «Сеть»); читается раз на прогон.</summary>
    private static AddressOwners _owners = AddressOwners.None;

    /// <summary>Почерки поломок прогона — в «Подробностях» имени, которого касаются.</summary>
    private static IReadOnlyList<SignatureFinding> _findings = [];

    /// <summary>Правила прогона — для проверки одного имени вне его.</summary>
    private static RuleEngine? _engine;

    /// <summary>Замер зарубежных узлов видео YouTube этого прогона; <c>null</c> — не мерили.</summary>
    private static VideoNodesReport? _video;

    /// <summary>Почему узлы видео не мерились, когда прогон их касался.</summary>
    private static string? _videoNote;

    /// <summary>Режим «Мимо десинка» (порты пробы 39100–39199, без остановки движков).</summary>
    private static bool _bypassDesync;

    /// <summary>Был ли последний прогон запущен в режиме «Мимо десинка».</summary>
    private static bool _measuredBypassDesync;

    /// <summary>Снимок имен в щите последнего прогона — для почерка <see cref="Signatures.ShieldExcluded"/>.</summary>
    private static IReadOnlyDictionary<string, DesyncBypass>? _lastBypasses;

    /// <summary>Мини-проба Discord (шлюз, *.discord.media:443/2083, UDP) последнего прогона.</summary>
    private static DiscordVoiceProbeResult? _discordProbe;

    /// <summary>Мини-проба Telegram (порт прокси, прямой WS, CF-мост) последнего прогона.</summary>
    private static TgLiveProbeResult? _tgProbe;

    /// <summary>Сравнение текущего прогона с предыдущим сохранённым отчётом.</summary>
    private static BlockCheckComparison? _comparison;

    /// <summary>Сравнение парного A/B-прогона «без обхода → с обходом».</summary>
    private static AbComparison? _abComparison;

    /// <summary>Снимок свидетелей сети (captive portal и 3 российских сайта), если проверялся.</summary>
    private static NetworkWitnessReport? _witness;

    private ICollectionView? _view;
    private readonly System.Windows.Threading.DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CancellationTokenSource? _viewLife;

    private CancellationToken ViewLifeToken()
    {
        _viewLife ??= new CancellationTokenSource();
        return _viewLife.Token;
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    public CheckView()
    {
        InitializeComponent();

        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();
            if (IsLoaded)
                ApplySearchFilter();
        };

        DetailResources.Fixed += result =>
        {
            if (result.Applied is not null && result.NeedsRestart)
                View.Offer(SiteFix.OfferMessage(result));
        };

        Unloaded += (_, _) =>
        {
            _searchDebounce.Stop();
            CancelSafely(Interlocked.Exchange(ref _viewLife, null));
            Themes.Changed -= OnThemeChanged;
            Collected.CollectionChanged -= OnCollected;

            // Отвязываем ListCollectionView от статической Collected, чтобы
            // закрытая вкладка не оставалась в памяти до очистки WeakEventManager.
            if (_view is not null)
            {
                _view.Filter = null;
                _view = null;
            }

            Rows.ItemsSource = null;

            if (_shown == this)
                _shown = null;
        };

        Loaded += (_, _) =>
        {
            _shown = this;
            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;
            Collected.CollectionChanged -= OnCollected;
            Collected.CollectionChanged += OnCollected;

            // Отбор — представлением над общими строками: прогон дописывает их,
            // а представление само решает, видна ли новая.
            _view = new ListCollectionView(Collected) { Filter = Passes };
            Rows.ItemsSource = _view;

            ShowSetup(Collected.Count > 0 ? _measuredWithEngines : null);
            ShowScopes();

            // Возвращаемся к тому, что успело набраться, и к своему состоянию
            // кнопок: уйти и вернуться не должно выглядеть как «ничего не было».
            Status.Text = _status;
            Sections.ItemsSource = _sections;
            RefreshThemeIfNeeded();
            Search.Text = _query;
            Recount();
            ShowTiles();

            RunButton.IsEnabled = !_running;
            AbButton.IsEnabled = !_running;
            StopButton.IsEnabled = _running;
            StopButton.Visibility = _running ? Visibility.Visible : Visibility.Collapsed;
            BypassDesyncCheck.IsChecked = _bypassDesync;
            BypassDesyncCheck.IsEnabled = !_running;
            ResourcesButton.IsEnabled = !_scanningResources;
            ResourcesButton.Content = _scanningResources ? "Проверяю ресурсы…" : "Проверить ресурсы страницы";
            FlakyButton.IsEnabled = !_rechecking && !_running;
            FlakyButton.Content = _rechecking ? "Проверяю стабильность…" : "Проверить стабильность (3×)";

            if (_selected is not null && Collected.Contains(_selected))
                Rows.SelectedItem = _selected;
            else
                ShowPanel(null);

            FixButton.IsEnabled = !_fixing;
            SetPathButtons(!_probingPath);

            // Пришли из поиска окна «Проверить сайт» (11.11).
            if (PendingHost is { } host)
            {
                PendingHost = null;
                CheckHost(host);
            }
        };
    }

    private readonly record struct ThemePalette(Brush Accent, Brush Warn, Brush Danger, Brush Muted, Brush Faint, Brush Text);

    private static ThemePalette? _lastThemePalette;

    private ThemePalette CapturePalette() => new(
        (Brush)FindResource("Accent"),
        (Brush)FindResource("Warn"),
        (Brush)FindResource("Danger"),
        (Brush)FindResource("Muted"),
        (Brush)FindResource("Faint"),
        (Brush)FindResource("Text"));

    private static Brush RemapBrush(Brush current, ThemePalette prev, ThemePalette next)
    {
        if (ReferenceEquals(current, prev.Accent)) return next.Accent;
        if (ReferenceEquals(current, prev.Warn)) return next.Warn;
        if (ReferenceEquals(current, prev.Danger)) return next.Danger;
        if (ReferenceEquals(current, prev.Muted)) return next.Muted;
        if (ReferenceEquals(current, prev.Faint)) return next.Faint;
        if (ReferenceEquals(current, prev.Text)) return next.Text;

        if (current is SolidColorBrush scb)
        {
            var c = scb.Color;
            if (prev.Accent is SolidColorBrush a && a.Color == c) return next.Accent;
            if (prev.Warn is SolidColorBrush w && w.Color == c) return next.Warn;
            if (prev.Danger is SolidColorBrush d && d.Color == c) return next.Danger;
            if (prev.Muted is SolidColorBrush m && m.Color == c) return next.Muted;
            if (prev.Faint is SolidColorBrush f && f.Color == c) return next.Faint;
            if (prev.Text is SolidColorBrush t && t.Color == c) return next.Text;
        }

        return current;
    }

    private void RefreshThemeIfNeeded()
    {
        var next = CapturePalette();
        if (_lastThemePalette is not { } prev)
        {
            _lastThemePalette = next;
            return;
        }

        if (ReferenceEquals(prev.Accent, next.Accent) && ReferenceEquals(prev.Text, next.Text))
            return;

        _lastThemePalette = next;

        Brush Find(string key) => (Brush)FindResource(key);
        foreach (var row in Collected)
        {
            row.RefreshTheme(Find, Tint);

            for (int i = 0; i < row.Paths.Count; i++)
                row.Paths[i] = row.Paths[i] with { Ink = RemapBrush(row.Paths[i].Ink, prev, next) };

            for (int i = 0; i < row.FixLines.Count; i++)
                row.FixLines[i] = row.FixLines[i] with { Ink = RemapBrush(row.FixLines[i].Ink, prev, next) };

            if (row.FixInk is { } fixInk)
                row.FixInk = RemapBrush(fixInk, prev, next);
        }

        if (_setupRow is not null)
            _setupRow = _setupRow with { Color = RemapBrush(_setupRow.Color, prev, next) };

        if (_sections.Count > 0)
        {
            _sections = _sections
                .Select(s => s with { Color = RemapBrush(s.Color, prev, next) })
                .ToList();
            Sections.ItemsSource = _sections;
        }

        if (_selected is not null)
            ShowPanel(_selected);
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        RefreshThemeIfNeeded();
    }

    private void OnCollected(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (_shown == this)
            Recount();
    }

    /// <summary>Открывает «Маршруты» на части, чьё правило решает это имя (RoutesView.Reveal).</summary>
    private void Reveal(string host)
    {
        RoutesView.PendingReveal = host;
        (Window.GetWindow(this) as MainWindow)?.Open("routes");
    }

    /// <summary>Выставляет выбор глубины и подпись кнопки.</summary>
    private void ShowScopes()
    {
        ScopeQuick.IsChecked = _target is null && !_deep;
        ScopeFull.IsChecked = _target is null && _deep;
        ScopeSpot.IsChecked = _target is not null;

        RunButton.Content = ChooseLabel();
    }

    private void OnScope(object sender, RoutedEventArgs e)
    {
        if (sender == ScopeSpot)
        {
            AskTarget();
            return;
        }

        _deep = sender == ScopeFull;
        _target = null;

        ShowScopes();
    }

    private void OnBypassDesync(object sender, RoutedEventArgs e)
    {
        _bypassDesync = BypassDesyncCheck.IsChecked == true;
    }

    /// <summary>
    /// Спрашивает, что проверять точечно.
    /// </summary>
    /// <remarks>
    /// Отказ возвращает выбор к прежнему: «точечная» без цели не значит
    /// ничего, и оставить её выбранной означало бы кнопку, которой нечего
    /// проверять.
    /// </remarks>
    private void AskTarget()
    {
        var picker = new TargetPicker { Owner = Window.GetWindow(this) };

        if (picker.ShowDialog() == true && picker.Chosen is { } chosen)
            _target = chosen;

        ShowScopes();
    }

    private string ChooseLabel()
    {
        if (_target is null)
            return _deep ? "Проверить полностью" : "Проверить всё";

        var what = _target.Describe;

        // Длинные имена режутся: ширина кнопки постоянная, и подпись
        // длиннее её ушла бы за край.
        return "Проверить «" + (what.Length > 11 ? what[..10] + "…" : what) + "»";
    }

    /// <summary>
    /// Говорит, в какой обстановке снят замер.
    /// </summary>
    /// <remarks>
    /// При работающем обходе видно сеть уже вылеченной. Умолчать об этом
    /// значит выдать «доступно благодаря десинку» за «доступно и так».
    /// </remarks>
    /// <param name="measured">
    /// Работали ли движки при замере, что сейчас на экране; <c>null</c> —
    /// замера нет, и говорить надо о нынешних.
    /// </param>
    /// <remarks>
    /// Раздел пересоздаётся при каждом возврате на вкладку, и прежде
    /// плашка решала по нынешнему состоянию. 23.09 проверка шла при
    /// остановленных движках, а посреди неё их подняли на «Главной» —
    /// вернувшись, раздел написал «видно сеть уже с обходом» над строками,
    /// снятыми без обхода. Отчёт при этом честно записал «остановлены».
    /// </remarks>
    private bool ShowSetup(bool? measured = null)
    {
        bool running = measured ?? (SupervisorState.Load(SupervisorState.DefaultPath) is { } state && state.IsSupervisorAlive());

        SetupDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, running ? "Accent" : "Faint");

        SetupLine.Text = _setupLine ?? (_measuredBypassDesync && Collected.Count > 0
            ? "Прогон мимо десинка (порты пробы) — видно чистую сеть провайдера"
            : running
                ? "Движки подняты — видно сеть уже с обходом"
                : "Движки остановлены — видно, что закрыто на самом деле");

        SetupLine.ToolTip = running
            ? "Доступное сейчас может быть доступно как раз благодаря обходу. Чтобы увидеть сеть "
              + "без него, остановите движки на «Главной» и повторите."
            : null;

        return running;
    }

    /// <summary>Обстановка замера одной строкой — для полосы под шапкой.</summary>
    private static string? _setupLine;

    private async void OnRun(object sender, RoutedEventArgs e) =>
        await ExecuteRunAsync(abMode: false);

    private async void OnRunAb(object sender, RoutedEventArgs e)
    {
        if (_running)
            return;

        var state = await Task.Run(() => SupervisorState.Load(SupervisorState.DefaultPath));
        bool running = state is not null && state.IsSupervisorAlive();
        bool keepsProbesOut = state?.Services.FirstOrDefault(s => s.Name == "winws2") is { KeepsProbesOut: true };

        if (!running || !keepsProbesOut)
        {
            Say("Режим «С обходом и без» требует запущенного десинка с портами пробы (режим «Десинк» или «Гибрид»).");
            return;
        }

        await ExecuteRunAsync(abMode: true);
    }

    private async Task ExecuteRunAsync(bool abMode)
    {
        bool running = false;
        bool interrupted = false;
        CancellationTokenSource? work = null;

        try
        {
            running = ShowSetup();
            _measuredWithEngines = running;
            _measuredBypassDesync = !abMode && _bypassDesync;

            Collected.Clear();
            _markers.Clear();
            _reports.Clear();
            _sections = [];

            // Метка журнала снимается до первой пробы: всё, что движок напишет
            // после неё, относится к этому прогону, а всё, что было раньше, —
            // к прошлым запускам и к делу не относится.
            _logMark = EngineLog.Position();
            View.Sections.ItemsSource = null;
            _findings = [];
            _video = null;
            _videoNote = null;
            _discordProbe = null;
            _tgProbe = null;
            _comparison = null;
            _abComparison = null;
            _witness = null;
            _lastBypasses = null;
            _setupLine = abMode
                ? "A/B-прогон: без обхода (порты пробы) → с обходом, без остановки движков"
                : _measuredBypassDesync
                    ? "Прогон мимо десинка (порты пробы) — видно чистую сеть провайдера"
                    : null;
            _selected = null;
            View.ShowPanel(null);
            View.ShowSetup(running);

            work = new CancellationTokenSource();
            CancelSafely(Interlocked.Exchange(ref _work, work));
            CancelSafely(Interlocked.Exchange(ref _iconWork, new CancellationTokenSource()));
            _runGen++;
            _running = true;

            View.RunButton.IsEnabled = false;
            View.AbButton.IsEnabled = false;
            View.StopButton.IsEnabled = true;
            View.StopButton.Visibility = Visibility.Visible;
            View.BypassDesyncCheck.IsEnabled = false;
            View.FlakyButton.IsEnabled = false;
            View.RecheckButton.IsEnabled = false;
            View.FixButton.IsEnabled = false;
            View.Recount();

            var token = work.Token;
            var scopeTarget = _target;
            bool scopeDeep = _deep;

            // Правила, списки адресов, зоны пресета и перечень целей — в фоне:
            // раньше всё кроме AddressOwners разбиралось на потоке окна перед прогоном.
            var prepared = await Task.Run(() =>
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                var zapretRoot = ZapretPaths.Discover()?.Root;

                RuleEngine? engine = null;

                try
                {
                    engine = RuleSetLoader.LoadFor(settings);
                    RuleSetExpander.Expand(engine.RuleSet, zapretRoot);
                }
                catch (Exception)
                {
                    // Без правил проверка всё равно осмысленна: она мерит сеть,
                    // а не настройку. Пометок «через туннель» просто не будет.
                }

                var owners = AddressOwners.Load(zapretRoot);

                PresetZones? zones = null;
                Func<string, PresetMatch?>? own = null;

                try
                {
                    if (settings.PresetName is { } name && ZapretPaths.FindPreset(name) is { } path)
                        zones = PresetZones.Build(new PresetReader().Load(path), zapretRoot);

                    own = OwnDesyncLists.Lookup(OwnDesyncLists.Read());
                }
                catch (Exception)
                {
                    // Пресета может не быть — в режиме «только VPN» он не запускается,
                    // да и файл могли удалить. Тогда строк про секции просто не будет.
                }

                var targets = Targets(zapretRoot, scopeTarget, scopeDeep);
                return (settings, engine, owners, zones, own, targets);
            }, token);

            var settings = prepared.settings;
            var engine = prepared.engine;
            _settings = settings;
            _engine = engine;
            _owners = prepared.owners;
            _zones = prepared.zones;
            _own = prepared.own;
            var targets = prepared.targets;

            if (targets.Count == 0)
            {
                Say(_target is null
                    ? "Проверять нечего: ни один список доменов не прочитался."
                    : $"У «{_target.Describe}» нет доменных частей — проверять нечего. "
                      + "Такой сервис задан подсетями, и стучаться в подсеть наугад не проверка.");

                return;
            }

            Say(abMode
                ? $"A/B-проверка ({targets.Count} имён): сначала без обхода (порты пробы), затем с обходом."
                : _target is not null
                    ? $"Проверяю «{_target.Describe}»: {targets.Count} имён, по каждому четыре пробы."
                    : _deep
                        ? $"Полная проверка: {targets.Count} имён, по два с каждой части, "
                          + "по каждому четыре пробы."
                        : $"Проверяю {targets.Count} — по каждому четыре пробы.");

            // Обстановка выясняется до проб, а не после. Мёртвый туннель
            // обесценивает вердикты по проксируемым именам, и знать об этом
            // надо раньше, чем они появятся на экране.
            await ReadSetupAsync(settings, running, token);

            bool canProbeWithoutDesync = !_measuredBypassDesync && running && settings.NeedsDesync
                && SupervisorState.Load(SupervisorState.DefaultPath)?.Services.FirstOrDefault(s => s.Name == "winws2") is { KeepsProbesOut: true };

            IReadOnlyList<TargetReport>? withoutBypass = null;
            if (abMode)
            {
                Say($"A/B (1/2) без обхода: проверяю {targets.Count}…");
                withoutBypass = await RunWithoutBypassPassAsync(targets, token);
                Say($"A/B (2/2) с обходом: проверяю {targets.Count}…");
            }

            // Основной прогон идёт отдельно от тяжёлых фоновых проб YouTube/Discord/Telegram:
            // раньше они стартовали залпом в одну секунду (8 слотов + 14 задач VideoNodes +
            // Discord/TG + загрузка иконок), роняя TLS на первых доменах и узлах видео
            // (18.12, прогоны 00:04 и 00:52: 0/30 на VideoNodes при 30/30 в одиночку).
            await RunAsync(
                targets,
                engine,
                running && settings.TunnelCarriesRoutes,
                token,
                bypassDesync: _measuredBypassDesync,
                checkWithoutDesync: !abMode && canProbeWithoutDesync,
                desyncActive: running && settings.NeedsDesync && !_measuredBypassDesync);

            if (abMode && withoutBypass is not null)
                _abComparison = BlockCheckDiff.CompareAb(withoutBypass, _reports);

            if (!_measuredBypassDesync && VideoNodes.Concerns(targets.Select(t => t.Host)))
            {
                Say("Проверяю зарубежные узлы видео YouTube…");
                (_video, _videoNote) = await MeasureVideoAsync(settings, token);
            }

            bool checkDiscord = !_measuredBypassDesync
                && targets.Any(t => t.Host.Contains("discord", StringComparison.OrdinalIgnoreCase));
            bool checkTg = !_measuredBypassDesync
                && (settings.TelegramProxy
                    || targets.Any(t => t.Host.Contains("telegram", StringComparison.OrdinalIgnoreCase)
                        || t.Host.Equals("t.me", StringComparison.OrdinalIgnoreCase)));

            if (checkDiscord || checkTg)
            {
                Say("Проверяю Discord и Telegram…");
                var discordProbeTask = checkDiscord ? MeasureDiscordAsync(token) : null;
                var tgProbeTask = checkTg ? MeasureTelegramAsync(settings, token) : null;

                if (discordProbeTask is not null)
                    _discordProbe = await discordProbeTask;

                if (tgProbeTask is not null)
                    _tgProbe = await tgProbeTask;
            }

            await Summarise(engine);
        }
        catch (OperationCanceledException)
        {
            interrupted = true;
            Say($"Прервано. Успело проверить {Collected.Count}.");
        }
        catch (Exception ex)
        {
            Say("Проверка сорвалась: " + ex.GetBaseException().Message);
        }
        finally
        {
            // Признак снимается здесь, а не только у кнопок. Прежде он
            // оставался поднятым навсегда, и раздел, пересозданный при
            // возврате на вкладку, восстанавливал по нему состояние кнопок:
            // проверка давно закончилась, а «Проверить» больше не нажималась.
            _running = false;
            if (work is not null)
            {
                Interlocked.CompareExchange(ref _work, null, work);
                work.Dispose();
            }

            View.RunButton.IsEnabled = true;
            View.AbButton.IsEnabled = true;
            View.StopButton.IsEnabled = false;
            View.StopButton.Visibility = Visibility.Collapsed;
            View.BypassDesyncCheck.IsEnabled = true;
            View.FlakyButton.IsEnabled = !_rechecking;
            View.RecheckButton.IsEnabled = !_rechecking;
            View.FixButton.IsEnabled = !_fixing;

            // Счёт и подсказки — по снятому признаку: иначе в итоге оставалось
            // «Проверка идёт…» под «Готово» (снимок владельца 27.10).
            View.Recount();

            // Прерванная проверка тоже пишется: набранное до остановки —
            // такой же замер, а переделывать его ради файла значит потратить
            // ещё столько же времени.
            try
            {
                if (await SaveReportAsync(running, interrupted) is { } note)
                    Say(_status + "  " + note);
            }
            catch (Exception ex)
            {
                Journal.Write("проверка", "не удалось сохранить отчёт: " + ex.GetBaseException().Message);
            }
        }
    }

    private async Task<IReadOnlyList<TargetReport>> RunWithoutBypassPassAsync(
        IReadOnlyList<(string Host, string Service)> targets,
        CancellationToken cancellationToken)
    {
        using var slots = new SemaphoreSlim(Parallelism);
        var session = new BlockCheck.Session(cancellationToken);
        var bag = new System.Collections.Concurrent.ConcurrentBag<TargetReport>();
        int done = 0;

        var tasks = targets.Select(target => Task.Run(async () =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                var report = await BlockCheck.ProbeAroundTunnelAsync(
                    target.Host, target.Service, desync: false, cancellationToken, session).ConfigureAwait(false);
                bag.Add(report);

                int n = Interlocked.Increment(ref done);
                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (!cancellationToken.IsCancellationRequested)
                        Say($"A/B (1/2) без обхода: {n} из {targets.Count}…");
                });
            }
            finally
            {
                slots.Release();
            }
        }, cancellationToken));

        await Task.WhenAll(tasks);
        return bag.ToList();
    }

    /// <summary>
    /// Мерит зарубежные узлы видео; сорвалось или прервано — как будто не мерили.
    /// </summary>
    /// <remarks>
    /// Исключения гасятся здесь: задача идёт рядом с основным прогоном, и сорвись
    /// тот раньше, чем её дождутся, её исключение осталось бы ничьим.
    /// </remarks>
    private static async Task<(VideoNodesReport? Report, string? Why)> MeasureVideoAsync(
        AppSettings settings,
        CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run(() => VideoNodesRun.MeasureAsync(settings, cancellationToken), cancellationToken);
        }
        catch (Exception)
        {
            return (null, null);
        }
    }

    private static async Task<DiscordVoiceProbeResult?> MeasureDiscordAsync(CancellationToken cancellationToken)
    {
        try
        {
            var latest = await Task.Run(() => DiscordVoiceLearn.LatestEndpoint(), cancellationToken);
            return await DiscordVoiceProbe.RunAsync(latest?.Address, latest?.Port ?? 0, cancellationToken);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static async Task<TgLiveProbeResult?> MeasureTelegramAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        try
        {
            return await TgProxyReport.ProbeLiveAsync(settings, cancellationToken);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Сколько отчётов держать. То же число, что у консоли.</summary>
    private const int KeepReports = 20;

    /// <summary>
    /// Записывает отчёт в фоне и возвращает, чем это кончилось.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Запись идёт всегда, а не по просьбе, и по той же причине, что в консоли:
    /// отчёт затем и нужен, чтобы его показать, — а до сих пор таблицу
    /// переносили выделением мышью, теряя половину при прокрутке.
    /// </para>
    /// <para>
    /// Имя со временем замера, а не одно на все прогоны: сравнить «было —
    /// стало» это половина разбора, потому что сайт ломается между двумя
    /// проверками, а не во время одной.
    /// </para>
    /// </remarks>
    private async Task<string?> SaveReportAsync(bool enginesRunning, bool interrupted)
    {
        if (Collected.Count == 0)
            return null;

        try
        {
            // Текст собираем в потоке окна из Collected, а запись на диск и чистку
            // старых отчётов выносим в пул.
            var text = BuildReport(enginesRunning, interrupted);
            var full = Path.GetFullPath(Path.Combine(
                "reports", $"blockcheck-{DateTime.Now:yyyy-MM-dd-HHmm}.txt"));

            await Task.Run(() =>
            {
                Directory.CreateDirectory(Path.GetDirectoryName(full)!);

                // Без метки порядка байтов: файл читают и Windows, и веб-формы,
                // куда его прикладывают.
                File.WriteAllText(full, text, new UTF8Encoding(false));

                KeepRecentReports();
            });

            return $"Отчёт: {full}";
        }
        catch (Exception ex)
        {
            return "Отчёт записать не вышло: " + ex.GetBaseException().Message;
        }
    }

    private string BuildReport(bool enginesRunning, bool interrupted)
    {
        var text = new StringBuilder();

        text.AppendLine($"Проверка блокировок — {DateTime.Now:dd.MM.yyyy HH:mm}");
        text.AppendLine(new string('=', 78));
        text.AppendLine();
        text.AppendLine($"Охват:   {_target?.Describe ?? (_deep ? "все сервисы, полная" : "все сервисы, быстрая")}");

        // Состояние движков в отчёте обязательно: без него цифры нечитаемы.
        // Доступное при работающем обходе может быть доступно как раз
        // благодаря ему, и через неделю этого уже не вспомнить.
        text.AppendLine(_measuredBypassDesync
            ? "Движки:  прогон мимо десинка (порты пробы) — видно чистую сеть провайдера"
            : enginesRunning
                ? "Движки:  работали — сеть видна уже с обходом"
                : "Движки:  остановлены — видно, что закрыто на самом деле");

        text.AppendLine($"Имён:    {Collected.Count}{(interrupted ? " (проверка прервана)" : string.Empty)}");
        text.AppendLine();

        text.AppendLine(
            Fit("ИМЯ", 38) + Fit("TCP", 8) + Fit("TLS", 8)
            + Fit("ПОРТ 80", 9) + Fit("ДАННЫЕ", 9) + "ВЕРДИКТ");

        text.AppendLine(new string('-', 78));

        foreach (var row in Collected)
        {
            var name = row.MarkShown == Visibility.Visible ? $"{row.Host} [{row.Mark}]" : row.Host;

            text.AppendLine(
                Fit(name, 38) + Fit(row.Tcp, 8) + Fit(row.Tls, 8)
                + Fit(row.Http, 9) + Fit(row.Data, 9) + row.Verdict);
        }

        if (_markers.Count > 0)
        {
            text.AppendLine();
            text.AppendLine(
                $"Пропущено маркеров зон: {_markers.Count} — {string.Join(", ", _markers)}. "
                + "Записи A у них нет ни у кого: работают только поддомены, "
                + "а само имя стоит в списке, чтобы покрыть зону целиком.");
        }

        // Имена без объяснения, но выведенные из-под десинка, тоже сюда:
        // отчёт читают через неделю, и файл, умалчивающий про исключение,
        // вводит в заблуждение ровно так же, как вводило окно.
        var explained = Collected
            .Where(r => (r.WhyShown == Visibility.Visible && !string.IsNullOrWhiteSpace(r.Why))
                || !string.IsNullOrWhiteSpace(r.Bypass))
            .ToList();

        if (explained.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("ПОЧЕМУ");
            text.AppendLine(new string('-', 78));

            // Пометка идёт первой: она отменяет совет, а не дополняет его.
            foreach (var row in explained)
                text.AppendLine($"{row.Host}: {Explain(row)}");
        }

        // Узлы видео — таблицей и тогда, когда всё открыто: по отчёту человека,
        // у которого «редкое не идёт», нужны числа по каждому узлу, а не только итог.
        if (_video is not null || _videoNote is not null)
        {
            text.AppendLine();
            text.AppendLine("ЗАРУБЕЖНЫЕ УЗЛЫ ВИДЕО YOUTUBE");
            text.AppendLine(new string('-', 78));

            if (_video is { } video)
            {
                // С задержками, временем каждой попытки, кэшем провайдера и сводкой:
                // по одному итогу случай человека не разобрать (11.11).
                foreach (var line in video.Details)
                    text.AppendLine(line);

                text.AppendLine();
                text.AppendLine(video.Summary is { } summary
                    ? "Итог: " + summary
                    : "Итог: судить не по чему — узлов с адресом слишком мало");
            }
            else
            {
                text.AppendLine(_videoNote);
            }
        }

        if (_discordProbe is not null || _tgProbe is not null)
        {
            text.AppendLine();
            text.AppendLine("DISCORD И TELEGRAM");
            text.AppendLine(new string('-', 78));

            if (_discordProbe is { } dp)
                text.Append(dp.Format());

            if (_tgProbe is { } tp)
            {
                if (_discordProbe is not null)
                    text.AppendLine();
                text.AppendLine("Telegram (живая проба): " + tp.Summary);
                foreach (var line in tp.Lines)
                    text.AppendLine("  " + line);
            }
        }

        if (_abComparison is { Total: > 0 } ab)
        {
            text.AppendLine();
            text.AppendLine("СРАВНЕНИЕ A/B (БЕЗ ОБХОДА → С ОБХОДОМ)");
            text.AppendLine(new string('-', 78));
            text.AppendLine(ab.Describe(maxPerGroup: 30));
        }

        if (_comparison is { CommonHosts: > 0 } cmp)
        {
            text.AppendLine();
            text.AppendLine("СРАВНЕНИЕ С ПРОШЛЫМ ПРОГОНОМ");
            text.AppendLine(new string('-', 78));
            text.AppendLine(cmp.Describe(maxPerGroup: 25));
        }

        if (_sections.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("ЧТО С ЭТИМ ДЕЛАТЬ");
            text.AppendLine(new string('-', 78));

            foreach (var section in _sections)
            {
                text.AppendLine();
                text.AppendLine(section.ReportText);
            }
        }

        return text.ToString();
    }

    /// <summary>Подрезает и добивает значение до ширины колонки.</summary>
    private static string Fit(string? value, int width)
    {
        var text = value ?? string.Empty;

        if (text.Length >= width)
            text = text[..(width - 1)];

        return text.PadRight(width);
    }

    /// <summary>
    /// Убирает старые отчёты, оставляя последние.
    /// </summary>
    /// <remarks>
    /// Папка, растущая без предела, однажды станет поводом вычистить её
    /// целиком — вместе с тем отчётом, ради которого всё и затевалось.
    /// </remarks>
    private static void KeepRecentReports()
    {
        try
        {
            var directory = new DirectoryInfo("reports");

            if (!directory.Exists)
                return;

            foreach (var file in directory.GetFiles("blockcheck-*.txt")
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Skip(KeepReports))
            {
                file.Delete();
            }
        }
        catch (Exception)
        {
            // Уборка не стоит того, чтобы из-за неё пропал только что
            // записанный отчёт.
        }
    }

    /// <summary>Говорит и запоминает: раздел пересоздаётся, а сказанное должно пережить уход.</summary>
    private void Say(string text)
    {
        _status = text;
        View.Status.Text = text;
    }

    /// <summary>
    /// Прерывает проверку.
    /// </summary>
    /// <remarks>
    /// Отзыв обязателен: пробы, уже ушедшие в сеть, досматриваются до своего
    /// таймаута, и это секунды. Прежде кнопка молча ничего не показывала, и
    /// отличить «прерываю» от «зависло» было нельзя — жали ещё раз.
    /// </remarks>
    private void OnStop(object sender, RoutedEventArgs e)
    {
        StopButton.IsEnabled = false;
        Say("Прерываю — жду, пока вернутся уже начатые пробы…");

        CancelSafely(_work);
        CancelSafely(_iconWork);
    }

    /// <summary>
    /// Имена, которые в отчёт не идут.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Повторяет набор консоли — в интерфейсе решено дублировать, а не тянуть
    /// общий. Расхождение здесь стоит дорого: одна и та же машина в двух видах
    /// программы выдавала бы два разных отчёта, и верить нельзя было бы ни
    /// одному.
    /// </para>
    /// <para>
    /// Две причины попадания. Голые зоны сетей доставки — записи A у них нет
    /// и не было, работают только поддомены, и «нет адреса у имени» в каждом
    /// отчёте чистый шум; список измерен на 1.1.1.1 2026-09-04, а не составлен
    /// на глаз. И три имени, снятых по решению владельца проекта: у него они
    /// работают, а отчёт третий прогон подряд утверждал обратное.
    /// </para>
    /// </remarks>

    /// <summary>
    /// Что проверять.
    /// </summary>
    /// <remarks>
    /// <para>
    /// По всему справочнику — по имени с части: сорок имён, и это уже минуты.
    /// По одному сервису — по четыре: там, где чинят конкретную поломку,
    /// глубина важнее охвата, а времени на неё уходит меньше, чем на полный
    /// прогон.
    /// </para>
    /// <para>
    /// Пропущенное имя расходует свой слот. Иначе пропуск втягивает в проверку
    /// имя глубже по списку — часто такое же бесполезное: у GitHub вместо
    /// githubusercontent.com проверялся бы githubassets.com. Замалчивая одну
    /// пустую строку, набирали бы другую.
    /// </para>
    /// </remarks>
    internal static IReadOnlyList<(string Host, string Service)> Targets(
        string? zapretRoot,
        CheckTarget? target,
        bool deep,
        UserRulesFile? userRules = null)
    {
        // Своё имя проверяется как есть: справочник о нём ничего не знает,
        // раскладывать его по частям не на что, а спросили именно про него.
        if (target?.Host is { } own)
            return [(own.TrimStart('*', '.'), OwnLists.NameLabel)];

        // Папка или маршрут «Маршрутов» (27.10): по четыре имени с маршрута — теми
        // же именами, что «Маршруты» показывают у строки (RouteKeys.Zones).
        if (target is { Routes.Count: > 0 })
        {
            var picked = new List<(string, string)>();
            var taken = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var routeZones = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var (key, label) in target.Routes)
            {
                var zones = RouteKeys.Zones(key, zapretRoot);

                foreach (var zone in zones)
                    routeZones.TryAdd(zone.TrimStart('*', '.'), label);

                foreach (var host in zones
                    .Where(h => !NotWorthChecking.Contains(h))
                    .Take(4))
                {
                    if (taken.Add(host))
                        picked.Add((host, label));
                }

                if (RouteKeys.Parse(key) is { Kind: RouteKeys.HostList, Value: var listPath })
                {
                    foreach (var extra in ServiceCatalog.ExtraCheckHostsFor(listPath))
                    {
                        if (taken.Add(extra))
                            picked.Add((extra, label));
                    }
                }
            }

            picked.AddRange(RecentNodes.Pick(
                RecentNodes.FromDnsCache().Where(h => !NotWorthChecking.Contains(h)), routeZones, taken));

            return picked;
        }

        // Одно имя с части — быстрая; два — полная. Второе имя и отделяет
        // случайную неудачу одного хоста от закрытой части целиком: одно имя
        // ошибается само по себе, два подряд — уже нет. Точечная берёт по четыре
        // (выше): там время есть, а подробность и есть смысл выбора.
        //
        // 26.09 полная ненадолго брала три — ради claudeusercontent.com
        // третьей строкой claude.txt. Правильным оказалось не расширять
        // проверку, а дать имени свою часть: то, что ломается врозь,
        // и проверяется врозь.
        int perPart = deep ? 2 : 1;

        var loadedRules = userRules;
        if (loadedRules is null)
        {
            try
            {
                loadedRules = UserRulesFile.Load();
            }
            catch (Exception)
            {
                // Свои правила не прочитались — проверка каталога от этого
                // не теряет смысла.
            }
        }

        var targets = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Зоны частей — для узлов, на которые недавно ходили (RecentNodes, 08.11).
        var partZones = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var service in ServiceCatalog.All)
        {
            foreach (var part in service.Parts)
            {
                // Адресные части проверять нечем: у них нет имени, а стучаться
                // в подсеть наугад — не проверка. Большой перечень (реестр
                // блокировок, 15.10) — тоже мимо: его первые записи — мёртвые
                // домены вроде a1b1.ru, в отчёте от них был бы только шум.
                // Выключенные по умолчанию части (DefaultOff, 24.12) в общий
                // прогон идут, только если человек сам выбрал им путь.
                if (part.ByAddress || part.Bulk || !ServiceRouting.IsActiveForGlobalCheck(part, loadedRules))
                    continue;

                int taken = 0;
                var domains = HostListReader.Read(part.List, zapretRoot, out _);

                foreach (var zone in domains)
                    partZones.TryAdd(zone.TrimStart('*', '.'), $"{service.Name} · {part.Name}");

                foreach (var domain in domains)
                {
                    if (taken == perPart)
                        break;

                    var host = domain.TrimStart('*', '.');

                    if (NotWorthChecking.Contains(host))
                    {
                        taken++;
                        continue;
                    }

                    if (!seen.Add(host))
                        continue;

                    targets.Add((host, $"{service.Name} · {part.Name}"));
                    taken++;
                }

                if (part.ExtraCheckHosts is { Count: > 0 })
                {
                    foreach (var extra in part.ExtraCheckHosts)
                    {
                        if (seen.Add(extra))
                            targets.Add((extra, $"{service.Name} · {part.Name}"));
                    }
                }
            }
        }

        // Своё — в общей проверке. Владелец 26.09: всё, что добавлено в маршруты,
        // обязано быть в проверке; прежде она знала только каталог, и свой
        // список в отчёт не попадал.
        if (loadedRules is not null)
        {
            try
            {
                foreach (var (host, label) in OwnLists.CheckTargets(loadedRules, perPart))
                {
                    if (!NotWorthChecking.Contains(host) && seen.Add(host))
                        targets.Add((host, label));
                }
            }
            catch (Exception)
            {
                // Свои списки не прочитались — проверка каталога от этого
                // не теряет смысла.
            }
        }

        // Узлы, на которые на этой машине недавно ходили (кэш DNS Windows):
        // списки держат зоны, а картинки и видео идут с узлов внутри них —
        // scontent-hel3-1.cdninstagram.com, rr…googlevideo.com. 07.11 проверка
        // Instagram говорила «десинк решает», а медиа с узла не грузились.
        targets.AddRange(RecentNodes.Pick(
            RecentNodes.FromDnsCache().Where(h => !NotWorthChecking.Contains(h)), partZones, seen));

        return targets;
    }

    private async Task RunAsync(
        IReadOnlyList<(string Host, string Service)> targets,
        RuleEngine? engine,
        bool tunnelInUse,
        CancellationToken cancellationToken,
        bool bypassDesync = false,
        bool checkWithoutDesync = false,
        bool desyncActive = false)
    {
        using var slots = new SemaphoreSlim(Parallelism);
        int? healthPort = _tunnel == TunnelState.Alive
            ? await Task.Run(() => EnginePorts.CurrentHealthPort(), cancellationToken)
            : null;
        var session = new BlockCheck.Session(cancellationToken, healthPort);

        // Имена, выведенные из-под десинка, и дыры в щите — в фоне: вызов читает
        // hosts и проходит реестр блокировок (десятки тысяч зон).
        var (bypassed, holes) = await Task.Run(() =>
        {
            IReadOnlyList<(string Name, DesyncBypass Why)> b = !desyncActive || engine is null
                ? []
                : HostsFile.DescribeDesyncExclusions(engine.RuleSet, tunnelUp: tunnelInUse);

            var h = HostsFile.ShieldHoleSet(!desyncActive || engine is null
                ? []
                : HostsFile.CollectShieldHoles(engine.RuleSet, b));

            return (b, h);
        }, cancellationToken);

        if (desyncActive)
        {
            var map = new Dictionary<string, DesyncBypass>(StringComparer.OrdinalIgnoreCase);
            foreach (var target in targets)
            {
                var why = HostsFile.BypassFor(bypassed, target.Host, holes);
                if (why is not (DesyncBypass.None or DesyncBypass.Tunnel))
                    map[target.Host] = why;
            }
            _lastBypasses = map;
        }
        else
        {
            _lastBypasses = null;
        }

        var running = targets.Select(target => Task.Run(async () =>
        {
            await slots.WaitAsync(cancellationToken).ConfigureAwait(false);

            try
            {
                bool tunnelled = !bypassDesync && tunnelInUse && engine is not null && Proxied(engine, target.Host);

                var report = bypassDesync
                    ? await BlockCheck.ProbeAroundTunnelAsync(
                        target.Host, target.Service, desync: false, cancellationToken).ConfigureAwait(false)
                    : await BlockCheck.CheckAsync(
                        target.Host, target.Service, cancellationToken, tunnelled, session, checkWithoutDesync).ConfigureAwait(false);

                var bypass = bypassDesync ? DesyncBypass.None : HostsFile.BypassFor(bypassed, target.Host, holes);

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (cancellationToken.IsCancellationRequested)
                        return;

                    if (report.Kind == BlockKind.NoAddress && !OwnLists.IsOwnTarget(target.Service))
                    {
                        _markers.Add(report.Host);
                        Say($"Проверено {Collected.Count} из {targets.Count}…");
                        return;
                    }

                    _reports.Add(report);

                    var added = Row(report, tunnelled, bypass);
                    Collected.Add(added);
                    LoadIcon(added);
                    Say($"Проверено {Collected.Count} из {targets.Count}…");
                });
            }
            finally
            {
                slots.Release();
            }
        }, cancellationToken));

        await Task.WhenAll(running);

        // Ждём, пока все поставленные BeginInvoke-строки дойдут до Collected,
        // прежде чем Summarise начнёт подводить итог.
        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private static bool Proxied(RuleEngine engine, string host) =>
        engine.Evaluate(new ConnectionEvent
        {
            Timestamp = DateTimeOffset.Now,
            Protocol = ProtocolKind.Tcp,
            RemoteAddress = null,
            RemotePort = 443,
            Hostname = host,
        }).Mode == RoutingMode.Proxy;

    private CheckRow Row(TargetReport report, bool tunnelled, DesyncBypass bypass)
    {
        // Причину выбирает сам отчёт — по той стадии, что решила вердикт.
        // Прежде здесь бралась первая непустая, и у имени с убитым
        // рукопожатием в строке оказывался рассказ про удавшийся TCP.
        var why = report.Why;

        // Имя, выведенное из-под десинка, проваливается и получает вердикт
        // «DPI по TLS» с советом «десинк» — которого к нему по нашему же
        // решению не применяют: список уходит в --hostlist-exclude, и winws2
        // отбрасывает имя раньше, чем начнёт разбирать секции. Со стороны
        // это неотличимо от неудачного рецепта, и вечер уходил на правку
        // секции, до которой дело не доходит. Теперь строка говорит об этом
        // сама.
        //
        // Только у провалившихся, как и в консоли: у «доступен» объяснять
        // нечего, а пометка на всех пятидесяти строках стала бы шумом.
        //
        // Подмена DNS важнее всех прочих пометок и потому ставится вместо них.
        // Она не уточняет вердикт, а отменяет его: до настоящего сайта мы
        // не дошли вовсе, и всё, что замерено, замерено на чужом узле.
        // Лечения в совете названо два, и оба верны: подстановка адреса
        // в hosts и туннель. Рецепта — нет: он судит по имени в приветствии,
        // а подменён адрес. На этом я и обжёгся 19.09: мерил QUIC по адресу
        // из подменённого ответа и получал «QUIC не доходит» при исправном QUIC.
        var warning = report.Spoof.Spoofed
            ? report.Spoof.Advice
            : report.Actionable ? HostsFile.DescribeBypass(bypass) : string.Empty;

        // Какая секция пресета взяла бы это имя. Без неё правка пресета —
        // угадывание: чинят секцию, до которой исполнение не доходит, потому
        // что раньше сработала другая, по большому списку. На этом обжигались
        // трижды за двое суток — голос Discord чинился секцией, до которой
        // не доходила очередь; пять новых секций встали ниже «Моих сайтов»
        // и не работали ни дня.
        //
        // Не показывается там, где имя выведено из-под десинка или подменено:
        // секция вычисляется и ничего не значит. С 27.10 — справка в таблице
        // «Подробностей», а не предупреждение: жёлтой строкой над кнопками
        // она читалась как беда (владелец).
        var section = string.Empty;

        if (!report.Spoof.Spoofed && report.Actionable && warning.Length == 0 && _own?.Invoke(report.Host) is { } own)
        {
            section = $"свой рецепт {own.Describe()}";
        }
        else if (!report.Spoof.Spoofed && report.Actionable && warning.Length == 0 && _zones is { } zones)
        {
            section = zones.MatchFor(report.Host) is { } match
                ? $"секция #{match.Ordinal} {match.Describe()}"
                : "секция: ни одна доменная не совпала";
        }

        // Правило ведёт в туннель, а замер прошёл мимо. Пометка важнее той,
        // что про десинк: она меняет смысл вердикта целиком — он описал
        // прямой путь, а не трубу, и чинить подписку по нему не туда.
        //
        // Тоже только у провалившихся, и это исправление. Условие стояло
        // без оглядки на Actionable, и в отчёте 20:45 семь открытых имён —
        // t.me, telegram.org, instagram.com, facebook.com, valheim.com,
        // linkedin.com, rutracker.org — получили в разделе «ПОЧЕМУ» строку
        // про туннель. У «доступен» объяснять нечего: имя открылось, и каким
        // путём оно шло, вердикта не меняет.
        if (report.Actionable && report.TunnelMissed)
        {
            warning = "правило ведёт в VPN, а замер пошёл напрямую — вердикт не о туннеле"
                + (warning.Length == 0 ? string.Empty : "; " + warning);
        }

        if (report.WorksWithoutDesync)
        {
            var desyncNote = "мимо десинка адрес отвечает — мешает секция пресета"
                + (report.WithoutDesyncDetail is { Length: > 0 } d ? $" ({d})" : string.Empty);
            warning = warning.Length == 0 ? desyncNote : warning + "; " + desyncNote;
        }

        // В файл отчёта — обе пометки одной строкой, как было.
        var note = string.Join("; ", new[] { warning, section }.Where(s => s.Length > 0));

        var (status, ink) = report.IsFlaky
            ? ($"Через раз ({report.FlakyPassed}/{report.FlakyTries})", "Warn")
            : report.Reach switch
            {
                Reach.Open => ("Доступен", "Accent"),
                Reach.Limited => ("С ограничениями", "Warn"),
                Reach.Closed => ("Недоступен", "Danger"),
                _ => ("Не проверить", "Faint"),
            };

        var dot = (Brush)FindResource(ink);
        var (route, glyph, routeInk, routeTip) = RouteOf(report, bypass);

        // Время рукопожатия: TCP до подставного адреса туннеля встаёт мгновенно
        // и не говорит ни о чём, а рукопожатие идёт до самого сайта.
        var latency = report.Tls.Ok ? report.Tls.Elapsed : (TimeSpan?)null;

        return new CheckRow
        {
            Report = report,
            Host = report.Host,
            Title = TitleOf(report),

            // Пометка ставится по замеру, а не по правилу: у имени, ушедшего
            // мимо туннеля, прежде всё равно стояло «чз».
            Mark = report.Tunnelled ? "чз" : string.Empty,
            MarkShown = report.Tunnelled ? Visibility.Visible : Visibility.Collapsed,
            Tcp = report.Tcp.Describe(),
            Tls = report.DescribeTls(),
            Http = report.Http.Describe(),
            Data = report.DescribeData(),
            Verdict = report.Describe(),
            Why = why ?? string.Empty,
            WhyShown = (report.Actionable || report.ServerUnresponsive) && why is not null ? Visibility.Visible : Visibility.Collapsed,
            Bypass = note,
            Warning = warning,
            Section = section,
            Remedy = report.Actionable || report.ServerUnresponsive ? report.Remedy().TrimEnd('.') + "." : string.Empty,
            Actionable = report.Actionable,
            Status = status,
            StatusKey = ink,
            StatusInk = dot,
            StatusWordInk = report.Reach == Reach.Open ? (Brush)FindResource("Text") : dot,
            StatusTint = Tint(dot),
            Latency = latency is { } t ? Ms(t) : "—",
            LatencyKey = latency is { TotalSeconds: >= 1 } ? "Warn" : "Text",
            LatencyInk = (Brush)FindResource(latency is { TotalSeconds: >= 1 } ? "Warn" : "Text"),
            Route = route,
            RouteGlyph = glyph,
            RouteKey = routeInk,
            RouteInk = (Brush)FindResource(routeInk),
            RouteTip = routeTip,
            Network = report.Tunnelled ? "—" : _owners.Of(report.Answered ?? report.Addresses.FirstOrDefault()) ?? "—",
            Brief = report.Brief() ?? "—",
            Explain = Sentence(report),
        };
    }

    /// <summary>Время словами: «41 мс», «1,3 с».</summary>
    private static string Ms(TimeSpan t) =>
        t.TotalSeconds >= 1 ? $"{t.TotalSeconds:0.0} с" : $"{t.TotalMilliseconds:0} мс";

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Color, Brush> TintCache = new();

    /// <summary>Подложка полосы статуса: цвет ступени на 14 % (потокобезопасный замороженный кэш по цвету).</summary>
    private static Brush Tint(Brush ink)
    {
        var color = ink is SolidColorBrush solid ? solid.Color : Colors.Gray;
        if (TintCache.TryGetValue(color, out var cached))
            return cached;

        if (TintCache.Count >= 32)
            TintCache.Clear();

        var brush = new SolidColorBrush(Color.FromArgb(36, color.R, color.G, color.B));
        brush.Freeze();
        return TintCache.GetOrAdd(color, brush);
    }

    /// <summary>Сервис из справочника — до « · », иначе само имя.</summary>
    private static string TitleOf(TargetReport report) =>
        report.Service is { Length: > 0 } service && !OwnLists.IsOwnTarget(service)
            ? service.Split(" · ", 2)[0]
            : report.Host;

    /// <summary>
    /// Каким путём шёл замер — словом, значком и цветом.
    /// </summary>
    /// <remarks>
    /// По замеру, а не по правилу: правило «через VPN» у имени, прибитого в hosts,
    /// ничего не значит, и подписать такой замер «через VPN» значило бы соврать.
    /// Разошлись правило и замер — жёлтым и с объяснением.
    /// </remarks>
    private (string Word, string Glyph, string Ink, string Tip) RouteOf(TargetReport report, DesyncBypass bypass)
    {
        if (!_measuredWithEngines)
            return ("без обхода", "", "Muted", "Движки были остановлены: замер без десинка и туннеля.");

        if (report.Tunnelled)
            return ("через VPN", "", "Text", "Замер ушёл в туннель: имя получило подставной адрес движка.");

        if (report.TunnelMissed)
        {
            return ("мимо VPN", "", "Warn",
                "Правило ведёт в VPN, а замер пошёл напрямую — например, имя прибито в hosts. "
                + "Вердикт описывает прямой путь, а не туннель.");
        }

        var mode = _engine is { } engine
            ? engine.Evaluate(ConnectionEvent.Describe(report.Host)).Mode
            : RoutingMode.Desync;

        if (_settings is { } settings)
            mode = settings.Engines.Effective(mode, settings.TunnelCarriesRoutes);

        if (mode == RoutingMode.Desync && bypass == DesyncBypass.None)
            return ("десинк", "", "Text", "Мимо VPN; пакеты обрабатывает десинк — секцией пресета по имени или адресу.");

        return ("напрямую", "", "Text", bypass == DesyncBypass.None
            ? "Мимо VPN и без десинка: имя в щите."
            : HostsFile.DescribeBypass(bypass));
    }

    /// <summary>Что выяснилось — фразой для панели.</summary>
    private static string Sentence(TargetReport report)
    {
        if (report.Reach == Reach.Open)
        {
            return report.Quic is { Ok: true }
                ? "Сайт открывается, по QUIC тоже."
                : "Сайт открывается, блокировок не видно.";
        }

        var said = report.Describe();
        var why = report.Why;

        // Лечение — не здесь, а своей строкой панели (CheckRow.Remedy): слитое
        // с объяснением, оно терялось в конце длинного абзаца (владелец 27.10).
        return char.ToUpperInvariant(said[0]) + said[1..]
            + (why is { Length: > 0 } ? ": " + why.TrimEnd('.') : string.Empty) + ".";
    }

    /// <summary>Строка с пометкой про путь и про десинк — для сохраняемого отчёта.</summary>
    private static string Explain(CheckRow row) => (row.Bypass, row.Why) switch
    {
        ("", var why) => why,
        (var bypass, "") => bypass,
        var (bypass, why) => $"{bypass}; {why}",
    };

    /// <summary>
    /// Чем лечится вид блокировки — словами самого отчёта.
    /// </summary>
    /// <remarks>
    /// Раздел обещает «что закрыто и чем лечится», а до 23.09 говорил только
    /// первое: итог перечислял вид и имена, совет не называл вовсе. Совет
    /// был в TargetReport.Remedy и выверен тестами — «зависание стоит другого
    /// рецепта раньше туннеля», «отказ по стране десинком не лечится», —
    /// но звала его только консоль. С 08.11 в итоге — короткий совет
    /// (<see cref="TargetReport.RemedyBrief"/>): полный у каждого вида разом
    /// складывался в стену текста. Полный — в панели имени.
    /// </remarks>
    private static string Cure(string host) =>
        _reports.FirstOrDefault(r => r.Host == host) is { } report
            ? Capital(report.RemedyBrief())
            : string.Empty;

    private static string Capital(string text) =>
        text.Length > 0 ? char.ToUpperInvariant(text[0]) + text[1..] : text;

    /// <summary>Имена через запятую, не больше шести — остальные числом.</summary>
    private static string Names(IEnumerable<string> hosts)
    {
        var all = hosts.ToList();
        var shown = string.Join(", ", all.Take(6));

        return all.Count > 6 ? $"{shown} и ещё {all.Count - 6}" : shown;
    }

    /// <summary>
    /// Итог: по видам блокировок и по спорящим правилам.
    /// </summary>
    /// <remarks>
    /// Спорящие правила показываются даже когда всё открыто: правило, до
    /// которого не доходит очередь, — поломка, которая ждёт своего часа,
    /// и заметить её иначе нечем.
    /// </remarks>
    private async Task Summarise(RuleEngine? engine)
    {
        var sections = new List<SectionRow>();

        // По признаку, а не по тексту вердикта. Сверка со словами держалась,
        // пока видов «лечить нечего» было два — «доступен» и «нет адреса
        // у имени»; третий, «сторона не даёт наш TLS», в список слов никто
        // не дописал, и он попал в раздел «что с этим делать», где делать
        // нечего: браузер умеет больше версий, чем наша проба.
        //
        // Каждый вид — своей карточкой (08.11): закрытые первыми, затем
        // по числу имён. Прежде виды шли одним абзацем по числу, и «закрыт
        // полностью» с одним именем оказывался под «отказом пробе», которого
        // в браузере, скорее всего, нет.
        var byKind = Collected
            .Where(r => r.Actionable)
            .GroupBy(r => r.Verdict)
            .OrderByDescending(g => g.Any(r => r.Reach == Reach.Closed))
            .ThenByDescending(g => g.Count())
            .ToList();

        if (byKind.Count == 0)
        {
            sections.Add(new SectionRow(
                "Всё открыто",
                _target is null ? string.Empty : $"«{_target.Describe}» — обходить нечего.",
                (Brush)FindResource("Accent")));
        }

        foreach (var group in byKind)
        {
            sections.Add(new SectionRow(
                Capital(group.Key),
                Names(group.Select(r => r.Host)),
                (Brush)FindResource(group.Any(r => r.Reach == Reach.Closed) ? "Danger" : "Warn"))
            {
                Count = group.Count().ToString(),
                Cure = Cure(group.First().Host),
            });
        }

        var reportsSnapshot = _reports.ToList();
        var videoSnapshot = _video;
        var logMark = _logMark;
        var lost = reportsSnapshot
            .Where(r => r.Kind == BlockKind.TunnelFailed)
            .Select(r => r.Host)
            .ToList();

        // При массовом отказе (или если упали все прямые цели прогона) проверяем
        // физический канал (captive portal + 3 российских свидетеля), чтобы отличить
        // сбой интернета/оплаты от поломки обхода. На здоровых прогонах не тратит время.
        var directReports = reportsSnapshot.Where(r => !r.Tunnelled).ToList();
        int directSilent = directReports.Count(r => r.Kind is BlockKind.Full or BlockKind.HttpsPort);
        bool needWitness = (directReports.Count >= Signatures.MassFloor && directSilent * 2 > directReports.Count)
            || (directReports.Count > 0 && directReports.All(r => r.Kind is BlockKind.Full or BlockKind.HttpsPort or BlockKind.Dns or BlockKind.TlsByAddress));

        if (needWitness && _work is { IsCancellationRequested: false } witnessWork)
        {
            Say("Проверяю канал провайдера и российских свидетелей…");
            try
            {
                _witness = await NetworkWitness.CheckAsync(witnessWork.Token);
            }
            catch (OperationCanceledException)
            {
                _witness = null;
            }
            catch (Exception)
            {
                _witness = null;
            }
        }

        // Разбор почерков, спорящих правил, журнала движка и файла hosts — одним
        // заходом в пуле: раньше Summarise трижды читал hosts и лог в потоке окна.
        var bypassesSnapshot = _lastBypasses;
        var witnessSnapshot = _witness;
        var summaryData = await Task.Run(() =>
        {
            var hosts = ReadHosts();
            var findings = Signatures.Find(reportsSnapshot, hosts, videoSnapshot, bypassesSnapshot, witnessSnapshot);
            var conflicts = engine is not null ? RouteConflicts.Find(engine.RuleSet) : [];
            var complaints = lost.Count > 0 ? EngineLog.Complaints(lost, path: null, since: logMark) : [];
            var pinnedList = Pinned(reportsSnapshot, hosts);
            var whoReplaced = HostsEditor.WhoReplaced();
            var previous = BlockCheckDiff.LoadLatest();
            var comparison = previous is not null
                ? BlockCheckDiff.Compare(previous, reportsSnapshot, videoSnapshot)
                : null;
            return (findings, conflicts, complaints, pinnedList, whoReplaced, comparison);
        });

        _comparison = summaryData.comparison;

        if (_abComparison is { Total: > 0 } ab)
        {
            var abLines = new List<string>();
            if (ab.OpenedByBypass.Count > 0)
                abLines.Add("Открылись с обходом: " + string.Join(", ", ab.OpenedByBypass.Take(6).Select(x => x.Split(' ')[0]))
                    + (ab.OpenedByBypass.Count > 6 ? $" и ещё {ab.OpenedByBypass.Count - 6}" : string.Empty));
            if (ab.BrokenByBypass.Count > 0)
                abLines.Add("Сломались обходом: " + string.Join(", ", ab.BrokenByBypass.Take(6).Select(x => x.Split(' ')[0]))
                    + (ab.BrokenByBypass.Count > 6 ? $" и ещё {ab.BrokenByBypass.Count - 6}" : string.Empty));
            if (ab.StillClosed.Count > 0)
                abLines.Add("Остались закрыты: " + string.Join(", ", ab.StillClosed.Take(6).Select(x => x.Split(' ')[0]))
                    + (ab.StillClosed.Count > 6 ? $" и ещё {ab.StillClosed.Count - 6}" : string.Empty));

            var abBrush = ab.BrokenByBypass.Count > 0
                ? (Brush)FindResource("Danger")
                : ab.OpenedByBypass.Count > 0 ? (Brush)FindResource("Accent") : (Brush)FindResource("Muted");

            sections.Insert(0, new SectionRow(
                ab.SummaryLine,
                string.Join("\n", abLines),
                abBrush)
            {
                Tip = ab.Describe(maxPerGroup: 15),
                Report = ab.Describe(maxPerGroup: 30),
            });
        }

        // Почерки — то, чего одно имя не покажет: байты до обрыва, адрес
        // из hosts, общий узел у нескольких имён (Signatures, 14.10). Сразу
        // за итогом: при массовом отказе находка одна, и она отменяет
        // всё, что ниже.
        _findings = summaryData.findings;

        foreach (var finding in _findings)
        {
            sections.Add(new SectionRow(
                finding.Headline,
                string.Join("\n", finding.Lines.Take(6))
                + (finding.Lines.Count > 6 ? $"\nи ещё {finding.Lines.Count - 6}" : string.Empty),
                (Brush)FindResource(finding.Calm ? "Muted" : "Warn"))
            {
                Cure = Capital(finding.Signature.Remedy),
                Tip = finding.Signature.Meaning,
                Report = finding.Describe(),
            });
        }

        // Узлы видео — и когда находки нет: замер шёл, и молчание о нём читалось
        // бы как «не мерили». Спокойной строкой, с числами по узлам в подсказке.
        if (_findings.All(f => f.Signature != Signatures.VideoNodesLossy))
        {
            if (_video is { Summary: { } said } video)
            {
                sections.Add(new SectionRow(
                    "Зарубежные узлы видео YouTube " + said,
                    string.Empty,
                    (Brush)FindResource(video.Verdict == VideoNodesVerdict.Fine ? "Accent" : "Muted"))
                {
                    Tip = string.Join("\n", video.Lines),
                    Report = string.Join("\n", video.Lines),
                });
            }
            else if (_videoNote is { } note)
            {
                sections.Add(new SectionRow("Зарубежные узлы видео YouTube", note, (Brush)FindResource("Muted")));
            }
        }

        if (_comparison is { CommonHosts: > 0 } cmp)
        {
            var diffLines = new List<string>();
            if (cmp.Opened.Count > 0)
                diffLines.Add("Открылись: " + string.Join(", ", cmp.Opened.Take(5).Select(x => x.Split(':')[0]))
                    + (cmp.Opened.Count > 5 ? $" и ещё {cmp.Opened.Count - 5}" : string.Empty));
            if (cmp.Broken.Count > 0)
                diffLines.Add("Сломались: " + string.Join(", ", cmp.Broken.Take(5).Select(x => x.Split(':')[0]))
                    + (cmp.Broken.Count > 5 ? $" и ещё {cmp.Broken.Count - 5}" : string.Empty));
            if (cmp.Changed.Count > 0)
                diffLines.Add("Сменили причину: " + cmp.Changed.Count);
            if (cmp.YoutubeDelta is not null)
                diffLines.Add("YouTube: " + cmp.YoutubeDelta);

            var diffBrush = cmp.Broken.Count > 0
                ? (Brush)FindResource("Warn")
                : cmp.Opened.Count > 0 ? (Brush)FindResource("Accent") : (Brush)FindResource("Muted");

            sections.Add(new SectionRow(
                cmp.SummaryLine,
                string.Join("\n", diffLines),
                diffBrush)
            {
                Tip = cmp.Describe(maxPerGroup: 15),
                Report = cmp.Describe(maxPerGroup: 25),
            });
        }

        if (_discordProbe is { } dp)
        {
            bool ok = dp.Verdict.Contains("отвечают", StringComparison.OrdinalIgnoreCase)
                && !dp.Verdict.Contains("режется", StringComparison.OrdinalIgnoreCase)
                && !dp.Verdict.Contains("закрыт", StringComparison.OrdinalIgnoreCase)
                && !dp.Verdict.Contains("молчит", StringComparison.OrdinalIgnoreCase);

            var dLines = new List<string>();
            if (dp.Gateway is not null)
                dLines.Add($"Шлюз (443): {dp.Gateway.Detail}");
            foreach (var c in dp.Control)
                dLines.Add($"Голос TCP/TLS ({c.Port}): {c.Detail}");
            if (dp.Udp is not null)
                dLines.Add($"Голос UDP ({dp.Udp.Target}): {dp.Udp.Detail}");

            sections.Add(new SectionRow(
                "Discord: " + dp.Verdict,
                string.Join("\n", dLines),
                (Brush)FindResource(ok ? "Accent" : "Warn"))
            {
                Cure = ok ? string.Empty : "Запустить «Автонастройку Discord» на вкладке «Десинк» или перевести голос на VPN.",
                Tip = dp.Format().TrimEnd(),
                Report = dp.Format().TrimEnd(),
            });
        }

        if (_tgProbe is { } tp)
        {
            sections.Add(new SectionRow(
                "Telegram: " + tp.Summary,
                string.Join("\n", tp.Lines),
                (Brush)FindResource(tp.Ok ? "Accent" : "Warn"))
            {
                Cure = tp.Ok ? string.Empty : "Проверить вкладку «TG Proxy» и запустить автоподбор мостов.",
                Tip = string.Join("\n", tp.Lines),
                Report = "Telegram: " + tp.Summary + "\n" + string.Join("\n", tp.Lines),
            });
        }

        if (summaryData.conflicts.Count > 0)
        {
            var conflicts = summaryData.conflicts;
            sections.Add(new SectionRow(
                "Правила спорят об одних и тех же именах",
                string.Join("\n", conflicts.Take(8).Select(c =>
                    $"{c.Loser.Value} → {Describe(c.Loser.Mode)} перекрыто "
                    + $"{c.Winner.Value} → {Describe(c.Winner.Mode)}, например {c.Example}")),
                (Brush)FindResource("Warn"))
            {
                Count = conflicts.Count.ToString(),
                Tip = "Побеждает правило, до которого очередь доходит раньше. "
                    + "Перекрытое не применяется вовсе, хотя в файле есть.",
            });
        }

        // Системный резолвер против честного: у каких из закрытых имён
        // адрес от системы не работает, а от DoH — работает. Лечится это
        // сменой резолвера, а не рецептом и не туннелем, и без этой строки
        // человек чинил бы маршрут там, где сломан ответ DNS.
        //
        // Умела это только консоль; окно не спрашивало вовсе (найдено 23.09
        // при удалении консоли). Только у закрытых и не больше двенадцати —
        // как и там: каждое имя стоит двух соединений, а у открытого
        // спрашивать незачем.
        var closed = byKind.SelectMany(g => g).Select(r => r.Host).Distinct().Take(12).ToList();

        if (closed.Count > 0 && _work is { IsCancellationRequested: false } work)
        {
            try
            {
                var bad = await BlockCheck.FindBadSystemAddressesAsync(closed, work.Token);

                if (bad.Count > 0)
                {
                    sections.Add(new SectionRow(
                        "Системный резолвер даёт нерабочий адрес",
                        Names(bad),
                        (Brush)FindResource("Warn"))
                    {
                        Count = bad.Count.ToString(),
                        Cure = "Сменить резолвер в разделе «DNS»",
                        Tip = "Адрес от честного резолвера (DoH) у этих имён работает, от системного — нет. "
                            + "Маршрут тут не поможет.",
                    });
                }
            }
            catch (OperationCanceledException)
            {
                // Прервали — итог показываем без этой строки.
            }
        }

        // Обстановка замера — первой строкой и прежде вердиктов.
        //
        // Мёртвый туннель обесценивает всё, что сказано про проксируемые
        // имена: измерена труба, а не сайты. Случай стоил дня разбора —
        // у пользователя разом «сломались» WhatsApp и Telegram, проверка
        // показала на них блокировки и предложила менять маршруты, а в журнале
        // движка лежало четыре тысячи строк «timeout: no recent network
        // activity» и ни один из пятнадцати серверов не отвечал.
        //
        // Консоль говорила это с самого начала, окно — не говорило вовсе.
        sections.Insert(0, _setup);

        // Что сказал сам движок. Самый прямой источник, какой есть, и в окне
        // его до сих пор не было вовсе — только в консоли. Разница видна
        // на живом случае: 16 сентября четыре имени числились «туннель
        // не доставил», а движок за весь прогон не записал ни одной ошибки
        // соединения. Значит исходящий он поднял и байты провёз, а закрыла
        // рукопожатие удалённая сторона — то есть чинить надо не трубу.
        // Выяснять это пришлось чтением журнала руками, три захода подряд.
        if (lost.Count > 0)
        {
            var complaints = summaryData.complaints;

            sections.Add(complaints.Count > 0
                ? new SectionRow(
                    "Что об этом сказал сам движок",
                    string.Join("\n", complaints.Select(c => $"{c.Host} через {c.Outbound}: {c.Error}"
                        + (RealityRefusal.In(c.Error) ? $"\n    — {RealityRefusal.Explanation}." : ""))),
                    (Brush)FindResource("Warn"))
                {
                    Tip = "Имя движок разобрал верно — значит рукопожатие дошло до него целым, "
                        + "и десинк его не портил. Выход назван тот, через который шло на самом деле.",
                }
                : new SectionRow(
                    "Движку жаловаться не на что",
                    string.Empty,
                    (Brush)FindResource("Muted"))
                {
                    Note = "Соединение закрыла удалённая сторона, а не туннель — сервер подписки менять незачем.",
                    Tip = "За этот прогон движок не записал ни одной ошибки соединения по этим именам: "
                        + "исходящий поднят, байты провезены.\n\nЖурнал: " + EngineLog.DefaultPath,
                });
        }

        // Какие из проверенных имён прибиты — и потому измерены не там,
        // где кажется.
        //
        // Раздел «Файл hosts» это не заменяет и не дублирует: там показаны
        // пины, поставленные нами, а здесь читается весь файл целиком, вместе
        // с чужими. Чужие и опаснее: пины от редактора Zapret GUI на Canva,
        // RuTracker и LinkedIn однажды выглядели как неисправный VPN, и разбор
        // стоил дня.
        //
        // Смысл раздела не в списке, а в связи со строками таблицы. Пин бьёт
        // любой резолв, включая наш fakeip, поэтому вердикт по такому имени
        // описывает прибитый адрес, а не сайт. Вчера семь имён получили
        // пометку «правило ведёт в VPN, а замер пошёл напрямую» именно
        // поэтому — и чтобы это понять, пришлось читать hosts руками.
        var pinned = summaryData.pinnedList;

        if (pinned.Count > 0)
        {
            sections.Add(new SectionRow(
                "Прибиты в hosts",
                string.Join("\n", pinned.Take(12).Select(p => $"{p.Key} → {p.Value}"))
                + (pinned.Count > 12 ? $"\nи ещё {pinned.Count - 12}" : string.Empty),
                (Brush)FindResource("Muted"))
            {
                Count = pinned.Count.ToString(),
                Tip = "Их строки в таблице описывают прибитый адрес, а не сайт. Пин бьёт "
                    + "любой резолв, включая наш: правило «через VPN» на такое имя молча "
                    + "не работает, а десинк его не трогает вовсе.\n\nЗдесь читается весь файл, "
                    + "вместе с чужими записями — свои показывает и снимает раздел «Файл hosts».",
            });
        }

        if (summaryData.whoReplaced is { } who)
        {
            sections.Add(new SectionRow(
                $"Файл hosts переписан: {who}",
                "Изменённый hosts он считает признаком заражения и вернул файл к своему "
                + "умолчанию — вместе со всеми пинами.",
                (Brush)FindResource("Danger")));
        }

        _sections = sections;
        View.Sections.ItemsSource = sections;

        // Показ идёт до замера, а ожидание — после: итог на экране появляется
        // сразу, а разделы про туннель догоняют его через несколько секунд.
        await AddTunnelReachAsync(sections);
        //
        // Но дождаться обязательно: отчёт пишется сразу за этим вызовом,
        // и брошенный замер не попал бы в файл — то есть в единственное,
        // что остаётся от проверки назавтра.
        await AddLiveTunnelAsync(sections);

        Say(_target is null
            ? $"Готово: проверено {Collected.Count}."
            : $"Готово: «{_target.Describe}», проверено {Collected.Count}.");

        // Почерки посчитаны — у открытого в панели имени их видно в «Подробностях».
        View.ShowPanel(_selected);
    }

    /// <summary>
    /// Проверяет через сам туннель то, что он якобы не доставил.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отвечает на вопрос, который раздел «в туннель нарочно» задать не может:
    /// довёз бы это имя выбранный сервер. Тот ходит через служебный вход
    /// боевого движка, то есть меряет действующую сборку целиком; этот
    /// поднимает свой sing-box с одним сервером, без TUN и без прав
    /// администратора, — и потому отделяет вину сервера от вины конфига.
    /// </para>
    /// <para>
    /// Сервер спрашивается у движка, а не берётся из настроек. Это не придирка:
    /// настройка — то, что просили при сборке конфига, а выбор живёт своей
    /// жизнью, его меняет и группа по задержке, и рука через Clash API.
    /// Проверить не тот сервер, которым идёт трафик, значит выдать успех
    /// чужого замера за оправдание.
    /// </para>
    /// <para>
    /// Тот же <see cref="TunnelReach"/>, что и в консоли, — не вторая копия.
    /// </para>
    /// </remarks>
    private async Task AddTunnelReachAsync(List<SectionRow> sections)
    {
        var lost = _reports
            .Where(r => r.Kind == BlockKind.TunnelFailed)
            .Select(r => r.Host)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        if (lost.Count == 0)
            return;

        var token = _work?.Token ?? CancellationToken.None;

        var prep = await Task.Run(() =>
        {
            var s = AppSettings.Load(AppSettings.DefaultPath);
            var b = SubscriptionBook.Load();
            var src = b.Pool.Select(e => new PoolSource(e.Name, e.Url)).ToList();

            if (src.Count == 0 && !string.IsNullOrWhiteSpace(s.SubscriptionUrl))
                src.Add(new PoolSource("Основная", s.SubscriptionUrl));

            if (!s.WarpEnabled && src.Count == 0 && b.PoolKeys.Count == 0)
                return (Settings: s, Book: b, Sources: src, SingBox: (string?)null);

            return (Settings: s, Book: b, Sources: src, SingBox: TunnelStatus.FindSingBox());
        }, token);

        if (prep.SingBox is not { } singBox)
            return;

        var settings = prep.Settings;
        var book = prep.Book;
        var sources = prep.Sources;

        try
        {
            Say($"Проверяю через сам туннель: {lost.Count}…");

            IReadOnlyList<ProxyServer> fromSubscription = [];

            if (!settings.WarpEnabled)
            {
                // Тот же состав и порядок пула, что при сборке конфига (TunnelConfig):
                // с отдельными ключами и с опорой на запас, чтобы теги « · подписка»
                // и « #2» совпадали с именами у работающего sing-box.
                var pool = await SubscriptionPool.BuildAsync(
                    sources, token, keys: book.PoolKeys, deferPanels: true);
                fromSubscription = pool.Servers;
            }

            var servers = Warp.TunnelExits(settings, fromSubscription);
            var live = await TunnelStatus.CurrentServerAsync(token);

            if (TunnelReach.PickTarget(servers, live, Warp.PreferredExit(settings)) is not { } target)
                return;

            var readings = await TunnelReach.CheckAsync(
                singBox,
                target.Server,
                lost,
                Path.Combine("runtime", "reach"),

                // Порт заведомо не тот, на котором работает боевой инбаунд:
                // столкнуться с собственным движком значило бы проверить
                // не то и объявить об этом уверенно.
                listenPort: 24081,
                token,
                fragment: settings.TlsFragment,
                realityMlkem: settings.UseRealityMlkemFor(
                    target.Server.Tag,
                    settings.RealityMlkemAuto ? ServerHealthCache.Load().RealityMlkemTags() : null));

            if (readings.Count == 0)
                return;

            var body = string.Join("\n", readings.Select(r => r.Reached
                ? $"{r.Host}: дошло, ответ {r.Status}, {r.Elapsed.TotalSeconds:0.0} с"
                : $"{r.Host}: не дошло — {r.Detail}"));

            var verdict = TunnelReach.Summarize(target, readings);

            sections.Add(new SectionRow(
                verdict.Title,
                body,
                (Brush)FindResource(verdict.IsFailure ? "Danger" : "Warn"))
            {
                Note = verdict.Note,
                Cure = verdict.Cure,
                Tip = "Здесь поднимался отдельный движок с этим одним сервером, без TUN "
                    + "и без прав администратора — боевой обход при этом не трогался.",
            });

            View.Sections.ItemsSource = null;
            View.Sections.ItemsSource = sections;
            _sections = sections;
        }
        catch (OperationCanceledException)
        {
            // Проверку прервали — догонять нечего.
        }
        catch (Exception)
        {
            // Подписка могла не ответить, сервер — не подняться. Это незнание,
            // и раздела просто не будет: пустая проверка лучше выдуманной.
        }
    }

    /// <summary>Файл hosts целиком; не прочитался — <c>null</c>, и почерк пина не ищется.</summary>
    private static IReadOnlyDictionary<string, List<System.Net.IPAddress>>? ReadHosts()
    {
        try
        {
            return HostsFile.Read();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Проверенные имена, прибитые в файле hosts.
    /// </summary>
    /// <remarks>
    /// Сравнение по зоне: прибивают обычно поддомен, а проверяем мы апекс,
    /// и дословное сравнение прошло бы мимо ровно тех случаев, ради которых
    /// раздел и заведён.
    /// </remarks>
    private static IReadOnlyList<KeyValuePair<string, string>> Pinned(
        IReadOnlyList<TargetReport> reports,
        IReadOnlyDictionary<string, List<System.Net.IPAddress>>? preloadedHosts = null)
    {
        try
        {
            var hosts = preloadedHosts ?? HostsFile.Read();

            if (hosts.Count == 0)
                return [];

            var found = new List<KeyValuePair<string, string>>();

            foreach (var report in reports)
            {
                foreach (var (name, addresses) in hosts)
                {
                    if (addresses.Count == 0)
                        continue;

                    bool covers = string.Equals(name, report.Host, StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("." + report.Host, StringComparison.OrdinalIgnoreCase)
                        || report.Host.EndsWith("." + name, StringComparison.OrdinalIgnoreCase);

                    if (covers)
                        found.Add(new(name, string.Join(", ", addresses.Take(2))));
                }
            }

            return found
                .GroupBy(f => f.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First())
                .OrderBy(f => f.Key, StringComparer.Ordinal)
                .ToList();
        }
        catch (Exception)
        {
            // Файл системный и может быть занят. Отсутствие раздела честнее
            // жалобы поверх готового отчёта.
            return [];
        }
    }

    /// <summary>
    /// Выясняет, через что шёл замер и куда он вышел.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Тем же <see cref="TunnelStatus"/>, что и консоль: сервер спрашивается
    /// у самого движка через Clash API, состояние — его же диагностикой,
    /// а страна выхода отдельно от того, шёл ли сам этот запрос через туннель.
    /// Последнее существенно: с поднятым туннелем ответ службы определения
    /// адреса может прийти и по домашнему каналу, и тогда «страна выхода»
    /// описывает провайдера, а не сервер подписки.
    /// </para>
    /// <para>
    /// Цвет несёт смысл. Мёртвый туннель — красный, потому что он отменяет
    /// доверие к целой половине отчёта; выход в России — жёлтый, потому что
    /// связь при этом исправна, а вот сервисы, закрывающиеся от страны,
    /// откажут так же, как без туннеля.
    /// </para>
    /// </remarks>
    private async Task ReadSetupAsync(AppSettings settings, bool enginesRunning, CancellationToken cancellationToken)
    {
        _tunnel = TunnelState.Unknown;

        if (!enginesRunning)
        {
            _setupRow = new SectionRow(
                "Движки остановлены",
                string.Empty,
                (Brush)FindResource("Muted"))
            {
                Note = "Ни десинк, ни туннель не вмешиваются — видно, что закрыто на самом деле.",
            };

            return;
        }

        Say("Выясняю, через что пойдёт замер…");

        try
        {
            var server = await TunnelStatus.CurrentServerAsync(cancellationToken);

            _tunnel = settings.NeedsProxy
                ? await TunnelStatus.StateAsync(server, cancellationToken)
                : TunnelState.Off;

            var exit = settings.NeedsProxy
                ? await TunnelStatus.ReadExitAsync(cancellationToken)
                : new ExitReading { Tunnelled = false };

            var pairs = new List<DetailLine>
            {
                new("Режим", settings.DescribeMode()),
                new("Пресет", settings.DescribePreset()),
                new("Сервер", server ?? "не определён"),
                new("Туннель", TunnelHealth.Describe(_tunnel)),
                new("DNS", DnsModes.FormatCompact(settings)),
            };

            if (exit.Address is { Length: > 0 })
            {
                pairs.Add(new("Выход", exit.Address
                    + (exit.Country is { Length: > 0 } c ? $" · {c}" : string.Empty)
                    + (exit.Tunnelled ? " · через туннель" : " · мимо туннеля")));
            }

            var key = _tunnel == TunnelState.Dead ? "Danger"
                : exit.TunnelExitsDomestically ? "Warn"
                : "Muted";

            _setupRow = new SectionRow("Обстановка замера", string.Empty, (Brush)FindResource(key))
            {
                Pairs = pairs,
                Note = _tunnel == TunnelState.Dead
                    ? "Туннель не пропускает ничего: вердикты по именам «через VPN» описывают его, а не сайты."
                    : exit.TunnelExitsDomestically
                        ? "Выход туннеля в России: сайты, закрытые от страны, откажут и через него."
                        : string.Empty,
            };

            // Одной строкой — в полосу под шапкой; подробно — в итоге.
            _setupLine = string.Join(" · ", new[]
            {
                "Движки подняты",
                settings.DescribeMode(),
                exit.Country is { Length: > 0 } country ? $"выход: {country}" : null,
                _tunnel == TunnelState.Dead ? "туннель не пропускает" : null,
            }.Where(s => s is not null));

            View.ShowSetup(true);
            View.SetupDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, key == "Muted" ? "Accent" : key);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _setupRow = new SectionRow(
                "Обстановка не выяснена",
                ex.GetBaseException().Message,
                (Brush)FindResource("Muted"));
        }
    }

    /// <summary>
    /// Догоняет итог замером недоставленных имён через действующий туннель.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Отвечает на вопрос, который прямая проба задать не может: имя
    /// уезжает движку именем через служебный вход на петле, и доменные
    /// правила срабатывают так же, как для настоящей программы. Открылось
    /// там, но не открылось в таблице — значит виноват не сервер, а то,
    /// как собран конфиг.
    /// </para>
    /// <para>
    /// Тот же <see cref="BlockCheck.ProbeThroughTunnelAsync"/>, что и в консоли.
    /// Раздел молча не появляется, когда служебного входа нет: он поднимается
    /// выключателем «проверять проход трафика», а перезапускать ради замера
    /// работающие движки нельзя — они несут весь трафик машины.
    /// </para>
    /// </remarks>
    private async Task AddLiveTunnelAsync(List<SectionRow> sections)
    {
        var lost = _reports
            .Where(r => r.Kind == BlockKind.TunnelFailed)
            .Select(r => r.Host)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(8)
            .ToList();

        if (lost.Count == 0)
            return;

        var token = _work?.Token ?? CancellationToken.None;

        try
        {
            int healthPort = await Task.Run(() => EnginePorts.CurrentHealthPort(), token);

            if (!await TunnelProbe.IsUpAsync(healthPort, token))
            {
                sections.Add(new SectionRow(
                    "Через туннель нарочно проверить нечем",
                    string.Empty,
                    (Brush)FindResource("Muted"))
                {
                    Cure = "Включить «Проверять проход трафика» в «Ещё» и перезапустить движки",
                    Tip = "Служебный вход не поднят, а без него не узнать, довозит ли туннель эти "
                        + "имена, когда их отправляют в него намеренно.",
                });

                View.Sections.ItemsSource = null;
                View.Sections.ItemsSource = sections;
                _sections = sections;

                return;
            }

            var lines = new List<string>();
            int opened = 0;

            foreach (var host in lost)
            {
                token.ThrowIfCancellationRequested();

                var report = await BlockCheck.ProbeThroughTunnelAsync(
                    host, null, healthPort, token);

                if (report.Opens)
                    opened++;

                lines.Add($"{host}: {report.Describe()}"
                    + (report.Why is { Length: > 0 } why ? $" — {why}" : string.Empty));
            }

            // Вывод зависит от исхода, а не печатается один на все случаи.
            // Прежде под таблицей стояло «открылось тут, но не открылось
            // выше», когда тут как раз не открылось ни одно имя, — то есть
            // раздел спорил сам с собой в двух строках подряд.
            var conclusion = opened == lost.Count
                ? "Открылись все: сервер их довозит, дело в сборке конфига — адрес, fakeip либо порядок правил."
                : opened > 0
                    ? "Часть открылась: по ним виноват не сервер, а сборка конфига. Остальные не дошли и так."
                    : "Не открылось ни одно: не довозит сервер либо отвергает сама удалённая сторона.";

            sections.Add(new SectionRow(
                "Те же имена, пущенные в туннель нарочно",
                string.Join("\n", lines),
                (Brush)FindResource("Warn"))
            {
                Note = conclusion,
                Tip = "Здесь имя уехало движку именем, через служебный вход на петле, — "
                    + "доменные правила срабатывают так же, как для настоящей программы.",
            });

            View.Sections.ItemsSource = null;
            View.Sections.ItemsSource = sections;
            _sections = sections;
        }
        catch (OperationCanceledException)
        {
            // Проверку прервали — догонять нечего.
        }
        catch (Exception ex)
        {
            sections.Add(new SectionRow(
                "Замер через туннель не состоялся",
                ex.GetBaseException().Message,
                (Brush)FindResource("Muted")));

            View.Sections.ItemsSource = null;
            View.Sections.ItemsSource = sections;
            _sections = sections;
        }
    }

    private static string Describe(RoutingMode mode) => mode switch
    {
        RoutingMode.Direct => "напрямую",
        RoutingMode.Desync => "десинк",
        _ => "VPN",
    };

    // ── Отбор, панель, меню строки ────────────────────────────────────────

    private bool Passes(object item)
    {
        if (item is not CheckRow row)
            return false;

        if (_filter is { } reach && row.Reach != reach)
            return false;

        return _query.Length == 0
            || row.Host.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || row.Title.Contains(_query, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Счёт по ступеням на плитках и подсказка в пустой таблице.</summary>
    private void Recount()
    {
        int all = Collected.Count;
        int open = 0, limited = 0, closed = 0;

        for (int i = 0; i < all; i++)
        {
            switch (Collected[i].Reach)
            {
                case Reach.Open: open++; break;
                case Reach.Limited: limited++; break;
                case Reach.Closed: closed++; break;
            }
        }

        CountAll.Text = all.ToString();
        CountAllUnit.Text = " " + Ru.Plural(all, "имя", "имени", "имён");
        CountOpen.Text = open.ToString();
        CountLimited.Text = limited.ToString();
        CountClosed.Text = closed.ToString();

        string Share(int part) => all == 0 ? string.Empty : $"{Math.Round(100.0 * part / all):0} %";

        ShareOpen.Text = Share(open);
        ShareLimited.Text = Share(limited);
        ShareClosed.Text = Share(closed);

        bool empty = _view is null || _view.IsEmpty;

        EmptyHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        EmptyHint.Text = all == 0
            ? _running
                ? "Первые ответы появятся через несколько секунд…"
                : "Пока пусто. Проверка идёт минуты: каждое имя ждёт ответа."
            : "Под этот отбор ничего не подходит."
              + (_query.Length > 0 ? " Enter — проверить «" + _query + "» отдельно." : string.Empty);

        SummaryHint.Text = all == 0
            ? "Здесь будет итог проверки, а щелчок по строке покажет всё о ней."
            : _running ? "Проверка идёт — итог появится, когда она закончится." : string.Empty;

        SummaryHint.Visibility = SummaryHint.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Выбранная плитка — обводкой Accent (для ограничений/недоступных — своим тоном).</summary>
    private void ShowTiles()
    {
        var current = _filter?.ToString() ?? string.Empty;

        void MarkTile(Button tile, string activeKey) =>
            tile.SetResourceReference(BorderBrushProperty, (tile.Tag as string) == current ? activeKey : "CardEdge");

        MarkTile(TileAll, "Accent");
        MarkTile(TileOpen, "Accent");
        MarkTile(TileLimited, "Warn");
        MarkTile(TileClosed, "Danger");
    }

    private void OnTile(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string tag })
            return;

        _filter = Enum.TryParse<Reach>(tag, out var reach) ? reach : null;

        ShowTiles();
        _view?.Refresh();
        Recount();
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        if (Search.Text.Length == 0 || !IsLoaded)
        {
            _searchDebounce.Stop();
            ApplySearchFilter();
            return;
        }

        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void ApplySearchFilter()
    {
        _query = Search.Text.Trim();
        _view?.Refresh();
        Recount();
    }

    /// <summary>
    /// Сайт, который просили проверить из поиска окна, пока раздела не было на экране.
    /// </summary>
    /// <remarks>
    /// Заявкой, а не вызовом — как <see cref="RoutesView.PendingReveal"/>: раздел
    /// создаётся заново при переходе, и проверку начинает, когда встанет.
    /// </remarks>
    internal static string? PendingHost { get; set; }

    /// <summary>
    /// Проверить один сайт — как вписать его в поиск раздела и нажать Enter.
    /// </summary>
    /// <remarks>
    /// Идёт полный прогон — имя только ставится в поиск: второй прогон рядом
    /// с первым мерил бы сам себя.
    /// </remarks>
    internal void CheckHost(string host)
    {
        Search.Text = host;
        _searchDebounce.Stop();
        ApplySearchFilter();

        if (!_running)
            _ = CheckOneAsync(host);
    }

    /// <summary>Enter: первое найденное — в панель; не нашлось — проверить имя отдельно.</summary>
    private void OnSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        if (_searchDebounce.IsEnabled)
        {
            _searchDebounce.Stop();
            ApplySearchFilter();
        }

        if (_view is { IsEmpty: false })
        {
            Rows.SelectedIndex = 0;
            return;
        }

        if (SiteFixer.HostOf(Search.Text) is { } host && !_running)
            _ = CheckOneAsync(host);
    }

    private void OnRowSelected(object sender, SelectionChangedEventArgs e)
    {
        _selected = Rows.SelectedItem as CheckRow;
        ShowPanel(_selected);

        if (_selected is not null)
            Rows.ScrollIntoView(_selected);
    }

    private void OnPanelClose(object sender, RoutedEventArgs e)
    {
        _selected = null;
        Rows.SelectedItem = null;
        ShowPanel(null);
    }

    private void OnWikiBasics(object sender, RoutedEventArgs e) => ShellOpen.Open(About.WikiBasics);

    private sealed record PanelDnsSnapshot(
        DateTime CapturedUtc,
        AppSettings Settings,
        IReadOnlyDictionary<string, List<System.Net.IPAddress>>? Hosts,
        System.Text.Json.Nodes.JsonNode? EngineConfig,
        bool EngineAnswersDns,
        IReadOnlyList<string> SystemResolvers);

    private static volatile PanelDnsSnapshot? _panelDnsSnapshot;
    private int _panelDnsGen;

    /// <summary>Панель: выбранное имя целиком, а без выбора — итог прогона.</summary>
    internal void ShowPanel(CheckRow? row)
    {
        int gen = ++_panelDnsGen;

        // Если свежий снимок уже в памяти (< 5 с) — считаем DNS мгновенно без I/O на потоке окна;
        // иначе сначала рисуем панель, а singbox.json / hosts / адаптеры читаем в фоне.
        var cached = _panelDnsSnapshot;
        bool fresh = cached is not null && (DateTime.UtcNow - cached.CapturedUtc) < TimeSpan.FromSeconds(5);
        var dnsInfo = row is not null && fresh ? AnalyzeDnsWithSnapshot(row.Host, cached!, _engine) : null;

        bool openingDetail = row is not null && DetailPane.Visibility != Visibility.Visible;
        SummaryPane.Visibility = row is null ? Visibility.Visible : Visibility.Collapsed;
        DetailPane.Visibility = row is null ? Visibility.Collapsed : Visibility.Visible;
        if (DetailPane.Children.OfType<StageChain>().FirstOrDefault() is { } chain)
            chain.DnsInfo = dnsInfo;
        DetailPane.DataContext = row;
        Details.ItemsSource = row is null ? null : DetailsOf(row, dnsInfo);
        DetailResources.Show(row?.Resources);

        if (openingDetail && IsLoaded)
            Motion.Reveal(DetailPane, dy: 0, ms: 150);

        PanelScroll.ScrollToTop();
        Recount();

        if (row is not null && !fresh)
            _ = RefreshPanelDnsAsync(row, gen);
    }

    private async Task RefreshPanelDnsAsync(CheckRow row, int gen)
    {
        DnsResolutionInfo? dnsInfo;
        try
        {
            var settings = _settings;
            var engine = _engine;
            dnsInfo = await Task.Run(() =>
            {
                var snap = CapturePanelDnsSnapshot(settings);
                _panelDnsSnapshot = snap;
                return AnalyzeDnsWithSnapshot(row.Host, snap, engine);
            });
        }
        catch (Exception)
        {
            return;
        }

        if (!IsLoaded || gen != _panelDnsGen || !ReferenceEquals(_selected, row))
            return;

        if (DetailPane.Children.OfType<StageChain>().FirstOrDefault() is { } chain)
            chain.DnsInfo = dnsInfo;
        Details.ItemsSource = DetailsOf(row, dnsInfo);
    }

    private static PanelDnsSnapshot CapturePanelDnsSnapshot(AppSettings? settings)
    {
        var effectiveSettings = settings ?? AppSettings.Load(AppSettings.DefaultPath);
        var hosts = ReadHosts();
        var engineConfig = RouteWhy.EngineConfig();
        bool engineAnswersDns = SupervisorState.Load(SupervisorState.DefaultPath)?.EngineAnswersDns() == true;
        var sysResolvers = SystemResolvers.Discover();
        return new PanelDnsSnapshot(DateTime.UtcNow, effectiveSettings, hosts, engineConfig, engineAnswersDns, sysResolvers);
    }

    private static DnsResolutionInfo? AnalyzeDnsWithSnapshot(string host, PanelDnsSnapshot snap, RuleEngine? engine)
    {
        if (string.IsNullOrWhiteSpace(host))
            return null;

        try
        {
            var decision = engine?.Evaluate(ConnectionEvent.Describe(host));
            return DnsPath.Analyze(host, snap.Settings, decision, snap.Hosts, snap.EngineConfig, snap.EngineAnswersDns, snap.SystemResolvers);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>«Подробности» — то, чему в таблице места нет.</summary>
    internal static List<DetailLine> DetailsOf(CheckRow row, DnsResolutionInfo? dnsInfo = null)
    {
        var report = row.Report;
        var lines = new List<DetailLine>();

        if (report.Tunnelled)
        {
            lines.Add(new("Адреса", dnsInfo?.RealUpstreamLabel is { Length: > 0 } realUpstream
                ? $"подставной адрес движка — реальный DNS: {realUpstream}"
                : "подставной адрес движка — имя разрешает туннель на своей стороне"));
        }
        else if (report.Addresses.Count > 0)
        {
            lines.Add(new("Адреса", string.Join("\n", report.Addresses.Select(a =>
                a == report.Answered ? $"{a} (ответил)"
                : report.Answered is null || report.Tcp.Silent.Contains(a) ? $"{a} (молчит)"
                : a))));
        }

        if (row.Network != "—")
            lines.Add(new("Сеть", row.Network));

        if (dnsInfo is not null)
            lines.Add(new("DNS-путь", dnsInfo.Detail));

        lines.Add(new("Подмена DNS", report.Spoof.Spoofed
            ? "подменён — " + report.Spoof.Advice
            : report.Spoof.Verdict == DnsVerdict.Unknown ? "не проверялся" : "не подменён"));

        lines.Add(new("ECH", report.EchName is not { } ech
            ? "нет или не спрашивали"
            : report.EchHelloAccepted ? $"{ech} — приветствие с ним принято" : ech));

        lines.Add(new("QUIC", report.Quic is not { } quic
            ? "не проверялся"
            : quic.Ok
                ? "отвечает"
                : report.QuicBlockedByName switch
                {
                    true => "режется по имени — поможет подделка QUIC или отключение QUIC в браузере",
                    false => "узел не отвечает по QUIC (или UDP 443 закрыт по адресу) — подделка по имени не поможет",
                    null => "молчит — браузер ждёт его и подвисает",
                }));

        if (report.CertIssue != CertTrustIssue.None && !report.Spoof.Spoofed)
        {
            lines.Add(new("Сертификат",
                report.CertIssueDetail ?? (report.CertIssue == CertTrustIssue.Expired
                    ? "срок действия сертификата истёк"
                    : "недоверенный издатель")));
        }

        if (report.Http.HttpRedirectTarget is { Length: > 0 } httpRedirect)
            lines.Add(new("Порт 80", $"перенаправляет на заглушку {httpRedirect}"));

        if (report.TlsFailedAddresses.Count > 0)
            lines.Add(new("Битые IP (TLS)", string.Join(", ", report.TlsFailedAddresses) + " — на них рвался TLS, открыл соседний IP"));

        if (report.WorksWithoutDesync)
            lines.Add(new("Без десинка", report.WithoutDesyncDetail ?? "отвечает мимо winws2 — мешает секция пресета"));

        if (report.FlakyTries is > 1)
            lines.Add(new("Стабильность", $"открылось {report.FlakyPassed} из {report.FlakyTries} попыток подряд"
                + (report.IsFlaky ? " (плавает «через раз»)" : string.Empty)));

        lines.Add(new("Маршрут", row.Route));

        if (row.Section.Length > 0)
            lines.Add(new("Секция", FormatSectionDetail(row.Section)));

        foreach (var finding in _findings.Where(f => f.Hosts.Contains(report.Host, StringComparer.OrdinalIgnoreCase)))
            lines.Add(new("Почерк", $"{finding.Signature.Title}. {finding.Signature.Remedy}"));

        lines.Add(new("Проверено", row.Checked.ToString("dd.MM.yyyy HH:mm")));

        return lines;
    }

    /// <summary>
    /// Убирает служебную приставку «секция » в строке таблицы подробностей,
    /// не обрезая «свой рецепт …» и прочие подписи без неё.
    /// </summary>
    internal static string FormatSectionDetail(string section)
    {
        if (section.StartsWith("секция: ", StringComparison.Ordinal))
            return "ни одна по имени не совпала";

        if (section.StartsWith("секция ", StringComparison.Ordinal))
            return section["секция ".Length..];

        return section;
    }

    private void OnRowMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: CheckRow row } button)
            return;

        Rows.SelectedItem = row;

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        MenuItem Entry(string glyph, string text, Action act, bool busy = false) =>
            ContextMenuItems.Entry(glyph, text, act, enabled: !busy);

        menu.Items.Add(Entry("", "Проверить ещё раз", () => _ = CheckOneAsync(row.Host), busy: _running));

        if (row.Actionable)
            menu.Items.Add(Entry("", "Подобрать маршрут", () => _ = FixAsync(row), busy: _running));

        menu.Items.Add(Entry("", "Открыть маршрут", () => Reveal(row.Host)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Entry("", "Скопировать имя", () => CopyText(row.Host)));

        if (!row.Report.Tunnelled && (row.Report.Answered ?? row.Report.Addresses.FirstOrDefault()) is { } address)
            menu.Items.Add(Entry("", "Скопировать адрес", () => CopyText(address)));

        menu.IsOpen = true;
    }

    private static void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception)
        {
            // Буфер обмена держит другая программа — бывает, и не наша беда.
        }
    }

    // ── Одно имя: перепроверка, подбор маршрута, пробы другим путём ───────

    private static int _runGen;
    private static bool _rechecking;
    private static bool _probingPath;
    private static bool _fixing;
    private static bool _scanningResources;

    private void SetPathButtons(bool enabled)
    {
        View.PathVpn.IsEnabled = enabled;
        View.PathDesync.IsEnabled = enabled;
        View.PathDirect.IsEnabled = enabled;
    }

    private void OnRecheck(object sender, RoutedEventArgs e)
    {
        if (_selected is { } row && !_running && !_rechecking)
            _ = CheckOneAsync(row.Host, flakyTries: 1);
    }

    private void OnCheckFlaky(object sender, RoutedEventArgs e)
    {
        if (_selected is { } row && !_running && !_rechecking)
            _ = CheckOneAsync(row.Host, flakyTries: 3);
    }

    /// <summary>
    /// Проверяет одно имя и ставит его строку на место прежней — или первой.
    /// </summary>
    /// <remarks>
    /// Той же пробой, что и прогон, и тем же путём по правилам. При <paramref name="flakyTries"/> &gt; 1
    /// делает несколько замеров подряд, чтобы поймать плавающую блокировку «через раз».
    /// </remarks>
    private async Task CheckOneAsync(string host, int flakyTries = 1)
    {
        if (_rechecking || _running)
            return;

        int runGen = _runGen;
        _rechecking = true;
        View.RecheckButton.IsEnabled = false;
        View.FlakyButton.IsEnabled = false;
        if (flakyTries > 1)
            View.FlakyButton.Content = "Проверяю стабильность…";
        Say(flakyTries > 1 ? $"Проверяю стабильность {host} ({flakyTries}×)…" : $"Проверяю {host}…");

        try
        {
            if (Collected.Count == 0)
                _measuredWithEngines = ShowSetup();

            var needEngine = _engine is null;
            var needOwners = ReferenceEquals(_owners, AddressOwners.None);
            var existingEngine = _engine;

            var prep = await Task.Run(() =>
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                var zapretRoot = ZapretPaths.Discover()?.Root;
                var engine = existingEngine;

                if (needEngine)
                {
                    try
                    {
                        engine = RuleSetLoader.LoadFor(settings);
                        RuleSetExpander.Expand(engine.RuleSet, zapretRoot);
                    }
                    catch (Exception)
                    {
                        // Без правил проверка всё равно мерит сеть.
                    }
                }

                var owners = needOwners ? AddressOwners.Load(zapretRoot) : null;
                return (settings, engine, owners);
            });

            if (needEngine)
            {
                _settings = prep.settings;
                _engine = prep.engine;
            }

            if (prep.owners is not null)
                _owners = prep.owners;

            bool tunnelUp = _measuredWithEngines && prep.settings.TunnelCarriesRoutes;
            var engineForProbe = _engine;
            var service = Collected.FirstOrDefault(r => r.Host == host)?.Report.Service ?? OwnLists.NameLabel;

            bool canProbeWithoutDesync = _measuredWithEngines && prep.settings.NeedsDesync
                && SupervisorState.Load(SupervisorState.DefaultPath)?.Services.FirstOrDefault(s => s.Name == "winws2") is { KeepsProbesOut: true };

            var (report, tunnelled, bypass) = await Task.Run(async () =>
            {
                bool viaTunnel = tunnelUp && engineForProbe is not null && Proxied(engineForProbe, host);
                var r = flakyTries > 1
                    ? await BlockCheck.CheckFlakyAsync(host, service, CancellationToken.None, viaTunnel, flakyTries, canProbeWithoutDesync).ConfigureAwait(false)
                    : await BlockCheck.CheckAsync(host, service, CancellationToken.None, viaTunnel, session: null, checkWithoutDesync: canProbeWithoutDesync).ConfigureAwait(false);
                var b = DesyncBypass.None;

                if (engineForProbe is not null)
                {
                    var bypassed = HostsFile.DescribeDesyncExclusions(engineForProbe.RuleSet, tunnelUp: tunnelUp);
                    var holes = HostsFile.ShieldHoleSet(HostsFile.CollectShieldHoles(engineForProbe.RuleSet, bypassed));
                    b = HostsFile.BypassFor(bypassed, host, holes);
                }

                return (r, viaTunnel, b);
            });

            if (_running || runGen != _runGen)
                return;

            var fresh = Row(report, tunnelled, bypass);
            int at = -1;

            for (int i = 0; i < Collected.Count; i++)
            {
                if (Collected[i].Host == host)
                {
                    at = i;
                    break;
                }
            }

            _reports.RemoveAll(r => r.Host == host);
            _reports.Add(report);

            if (at >= 0)
            {
                Collected[at] = Replace(Collected[at], fresh);
            }
            else
            {
                Collected.Insert(0, fresh);
                LoadIcon(fresh);
            }

            var shown = Collected.First(r => r.Host == host);
            _selected = shown;
            View.Rows.SelectedItem = shown;
            View.Rows.ScrollIntoView(shown);
            // Если активный отбор (напр. «Недоступны») скрыл строку, ListBox сбросит SelectedItem —
            // возвращаем _selected, чтобы кнопки панели оставались рабочими.
            _selected = shown;
            View.ShowPanel(shown);

            Say(report.IsFlaky
                ? $"{host}: открывается через раз ({report.FlakyPassed} из {report.FlakyTries}) — {report.Describe()}."
                : $"{host}: {report.Describe()}.");
        }
        catch (Exception ex)
        {
            Say($"{host}: проверка не удалась — " + ex.GetBaseException().Message);
        }
        finally
        {
            _rechecking = false;
            View.RecheckButton.IsEnabled = !_running;
            View.FlakyButton.IsEnabled = !_running;
            View.FlakyButton.Content = "Проверить стабильность (3×)";
        }
    }

    /// <summary>Новая строка вместо старой — со значком, пробами и выбором прежней.</summary>
    private static CheckRow Replace(CheckRow old, CheckRow fresh)
    {
        fresh.Icon = old.Icon;
        fresh.Resources = old.Resources;

        foreach (var line in old.Paths)
            fresh.Paths.Add(line);

        if (_selected == old)
            _selected = fresh;

        return fresh;
    }

    /// <summary>Значок сайта: из памяти сразу, с диска или сети — когда придёт.</summary>
    private static void LoadIcon(CheckRow row)
    {
        if (SiteIcons.FromMemory(row.Host) is { } cached)
        {
            row.Icon = cached;
            return;
        }

        if (SiteIcons.Known(row.Host))
            return;

        var dispatcher = Application.Current?.Dispatcher;
        CancellationToken token;
        try
        {
            token = _iconWork?.Token ?? CancellationToken.None;
        }
        catch (ObjectDisposedException)
        {
            token = CancellationToken.None;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await IconSlots.WaitAsync(token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            try
            {
                var icon = await SiteIcons.ForAsync(row.Host, token);

                if (icon is not null && !token.IsCancellationRequested
                    && dispatcher is { HasShutdownStarted: false, HasShutdownFinished: false })
                {
                    _ = dispatcher.BeginInvoke(() => row.Icon = icon);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (ObjectDisposedException)
            {
            }
            finally
            {
                IconSlots.Release();
            }
        });
    }

    /// <summary>Отдельный токен отмены для фоновой догрузки фавиконок — не освобождается вместе с <c>_work</c>.</summary>
    private static CancellationTokenSource? _iconWork;

    /// <summary>Значки качаются по четыре: прогон добавляет сотню строк за минуту.</summary>
    private static readonly SemaphoreSlim IconSlots = new(4);

    private void OnFix(object sender, RoutedEventArgs e)
    {
        if (_selected is { } row && !_running)
            _ = FixAsync(row);
    }

    /// <summary>
    /// Подбор маршрута — тот же, что «Сайт не открывается?» в «Ещё» (SiteFixer):
    /// пути по симптому, первый открывший записывается в правила.
    /// </summary>
    private async Task FixAsync(CheckRow row)
    {
        if (_fixing || _running)
            return;

        int runGen = _runGen;
        _fixing = true;
        View.FixButton.IsEnabled = false;

        row.FixLines.Clear();
        row.FixSummary = "Подбираю маршрут…";
        row.FixInk = (Brush)FindResource("Muted");

        bool done = false;
        var progress = new Progress<string>(text =>
        {
            if (!done)
                row.FixSummary = text;
        });
        var stepDone = new Progress<SiteFixStep>(step =>
        {
            if (done)
                return;

            row.FixLines.Add(View.FixStepLine(step));
            row.FixMoved();
        });

        try
        {
            var engineForFix = _engine;
            bool tunnelUp = _measuredWithEngines && (_settings?.TunnelCarriesRoutes == true);

            var (result, bypass) = await Task.Run(async () =>
            {
                var fixResult = await SiteFixer.FixAsync(row.Host, progress, CancellationToken.None, stepDone).ConfigureAwait(false);
                var b = DesyncBypass.None;

                if (engineForFix is not null)
                {
                    var bypassed = HostsFile.DescribeDesyncExclusions(engineForFix.RuleSet, tunnelUp: tunnelUp);
                    var holes = HostsFile.ShieldHoleSet(HostsFile.CollectShieldHoles(engineForFix.RuleSet, bypassed));
                    b = HostsFile.BypassFor(bypassed, row.Host, holes);
                }

                return (fixResult, b);
            });

            done = true;

            if (!_running && runGen == _runGen)
                View.ApplyFixOutcome(row, result, bypass);

            Journal.Write("починка сайта", $"{result.Host}: "
                + string.Join("; ", result.Steps.Select(s => $"{s.Path} — {(s.Works ? "да" : "нет")}, {s.Detail}"))
                + result.Outcome());

            if (result.Applied is not null && result.NeedsRestart)
                View.Offer(SiteFix.OfferMessage(result));
        }
        catch (Exception ex)
        {
            done = true;
            row.FixSummary = "Подбор не удался: " + ex.GetBaseException().Message;
            row.FixInk = (Brush)FindResource("Warn");
        }
        finally
        {
            _fixing = false;
            View.FixButton.IsEnabled = !_running;
        }
    }

    private DotLine FixStepLine(SiteFixStep step)
    {
        bool skipped = step.Detail.StartsWith("не пробовал", StringComparison.Ordinal)
            || step.Detail.StartsWith("не проверял", StringComparison.Ordinal);
        var label = step.Path.Contains(" + ", StringComparison.Ordinal)
            ? step.Path
            : step.Recipe ?? step.Path;

        return new DotLine(
            label,
            step.Detail,
            (Brush)FindResource(step.Works ? "Accent" : skipped ? "Warn" : "Danger"));
    }

    /// <summary>
    /// Применяет итог <see cref="SiteFixer.FixAsync"/> к строке таблицы и панели подробностей:
    /// обновляет вердикт, стадии и адреса по свежей пробе «как есть», чтобы верхняя плашка
    /// не противоречила итогу подбора под кнопкой (18.12).
    /// </summary>
    internal CheckRow ApplyFixOutcome(CheckRow row, SiteFixResult result, DesyncBypass bypass)
    {
        var summaryInk = (Brush)FindResource(
            result.Applied is not null || result.Pinned is not null ? "Accent"
            : result.Dns is { Length: > 0 } ? "Warn"
            : "Muted");

        bool showReveal = result.Applied is not null || result.Dns is { Length: > 0 };

        void CopyFixTo(CheckRow target)
        {
            if (result.Steps.Count > 0)
            {
                target.FixLines.Clear();
                foreach (var step in result.Steps)
                    target.FixLines.Add(FixStepLine(step));
                target.FixMoved();
            }

            target.FixSummary = result.Summary;
            target.FixInk = summaryInk;

            if (result.Resources is { } res)
                target.Resources = res;

            if (showReveal)
                target.ShowReveal();
        }

        var latestReport = result.Steps.LastOrDefault(s => s.Report is not null)?.Report;
        if (latestReport is null)
        {
            CopyFixTo(row);
            if (result.Resources is { } res && ReferenceEquals(_selected, row))
                DetailResources.Show(res);
            return row;
        }

        var updatedReport = latestReport with { Service = row.Report.Service };
        var fresh = Row(updatedReport, updatedReport.Tunnelled, bypass);
        fresh.Icon = row.Icon;
        fresh.Resources = result.Resources ?? row.Resources;

        foreach (var line in row.Paths)
            fresh.Paths.Add(line);

        CopyFixTo(fresh);

        bool wasSelected = ReferenceEquals(_selected, row);
        int at = Collected.IndexOf(row);
        if (at >= 0)
            Collected[at] = fresh;

        _reports.RemoveAll(r => r.Host == row.Host);
        _reports.Add(updatedReport);

        if (wasSelected)
        {
            _selected = fresh;
            Rows.SelectedItem = fresh;
            Rows.ScrollIntoView(fresh);
            // Если включён отбор «Недоступны», а свежая проба открыла сайт,
            // ListBox снимет SelectedItem — возвращаем _selected, чтобы панель
            // осталась на обновлённом сайте и догрузила DNS-путь.
            _selected = fresh;
            ShowPanel(fresh);
        }

        return fresh;
    }

    private void OnReveal(object sender, RoutedEventArgs e)
    {
        if (_selected is { } row)
            Reveal(SiteFixer.RuleValue(row.Host));
    }

    /// <summary>Проверяет сторонние домены (скрипты, стили, картинки, фреймы) на странице выбранного сайта.</summary>
    private async void OnScanResources(object sender, RoutedEventArgs e)
    {
        if (_scanningResources || _selected is not { } row)
            return;

        var token = ViewLifeToken();
        _scanningResources = true;
        View.ResourcesButton.IsEnabled = false;
        View.ResourcesButton.Content = "Проверяю ресурсы…";
        View.DetailResources.Start($"Загружаю страницу {row.Host}…");

        var progress = new Progress<string>(text =>
        {
            if (_shown is { IsLoaded: true } view && _selected == row && !token.IsCancellationRequested)
                view.DetailResources.Now(text);
        });

        try
        {
            var report = await Task.Run(() => SiteFixer.ScanResourcesAsync(row.Host, progress, token), token);
            if (token.IsCancellationRequested)
                return;

            row.Resources = report;

            if (_shown is { IsLoaded: true } view && _selected == row)
                view.DetailResources.Show(report);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            var err = new PageResourcesReport(row.Host, row.Host, [], 0, 0, ex.GetBaseException().Message);
            row.Resources = err;

            if (_shown is { IsLoaded: true } view && _selected == row)
                view.DetailResources.Show(err);
        }
        finally
        {
            _scanningResources = false;
            if (_shown is { IsLoaded: true } view)
            {
                view.ResourcesButton.IsEnabled = true;
                view.ResourcesButton.Content = "Проверить ресурсы страницы";
            }
        }
    }

    /// <summary>
    /// Тот же замер другим путём: через VPN, десинком мимо туннеля или вовсе без обхода.
    /// </summary>
    /// <remarks>
    /// Владелец 27.10: «Через VPN, Десинк, Напрямую». Отвечает на вопрос, который
    /// прогон задать не может: прогон идёт тем путём, каким имя ведут правила,
    /// и про имя «через VPN» не скажет, открылось бы оно без VPN.
    /// </remarks>
    private async void OnPath(object sender, RoutedEventArgs e)
    {
        if (_probingPath || sender is not Button { Tag: string path } || _selected is not { } row)
            return;

        var token = ViewLifeToken();
        _probingPath = true;
        SetPathButtons(false);

        var name = path switch
        {
            "vpn" => "Через VPN",
            "desync" => "Десинк",
            _ => "Напрямую",
        };

        var pending = new DotLine(name, "проверяю…", (Brush)FindResource("Faint"));
        row.Paths.Insert(0, pending);

        void Settle(DotLine line)
        {
            int at = row.Paths.IndexOf(pending);

            if (at >= 0)
                row.Paths[at] = line;
        }

        try
        {
            var (engines, winws, settings, hasInterface) = await Task.Run(() =>
            {
                var state = SupervisorState.Load(SupervisorState.DefaultPath);
                bool alive = state is not null && state.IsSupervisorAlive();
                var w = alive ? state!.Services.FirstOrDefault(s => s.Name == "winws2") : null;
                var s = AppSettings.Load(AppSettings.DefaultPath);
                bool iface = PhysicalNetwork.Interface() is not null;
                return (alive, w, s, iface);
            }, token);

            TargetReport report;
            string? note = null;

            if (path == "vpn")
            {
                int healthPort = EnginePorts.CurrentHealthPort();

                if (!await TunnelProbe.IsUpAsync(healthPort, token))
                {
                    if (!IsLoaded || token.IsCancellationRequested)
                    {
                        row.Paths.Remove(pending);
                        return;
                    }

                    Settle(new DotLine(name,
                        "не проверить: служебный вход туннеля не поднят — движки остановлены или туннеля нет в этом режиме",
                        (Brush)FindResource("Faint")));
                    return;
                }

                report = await BlockCheck.ProbeThroughTunnelAsync(row.Host, null, healthPort, token);
            }
            else
            {
                bool desync = path == "desync";

                // Оговорки — до замера: по ним видно, что именно мерилось.
                note = !hasInterface
                    ? "адаптер с маршрутом по умолчанию не найден — проба шла обычным путём"
                    : settings.KillSwitchActive && engines
                        ? "аварийный выключатель закрывает всё мимо туннеля — эта проба не пройдёт"
                        : desync && winws is null
                            ? "десинк не запущен — это замер без обхода"
                            : desync && row.Route == "напрямую"
                                ? "имя в щите — десинк его пропускает"
                                : !desync && winws is { KeepsProbesOut: false }
                                    ? "десинк этой сборки перехватывает и порты пробы — перезапустите движки"
                                    : null;

                report = await BlockCheck.ProbeAroundTunnelAsync(row.Host, null, desync, token);
            }

            if (!IsLoaded || token.IsCancellationRequested)
            {
                row.Paths.Remove(pending);
                return;
            }

            var (word, ink) = report.Reach switch
            {
                Reach.Open => ("открывается", "Accent"),
                Reach.Limited => ("с ограничениями", "Warn"),
                Reach.Closed => ("не открывается", "Danger"),
                _ => ("не проверить", "Faint"),
            };

            var value = word
                + (report.Tls.Ok ? $" · {Ms(report.Tls.Elapsed)}" : string.Empty)
                + (report.Reach == Reach.Open ? string.Empty : $" — {report.Describe()}")
                + (path != "vpn" && report.Answered is { } address ? $", {address}" : string.Empty)
                + (note is null ? string.Empty : $". {char.ToUpperInvariant(note[0])}{note[1..]}");

            Settle(new DotLine(name, value, (Brush)FindResource(ink)));

            Journal.Write("проверка блокировок", $"{row.Host}, {name.ToLowerInvariant()}: {value}");
        }
        catch (OperationCanceledException)
        {
            row.Paths.Remove(pending);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Settle(new DotLine(name, "не удалась: " + ex.GetBaseException().Message, (Brush)FindResource("Warn")));
            else
                row.Paths.Remove(pending);
        }
        finally
        {
            _probingPath = false;
            if (_shown is { IsLoaded: true } view)
                view.SetPathButtons(true);
        }
    }

    // ── Раскладка ─────────────────────────────────────────────────────────

    /// <summary>
    /// Колонки и панель — по ширине страницы.
    /// </summary>
    /// <remarks>
    /// У владельца страница ~1230 (окно 1536 при 125 %): таблица и панель рядом.
    /// Уже — сначала уходит «Сеть», потом «Ответ» и «Почему», а у самого узкого
    /// окна (880) панель встаёт под таблицу.
    /// </remarks>
    private (bool Stacked, bool HeaderWrapped, bool CompactTiles, bool HideNet, bool HideWhy, bool HideLatency, bool MediumPanel)? _pageSizeBucket;

    private void OnPageSize(object sender, SizeChangedEventArgs e)
    {
        double width = e.NewSize.Width;
        if (width <= 0)
            return;

        bool stacked = width < 900;
        bool headerWrapped = width < 1120;
        bool compactTiles = width < 720;
        bool mediumPanel = width < 1180;
        double tableWidth = stacked ? width : width - (mediumPanel ? 300 : 360) - 16;
        bool hideNet = tableWidth < 760;
        bool hideWhy = tableWidth < 660;
        bool hideLatency = tableWidth < 530;
        var bucket = (stacked, headerWrapped, compactTiles, hideNet, hideWhy, hideLatency, mediumPanel);

        if (_pageSizeBucket == bucket)
        {
            if (e.HeightChanged)
                FitPanel(Main.ActualHeight);
            return;
        }

        _pageSizeBucket = bucket;

        // Шапка на узком окне (< 960): переносим панель управления на вторую строку,
        // чтобы WrapPanel получил полную ширину и не давил заголовок.
        HeaderControlsCol.Width = headerWrapped ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(HeaderControls, headerWrapped ? 1 : 0);
        Grid.SetColumn(HeaderControls, headerWrapped ? 0 : 1);
        Grid.SetColumnSpan(HeaderControls, headerWrapped ? 2 : 1);
        HeaderControls.HorizontalAlignment = headerWrapped ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        HeaderControls.Margin = headerWrapped ? new Thickness(0, 10, 0, 0) : new Thickness(0);
        RunButton.Width = compactTiles ? double.NaN : 210;
        RunButton.MinWidth = compactTiles ? 156 : 0;

        Resources["NetColumn"] = new GridLength(hideNet ? 0 : 100);
        Resources["LatencyColumn"] = new GridLength(hideLatency ? 0 : 68);
        Resources["WhyColumn"] = new GridLength(hideWhy ? 0 : 132);

        // Плитки всегда в один ряд: в два они съедали высоту, и на окне 1080×720
        // таблице оставалось две строки. На узком — без значков и с плотнее полями.
        Resources["TileIconShown"] = width < 960 ? Visibility.Collapsed : Visibility.Visible;
        Resources["TilePadding"] = compactTiles ? new Thickness(10, 8, 10, 8) : new Thickness(16, 12, 16, 12);

        PanelColumn.Width = stacked ? new GridLength(0) : new GridLength(mediumPanel ? 300 : 360);
        GapColumn.Width = stacked ? new GridLength(0) : new GridLength(16);
        GapRow.Height = stacked ? new GridLength(12) : new GridLength(0);

        // Под таблицей панель берёт столько, сколько в ней есть, но не больше
        // половины: прежде строки делили высоту пополам, и итог из одной строки
        // («Проверка идёт…») оставлял таблице две с половиной строки (снимок
        // владельца 10.11, окно 1330 при 125 %).
        PanelRow.Height = stacked ? GridLength.Auto : new GridLength(0);
        _stacked = stacked;
        FitPanel(Main.ActualHeight);

        Grid.SetColumn(PanelCard, stacked ? 0 : 2);
        Grid.SetRow(PanelCard, stacked ? 2 : 0);
    }

    /// <summary>Панель стоит под таблицей, а не рядом.</summary>
    private bool _stacked;

    private void OnMainSize(object sender, SizeChangedEventArgs e) => FitPanel(e.NewSize.Height);

    /// <summary>Предел высоты панели под таблицей — половина места; рядом с таблицей предела нет.</summary>
    private void FitPanel(double height) =>
        PanelCard.MaxHeight = _stacked && height > 0 ? Math.Max(120, height / 2) : double.PositiveInfinity;
}
