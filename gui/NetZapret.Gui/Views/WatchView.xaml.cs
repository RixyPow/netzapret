using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Net;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>Одно замеченное соединение — строка таблицы.</summary>
public sealed record WatchRow(
    string Time,
    string Mode,
    Brush Colour,
    Brush Dot,
    string CertaintyHint,
    string Process,
    string Endpoint,
    string AddressLine,
    Visibility AddressShown,
    string RuleName,
    string Rule,
    WatchEntry Entry);

/// <summary>Строка легенды кольца.</summary>
public sealed record WatchLegendLine(WatchRoute Route, Brush Brush, string Word, int Count, string Share);

/// <summary>Строка «Шумят больше всех» или «Сайты».</summary>
public sealed record WatchTopLine(string Name, int Count, double Bar, double Track, string Hint, bool IsSite);

/// <summary>
/// Показывает соединения по мере появления и правило, применённое к каждому.
/// </summary>
/// <remarks>
/// <para>
/// Отвечает на вопрос, на который не отвечает ничто другое: «почему это пошло
/// не туда». Маршруты показывают, как правила <i>записаны</i>, проверка
/// блокировок — что закрыто снаружи, а здесь видно, какое правило досталось
/// настоящему соединению настоящей программы.
/// </para>
/// <para>
/// Не перенаправляет ничего и ни на что не влияет: события только читаются.
/// </para>
/// <para>
/// Источник — события ядра (ETW), сеанс — <see cref="ConnectionWatch"/>, общий
/// с <c>nz watch</c>; каждое соединение пишется в <c>runtime\watch.log</c>,
/// и журнал со сводкой по программам едет в отчёт.
/// </para>
/// <para>
/// Вид — по макету владельца 10.10: поиск, отборы «Программа», «Куда»,
/// «Правило», счётчики, кружок «точно / по правилам», меню у строки
/// («Проверить», «Почему так», «Добавить маршрут»), справа кольцо долей
/// и «кто шумит».
/// </para>
/// </remarks>
public partial class WatchView : UserControl
{
    /// <summary>
    /// Сколько строк рисовать.
    /// </summary>
    /// <remarks>
    /// Список не виртуализирован, и тысячи строк окно не потянет: браузер
    /// с десятком вкладок даёт сотни соединений в минуту.
    /// </remarks>
    private const int Limit = 400;

    /// <summary>
    /// Как часто переносить накопленное в таблицу.
    /// </summary>
    /// <remarks>
    /// Пачками, а не по событию: вставка каждого поодиночке заставляет WPF
    /// пересчитывать разметку столько же раз — окно начинает заикаться ровно
    /// тогда, когда на него смотрят.
    /// </remarks>
    private static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Правая колонка и кольцо — раз в столько перерисовок таблицы.</summary>
    private const int SideEvery = 4;

    /// <summary>
    /// Сколько строк помнить для отбора.
    /// </summary>
    /// <remarks>
    /// Больше, чем рисуется: браузер вытесняет из четырёхсот последних строк
    /// всё остальное за минуту, и отбор по редкой программе иначе находил
    /// бы пустоту.
    /// </remarks>
    private const int StoreLimit = 5000;

    /// <summary>Сколько строк в меню программ и правил, в «кто шумит».</summary>
    private const int MenuItems = 15;
    private const int TopItems = 5;

    /// <summary>
    /// «Сайтов» в правой колонке широкого окна — с запасом: рисуется столько,
    /// сколько влезло по высоте (FitStack), на высоком окне больше пяти.
    /// </summary>
    private const int SiteItemsWide = 15;

    /// <summary>Правая колонка уходит под таблицу, когда раздел уже этого.</summary>
    private const double NarrowBelow = 1100;

    private static readonly WatchRoute[] Routes =
        [WatchRoute.Proxy, WatchRoute.Desync, WatchRoute.Direct, WatchRoute.Local, WatchRoute.Engine];

    /// <summary>
    /// Цвет движка: своего в палитре нет, а серый уже у «напрямую»
    /// и «локально». Голубовато-серый, как на макете.
    /// </summary>
    private static readonly Brush EngineDarkBrush = Frozen(Color.FromRgb(0x7D, 0x8F, 0xB0));
    private static readonly Brush EngineLightBrush = Frozen(Color.FromRgb(0x3B, 0x59, 0x98));

    private static Brush CurrentEngineBrush => Themes.IsDark ? EngineDarkBrush : EngineLightBrush;

    // Сеанс и накопленное — статические, как у «Замера скорости»: раздел
    // создаётся заново при каждом заходе, и прежде уход с вкладки (Unloaded)
    // останавливал наблюдение. Владелец 10.10: «не останавливай наблюдение
    // при переключении вкладок». Останавливают кнопка и выход из программы.

    /// <summary>Замок над запомненным: его пишет фоновое чтение, читает раздел.</summary>
    private static readonly object Gate = new();

    /// <summary>Запомненные строки, старые первыми.</summary>
    private static readonly List<WatchRow> _store = [];

    /// <summary>Пришедшее с последней перерисовки — пока раздел открыт.</summary>
    private static readonly List<WatchRow> _pending = [];

    // Счёт с последнего «Очистить» — для кольца, счётчиков и «кто шумит».
    private static readonly Dictionary<string, int> _perProcess = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>То же, только наружу — для «кто шумит» при «Куда: наружу».</summary>
    private static readonly Dictionary<string, int> _perProcessOutside = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, int> _perSite = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, int> _perRule = new(StringComparer.Ordinal);
    private static readonly Dictionary<WatchRoute, int> _perRoute = [];
    private static readonly HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> _addresses = new(StringComparer.OrdinalIgnoreCase);

    // Отбор показа; в журнал соединение уходит всякое.
    private static string? _process;
    private static WatchRoute? _route;

    /// <summary>
    /// Без отбора по виду — только «наружу»: туннель, десинк, напрямую.
    /// </summary>
    /// <remarks>
    /// По умолчанию: на снимках владельца 10.10 локальное и движок — 70 %
    /// строк (мультикаст, DNS к 172.19.0.2, sing-box к серверу), а разбирают
    /// почти всегда то, что уходит наружу. «Всё» — в меню «Куда».
    /// </remarks>
    private static bool _outsideOnly = true;
    private static string? _rule;
    private static string _search = string.Empty;

    private static CancellationTokenSource? _work;
    private static ConnectionWatch? _watch;
    private static volatile WatchDnsContext _dnsContext = WatchDnsContext.Empty;
    private static Dictionary<WatchRoute, Brush> _brushes = [];
    private static DateTimeOffset _startedAt;

    /// <summary>Счёт сеанса на миг «Очистить»: таблица считает с нуля, журнал — нет.</summary>
    private static long _totalBase;
    private static long _matchedBase;

    /// <summary>Открытый раздел; <c>null</c> — наблюдение идёт без него.</summary>
    private static WatchView? _open;

    /// <summary>Последнее, что сказать без сеанса: почему не началось или прервалось.</summary>
    private static string? _note;

    private static bool _exitHooked;

    private readonly ObservableCollection<WatchRow> _rows = [];
    private readonly DispatcherTimer _flush = new() { Interval = FlushInterval };
    private readonly DispatcherTimer _searchDebounce = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Button, Action> _answerTimers = new();
    private volatile bool _seen;
    private volatile bool _needsRefill;
    private int _ticks;
    private int _detailsGen;

    /// <summary>Проверка имени из меню строки — одна за раз.</summary>
    private CancellationTokenSource? _probe;

