using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;

namespace NetZapret.Gui.Views;

/// <summary>
/// Журналы движков.
/// </summary>
/// <remarks>
/// <para>
/// Не свалка, а источник. Именно журнал sing-box ответил на вопрос, который
/// мы разбирали неделю: имя он разобрал верно — значит рукопожатие дошло
/// целым и десинк его не портил, — а выход, через который шло, оказался
/// не тем, что назван в шапке отчёта.
/// </para>
/// <para>
/// Читается хвост: журнал вырастает до мегабайтов за сутки, а занимает нас
/// то, что было сейчас.
/// </para>
/// </remarks>
public partial class LogView : UserControl, IConfigRefreshable
{
    void IConfigRefreshable.RefreshFromConfig()
    {
        _ = Task.Run(() =>
        {
            bool enabled = true;
            try
            {
                enabled = Core.AppSettings.Load(Core.AppSettings.DefaultPath).LogsEnabled;
            }
            catch (Exception)
            {
            }

            _ = Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded)
                    return;

                LogsSwitch.IsChecked = enabled;
                Reload();
            });
        });
    }
    /// <summary>Сколько последних строк показывать.</summary>
    private const int Tail = 600;

    private static readonly Regex AnsiEscape = new(@"\x1B\[[0-9;]*m", RegexOptions.Compiled);

    private bool _errorsOnly;
    private int _reloadGen;
    private string[] _loadedLines = [];
    private string? _loadedPath;
    private double _loadedSizeKb;
    private bool _loadedScrollEnd = true;
    private bool _loadedIsDnsDebug;
    private bool _loadedExists;
    private CancellationTokenSource? _copyFeedbackCts;

    public LogView()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            try
            {
                LogsSwitch.IsChecked = Core.AppSettings.Load(Core.AppSettings.DefaultPath).LogsEnabled;
            }
            catch (Exception)
            {
                LogsSwitch.IsChecked = true;
            }
            Reload();
        };

        Unloaded += (_, _) =>
        {
            _reloadGen++;
            Interlocked.Exchange(ref _copyFeedbackCts, null)?.Cancel();
        };
    }

    /// <summary>«Вести журнал» — записать и предложить перезапуск: движки читают её при запуске.</summary>
    private void OnLogsSwitch(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = Core.AppSettings.Load(Core.AppSettings.DefaultPath);
            var next = settings with { LogsEnabled = LogsSwitch.IsChecked == true };

            next.Save(Core.AppSettings.DefaultPath);
            this.Offer(next.LogsEnabled ? "Журнал включён" : "Журнал выключен");

            // В отдельном LogWindow нет плашки MainWindow — даём заметный отклик прямо здесь.
            if (Window.GetWindow(this) is not MainWindow)
            {
                Status.Text = next.LogsEnabled
                    ? "Ведение журнала включено — заработает после перезапуска движков."
                    : "Ведение журнала выключено — применится после перезапуска движков.";
            }
        }
        catch (Exception ex)
        {
            LogsSwitch.IsChecked = !LogsSwitch.IsChecked;
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
        }
    }

    private const int DnsDebugSourceIndex = 5;

    internal static string? SourcePath(int source) => source switch
    {
        0 => System.IO.Path.Combine("runtime", "sing-box.log"),
        1 => System.IO.Path.Combine("runtime", "winws2.log"),
        2 => System.IO.Path.Combine("runtime", "supervisor.log"),
        3 => System.IO.Path.Combine("logs", "gui.log"),
        4 => NetZapret.Supervisor.SiteFixer.LogPath,
        DnsDebugSourceIndex => null,
        6 => NetZapret.Zapret.WinwsOptimizer.DefaultReportPath,
        7 => NetZapret.Proxy.PinRefresh.LogPath,
        8 => NetZapret.Supervisor.YoutubeTuneLog.DefaultPath,
        9 => NetZapret.Supervisor.DiscordTuneLog.DefaultPath,
        10 => System.IO.Path.Combine("runtime", "tg-ws-proxy.log"),
        11 => System.IO.Path.Combine("runtime", "dnscrypt-proxy.log"),
        _ => Core.Updates.UpdateInstaller.LogFile,
    };

    /// <summary>Выделяет строки ошибок и предупреждений как в англоязычных логах движков, так и в русских журналах NetZapret.</summary>
    internal static bool IsErrorLine(string line) =>
        line.Contains("ERROR", StringComparison.OrdinalIgnoreCase)
        || line.Contains("FATAL", StringComparison.OrdinalIgnoreCase)
        || line.Contains("WARN", StringComparison.OrdinalIgnoreCase)
        || line.Contains("ошибк", StringComparison.OrdinalIgnoreCase)
        || line.Contains("сбой", StringComparison.OrdinalIgnoreCase)
        || line.Contains("Предупреждение", StringComparison.OrdinalIgnoreCase)
        || line.Contains("[нет]", StringComparison.OrdinalIgnoreCase)
        || line.Contains("NZ-", StringComparison.Ordinal);

    private async void Reload()
    {
        int gen = ++_reloadGen;
        int sourceIndex = Source.SelectedIndex;
        var path = SourcePath(sourceIndex);

        try
        {
            var result = await Task.Run<(bool Exists, string[] Lines, double SizeKb, bool ScrollEnd, bool IsDnsDebug)>(() =>
            {
                if (sourceIndex == DnsDebugSourceIndex)
                {
                    var settings = Core.AppSettings.Load(Core.AppSettings.DefaultPath);
                    var state = NetZapret.Supervisor.SupervisorState.Load(NetZapret.Supervisor.SupervisorState.DefaultPath);
                    var report = NetZapret.Supervisor.DnsDebugReport.Build(settings, state, root: null, singBoxJson: null, machine: true);
                    var rawLines = report.Replace("\r", string.Empty).Split('\n');
                    var kb = System.Text.Encoding.UTF8.GetByteCount(report) / 1024.0;
                    return (true, rawLines, kb, false, true);
                }

                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return (false, [], 0, true, false);

                var raw = ReadTail(path, Tail);
                var lines = raw.Select(Strip).ToArray();
                var size = new FileInfo(path).Length / 1024.0;
                return (true, lines, size, true, false);
            });

            if (gen != _reloadGen || !IsLoaded)
                return;

            _loadedExists = result.Exists;
            _loadedPath = path;
            _loadedLines = result.Lines;
            _loadedSizeKb = result.SizeKb;
            _loadedScrollEnd = result.ScrollEnd;
            _loadedIsDnsDebug = result.IsDnsDebug;

            OpenFileButton.IsEnabled = result.Exists && !result.IsDnsDebug && !string.IsNullOrWhiteSpace(path);
            ApplyViewFilter();
        }
        catch (Exception ex)
        {
            if (gen == _reloadGen && IsLoaded)
                Status.Text = "Журнал не читается: " + ex.GetBaseException().Message;
        }
    }

    private void ApplyViewFilter()
    {
        if (!_loadedExists)
        {
            Text.Text = string.Empty;
            CopyButton.IsEnabled = false;
            Status.Text = $"Журнала нет: {_loadedPath}. Он появится после соответствующего запуска или проверки.";
            return;
        }

        var query = SearchBox.Text.Trim();
        IEnumerable<string> filtered = _loadedLines;

        if (_errorsOnly)
            filtered = filtered.Where(IsErrorLine);

        if (query.Length > 0)
            filtered = filtered.Where(line => line.Contains(query, StringComparison.OrdinalIgnoreCase));

        var shown = filtered.ToList();
        Text.Text = string.Join('\n', shown);
        CopyButton.IsEnabled = shown.Count > 0;

        var filterNote = query.Length > 0 ? $" по фильтру «{query}»" : string.Empty;

        if (_loadedIsDnsDebug)
        {
            Status.Text = $"Живая сводка DNS (Split-DNS, без секретов) — {shown.Count} строк"
                + (_errorsOnly ? " с предупреждениями" : string.Empty)
                + filterNote + ".";
        }
        else
        {
            Status.Text = $"{_loadedPath} — {_loadedSizeKb:N0} КБ, показаны последние {shown.Count} строк"
                + (_errorsOnly ? " с ошибками" : string.Empty)
                + filterNote + ".";
        }

        if (_loadedScrollEnd && query.Length == 0)
            Text.ScrollToEnd();
        else
            Text.ScrollToHome();
    }

    /// <summary>
    /// Последние строки файла, который движок держит открытым.
    /// </summary>
    /// <remarks>
    /// Общий доступ обязателен: без него чтение отказывало бы всегда — то есть
    /// ровно тогда, когда журнал и нужен, при работающем движке. Для больших
    /// файлов читаем с конца, расширяя окно при необходимости, чтобы не
    /// сканировать десятки мегабайт от начала.
    /// </remarks>
    private static string[] ReadTail(string path, int count)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        long length = stream.Length;

        if (length == 0 || count <= 0)
            return [];

        long window = Math.Min(length, 256 * 1024);

        while (true)
        {
            long start = Math.Max(0, length - window);
            stream.Seek(start, SeekOrigin.Begin);

            using var reader = new StreamReader(stream, leaveOpen: true);

            // Если встали не с начала файла, первая строка может быть оборвана посередине.
            if (start > 0)
                _ = reader.ReadLine();

            var ring = new string[count];
            int written = 0;

            while (reader.ReadLine() is { } line)
                ring[written++ % count] = line;

            if (written >= count || start == 0)
            {
                if (written <= count)
                    return ring[..written];

                var ordered = new string[count];
                for (int i = 0; i < count; i++)
                    ordered[i] = ring[(written + i) % count];
                return ordered;
            }

            window = Math.Min(length, window * 2);
        }
    }

    /// <summary>
    /// Снимает управляющие последовательности цвета.
    /// </summary>
    /// <remarks>
    /// Движок красит вывод даже при записи в файл, и без очистки строка
    /// приходит с ESC[31m посреди слова.
    /// </remarks>
    private static string Strip(string line) =>
        AnsiEscape.Replace(line, string.Empty);

    private void OnReload(object sender, RoutedEventArgs e) => Reload();

    private void OnSource(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded)
            Reload();
    }

    private void OnFilter(object sender, RoutedEventArgs e)
    {
        bool next = ErrorsOnlyTab.IsChecked == true;
        if (_errorsOnly == next)
            return;

        _errorsOnly = next;
        ApplyViewFilter();
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded)
            ApplyViewFilter();
    }

    private void OnWrapToggle(object sender, RoutedEventArgs e)
    {
        bool wrap = WrapToggle.IsChecked == true;
        Text.TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        Text.HorizontalScrollBarVisibility = wrap ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto;
    }

    private async void OnCopy(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(Text.Text))
            return;

        try
        {
            Clipboard.SetText(Text.Text);
            var cts = new CancellationTokenSource();
            Interlocked.Exchange(ref _copyFeedbackCts, cts)?.Cancel();
            CopyButton.Content = "Скопировано";
            await Task.Delay(2000, cts.Token);
            if (IsLoaded && ReferenceEquals(_copyFeedbackCts, cts))
                CopyButton.Content = "Копировать";
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось скопировать: " + ex.GetBaseException().Message;
        }
    }

    private void OnOpenFile(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_loadedPath) || !File.Exists(_loadedPath))
            return;

        ShellOpen.Open(_loadedPath, this,
            ex => Status.Text = "Не удалось открыть файл: " + ex.GetBaseException().Message);
    }

    private bool? _narrowHeader;

    private void OnPageSize(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0)
            return;

        bool narrow = e.NewSize.Width < 780;
        if (_narrowHeader == narrow)
            return;

        _narrowHeader = narrow;
        HeaderControlsCol.Width = narrow ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(HeaderControls, narrow ? 1 : 0);
        Grid.SetColumn(HeaderControls, narrow ? 0 : 1);
        Grid.SetColumnSpan(HeaderControls, narrow ? 2 : 1);
        HeaderControls.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Right;
        HeaderControls.Margin = narrow ? new Thickness(0, 10, 0, 0) : new Thickness(0);
    }
}
