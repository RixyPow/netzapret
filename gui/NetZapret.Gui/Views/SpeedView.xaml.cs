using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using NetZapret.Core.Updates;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>
/// Раздел «Замер скорости».
/// </summary>
/// <remarks>
/// <para>
/// Владелец 30.09: «замер скорости прям в программе», «как спидтест»,
/// «на отдельной вкладке». Считает <see cref="SpeedTest"/>, помнит
/// <see cref="SpeedHistory"/>, выводит <see cref="SpeedVerdict"/> — раздел
/// только показывает.
/// </para>
/// <para>
/// Путей два, и в этом весь смысл: «через туннель» идёт через вход проверки
/// движка (тот же, которым надзор проверяет проход трафика), «напрямую» —
/// мимо всякого прокси, так, как идёт трафик, не уведённый в VPN. В день,
/// когда замер появился, разница между ними и нашла главную беду туннеля.
/// </para>
/// <para>
/// Раздел создаётся заново при каждом заходе (MainWindow.OnSection). Итоги
/// лежат в файле истории; кривые последнего замера каждого пути и адрес,
/// с которого нас видели, — в статических полях, до закрытия программы:
/// кривые в файл не идут за ненадобностью, адрес — потому что личный.
/// Уход из раздела замер обрывает: он гонит трафик, а показывать его некому.
/// </para>
/// </remarks>
public partial class SpeedView : UserControl
{
    private static readonly Point Centre = new(150, 112);
    private const double Radius = 100;
    private const double Thickness = 11;

    /// <summary>Сколько прошлых замеров показывать.</summary>
    private const int HistoryShown = 4;

    /// <summary>
    /// Уже этого вывод уходит под таблицу замеров.
    /// </summary>
    /// <remarks>
    /// Считается от таблицы, а не на глаз: её столбцы с цифрами занимают 356
    /// точек, путю нужно не меньше 150 («Через туннель» со значком), поля
    /// карточки и строки — 56, и рядом ещё 312 под вывод. Первый порог, 760,
    /// был взят на глаз: на окне владельца в 765 точек столбцу пути осталось
    /// сорок, и «Через туннель» легло поверх скорости (снимок 30.09).
    /// </remarks>
    private const double NarrowBelow = 356 + 150 + 56 + 312 + 6;

    /// <summary>Последний замер пути со всем, чего нет в истории.</summary>
    private sealed record Shot(
        SpeedEntry Entry, string? Address, List<double> Down, List<double> Up, List<double> Ping);

    private static Shot? _tunnelShot;
    private static Shot? _directShot;

    private readonly DialArc _value = new();
    private readonly RotateTransform _needle = new(SpeedGauge.StartAngle, Centre.X, Centre.Y);

    /// <summary>
    /// Идущий замер — общий для всех заходов в раздел.
    /// </summary>
    /// <remarks>
    /// Владелец 08.10: «чтоб замер скорости не останавливался при переходе
    /// на другие вкладки, по аналогии с блокчеком». Раздел пересоздаётся
    /// при каждом заходе, и прежде уход отменял замер (Unloaded). Теперь
    /// замер живёт сам по себе, как проверка блокировок: показания копятся
    /// здесь, рисуются на разделе, пока он открыт (<see cref="_open"/>),
    /// а вернувшийся раздел подхватывает идущий замер или его итог.
    /// </remarks>
    private static CancellationTokenSource? _run;

    /// <summary>Каким путём идёт замер — к нему раздел и вернётся.</summary>
    private static bool _runTunnel;

    /// <summary>Открытый сейчас раздел; <c>null</c> — человек на другой вкладке.</summary>
    private static SpeedView? _open;

    /// <summary>Чем кончился замер, пока раздел был закрыт, — сказать при возврате.</summary>
    private static string? _note;

    /// <summary>Показания идущего замера — для кривых.</summary>
    private static List<double> _down = [];
    private static List<double> _up = [];
    private static List<double> _ping = [];

    /// <summary>Что сейчас на крупных цифрах и стрелке идущего замера.</summary>
    private static string _phase = string.Empty;
    private static string _pingNow = "—";
    private static string _downNow = "—";
    private static string _upNow = "—";
    private static double _needleNow;
    private static string _strokeNow = "Accent";

    private bool _tunnel;
    private bool _tunnelUp;
    private string? _exit;

    /// <summary>Куда стрелка идёт и где она сейчас, Мбит/с.</summary>
    private double _target;
    private double _shown;