    public WatchView()
    {
        InitializeComponent();

        Rows.ItemsSource = _rows;
        _flush.Tick += (_, _) => Flush();
        _searchDebounce.Tick += (_, _) =>
        {
            _searchDebounce.Stop();

            // Раздел уже ушёл с экрана: запоминаем отбор без перерисовки — его
            // применит Refill при следующем Loaded (_search общий для всех экземпляров).
            if (!IsLoaded)
            {
                CommitPendingSearch();
                return;
            }

            ApplySearch();
        };

        Loaded += (_, _) =>
        {
            lock (Gate)
                _open = this;

            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;

            // Обновляем палитру при каждом заходе, чтобы смена темы не оставляла старые кисти.
            RecolorForCurrentTheme();

            Search.Text = _search;
            ShowFilters();
            Refill();
            ShowSide();
            ShowCounters();

            ShowPower(_watch is not null);
            Say(_watch is null ? _note : AutoNote());
            SyncFlushTimer();
        };

        // Перерисовка по таймеру — только пока вкладка на экране и идёт наблюдение.
        OnScreen.Watch(this, seen =>
        {
            _seen = seen;

            if (seen)
            {
                if (_needsRefill)
                {
                    _needsRefill = false;
                    lock (Gate)
                        _pending.Clear();
                    Refill();
                    ShowSide();
                    ShowCounters();
                }
                else
                {
                    Flush();
                }
            }

            SyncFlushTimer();
        });

        // Уход с вкладки сеанс не трогает: раздел только перестаёт рисовать.
        Unloaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            _flush.Stop();

            // Ушли с вкладки быстрее 100 мс после ввода — последний текст поиска
            // не теряется: следующий заход покажет его в поле и применит в Refill.
            if (_searchDebounce.IsEnabled)
            {
                _searchDebounce.Stop();
                CommitPendingSearch();
            }

            _detailsGen++;
            CancelProbe();

            lock (Gate)
            {
                if (_open == this)
                    _open = null;

                _pending.Clear();
            }
        };
    }

    private void CancelProbe() =>
        CancelSafely(Interlocked.Exchange(ref _probe, null));

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void SyncFlushTimer()
    {
        if (_seen && _watch is not null)
            _flush.Start();
        else
            _flush.Stop();
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        RecolorForCurrentTheme();
        _lastLegend = null;
        _emptyRingFor = null;
        _emptyRingBrush = null;
        Refill();
        ShowSide();
    }

    private void RecolorForCurrentTheme()
    {
        var palette = Palette();
        _brushes = palette;

        lock (Gate)
        {
            for (int i = 0; i < _store.Count; i++)
            {
                var row = _store[i];
                var colour = palette.GetValueOrDefault(row.Entry.Mode, palette[WatchRoute.Direct]);
                _store[i] = row with
                {
                    Colour = colour,
                    Dot = row.Entry.Certain ? colour : Brushes.Transparent,
                };
            }

            for (int i = 0; i < _pending.Count; i++)
            {
                var row = _pending[i];
                var colour = palette.GetValueOrDefault(row.Entry.Mode, palette[WatchRoute.Direct]);
                _pending[i] = row with
                {
                    Colour = colour,
                    Dot = row.Entry.Certain ? colour : Brushes.Transparent,
                };
            }
        }
    }

    private Dictionary<WatchRoute, Brush> Palette() => new()
    {
        [WatchRoute.Proxy] = (Brush)FindResource("Accent"),
        [WatchRoute.Desync] = (Brush)FindResource("Warn"),
        [WatchRoute.Direct] = (Brush)FindResource("Muted"),
        [WatchRoute.Local] = Brush("Faint", Brushes.DimGray),
        [WatchRoute.Engine] = CurrentEngineBrush,
    };

    /// <summary>Та же палитра без раздела — для наблюдения, начатого при запуске окна.</summary>
    private static Dictionary<WatchRoute, Brush> ThemePalette()
    {
        Brush Of(string key, Brush fallback) => Application.Current?.TryFindResource(key) as Brush ?? fallback;

        return new()
        {
            [WatchRoute.Proxy] = Of("Accent", Brushes.SteelBlue),
            [WatchRoute.Desync] = Of("Warn", Brushes.Goldenrod),
            [WatchRoute.Direct] = Of("Muted", Brushes.Gray),
            [WatchRoute.Local] = Of("Faint", Brushes.DimGray),
            [WatchRoute.Engine] = CurrentEngineBrush,
        };
    }

    /// <summary>Кисть темы; у темы без неё — запасная, а не падение раздела.</summary>
    private Brush Brush(string key, Brush fallback) => TryFindResource(key) as Brush ?? fallback;

    private static Brush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private void Say(string? text)
    {
        Status.Text = text ?? string.Empty;
        Status.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Подпись и значок кнопки по тому, идёт ли наблюдение.</summary>
    private void ShowPower(bool running)
    {
        PowerButton.Content = running ? "Остановить" : "Начать";
        ButtonGlyph.SetLead(PowerButton, running ? Glyph.Stop : Glyph.Play);
        ShowEmpty();
    }

    private void ShowEmpty()
    {
        if (_rows.Count > 0)
        {
            EmptyState.Visibility = Visibility.Collapsed;
            return;
        }

        bool hasStored;
        lock (Gate)
            hasStored = _store.Count > 0;

        EmptyState.Visibility = Visibility.Visible;
        if (hasStored)
        {
            EmptyTitle.Text = "Ничего не подошло под отбор";
            EmptyHint.Text = "Сбросьте поиск или фильтры «Программа», «Куда», «Правило».";
        }
        else if (_watch is not null)
        {
            EmptyTitle.Text = "Жду соединений…";
            EmptyHint.Text = "Откройте сайт или программу — здесь сразу появятся их соединения и сработавшие правила.";
        }
        else
        {
            EmptyTitle.Text = "Наблюдение остановлено";
            EmptyHint.Text = "Нажмите «Начать», чтобы видеть живые соединения и правила.";
        }
    }

    private async void OnPower(object sender, RoutedEventArgs e)
    {
        // Нажатое человеком — его: остановка по выходу программы такой сеанс не тронет.
        _auto = null;

        if (_watch is not null)
        {
            StopSession();
            ShowPower(false);
            ShowCounters();
            return;
        }

        if (_starting)
            return;

        // Кисти — здесь, в потоке окна: строки собираются в фоне.
        _brushes = Palette();

        // Правила со всеми списками читаются в фоне: прямо из кнопки это стоило
        // потоку окна те же 0,54–0,64 с, что при запуске окна (StartSessionAsync).
        PowerButton.IsEnabled = false;
        bool started = false;

        try
        {
            started = await StartSessionAsync();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Say("Наблюдение не запустилось: " + ex.GetBaseException().Message);
            return;
        }
        finally
        {
            if (IsLoaded)
                PowerButton.IsEnabled = true;
        }

        if (!IsLoaded)
            return;

        SyncFlushTimer();

        if (!started || _watch is not { } watch)
        {
            Say(_note);
            return;
        }

        ShowPower(true);
        // Строкой под кнопками это отъедало у таблицы высоту — в подсказку.
        Say(null);
        ClockText.ToolTip = $"Правил {watch.RuleCount}, режим «{watch.Mode}». Журнал — {ConnectionWatch.DefaultJournal}.";
    }

    /// <summary>Наблюдение начинается в фоне.</summary>
    private static bool _starting;

    /// <summary>
    /// Программа, чей запуск начал сеанс (<see cref="AutoFillWatch"/>); <c>null</c> —
    /// сеанс начал человек кнопкой или его нет.
    /// </summary>
    /// <remarks>
    /// Владелец 19.10 спросил, почему наблюдение идёт и после пересборки, —
    /// его начинало окно ради автопополнения REPO.exe, и в разделе об этом
    /// не было ни слова. Теперь начатое программой так и подписано и с её
    /// выходом останавливается; начатое человеком — нет.
    /// </remarks>
    private static string? _auto;
    private static bool _autoCancelRequested;

    private static string? AutoNote() => _auto is { } program
        ? $"Начато само: запущена {program}, у её маршрута включено автопополнение. Остановится через полминуты после её выхода."
        : null;

    /// <summary>Начинает наблюдение ради запущенной программы — если его ещё нет.</summary>
    /// <remarks>Идущий сеанс человека остаётся его: остановка по выходу программы его не тронет.</remarks>
    internal static async Task StartForProgramAsync(string program)
    {
        if (_watch is not null || _starting)
            return;

        _auto = program;
        _autoCancelRequested = false;

        if (!await StartSessionAsync())
        {
            _auto = null;
            _autoCancelRequested = false;
            Journal.Write("маршрут программы", $"запущена {program}, а наблюдение для автопополнения не началось: {_note}");
            return;
        }

        // Программа могла закрыться, пока поднималась сессия ETW:
        // сразу гасим начатый ради неё сеанс, не оставляя сироту.
        if (_autoCancelRequested)
        {
            _autoCancelRequested = false;
            _auto = null;
            StopSession();
            Journal.Write("маршрут программы", $"{program} закрылась во время запуска наблюдения — сеанс сразу остановлен");
            return;
        }

        Journal.Write("маршрут программы", $"запущена {program} — наблюдение начато для автопополнения");

        if (_open is { } open)
            _ = open.Dispatcher.BeginInvoke(() => open.Say(AutoNote()));
    }

    /// <summary>Останавливает наблюдение, начатое ради программы, — она закрылась.</summary>
    internal static void StopForProgram()
    {
        if (_auto is not { } program)
            return;

        if (_watch is null)
        {
            if (_starting)
                _autoCancelRequested = true;
            else
                _auto = null;
            return;
        }

        _auto = null;
        _autoCancelRequested = false;
        StopSession();
        Journal.Write("маршрут программы", $"{program} закрыта — наблюдение для автопополнения остановлено");

        if (_open is { } open)
        {
            open.Dispatcher.BeginInvoke(() =>
            {
                open.ShowPower(false);
                open.ShowCounters();
                open.Say($"Остановлено само: {program} закрыта. Начать вручную — кнопкой «Начать».");
            });
        }
    }

    /// <summary>
    /// Начинает наблюдение, если оно ещё не идёт, — и без открытого раздела;
    /// правила и сессия ETW — в фоне.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Нужно автопополнению маршрутов программ (13.10): оно видит соединения
    /// только через наблюдение, и ждать, пока человек нажмёт «Начать»,
    /// значило бы молча не пополнять.
    /// </para>
    /// <para>
    /// В фоне — потому что ConnectionWatch.Start читает правила со всеми
    /// списками, и в потоке окна это стоило 0,54–0,64 с замирания «Главной»
    /// на каждом запуске (журнал сторожа владельца 13.10, секунда в секунду
    /// с «наблюдение начато»).
    /// </para>
    /// </remarks>
    /// <returns><c>false</c> — не началось; причина в <see cref="_note"/>.</returns>
    internal static async Task<bool> StartSessionAsync()
    {
        if (_watch is not null || _starting)
            return true;

        _starting = true;

        try
        {
            // Прежний сеанс гасится в фоне (StopSession) — имя сессии ETW одно
            // на машину, и новый ждёт, пока старый уйдёт.
            var stopping = _stopping;
            var watch = await Task.Run(async () =>
            {
                await stopping;
                return Create();
            });
            Begin(watch);
            return true;
        }
        catch (Exception ex)
        {
            Failed(ex);
            return false;
        }
        finally
        {
            _starting = false;
        }
    }

    /// <summary>
    /// Тот же сеанс, что у nz watch (ConnectionWatch): те же правила, что у сборки
    /// конфига, и тот же журнал наблюдения.
    /// </summary>
    private static ConnectionWatch Create()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        _dnsContext = WatchDnsContext.Build(settings);
        return ConnectionWatch.Start(
            settings,
            ConnectionWatch.DefaultJournal,
            new ProgramRouteLearner(AppSettings.DefaultPath,
                games: () => AutoFillWatch.LearnedGames(AppSettings.Load(AppSettings.DefaultPath))));
    }

    private static void Failed(Exception ex)
    {
        StopSession();

        _note = "Не удалось начать: " + ex.GetBaseException().Message
            + ". Сессия ETW требует прав администратора — окно их запрашивает при запуске.";
    }

    /// <summary>Сеанс создан — дальше всё в потоке окна.</summary>
    private static void Begin(ConnectionWatch watch)
    {
        if (_brushes.Count == 0)
            _brushes = ThemePalette();

        _watch = watch;
        _watch.Learned += ProgramRouteNotice.Learned;
        _startedAt = DateTimeOffset.Now;
        _totalBase = 0;
        _matchedBase = 0;
        _note = null;

        // Сессия ETW переживает процесс: выход из программы обязан её
        // остановить, раз раздел этого больше не делает.
        if (!_exitHooked && Application.Current is { } app)
        {
            app.Exit += (_, _) => StopSession(wait: true);
            _exitHooked = true;
        }

        _work = new CancellationTokenSource();

        // Task.Run, а не прямой вызов: Begin идёт в потоке окна, и await внутри
        // чтения возвращался бы туда же — на каждое соединение решение правил,
        // строка журнала наблюдения (запись на диск) и пополнение списков
        // программ шли в потоке окна (нашлось 05.11 по разбору подвисаний).
        // Всё, что чтение трогает, — под замком Gate или через диспетчер.
        var token = _work.Token;
        _ = Task.Run(() => ReadAsync(watch, token));

        WatchView? open;
        lock (Gate)
            open = _open;

        if (open is not null)
        {
            open.Dispatcher.BeginInvoke(() =>
            {
                if (!open.IsLoaded)
                    return;

                open.ShowPower(true);
                open.SyncFlushTimer();
            });
        }
    }

    /// <summary>
    /// Читает соединения и запоминает готовые строки — и без открытого раздела.
    /// </summary>
    /// <remarks>
    /// В фоне, а не при показе: решение правил разворачивает списки доменов,
    /// и в потоке разметки это подвешивало бы окно на каждой строке.
    /// </remarks>
    private static async Task ReadAsync(ConnectionWatch watch, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var entry in watch.ReadAsync(cancellationToken))
            {
                var row = Row(entry);

                lock (Gate)
                {
                    _store.Add(row);
                    Count(entry);

                    // Срезается пачкой, а не по строке: сдвиг пятитысячного
                    // списка на каждое соединение — лишняя работа.
                    if (_store.Count > StoreLimit + StoreLimit / 10)
                        _store.RemoveRange(0, _store.Count - StoreLimit);

                    // Не копим _pending, пока окно свёрнуто в трей (_seen == false):
                    // при суточной работе список рос бы бесконечно; при возврате окна
                    // перечитаем последние строки из _store.
                    if (_open is { } openView)
                    {
                        if (openView._seen)
                        {
                            _pending.Add(row);
                            if (_pending.Count > StoreLimit)
                                _pending.RemoveRange(0, _pending.Count - StoreLimit);
                        }
                        else
                        {
                            openView._needsRefill = true;
                        }
                    }
                }
            }

            // Поток кончился без нашей остановки — сессию погасили снаружи:
            // имя сессии одно на машину, и nz watch --force её забирает.
            if (!cancellationToken.IsCancellationRequested)
                Interrupted("сессию забрал nz watch --force или остановила система");
        }
        catch (OperationCanceledException)
        {
            // Обычная остановка.
        }
        catch (Exception ex)
        {
            Interrupted(ex.GetBaseException().Message);
        }
    }

    private static WatchRow Row(WatchEntry entry) => BuildRow(entry, _dnsContext);

    internal static WatchRow BuildRow(WatchEntry entry, WatchDnsContext? dnsContext = null)
    {
        var colour = _brushes.TryGetValue(entry.Mode, out var brush) ? brush : Brushes.Gray;
        bool named = entry.Host is not null;
        var ctx = dnsContext ?? WatchDnsContext.Empty;

        var ruleName = entry.RuleName;
        var ruleShown = entry.RuleShown;

        if (ctx.TryDescribeEngineDns(entry.Process, entry.Ip, PortOf(entry.Address), out var upstream))
        {
            ruleName = upstream;
            ruleShown = entry.Dropped ? "система отбросила · " + upstream : upstream;
        }
        else if (entry.Mode is not (WatchRoute.Local or WatchRoute.Engine)
            && ctx.TryDescribeRuleDns(entry.Host, out var dnsCompact, out var dnsFull))
        {
            ruleName = $"{entry.RuleName} · DNS: {dnsCompact}";
            ruleShown = $"{entry.RuleShown} · DNS: {dnsFull}";
        }

        return new WatchRow(
            entry.Time.ToLocalTime().ToString("HH:mm:ss.fff"),
            entry.ModeWord,
            colour,
            entry.Certain ? colour : Brushes.Transparent,
            entry.Bypass
                ? "Известно точно: правила ведут в VPN, но имя получило настоящий адрес, а не подставной, "
                  + "и туннель его не забирает. DNS этого имени спросили мимо движка — сторонний DNS-клиент, "
                  + "DoH браузера или резолвер вне туннеля; проверка — в «Диагностике»"
                : entry.Certain
                ? "Известно точно: подставной адрес движка, сам движок или домашняя сеть"
                : "Так сказали бы правила — движок не спрашивали",
            entry.Process,
            entry.Endpoint,
            named ? entry.Address : string.Empty,
            named ? Visibility.Visible : Visibility.Collapsed,
            ruleName,
            ruleShown,
            entry);
    }

    private static int PortOf(string address)
    {
        int colon = address.LastIndexOf(':');
        return colon >= 0 && int.TryParse(address.AsSpan(colon + 1), out int port) ? port : 0;
    }

    private const int MaxTrackedKeys = 20_000;
    private const int MaxTrackedSmall = 4096;

    /// <summary>Учёт одной строки — под замком <see cref="Gate"/>.</summary>
    private static void Count(WatchEntry entry)
    {
        CountCapped(_perProcess, entry.Process, MaxTrackedSmall);
        _perRoute[entry.Mode] = _perRoute.GetValueOrDefault(entry.Mode) + 1;
        CountCapped(_perRule, entry.RuleName, MaxTrackedSmall);

        if (entry.Mode is not (WatchRoute.Local or WatchRoute.Engine))
        {
            CountCapped(_perProcessOutside, entry.Process, MaxTrackedSmall);

            if (_addresses.Count < MaxTrackedKeys)
                _addresses.Add(entry.Ip);

            if (entry.Host is { } host)
            {
                if (_names.Count < MaxTrackedKeys)
                    _names.Add(host);

                var site = WatchEntry.SiteOf(host);
                CountCapped(_perSite, site, MaxTrackedKeys);
            }
        }
    }

    private static void CountCapped(Dictionary<string, int> counts, string key, int limit)
    {
        if (counts.TryGetValue(key, out int count))
            counts[key] = count + 1;
        else if (counts.Count < limit)
            counts[key] = 1;
    }

    private static void Interrupted(string why) =>
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            StopSession();
            _note = "Наблюдение прервалось: " + why + ".";

            if (_open is { } view)
            {
                view.SyncFlushTimer();
                view.ShowPower(false);
                view.Say(_note);
                view.ShowCounters();
            }
        });

    /// <summary>Переносит накопленное в таблицу одной пачкой.</summary>
    private void Flush()
    {
        List<WatchRow> batch;

        lock (Gate)
        {
            if (_pending.Count == 0)
            {
                batch = [];
            }
            else
            {
                batch = [.. _pending];
                _pending.Clear();
            }
        }

        // Без новых событий и с выключенным наблюдением обновлять нечего:
        // раньше ShowSide каждую секунду перестраивал кольцо и три ItemsControl впустую.
        if (batch.Count == 0)
        {
            if (_watch is not null && ++_ticks % SideEvery == 0)
                ShowCounters();

            return;
        }

        // Собираем только проходящие отбор записи в порядке «новые сверху».
        var added = new List<WatchRow>(Math.Min(batch.Count, Limit));
        for (int i = batch.Count - 1; i >= 0 && added.Count < Limit; i--)
        {
            if (Shows(batch[i]))
                added.Add(batch[i]);
        }

        if (added.Count >= Limit)
        {
            // При шквале событий полная замена одним обходом вместо сотни Insert(0)+RemoveAt.
            _rows.Clear();
            foreach (var row in added)
                _rows.Add(row);
        }
        else if (added.Count > 0)
        {
            // Вставляем с конца added (от более старых к новейшим), чтобы порядок остался «новые сверху».
            for (int i = added.Count - 1; i >= 0; i--)
                _rows.Insert(0, added[i]);

            while (_rows.Count > Limit)
                _rows.RemoveAt(_rows.Count - 1);
        }

        ShowEmpty();
        ShowCounters();

        if (++_ticks % SideEvery == 0)
            ShowSide();
    }

    /// <summary>Проходит ли строка нынешний отбор.</summary>
    private static bool Shows(WatchRow row)
    {
        var e = row.Entry;

        if (_process is not null && !string.Equals(e.Process, _process, StringComparison.OrdinalIgnoreCase))
            return false;

        if (_route is { } route ? e.Mode != route : _outsideOnly && e.Mode is (WatchRoute.Local or WatchRoute.Engine))
            return false;

        if (_rule is not null && e.RuleName != _rule)
            return false;

        return _search.Length == 0
            || e.Process.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || e.Endpoint.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || e.Address.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || e.RuleShown.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.RuleName.Contains(_search, StringComparison.OrdinalIgnoreCase)
            || row.Rule.Contains(_search, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Таблица заново из запомненного — после смены отбора.</summary>
    private void Refill()
    {
        var shown = new List<WatchRow>(Limit);

        lock (Gate)
        {
            for (int i = _store.Count - 1; i >= 0 && shown.Count < Limit; i--)
            {
                var row = _store[i];
                if (Shows(row))
                    shown.Add(row);
            }

            _pending.Clear();
        }

        _rows.Clear();

        foreach (var row in shown)
            _rows.Add(row);

        ShowEmpty();
    }

    private void ShowFilters()
    {
        Mark(ProcessButton, _process is null ? "Программа: все" : $"Программа: {_process}", _process is not null);
        Mark(RouteButton, _route is { } r ? $"Куда: {WatchEntry.Word(r)}" : _outsideOnly ? "Куда: наружу" : "Куда: всё", _route is not null || !_outsideOnly);
        Mark(RuleButton, _rule is null ? "Правило: все" : $"Правило: {_rule}", _rule is not null);
    }

    private void Mark(Button button, string text, bool on)
    {
        button.Content = text;

        if (on)
            button.SetResourceReference(Control.ForegroundProperty, "Accent");
        else
            button.ClearValue(ForegroundProperty);
    }

    private void Filter(Action change)
    {
        change();
        ShowFilters();
        Refill();
        ShowSide();
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded || Search.Text.Length == 0)
        {
            _searchDebounce.Stop();
            ApplySearch();
            return;
        }

        _searchDebounce.Stop();
        _searchDebounce.Start();
    }

    private void ApplySearch()
    {
        var text = Search.Text.Trim();

        if (text == _search)
            return;

        _search = text;
        Refill();
    }

    /// <summary>Запомнить введённый, но ещё не применённый отбор без перерисовки таблицы.</summary>
    private void CommitPendingSearch() => _search = Search.Text.Trim();

    private void ShowCounters()
    {
        if (_watch is { } watch)
        {
            TotalText.Text = (watch.Total - _totalBase).ToString("N0");
            MatchedText.Text = (watch.Matched - _matchedBase).ToString("N0");

            var running = DateTimeOffset.Now - _startedAt;
            ClockText.Text = $"{(int)running.TotalHours:00}:{running.Minutes:00}:{running.Seconds:00}";
            ClockCaption.Text = watch.Dropped > 0 ? $"идёт · потеряно {watch.Dropped}" : "идёт";
        }
        else
        {
            ClockText.Text = "—";
            ClockCaption.Text = "выключено";
        }

        lock (Gate)
        {
            NamesText.Text = _names.Count.ToString("N0");
            AddressesText.Text = _addresses.Count.ToString("N0");
        }
    }

    /// <summary>Кольцо, легенда и «кто шумит».</summary>
    private void ShowSide()
    {
        // Размер приходит раньше Loaded, и кистей тогда ещё нет.
        if (_brushes.Count == 0)
            _brushes = Palette();

        var shown = SideRoutes(_outsideOnly, _route);
        bool outside = shown.Count < Routes.Length;

        Dictionary<WatchRoute, int> routes;
        List<KeyValuePair<string, int>> programs, sites;

        lock (Gate)
        {
            routes = new(_perRoute);
            programs = [.. (outside ? _perProcessOutside : _perProcess).OrderByDescending(p => p.Value).Take(TopItems)];
            sites = [.. _perSite.OrderByDescending(p => p.Value).Take(_narrow ? TopItems : SiteItemsWide)];
        }

        int total = shown.Sum(r => routes.GetValueOrDefault(r));

        var muted = Brush("Muted", Brushes.DimGray);
        if (!ReferenceEquals(_emptyRingFor, muted) || _emptyRingBrush is null)
        {
            _emptyRingFor = muted;
            _emptyRingBrush = muted is SolidColorBrush scb
                ? Frozen(Color.FromArgb(72, scb.Color.R, scb.Color.G, scb.Color.B))
                : Brush("Raised", Brushes.DimGray);
        }

        Ring.Show([.. shown.Select(r => ((double)routes.GetValueOrDefault(r), _brushes[r]))], _emptyRingBrush);
        RingTotal.Text = total.ToString("N0");

        var legend = shown
            .Select(r => new WatchLegendLine(
                r,
                _brushes[r],
                WatchEntry.Word(r),
                routes.GetValueOrDefault(r),
                total == 0 ? "—" : $"{100.0 * routes.GetValueOrDefault(r) / total:0}%"))
            .ToList();

        var topPrograms = Top(programs, isSite: false);
        var topSites = Top(sites, isSite: true);

        // Не пересоздаём шаблоны боковых списков каждую секунду, если их состав и числа не изменились.
        if (_lastLegend is null || !_lastLegend.SequenceEqual(legend))
        {
            _lastLegend = legend;
            RingLegend.ItemsSource = legend;
        }

        if (_lastTopPrograms is null || !_lastTopPrograms.SequenceEqual(topPrograms))
        {
            _lastTopPrograms = topPrograms;
            TopPrograms.ItemsSource = topPrograms;
            EmptyPrograms.Visibility = topPrograms.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (_lastTopSites is null || !_lastTopSites.SequenceEqual(topSites))
        {
            _lastTopSites = topSites;
            TopSites.ItemsSource = topSites;
            EmptySites.Visibility = topSites.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private List<WatchLegendLine>? _lastLegend;
    private List<WatchTopLine>? _lastTopPrograms;
    private List<WatchTopLine>? _lastTopSites;
    private Brush? _emptyRingFor;
    private Brush? _emptyRingBrush;
    private bool? _lastBodyNarrow;
    private bool? _lastBodyTight;

    /// <summary>Какие виды считают кольцо, легенда и «кто шумит».</summary>
    /// <remarks>
    /// При «Куда: наружу» — только туннель, десинк и напрямую, как в таблице
    /// (владелец 10.10: «сделай чтоб куда: наружу скрывал из кружка и из
    /// правой части локальные соединения»): иначе мультикаст, DNS к движку
    /// и sing-box к серверу занимали две трети кольца, а sing-box.exe
    /// и svchost.exe — верх «кто шумит». Выбран вид «локально» или «движок» —
    /// смотрят именно его, и кольцо показывает всё. «Сайты» и прежде
    /// считали только то, что наружу.
    /// </remarks>
    internal static IReadOnlyList<WatchRoute> SideRoutes(bool outsideOnly, WatchRoute? route) =>
        outsideOnly && route is not (WatchRoute.Local or WatchRoute.Engine)
            ? [.. Routes.Where(r => r is not (WatchRoute.Local or WatchRoute.Engine))]
            : Routes;

    /// <summary>Длина дорожки «кто шумит»: на узком окне вдвое короче — место имени.</summary>
    private double _track = 70;

    private List<WatchTopLine> Top(List<KeyValuePair<string, int>> items, bool isSite)
    {
        int max = items.Count == 0 ? 1 : Math.Max(1, items.Max(i => i.Value));

        return [.. items.Select(i => new WatchTopLine(
            i.Key,
            i.Value,
            _track * i.Value / max,
            _track,
            $"Показать только {i.Key}",
            isSite))];
    }

    private void OnTopClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WatchTopLine line })
            return;

        if (line.IsSite)
            Search.Text = line.Name;
        else
            Filter(() => _process = line.Name);
    }

    private void OnLegendClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WatchLegendLine line })
            Filter(() => _route = _route == line.Route ? null : line.Route);
    }

    /// <summary>На узком окне правая колонка встаёт строкой под таблицу.</summary>
    /// <remarks>
    /// У владельца ~830 точек содержимого: колонка в 300 оставила бы таблице
    /// пятьсот, и назначения обрезались бы на третьей букве.
    /// </remarks>
    private void OnBodySize(object sender, SizeChangedEventArgs e)
    {
        double width = Body.ActualWidth;
        if (width <= 0)
            return;

        bool narrow = width < NarrowBelow;
        bool tight = width < 760;

        if (_lastBodyNarrow == narrow && _lastBodyTight == tight)
            return;

        _lastBodyNarrow = narrow;
        _lastBodyTight = tight;

        // На узком окне (< 760) прячем значки пяти счётчиков и сужаем «Программу»,
        // чтобы подписи счётчиков и таблица не обрезались до трёх букв.
        Resources["StatGlyphShown"] = tight ? Visibility.Collapsed : Visibility.Visible;
        Resources["ProcessColumn"] = new GridLength(tight ? 104 : 150);

        // Узкое окно — сводка под таблицей, но скрыта, пока не попросят
        // кнопкой «Сводка»: открытая отнимала у таблицы всё, кроме трёх
        // строк (сборка 9), а прокрутка страницы, которой это лечилось
        // в сборке 10, заставляла мотать везде (владелец 10.10).
        bool changed = _narrow != narrow;
        _narrow = narrow;
        SummaryButton.Visibility = narrow ? Visibility.Visible : Visibility.Collapsed;
        ShowSummary();

        SideColumn.Width = new GridLength(narrow ? 0 : 330);
        SideRow.Height = narrow ? GridLength.Auto : new GridLength(0);

        Grid.SetColumn(SideHost, narrow ? 0 : 1);
        Grid.SetRow(SideHost, narrow ? 1 : 0);
        SideHost.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(16, 0, 0, 0);

        int wantedTrack = tight ? 48 : narrow ? 36 : 70;
        if (changed || _track != wantedTrack)
        {
            _track = wantedTrack;
            ShowSide();
        }

        // Кольцо под таблицей меньше: строка сводки должна быть низкой.
        RingBox.Width = RingBox.Height = narrow ? 88 : 116;
        RingCaption.Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;

        if (tight)
        {
            // Очень узкое окно (< 760): кольцо на всю ширину сверху, программы и сайты 2 колонками ниже.
            SideC0.Width = new GridLength(1, GridUnitType.Star);
            SideC1.Width = new GridLength(1, GridUnitType.Star);
            SideC2.Width = new GridLength(0);
            SideR2.Height = GridLength.Auto;

            Place(RingCard, 0, 0, new Thickness(0, 0, 0, 8));
            Grid.SetColumnSpan(RingCard, 2);
            Place(ProgramsCard, 1, 0, new Thickness(0, 0, 4, 0));
            Grid.SetColumnSpan(ProgramsCard, 1);
            Place(SitesCard, 1, 1, new Thickness(4, 0, 0, 0));
            Grid.SetColumnSpan(SitesCard, 1);
        }
        else if (narrow)
        {
            // Средне-узкое окно (760..NarrowBelow): 3 карточки в ряд под таблицей.
            SideC0.Width = new GridLength(1.6, GridUnitType.Star);
            SideC1.Width = new GridLength(1, GridUnitType.Star);
            SideC2.Width = new GridLength(1, GridUnitType.Star);
            SideR2.Height = GridLength.Auto;

            Place(RingCard, 0, 0, new Thickness(0, 0, 8, 0));
            Grid.SetColumnSpan(RingCard, 1);
            Place(ProgramsCard, 0, 1, new Thickness(4, 0, 4, 0));
            Grid.SetColumnSpan(ProgramsCard, 1);
            Place(SitesCard, 0, 2, new Thickness(8, 0, 0, 0));
            Grid.SetColumnSpan(SitesCard, 1);
        }
        else
        {
            // Широкое окно: одна правая колонка.
            SideC0.Width = new GridLength(1, GridUnitType.Star);
            SideC1.Width = new GridLength(0);
            SideC2.Width = new GridLength(0);
            SideR2.Height = new GridLength(1, GridUnitType.Star);

            Place(RingCard, 0, 0, new Thickness(0, 0, 0, 12));
            Grid.SetColumnSpan(RingCard, 1);
            Place(ProgramsCard, 1, 0, new Thickness(0, 0, 0, 12));
            Grid.SetColumnSpan(ProgramsCard, 1);
            Place(SitesCard, 2, 0, new Thickness(0));
            Grid.SetColumnSpan(SitesCard, 1);
        }
    }

    /// <summary>Открыта ли сводка на узком окне — помнится между заходами.</summary>
    private static bool _summaryOpen;

    private bool _narrow;

    private void ShowSummary()
    {
        SideHost.Visibility = !_narrow || _summaryOpen ? Visibility.Visible : Visibility.Collapsed;
        Mark(SummaryButton, _summaryOpen ? "Скрыть сводку" : "Сводка", _summaryOpen);
    }

    private void OnSummary(object sender, RoutedEventArgs e)
    {
        _summaryOpen = !_summaryOpen;
        ShowSummary();
    }

    private static void Place(FrameworkElement card, int row, int column, Thickness margin)
    {
        Grid.SetRow(card, row);
        Grid.SetColumn(card, column);
        card.Margin = margin;
    }

    /// <summary>
    /// Меню выбора программы — как «Добавить программу» в «Маршрутах».
    /// </summary>
    /// <remarks>
    /// Не только из замеченных (владелец 10.10: «почему ты выбираешь только
    /// из существующих»): программу выбирают, чтобы увидеть, куда она пойдёт,
    /// часто до того, как её запустили. Отбор по ней ждёт её первых соединений.
    /// </remarks>
    private void OnProcessMenu(object sender, RoutedEventArgs e)
    {
        var menu = Menu(ProcessButton);

        if (_process is not null)
            menu.Items.Add(MenuEntry("", "Все программы", () => Filter(() => _process = null)));

        menu.Items.Add(MenuEntry("", "Из запущенных…", PickRunning));
        menu.Items.Add(MenuEntry("", "Выбрать файл…", PickFile));

        List<KeyValuePair<string, int>> seen;

        lock (Gate)
            seen = [.. _perProcess.Where(p => p.Value > 0).OrderByDescending(p => p.Value).Take(MenuItems)];

        if (seen.Count > 0)
        {
            menu.Items.Add(new Separator());

            foreach (var (name, count) in seen)
                menu.Items.Add(MenuEntry(string.Empty, $"{name} — {count}", () => Filter(() => _process = name)));
        }

        menu.IsOpen = true;
    }

    private void OnRouteMenu(object sender, RoutedEventArgs e)
    {
        var menu = Menu(RouteButton);

        Dictionary<WatchRoute, int> counts;

        lock (Gate)
            counts = new(_perRoute);

        int outside = counts.GetValueOrDefault(WatchRoute.Proxy) + counts.GetValueOrDefault(WatchRoute.Desync)
            + counts.GetValueOrDefault(WatchRoute.Direct);

        menu.Items.Add(MenuEntry(string.Empty, $"Наружу: туннель, десинк, напрямую — {outside}",
            () => Filter(() => (_route, _outsideOnly) = (null, true))));
        menu.Items.Add(MenuEntry(string.Empty, $"Всё, и локальное с движком — {counts.Values.Sum()}",
            () => Filter(() => (_route, _outsideOnly) = (null, false))));
        menu.Items.Add(new Separator());

        foreach (var route in Routes)
            menu.Items.Add(MenuEntry(string.Empty, $"{WatchEntry.Word(route)} — {counts.GetValueOrDefault(route)}", () => Filter(() => _route = route)));

        menu.IsOpen = true;
    }

    private void OnRuleMenu(object sender, RoutedEventArgs e)
    {
        var menu = Menu(RuleButton);

        menu.Items.Add(MenuEntry(string.Empty, "Все", () => Filter(() => _rule = null)));

        List<KeyValuePair<string, int>> seen;

        lock (Gate)
            seen = [.. _perRule.OrderByDescending(p => p.Value).Take(MenuItems)];

        if (seen.Count > 0)
            menu.Items.Add(new Separator());

        foreach (var (name, count) in seen)
            menu.Items.Add(MenuEntry(string.Empty, $"{name} — {count}", () => Filter(() => _rule = name)));

        menu.IsOpen = true;
    }

    private static ContextMenu Menu(UIElement target) => new()
    {
        PlacementTarget = target,
        Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
    };

    private static MenuItem MenuEntry(string glyph, string text, Action act) =>
        ContextMenuItems.Entry(glyph, text, act);

    /// <summary>
    /// Знаки IconFont раздела. Проверены снимком 10.10 (Segoe Fluent Icons);
    /// «Маршрут», «VPN» и «Десинк» — те же, что у пунктов бокового меню.
    /// </summary>
    private static class Glyph
    {
        public const string Play = "\uE768";
        public const string Stop = "\uE71A";
        public const string Search = "\uE721";
        public const string Info = "\uE946";
        public const string Route = "\uE816";
        public const string Copy = "\uE8C8";
        public const string Filter = "\uE71C";
    }

    private void PickRunning()
    {
        var window = new ProgramPickerWindow { Owner = Window.GetWindow(this) };

        if (window.ShowDialog() == true && window.Chosen is { } chosen)
            Filter(() => _process = chosen.Name);
    }

    private void PickFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Программа",
            Filter = "Программы|*.exe",
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            Filter(() => _process = System.IO.Path.GetFileName(dialog.FileName));
    }

    private void OnProcessClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: WatchRow row })
            Filter(() => _process = row.Process);
    }

    /// <summary>
    /// Меню строки: от соединения к разбору в один щелчок (макет владельца 10.10).
    /// </summary>
    private void OnRowMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: WatchRow row } button)
            return;

        var entry = row.Entry;
        var target = entry.Host ?? entry.Ip;
        bool outside = entry.Mode is not (WatchRoute.Local or WatchRoute.Engine);
        var menu = Menu(button);

        if (outside)
        {
            menu.Items.Add(MenuEntry(Glyph.Search, entry.Host is null ? "Проверить этот адрес" : "Проверить это имя",
                () => _ = CheckAsync(entry)));
        }

        menu.Items.Add(MenuEntry(Glyph.Info, "Почему так", () => _ = WhyAsync(target)));

        // Подставной адрес без имени («Туннель») — маршрут для 198.18.x ничего не значит.
        bool fakeOnly = entry.Host is null && entry.Rule.EndsWith(WatchEntry.FakeForAllMark, StringComparison.Ordinal);

        if (outside && entry.Rule != WatchEntry.FakeRule && !fakeOnly)
        {
            // В «Маршруты», а не правилом отсюда (владелец 12.10: «кнопка
            // добавить маршрут должна вести на вкладку маршруты»): там видно,
            // в какой части имя уже лежит, есть выбор маршрута, рецепт и пин.
            // Имени нет ни в одной части — оно встаёт в поиск с «Добавить»,
            // адрес — так же, своей подсетью.
            var shown = entry.Host is { } host ? WatchEntry.SiteOf(host) : entry.Ip;

            menu.Items.Add(MenuEntry(Glyph.Route, $"Добавить маршрут для {shown}", () =>
            {
                RoutesView.PendingReveal = shown;
                (Window.GetWindow(this) as MainWindow)?.Open("routes");
            }));
        }

        if (NetZapret.Core.Rules.ProgramRoutes.Normalize(entry.Process) is { } programExe
            && entry.Mode != WatchRoute.Engine)
        {
            menu.Items.Add(MenuEntry(Glyph.Route, $"Маршрут для программы {programExe}", () =>
            {
                RoutesView.PendingReveal = programExe;
                (Window.GetWindow(this) as MainWindow)?.Open("routes");
            }));
        }

        menu.Items.Add(new Separator());

        if (entry.Host is { } name)
            menu.Items.Add(MenuEntry(Glyph.Copy, "Скопировать имя", () => CopyText(name)));

        menu.Items.Add(MenuEntry(Glyph.Copy, "Скопировать адрес", () => CopyText(entry.Ip)));
        menu.Items.Add(MenuEntry(Glyph.Filter, $"Показать только {entry.Process}", () => Filter(() => _process = entry.Process)));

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

    private void ShowDetails(string title, string text)
    {
        DetailsTitle.Text = title;
        DetailsText.Text = text;
        Details.Visibility = Visibility.Visible;
    }

    private void OnDetailsClose(object sender, RoutedEventArgs e)
    {
        _detailsGen++;
        CancelProbe();
        Details.Visibility = Visibility.Collapsed;
    }

    internal void CloseDetailsForTest() => OnDetailsClose(this, new RoutedEventArgs());

    /// <summary>«Почему так» — то же объяснение, что nz where (RouteWhy).</summary>
    private async Task WhyAsync(string target)
    {
        int gen = ++_detailsGen;
        CancelProbe();

        ShowDetails($"Почему так: {target}", "Смотрю правила, hosts и DNS…");

        try
        {
            var lines = await Task.Run(() => RouteWhy.Explain(target));

            if (gen == _detailsGen && IsLoaded)
                ShowDetails($"Почему так: {target}", string.Join(Environment.NewLine, lines));
        }
        catch (Exception ex)
        {
            if (gen == _detailsGen && IsLoaded)
                ShowDetails($"Почему так: {target}", "Не вышло: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// «Проверить это имя» — тот же разбор, что строка проверки блокировок.
    /// </summary>
    /// <remarks>
    /// Через туннель — если соединение и ушло в туннель: вердикты про DPI
    /// к такому имени неприменимы (<c>throughTunnel</c>).
    /// </remarks>
    internal Task CheckForTestAsync(WatchEntry entry) => CheckAsync(entry);

    private async Task CheckAsync(WatchEntry entry)
    {
        var target = entry.Host ?? entry.Ip;
        var title = $"Проверка: {target}";

        int gen = ++_detailsGen;
        CancelProbe();

        // Проверка блокировок умеет проверять только веб-порты (TCP 443/80 и QUIC UDP 443):
        // игровые UDP-порты (например Photon 5055) и нестандартные TCP-порты по 443 не проверишь.
        // Отклоняем до создания CancellationTokenSource, чтобы ранний return не оставил
        // в _probe уже освобождённый CTS (отчёт NZ-99E855, 27.12).
        int remotePort = RemotePortOf(entry.Address);
        bool isUdp = string.Equals(entry.Protocol, "udp", StringComparison.OrdinalIgnoreCase);
        if (remotePort > 0 && ((isUdp && remotePort != 443) || (!isUdp && remotePort is not (80 or 443))))
        {
            ShowDetails(title,
                $"Соединение шло по {(isUdp ? "UDP" : "TCP")} на порт {remotePort}.\n"
                + "Проверка блокировок проверяет только сайты по HTTPS/HTTP (порты 443 и 80) — "
                + "игровой или нестандартный порт проверить ею нельзя.");
            return;
        }

        if (entry.Host is { Length: > 0 } hostName && NetZapret.Core.Services.NotWorthChecking.IsNonWebHost(hostName))
        {
            ShowDetails(title,
                $"{hostName} относится к игровым/служебным узлам без веб-сервера на порту 443 — "
                + "HTTPS-проверка блокировок для него неприменима.");
            return;
        }

        ShowDetails(title, "Проверяю — до полуминуты, если имя молчит…");

        using var probe = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _probe, probe));
        var token = probe.Token;

        try
        {
            bool throughTunnel = entry.Mode == WatchRoute.Proxy;
            var report = await Task.Run(
                () => BlockCheck.CheckAsync(target, null, token, throughTunnel: throughTunnel), token);

            var text = report.Describe()
                + (report.Why is { } why ? Environment.NewLine + why : string.Empty)
                + Environment.NewLine
                + $"TCP: {report.Tcp.Describe()} · TLS: {report.Tls.Describe()} · данные: {report.DescribeData()}";

            if (gen == _detailsGen && !token.IsCancellationRequested && IsLoaded)
                ShowDetails(title, text);
        }
        catch (OperationCanceledException)
        {
            // Закрыли карточку или ушли с вкладки.
        }
        catch (Exception ex)
        {
            if (gen == _detailsGen && IsLoaded)
                ShowDetails(title, "Не вышло: " + ex.GetBaseException().Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _probe, null, probe);
        }
    }

    private static int RemotePortOf(string address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return 0;

        int colon = address.LastIndexOf(':');
        return colon >= 0 && int.TryParse(address[(colon + 1)..], out int port) ? port : 0;
    }

    private void OnJournal(object sender, RoutedEventArgs e)
    {
        var path = System.IO.Path.GetFullPath(ConnectionWatch.DefaultJournal);

        if (!System.IO.File.Exists(path))
        {
            Answer(JournalButton, "Открыть журнал", "Журнала ещё нет");
            return;
        }

        ShellOpen.Open(path, this,
            _ => Answer(JournalButton, "Открыть журнал", "Не открылся"));
    }

    /// <summary>
    /// Одна кнопка с выбором вместо двух (владелец 10.10: «сделаем кнопку
    /// скопировать где будет выбор сайты домены или айпи»). Сайты первыми:
    /// копируют, чтобы вписать в маршрут, а там имя и так означает зону.
    /// </summary>
    private void OnCopyMenu(object sender, RoutedEventArgs e)
    {
        List<WatchEntry> shown;

        lock (Gate)
            shown = _store.Where(Shows).Select(r => r.Entry).ToList();

        var menu = Menu(CopyButton);

        menu.Items.Add(MenuEntry(string.Empty, $"Сайты — {WatchEntry.SitesOf(shown).Count}",
            () => Copy(CopyButton, "Скопировать", WatchEntry.SitesOf)));
        menu.Items.Add(MenuEntry(string.Empty, $"Домены целиком — {WatchEntry.HostsOf(shown).Count}",
            () => Copy(CopyButton, "Скопировать", WatchEntry.HostsOf)));
        menu.Items.Add(MenuEntry(string.Empty, $"IP-адреса — {WatchEntry.AddressesOf(shown).Count}",
            () => Copy(CopyButton, "Скопировать", WatchEntry.AddressesOf)));

        menu.IsOpen = true;
    }

    /// <summary>
    /// Кладёт в буфер всё запомненное по нынешнему отбору, а не только
    /// видимые четыреста строк, и отвечает на самой кнопке.
    /// </summary>
    private static void Copy(Button button, string caption, Func<IEnumerable<WatchEntry>, IReadOnlyList<string>> pick)
    {
        IReadOnlyList<string> values;

        lock (Gate)
            values = pick(_store.Where(Shows).Select(r => r.Entry).ToList());

        if (values.Count == 0)
        {
            Answer(button, caption, "Нечего копировать");
            return;
        }

        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, values));
            Answer(button, caption, $"Скопировано: {values.Count}");
        }
        catch (Exception)
        {
            Answer(button, caption, "Буфер занят — ещё раз");
        }
    }

    /// <summary>Ответ на кнопке на две секунды, потом прежняя надпись.</summary>
    private static void Answer(Button button, string caption, string text)
    {
        button.Content = text;

        if (_answerTimers.TryGetValue(button, out var prevCleanup))
            prevCleanup();

        var back = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        RoutedEventHandler? onUnloaded = null;

        void Cleanup()
        {
            back.Stop();
            if (onUnloaded is not null)
            {
                button.Unloaded -= onUnloaded;
                onUnloaded = null;
            }
        }

        // Останавливаем таймер и снимаем подписку при выгрузке кнопки или повторном клике,
        // чтобы уход с вкладки не держал WatchView и не копил старые делегаты на кнопке.
        onUnloaded = (_, _) => Cleanup();
        button.Unloaded += onUnloaded;

        back.Tick += (_, _) =>
        {
            Cleanup();
            if (button.IsLoaded)
                button.Content = caption;
        };
        _answerTimers.AddOrUpdate(button, Cleanup);
        back.Start();
    }

    /// <summary>Сеанс, который гасится в фоне; следующий ждёт его конца.</summary>
    private static Task _stopping = Task.CompletedTask;

    /// <summary>Останавливает сеанс — кнопкой, с выходом программы или из программы.</summary>
    /// <remarks>
    /// Остановка сессии ETW ждёт поток-насос до 3 с (EtwConnectionSource), и прежде
    /// её ждал поток окна — на кнопке и на выходе игры с автопополнением
    /// (AutoFillWatch зовёт это через окно). Теперь — в фоне, а до конца
    /// ждёт только выход из программы (<paramref name="wait"/>).
    /// </remarks>
    private static void StopSession(bool wait = false)
    {
        var prevWork = Interlocked.Exchange(ref _work, null);
        try { prevWork?.Cancel(); }
        catch (ObjectDisposedException) { }

        var watch = Interlocked.Exchange(ref _watch, null);

        WatchView? openView;
        lock (Gate)
            openView = _open;

        // Останавливаем таймер _flush строго ПОСЛЕ обнуления _watch (и на UI-потоке),
        // иначе SyncFlushTimer видел живой _watch и оставлял 250-мс таймер тикать бесконечно.
        if (openView is not null)
        {
            if (openView.Dispatcher.CheckAccess())
                openView.SyncFlushTimer();
            else if (!openView.Dispatcher.HasShutdownStarted && !openView.Dispatcher.HasShutdownFinished)
                openView.Dispatcher.BeginInvoke(() => openView.SyncFlushTimer());
        }

        if (watch is not null)
        {
            var before = _stopping;

            _stopping = Task.Run(async () =>
            {
                try
                {
                    await before;
                    await watch.DisposeAsync();
                }
                catch (Exception ex)
                {
                    Journal.Write("наблюдение", "сеанс не остановился чисто: " + ex.GetBaseException().Message);
                }
            });
        }

        lock (Gate)
            _pending.Clear();

        // Синхронно и до конца: сессия ETW переживает процесс, и брошенная
        // она останется в системе именем NetZapret до перезагрузки.
        if (wait)
            _stopping.Wait(TimeSpan.FromSeconds(5));
    }

    /// <summary>
    /// Очистить таблицу и счёт. Отбор остаётся: очистка — чтобы смотреть
    /// выбранное с чистого листа, а не чтобы сбросить выбор.
    /// </summary>
    private void OnClear(object sender, RoutedEventArgs e)
    {
        _rows.Clear();

        lock (Gate)
        {
            _store.Clear();
            _pending.Clear();
            _perProcess.Clear();
            _perProcessOutside.Clear();
            _perSite.Clear();
            _perRule.Clear();
            _perRoute.Clear();
            _names.Clear();
            _addresses.Clear();
        }

        _totalBase = _watch?.Total ?? 0;
        _matchedBase = _watch?.Matched ?? 0;
        _startedAt = DateTimeOffset.Now;

        ShowEmpty();
        ShowCounters();
        ShowSide();
    }
}