    /// <summary>Стрелка в движении — подписка на кадры стоит.</summary>
    private bool _moving;

    /// <summary>
    /// Раз в несколько секунд смотрим, поднят ли туннель и через что идёт.
    /// </summary>
    /// <remarks>
    /// Прежде это узнавалось один раз, при входе в раздел. Владелец 30.09:
    /// «после замера через туннель/напрямую не меняется» — движки стояли
    /// (только что отработал build.cmd), половинка «Через туннель» была
    /// погашена, и подняв движки, он так бы и видел её погашенной до нового
    /// захода в раздел.
    /// </remarks>
    private readonly DispatcherTimer _watch = new() { Interval = TimeSpan.FromSeconds(4) };

    public SpeedView()
    {
        InitializeComponent();
        DrawDial();

        StreamsText.Text = $"{new SpeedTestOptions().Streams} разом";

        _watch.Tick += async (_, _) =>
        {
            try
            {
                // Во время замера путь не трогаем: он выбран и идёт.
                if (_run is null && await LookAtTunnelAsync() && IsLoaded && _run is null)
                    Choose(_tunnel);
            }
            catch (Exception)
            {
                // Периодическая проверка состояния туннеля не должна ронять окно.
            }
        };

        OnScreen.Watch(this, seen =>
        {
            _seen = seen;

            if (seen)
            {
                _watch.Start();

                if (_shown != _target)
                    Move(_target);
            }
            else
            {
                _watch.Stop();
                StopFrames();
            }
        });

        Loaded += async (_, _) =>
        {
            _open = this;
            Motion.Changed += OnMotionChanged;

            try
            {
                await LookAtTunnelAsync();
            }
            catch (Exception)
            {
                return;
            }

            if (!IsLoaded)
                return;

            if (_run is not null)
            {
                // Замер идёт с прошлого захода — его путь, его цифры и кривые.
                Choose(_runTunnel);
                ShowRunning(true);
                ShowLive();
            }
            else
            {
                // Туннель — первым выбором, если есть: за ним сюда и приходят.
                Choose(_tunnelUp);

                if (_note is not null)
                {
                    Status.Text = _note;
                    _note = null;
                }
            }

            ShowHistory();
        };

        // Уход с вкладки замер не останавливает — только отвязывает раздел.
        Unloaded += (_, _) =>
        {
            Motion.Changed -= OnMotionChanged;
            _watch.Stop();
            _copyReset?.Stop();
            StopFrames();

            if (_open == this)
                _open = null;
        };
    }

    private void OnMotionChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        if (!Motion.Enabled && _moving)
            Move(_target);
    }

    private bool _seen;
    private bool _looking;
    private int _quotaGen;
    private TimeSpan? _lastFrameAt;
    private string? _lastStrokeKey;

    /// <summary>
    /// Поднят ли туннель и через какой сервер он идёт.
    /// </summary>
    /// <returns>Изменилось ли что-нибудь с прошлого раза.</returns>
    private async Task<bool> LookAtTunnelAsync()
    {
        if (_looking)
            return false;

        _looking = true;

        try
        {
            var (up, exit) = await Task.Run(async () =>
            {
                var state = SupervisorState.Load(SupervisorState.DefaultPath);

                bool running = state is not null
                    && state.IsSupervisorAlive()
                    && state.Services.Any(s => s.Name == "sing-box" && s.ProcessId is not null);

                string? server = running
                    ? (await TunnelStatus.CurrentExitAsync(CancellationToken.None).ConfigureAwait(false)).Server
                    : null;

                return (running, server);
            });

            bool changed = up != _tunnelUp || exit != _exit;

            _tunnelUp = up;
            _exit = exit;

            return changed;
        }
        catch (Exception)
        {
            return false;
        }
        finally
        {
            _looking = false;
        }
    }

    /// <summary>Выбор пути: переключатель, справка и последний замер этого пути.</summary>
    private void Choose(bool tunnel)
    {
        _tunnel = tunnel;

        ViaTunnel.IsChecked = tunnel;
        Direct.IsChecked = !tunnel;

        var shot = tunnel ? _tunnelShot : _directShot;

        // Половинки переключателя живые всегда: погашенная «Через туннель»
        // читалась как сломанный переключатель. Нельзя мерить — гаснет кнопка
        // замера, и рядом сказано почему.
        bool possible = !tunnel || _tunnelUp;

        Go.IsEnabled = possible;

        // Что меряется, видно по выбранной половинке; здесь — только то, чего по ней не видно.
        WhatText.Text = !possible
            ? "Движок туннеля не запущен — запустите движки на «Главной»."
            : tunnel
            ? _exit == TunnelBypass.DirectTag
                ? "Сейчас включён обход: выходы не отвечают, и замер покажет прямую сеть."
                : ExitName(_exit) is { } name ? $"Туннель, выход «{name}»." : "Туннель; выход движок не назвал."
            : "Мимо VPN — вместе с десинком, если он поднят.";

        ServerText.Text = shot?.Entry.Node is { Length: > 0 } node ? $"Cloudflare, узел {node}" : "Cloudflare, ближайший узел";

        SeenText.Text = shot?.Address is { Length: > 0 } address
            ? address + (shot.Entry.Country is { Length: > 0 } country ? $" ({country})" : string.Empty)
            : "покажет замер";

        SpentText.Text = (shot?.Entry.Bytes > 0
                ? $"в прошлый раз {shot.Entry.Bytes / (1024 * 1024)} МБ"
                : "сотни мегабайт: чем быстрее, тем больше")
            + (tunnel ? " — из трафика подписки" : string.Empty);

        ShowShot(shot);
        _ = ShowQuotaAsync(tunnel && _tunnelUp);
    }

    /// <summary>
    /// Предупреждение о лимите трафика подписки — только для замера через туннель.
    /// </summary>
    /// <remarks>
    /// Считается вне потока окна: ради остатка трафика разбираются запасы
    /// всех подписок в работе. К панелям обращений нет — только запас на диске.
    /// </remarks>
    private async Task ShowQuotaAsync(bool wanted)
    {
        int gen = ++_quotaGen;
        QuotaBox.Visibility = Visibility.Collapsed;

        if (!wanted)
            return;

        var exit = _exit;
        long? spent = _tunnelShot?.Entry.Bytes;

        var warning = await Task.Run(() => QuotaWarning(exit, spent));

        // Пока считали, путь могли сменить или пришёл более свежий запрос.
        if (gen != _quotaGen || !IsLoaded || !_tunnel || warning is null)
            return;

        QuotaText.Text = warning;
        QuotaBox.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Слова о лимите у подписки, чей сервер держит туннель; сервер не нашёлся
    /// ни в одной — у всех подписок в работе, у которых лимит есть.
    /// </summary>
    private static string? QuotaWarning(string? exit, long? spent)
    {
        try
        {
            var parts = SubscriptionBook.Load().Pool
                .Select(entry => (entry.Name, Kept: SubscriptionPool.Kept(entry.Url)))
                .Where(part => part.Kept is not null)
                .Select(part => (part.Name, part.Kept!.Value.Info))
                .ToList();

            if (parts.Count == 0)
                return null;

            // Теги — те же, что в конфиге движка: по ним и ищем хозяина сервера.
            var tags = SubscriptionPool.Tag(
                parts.Select(part => (part.Name, part.Info.Servers)).ToList());

            int owner = exit is null ? -1 : tags.ToList().FindIndex(list => list.Contains(exit));

            // Расход — по прошлому замеру через туннель, если он был.
            spent ??= SpeedHistory.Load().FirstOrDefault(e => e.Tunnel && e.Bytes > 0)?.Bytes;

            var warnings = (owner >= 0 ? [parts[owner]] : parts)
                .Select(part => SpeedQuota.Warning(part.Name, part.Info, spent))
                .OfType<string>()
                .ToList();

            return warnings.Count == 0 ? null : string.Join(" ", warnings);
        }
        catch (Exception)
        {
            // Предупреждение — удобство: не вышло его собрать, замеру это не помеха.
            return null;
        }
    }

    private void OnTunnel(object sender, RoutedEventArgs e)
    {
        if (_run is null)
            Choose(true);
    }

    private void OnDirect(object sender, RoutedEventArgs e)
    {
        if (_run is null)
            Choose(false);
    }

    private async void OnGo(object sender, RoutedEventArgs e)
    {
        if (_run is not null)
        {
            _run.Cancel();
            return;
        }

        bool tunnel = _tunnel;

        // Выход — на момент начала: раздел, который закончит замер, может
        // быть уже другим (человек уходил и вернулся).
        string? exit = _exit;

        using var run = new CancellationTokenSource();
        _run = run;
        _runTunnel = tunnel;
        _note = null;

        _down = [];
        _up = [];
        _ping = [];
        _phase = string.Empty;
        _pingNow = _downNow = _upNow = "—";
        _needleNow = 0;

        ShowRunning(true);
        ShowShot(null);

        var options = new SpeedTestOptions
        {
            Proxy = tunnel
                ? EngineKeys.Loopback(EnginePorts.CurrentHealthPort(), EngineKeys.Current())
                : null,
        };

        // Progress создан в потоке окна и туда же возвращает показания —
        // в общее состояние, а на раздел, только если он открыт.
        var progress = new Progress<SpeedReading>(Record);

        string? note = null;

        try
        {
            var (result, entry, why) = await Task.Run(async () =>
            {
                var r = await new SpeedTest(options).RunAsync(progress, run.Token).ConfigureAwait(false);
                var e = SpeedEntry.From(r, tunnel, ExitName(exit), DateTimeOffset.Now);
                SpeedHistory.Add(e);

                // Не дошли через туннель — сказать, что видит надзор: 01.10 замер
                // нажали через 24 с после запуска, когда WARP ещё не пропускал
                // трафик, и прочли «сервер замера недоступен».
                string? readiness = tunnel && r.Problem is { Length: > 0 }
                    ? TunnelReadiness.Why(SupervisorState.Load(SupervisorState.DefaultPath), DateTimeOffset.Now)
                    : null;

                return (r, e, readiness);
            });

            var shot = new Shot(entry, result.Address, _down, _up, _ping);

            if (tunnel)
                _tunnelShot = shot;
            else
                _directShot = shot;

            if (why is not null && result.Problem is { Length: > 0 } problem)
                note = $"Замер не удался: {problem}. {why}";

            // В журнал — без адреса: он личный, а журнал уходит в отчёты.
            Journal.Write("замер", $"{(tunnel ? "через туннель" : "напрямую")}: {SpeedTest.Describe(result)}"
                + (result.Country is { } country ? $"; страна выхода {country}, узел {result.Node}" : string.Empty));
        }
        catch (OperationCanceledException)
        {
            note = "Замер остановлен.";
        }
        catch (Exception ex)
        {
            note = "Замер не удался: " + ex.GetBaseException().Message;
        }
        finally
        {
            _run = null;
            _needleNow = 0;

            // Раздел закрыт — итог покажет следующий заход: история уже
            // записана, а слово о неудаче ждёт в _note.
            if (_open is { } view)
                view.Finish(tunnel, note);
            else
                _note = note;
        }
    }

    /// <summary>Замер кончился при открытом разделе: стрелка на ноль, итог и история.</summary>
    private void Finish(bool tunnel, string? note)
    {
        Move(0);

        ShowRunning(false);

        // Тот же путь: справка подхватит свежий узел, адрес и расход,
        // блоки — итог с кривыми (либо прошлый замер, если этот оборван).
        Choose(tunnel);
        ShowHistory();

        if (note is not null)
            Status.Text = note;
    }

    /// <summary>Вернулись к идущему замеру: этап, цифры, кривые и стрелка — как они есть.</summary>
    private void ShowLive()
    {
        PhaseText.Text = _phase;
        PingText.Text = _pingNow;
        DownText.Text = _downNow;
        UpText.Text = _upNow;

        PingLine.Show(_ping);
        DownLine.Show(_down);
        UpLine.Show(_up);

        if (_lastStrokeKey != _strokeNow)
        {
            _lastStrokeKey = _strokeNow;
            _value.SetResourceReference(DialArc.StrokeProperty, _strokeNow);
        }
        Move(_needleNow);
    }

    private void ShowRunning(bool running)
    {
        Go.Content = running ? "Остановить" : "Начать замер";
        ButtonGlyph.SetLead(Go, running ? "\uE71A" : "\uE768");

        ViaTunnel.IsEnabled = !running;
        Direct.IsEnabled = !running;

        // Идёт замер — кнопка живая: она же «Остановить».
        if (running)
            Go.IsEnabled = true;

        PhaseText.Text = string.Empty;
    }

    /// <summary>
    /// Показание на ходу — в общее состояние замера; открыт раздел — и на него.
    /// </summary>
    private static void Record(SpeedReading reading)
    {
        if (_run is null)
            return;

        switch (reading.Phase)
        {
            case SpeedPhase.Connect:
                _phase = "устанавливается связь…";
                break;

            case SpeedPhase.Ping when reading.Done:
                _pingNow = reading.PingMs is { } median ? $"{median:0}" : "—";
                break;

            case SpeedPhase.Ping:
                _phase = "задержка";

                if (reading.PingMs is { } ms)
                {
                    _pingNow = $"{ms:0}";
                    _ping.Add(ms);
                }

                break;

            case SpeedPhase.Download when reading.Done:
                _downNow = SpeedVerdict.Number(reading.Mbps);
                _needleNow = 0;
                break;

            case SpeedPhase.Upload when reading.Done:
                _upNow = SpeedVerdict.Number(reading.Mbps);
                _needleNow = 0;
                break;

            case SpeedPhase.Download:
                _phase = "скачивание";
                _downNow = SpeedVerdict.Number(reading.Mbps);
                _needleNow = reading.Mbps;
                _strokeNow = "Accent";
                _down.Add(reading.Mbps);
                break;

            case SpeedPhase.Upload:
                _phase = "отдача";
                _upNow = SpeedVerdict.Number(reading.Mbps);
                _needleNow = reading.Mbps;
                _strokeNow = "Warn";
                _up.Add(reading.Mbps);
                break;
        }

        _open?.ShowLive();
    }

    /// <summary>Блоки с цифрами и кривыми — по замеру; <c>null</c> — пусто.</summary>
    private void ShowShot(Shot? shot)
    {
        var entry = shot?.Entry;

        DownText.Text = entry?.DownMbps is { } down ? SpeedVerdict.Number(down) : "—";
        UpText.Text = entry?.UpMbps is { } up ? SpeedVerdict.Number(up) : "—";
        PingText.Text = entry?.PingMs is { } ping ? $"{ping:0}" : "—";

        DownLine.Show(shot?.Down ?? []);
        UpLine.Show(shot?.Up ?? []);
        PingLine.Show(shot?.Ping ?? []);

        DownWord.Text = Steadiness(shot?.Down);
        UpWord.Text = Steadiness(shot?.Up);
        PingWord.Text = entry?.JitterMs is { } jitter ? $"разброс {jitter:0.#} мс" : " ";

        Status.Text = entry?.Problem is { Length: > 0 } problem
            ? char.ToUpper(problem[0]) + problem[1..] + "."
            : string.Empty;

        // Слово о том, как шла скорость: по разбросу показаний после разгона.
        static string Steadiness(List<double>? readings) =>
            readings is null ? " " : SpeedVerdict.Unevenness(readings) switch
            {
                null => " ",
                <= SpeedVerdict.Steady => "стабильно",
                _ => "неровно",
            };
    }

    private int _historyGen;
    private IReadOnlyList<SpeedEntry> _latestHistory = [];

    /// <summary>Таблица прошлых замеров и вывод из последнего.</summary>
    private async void ShowHistory()
    {
        int gen = ++_historyGen;
        IReadOnlyList<SpeedEntry> history;

        try
        {
            history = await Task.Run(() => SpeedHistory.Load());
        }
        catch (Exception)
        {
            return;
        }

        if (!IsLoaded || gen != _historyGen)
            return;

        _latestHistory = history;
        HistoryRows.Children.Clear();
        HistoryEmpty.Visibility = history.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        for (int i = 0; i < Math.Min(HistoryShown, history.Count); i++)
            HistoryRows.Children.Add(Row(history[i], latest: i == 0));

        if (history.Count == 0)
        {
            VerdictTitle.Text = "Пока нечего сказать";
            VerdictText.Text = "Замерьте оба пути — будет видно, сколько скорости стоит туннель.";
            CopyButton.IsEnabled = false;
            return;
        }

        var (title, text) = SpeedVerdict.Describe(history[0], SpeedVerdict.Pair(history[0], history));

        VerdictTitle.Text = title;
        VerdictText.Text = text;
        CopyButton.IsEnabled = true;
    }

    /// <summary>Строка таблицы замеров; свежая — на подложке.</summary>
    private Border Row(SpeedEntry entry, bool latest)
    {
        var grid = new Grid();

        foreach (var width in new[]
        {
            new GridLength(78), new GridLength(1, GridUnitType.Star),
            new GridLength(104), new GridLength(104), new GridLength(70),
        })
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
        }

        var at = entry.At.ToLocalTime();

        Add(0, at.Date == DateTime.Today ? $"{at:HH:mm}" : $"{at:dd.MM HH:mm}", muted: true);

        // DockPanel, а не StackPanel: тот отдаёт тексту сколько попросит,
        // и в тесном столбце подпись ложилась поверх соседнего. Здесь текст
        // получает остаток столбца и обрезается многоточием.
        var path = new DockPanel { LastChildFill = true, Margin = new Thickness(0, 0, 8, 0) };

        var glyph = new TextBlock
        {
            Text = entry.Tunnel ? "\uE774" : "\uE80F",
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };

        glyph.SetResourceReference(TextBlock.ForegroundProperty, entry.Tunnel ? "Accent" : "Muted");
        path.Children.Add(glyph);

        path.Children.Add(new TextBlock
        {
            Text = (entry.Tunnel ? "Через туннель" : "Напрямую")
                + (entry.DownMbps is null && entry.UpMbps is null ? " — не удался" : string.Empty),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        });

        Grid.SetColumn(path, 1);
        grid.Children.Add(path);

        Add(2, entry.DownMbps is { } down ? $"{SpeedVerdict.Number(down)} Мбит/с" : "—");
        Add(3, entry.UpMbps is { } up ? $"{SpeedVerdict.Number(up)} Мбит/с" : "—");
        Add(4, entry.PingMs is { } ping ? $"{ping:0} мс" : "—");

        var row = new Border
        {
            Child = grid,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 6, 10, 6),
            ToolTip = Tip(entry),
        };

        if (latest)
            row.SetResourceReference(Border.BackgroundProperty, "Raised");

        return row;

        void Add(int column, string text, bool muted = false)
        {
            var block = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center };

            if (muted)
                block.SetResourceReference(TextBlock.ForegroundProperty, "Muted");

            Grid.SetColumn(block, column);
            grid.Children.Add(block);
        }

        static string? Tip(SpeedEntry entry)
        {
            var parts = new List<string>();

            if (entry.Exit is { Length: > 0 } exit)
                parts.Add($"сервер {exit}");

            if (entry.Country is { Length: > 0 } country)
                parts.Add($"страна выхода {country}");

            if (entry.Node is { Length: > 0 } node)
                parts.Add($"узел Cloudflare {node}");

            if (entry.Bytes > 0)
                parts.Add($"ушло {entry.Bytes / (1024 * 1024)} МБ");

            if (entry.Problem is { Length: > 0 } problem)
                parts.Add(problem);

            return parts.Count == 0 ? null : string.Join("; ", parts);
        }
    }

    private DispatcherTimer? _copyReset;

    private void OnCopy(object sender, RoutedEventArgs e)
    {
        // Берём уже загруженную в фоне историю, чтобы клик не читал диск на UI-потоке.
        var history = _latestHistory.Count > 0 ? _latestHistory : SpeedHistory.Load();

        if (history.Count == 0)
            return;

        try
        {
            Clipboard.SetText(SpeedVerdict.Copy(history[0], SpeedVerdict.Pair(history[0], history), UpdateCheck.Current));
            CopyButton.Content = "Скопировано";
        }
        catch (Exception)
        {
            // Буфер обмена занят другой программой — бывает, и не наша беда.
            CopyButton.Content = "Буфер занят — ещё раз";
        }

        if (_copyReset is null)
        {
            _copyReset = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _copyReset.Tick += (_, _) =>
            {
                _copyReset.Stop();
                if (IsLoaded)
                    CopyButton.Content = "Скопировать результат";
            };
        }

        _copyReset.Stop();
        _copyReset.Start();
    }

    private bool? _lastNarrow;

    private bool? _lastStackDial;
    private bool? _lastStackHeader;

    /// <summary>На узком окне вывод уходит под таблицу замеров, а дуга — над фактами.</summary>
    private void OnPageSize(object sender, SizeChangedEventArgs e)
    {
        double width = Page.ActualWidth;
        if (width <= 0)
            return;

        bool stackHeader = width < 640;
        if (_lastStackHeader != stackHeader)
        {
            _lastStackHeader = stackHeader;
            SpeedHeaderCol.Width = stackHeader ? new GridLength(0) : GridLength.Auto;
            Grid.SetRow(SpeedPathBox, stackHeader ? 1 : 0);
            Grid.SetColumn(SpeedPathBox, stackHeader ? 0 : 1);
            Grid.SetColumnSpan(SpeedPathBox, stackHeader ? 2 : 1);
            SpeedPathBox.HorizontalAlignment = stackHeader ? HorizontalAlignment.Left : HorizontalAlignment.Right;
            SpeedPathBox.Margin = stackHeader ? new Thickness(0, 10, 0, 0) : new Thickness(0);
        }

        bool stackDial = width < 740;
        if (_lastStackDial != stackDial)
        {
            _lastStackDial = stackDial;
            DialCol.Width = stackDial ? new GridLength(1, GridUnitType.Star) : GridLength.Auto;
            DialGapCol.Width = new GridLength(stackDial ? 0 : 28);
            FactsCol.Width = stackDial ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            DialGapRow.Height = new GridLength(stackDial ? 14 : 0);
            Grid.SetRow(FactsPanel, stackDial ? 2 : 0);
            Grid.SetColumn(FactsPanel, stackDial ? 0 : 2);
            Grid.SetColumnSpan(FactsPanel, stackDial ? 3 : 1);
        }

        bool narrow = width < NarrowBelow;
        if (_lastNarrow == narrow)
            return;
        _lastNarrow = narrow;

        BottomGap.Width = new GridLength(narrow ? 0 : 12);
        BottomSide.Width = new GridLength(narrow ? 0 : 300);

        Grid.SetColumn(VerdictCard, narrow ? 0 : 2);
        Grid.SetRow(VerdictCard, narrow ? 1 : 0);
        VerdictCard.Margin = new Thickness(0, narrow ? 12 : 0, 0, 0);
    }

    /// <summary>
    /// Имя сервера без флага: WPF знаки флагов не рисует, и в строке они
    /// выходят двумя буквами («ᴇᴇ Эстония»).
    /// </summary>
    private static string? ExitName(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return null;

        var (_, name) = CountryTag.Split(tag);

        return name.Length > 0 ? name : tag;
    }

    /// <summary>
    /// Дуга, отметки шкалы и стрелка.
    /// </summary>
    private void DrawDial()
    {
        var track = new Path
        {
            StrokeThickness = Thickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            Data = Arc(SpeedGauge.StartAngle, SpeedGauge.StartAngle + SpeedGauge.Sweep),
        };

        // Приглушённый текст вполсилы, а не цвет поверхности: в теме со стеклом
        // поверхности прозрачны, и дуга цвета Raised терялась на картинке
        // (снимок на теме владельца, 30.09).
        track.SetResourceReference(Shape.StrokeProperty, "Muted");
        track.Opacity = 0.28;
        Dial.Children.Add(track);

        _value.SetResourceReference(DialArc.StrokeProperty, "Accent");
        Dial.Children.Add(_value);

        for (int i = 0; i < SpeedGauge.Marks.Count; i++)
        {
            double angle = SpeedGauge.StartAngle + SpeedGauge.Sweep * i / (SpeedGauge.Marks.Count - 1);
            var at = SpeedGauge.At(Centre, Radius - 27, angle);

            var label = new TextBlock
            {
                Text = $"{SpeedGauge.Marks[i]:0}",
                Width = 44,
                TextAlignment = TextAlignment.Center,
                Style = (Style)FindResource("Caption"),
            };

            Canvas.SetLeft(label, at.X - 22);
            Canvas.SetTop(label, at.Y - 8);
            Dial.Children.Add(label);
        }

        var needle = new Polygon
        {
            Points =
            [
                new Point(Centre.X, Centre.Y - (Radius - 42)),
                new Point(Centre.X - 3.5, Centre.Y),
                new Point(Centre.X + 3.5, Centre.Y),
            ],
            RenderTransform = _needle,
            Opacity = 0.9,
        };

        needle.SetResourceReference(Shape.FillProperty, "Text");
        Dial.Children.Add(needle);

        var hub = new Ellipse { Width = 13, Height = 13 };

        hub.SetResourceReference(Shape.FillProperty, "Text");
        Canvas.SetLeft(hub, Centre.X - 6.5);
        Canvas.SetTop(hub, Centre.Y - 6.5);
        Dial.Children.Add(hub);
    }

    /// <summary>Дуга шкалы от угла до угла; пустая — ничего.</summary>
    internal static Geometry Arc(double from, double to)
    {
        if (to - from < 0.5)
            return Geometry.Empty;

        var geometry = new StreamGeometry();
        using (var g = geometry.Open())
        {
            g.BeginFigure(SpeedGauge.At(Centre, Radius, from), isFilled: false, isClosed: false);
            g.ArcTo(
                SpeedGauge.At(Centre, Radius, to),
                new Size(Radius, Radius),
                rotationAngle: 0,
                isLargeArc: to - from > 180,
                SweepDirection.Clockwise,
                isStroked: true,
                isSmoothJoin: false);
        }

        geometry.Freeze();
        return geometry;
    }

    /// <summary>
    /// Велит стрелке идти к показанию.
    /// </summary>
    /// <remarks>
    /// Подписка на кадры — только пока стрелка идёт. Первая версия держала
    /// её всё время, пока раздел открыт, и окно из-за этого отрисовывалось
    /// без остановки: сторож подвисаний у владельца 30.09 писал «поток окна
    /// был занят 300–700 мс, раздел «Замер скорости»» каждые несколько секунд,
    /// при нуле процессорного времени, — и на простое, без всякого замера.
    /// </remarks>
    private void Move(double target)
    {
        _target = target;

        if (!Motion.Enabled)
        {
            StopFrames();
            _shown = target;
            double angle = SpeedGauge.Angle(_shown);
            _needle.Angle = angle;
            _value.Angle = angle;
            return;
        }

        if (!_seen || _moving || _target == _shown)
            return;

        _moving = true;
        _lastFrameAt = null;
        CompositionTarget.Rendering += OnFrame;
    }

    private void StopFrames()
    {
        if (!_moving)
            return;

        _moving = false;
        _lastFrameAt = null;
        CompositionTarget.Rendering -= OnFrame;
    }

    /// <summary>
    /// Стрелка догоняет показание: показания приходят раз в 150 мс, и без
    /// этого она шла бы рывками.
    /// </summary>
    private void OnFrame(object? sender, EventArgs e)
    {
        double factor = 0.16;

        if (e is RenderingEventArgs frame)
        {
            var at = frame.RenderingTime;
            if (_lastFrameAt is { } prev)
            {
                double dt = (at - prev).TotalSeconds;
                if (dt <= 0)
                    return;

                // Шаг по времени кадра: на 60 Гц даёт те же ~0.16, на 144/240 Гц
                // скорость стрелки не ускоряется в разы; масштабируется скоростью анимаций.
                factor = 1 - Math.Exp(-10.5 * Motion.Speed * Math.Min(dt, 0.1));
            }

            _lastFrameAt = at;
        }

        double next = Motion.Enabled ? _shown + (_target - _shown) * factor : _target;
        double targetAngle = SpeedGauge.Angle(_target);
        double nextAngle = SpeedGauge.Angle(next);

        if (Math.Abs(next - _target) < 0.05 || Math.Abs(nextAngle - targetAngle) < 0.15)
        {
            next = _target;
            nextAngle = targetAngle;
        }

        _shown = next;
        _needle.Angle = nextAngle;
        _value.Angle = nextAngle;

        // Дошла — кадры больше не нужны.
        if (_shown == _target)
            StopFrames();
    }

    /// <summary>
    /// Дуга шкалы на дочернем <see cref="DrawingVisual"/> без <see cref="Path.DataProperty"/>
    /// и без <see cref="UIElement.InvalidateVisual"/>: не поднимает <c>Measure</c>, <c>Arrange</c>
    /// и глобальный <c>LayoutUpdated</c> на каждом кадре замера скорости.
    /// </summary>
    private sealed class DialArc : FrameworkElement
    {
        public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(
            nameof(Stroke), typeof(Brush), typeof(DialArc),
            new FrameworkPropertyMetadata(null, OnStrokeChanged));

        private readonly DrawingVisual _visual = new();
        private double _angle = SpeedGauge.StartAngle;
        private Pen? _pen;

        public DialArc()
        {
            IsHitTestVisible = false;
            AddVisualChild(_visual);
        }

        protected override int VisualChildrenCount => 1;

        protected override Visual GetVisualChild(int index) =>
            index == 0 ? _visual : throw new ArgumentOutOfRangeException(nameof(index));

        public Brush? Stroke
        {
            get => (Brush?)GetValue(StrokeProperty);
            set => SetValue(StrokeProperty, value);
        }

        public double Angle
        {
            get => _angle;
            set
            {
                if (Math.Abs(_angle - value) < 0.05)
                    return;

                _angle = value;
                Draw();
            }
        }

        private static void OnStrokeChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var arc = (DialArc)d;
            if (e.NewValue is Brush brush)
            {
                var pen = new Pen(brush, Thickness)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                };
                if (pen.CanFreeze)
                    pen.Freeze();
                arc._pen = pen;
            }
            else
            {
                arc._pen = null;
            }

            arc.Draw();
        }

        private void Draw()
        {
            using var dc = _visual.RenderOpen();
            if (_pen is null || _angle - SpeedGauge.StartAngle < 0.5)
                return;

            dc.DrawGeometry(null, _pen, Arc(SpeedGauge.StartAngle, _angle));
        }
    }
}
