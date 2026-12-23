using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>
/// Панель результатов проверки сторонних ресурсов страницы (<see cref="PageResourcesReport"/>):
/// показывает проблемные домены с кнопками «Починить» и «Починить все».
/// </summary>
public partial class ResourceScanPanel : UserControl
{
    private readonly ObservableCollection<ResourceItemRow> _rows = [];
    private PageResourcesReport? _report;
    private CancellationTokenSource? _fixing;

    /// <summary>Вызывается после того, как для одного из сторонних доменов записан маршрут или пин.</summary>
    public event Action<SiteFixResult>? Fixed;

    public ResourceScanPanel()
    {
        InitializeComponent();
        List.ItemsSource = _rows;
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>Прячет панель и отменяет идущую починку.</summary>
    public void Clear()
    {
        Cancel();
        _report = null;
        _rows.Clear();
        SpinGlyph.Visibility = Visibility.Collapsed;
        SummaryText.Visibility = Visibility.Collapsed;
        FixAllButton.Visibility = Visibility.Collapsed;
        List.Visibility = Visibility.Collapsed;
        OtherOkText.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Collapsed;
    }

    /// <summary>Показывает состояние загрузки, пока сканируются ресурсы страницы.</summary>
    public void Start(string message)
    {
        Cancel();
        _report = null;
        _rows.Clear();

        SpinGlyph.Visibility = Visibility.Visible;
        HeaderText.Text = message;
        SummaryText.Visibility = Visibility.Collapsed;
        FixAllButton.Visibility = Visibility.Collapsed;
        List.Visibility = Visibility.Collapsed;
        OtherOkText.Visibility = Visibility.Collapsed;
        Visibility = Visibility.Visible;
    }

    /// <summary>Обновляет строку хода во время сканирования.</summary>
    public void Now(string message)
    {
        if (Visibility == Visibility.Visible && _report is null)
            HeaderText.Text = message;
    }

    /// <summary>Показывает готовый отчёт проверки сторонних ресурсов; <c>null</c> прячет панель.</summary>
    public void Show(PageResourcesReport? report)
    {
        if (report is null)
        {
            Clear();
            return;
        }

        Cancel();
        _report = report;
        RenderReport(report);
    }

    /// <summary>Отменяет идущую починку сторонних ресурсов.</summary>
    public void Cancel()
    {
        // Только отмена: Dispose() выполняет FixRowsAsync в своём finally,
        // чтобы параллельный await не получил ObjectDisposedException.
        try { Interlocked.Exchange(ref _fixing, null)?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Themes.Changed -= OnThemeChanged;
        Themes.Changed += OnThemeChanged;

        if (_report is { } report)
            RenderReport(report);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Themes.Changed -= OnThemeChanged;
        Cancel();
    }

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        foreach (var row in _rows)
        {
            row.Dot = Brush(row.DotKey);
            row.StatusInk = Brush(row.StatusKey);
        }
    }

    private void RenderReport(PageResourcesReport report)
    {
        SpinGlyph.Visibility = Visibility.Collapsed;
        _rows.Clear();

        if (report.PageError is { Length: > 0 } error)
        {
            HeaderText.Text = "Ресурсы страницы не проверены";
            SummaryText.Text = error;
            SummaryText.Visibility = Visibility.Visible;
            FixAllButton.Visibility = Visibility.Collapsed;
            List.Visibility = Visibility.Collapsed;
            OtherOkText.Visibility = Visibility.Collapsed;
            Visibility = Visibility.Visible;
            return;
        }

        if (report.Items.Count == 0)
        {
            HeaderText.Text = "Сторонних ресурсов на странице не найдено";
            SummaryText.Text = report.SkippedTrackers > 0
                ? $"Пропущено счётчиков и рекламы: {report.SkippedTrackers}."
                : string.Empty;
            SummaryText.Visibility = SummaryText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            FixAllButton.Visibility = Visibility.Collapsed;
            List.Visibility = Visibility.Collapsed;
            OtherOkText.Visibility = Visibility.Collapsed;
            Visibility = Visibility.Visible;
            return;
        }

        var broken = report.Broken;
        var notes = new List<string>(2);
        if (report.TotalFound > report.Items.Count)
            notes.Add($"проверены первые {report.Items.Count} из {report.TotalFound} по важности");
        if (report.SkippedTrackers > 0)
            notes.Add($"пропущено счётчиков и рекламы: {report.SkippedTrackers}");

        SummaryText.Text = notes.Count > 0 ? string.Join(" · ", notes) : string.Empty;
        SummaryText.Visibility = SummaryText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (broken.Count > 0)
        {
            var verb = broken.Count % 10 == 1 && broken.Count % 100 != 11 ? "не грузится" : "не грузятся";
            HeaderText.Text = $"Сторонние ресурсы · {verb} {broken.Count} из {report.Items.Count}";

            foreach (var item in broken)
                _rows.Add(BuildRow(item));

            var okHosts = report.Items.Where(i => !i.Broken).Select(i => i.Host).ToList();
            if (okHosts.Count > 0)
            {
                var preview = string.Join(", ", okHosts.Take(4)) + (okHosts.Count > 4 ? "…" : string.Empty);
                OtherOkText.Text = $"Доступны ({okHosts.Count}): {preview}";
                OtherOkText.Visibility = Visibility.Visible;
            }
            else
            {
                OtherOkText.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            HeaderText.Text = $"Сторонние ресурсы · все доступны ({report.Items.Count})";

            foreach (var item in report.Items.Take(6))
                _rows.Add(BuildRow(item));

            OtherOkText.Text = report.Items.Count > 6
                ? $"И ещё {report.Items.Count - 6} доступны."
                : string.Empty;
            OtherOkText.Visibility = OtherOkText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        List.Visibility = _rows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateFixAllButton();
        Visibility = Visibility.Visible;
    }

    private ResourceItemRow BuildRow(PageResourceCheck item)
    {
        var toneKey = !item.Broken
            ? "Accent"
            : item.Report.Reach switch
            {
                Reach.Open => "Accent",
                Reach.Limited => "Warn",
                Reach.Closed => "Danger",
                _ => "Muted",
            };

        var verdict = !item.Broken
            ? (item.Report.Kind == BlockKind.Forbidden ? "доступен (корень 403)" : "доступен")
            : item.Report.Describe();

        var countNote = item.Occurrences > 1 ? $" ({item.Occurrences})" : string.Empty;
        var status = $"{item.KindLabel}{countNote} · {verdict}";
        var tip = item.Report.Why is { Length: > 0 } why
            ? $"{item.Host}: {verdict} — {why}"
            : $"{item.Host}: {verdict}";

        var statusKey = item.Broken ? toneKey : "Muted";
        return new ResourceItemRow
        {
            Host = item.Host,
            DotKey = toneKey,
            StatusKey = statusKey,
            Dot = Brush(toneKey),
            Status = status,
            StatusInk = Brush(statusKey),
            Tip = tip,
            CanFix = item.Broken,
            ActionShown = item.Broken ? Visibility.Visible : Visibility.Collapsed,
        };
    }

    private async void OnFixOne(object sender, RoutedEventArgs e)
    {
        if (_fixing is not null || sender is not FrameworkElement { DataContext: ResourceItemRow row } || !row.CanFix)
            return;

        try
        {
            await FixRowsAsync([row]);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                SummaryText.Text = "Не удалось починить ресурс: " + ex.GetBaseException().Message;
                SummaryText.Visibility = Visibility.Visible;
            }
        }
    }

    private async void OnFixAll(object sender, RoutedEventArgs e)
    {
        if (_fixing is not null)
            return;

        var pending = _rows.Where(r => r.CanFix).ToList();
        if (pending.Count == 0)
            return;

        try
        {
            await FixRowsAsync(pending);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                SummaryText.Text = "Не удалось починить ресурсы: " + ex.GetBaseException().Message;
                SummaryText.Visibility = Visibility.Visible;
            }
        }
    }

    private async Task FixRowsAsync(IReadOnlyList<ResourceItemRow> targets)
    {
        var cts = new CancellationTokenSource();
        _fixing = cts;
        var token = cts.Token;

        SetButtonsEnabled(false);
        FixAllButton.Content = targets.Count > 1 ? "Чиню…" : "Починить все";

        try
        {
            foreach (var row in targets)
            {
                if (token.IsCancellationRequested || !IsLoaded)
                    break;

                row.ActionLabel = "Чиню…";
                row.Status = "Подбираю маршрут…";
                SetStatusInk(row, "Muted");

                var progress = new Progress<string>(text =>
                {
                    if (IsLoaded && !token.IsCancellationRequested)
                        row.Status = text;
                });

                try
                {
                    // checkResources: false — сторонний CDN/картинку рекурсивно как HTML не сканируем.
                    var result = await Task.Run(
                        () => SiteFixer.FixAsync(row.Host, progress, token, stepDone: null, checkResources: false),
                        token);

                    if (token.IsCancellationRequested || !IsLoaded)
                        break;

                    ApplyFixResult(row, result);

                    Journal.Write("ресурсы страницы", $"{row.Host}: "
                        + string.Join("; ", result.Steps.Select(s => $"{s.Path} — {(s.Works ? "да" : "нет")}, {s.Detail}"))
                        + result.Outcome());

                    if (result.Applied is not null || result.Pinned is not null)
                        Fixed?.Invoke(result);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    row.Status = "Ошибка: " + ex.GetBaseException().Message;
                    SetStatusInk(row, "Warn");
                    row.ActionLabel = "Повторить";
                }
            }
        }
        finally
        {
            Interlocked.CompareExchange(ref _fixing, null, cts);
            cts.Dispose();

            if (IsLoaded)
            {
                SetButtonsEnabled(true);
                FixAllButton.Content = "Починить все";
                UpdateFixAllButton();
            }
        }
    }

    private void ApplyFixResult(ResourceItemRow row, SiteFixResult result)
    {
        if (result.Applied is { } applied)
        {
            var suffix = result.NeedsRestart ? " — после перезапуска" : " (действует сразу)";
            row.CanFix = false;
            row.ActionShown = Visibility.Collapsed;
            SetTone(row, "Accent", "Accent");
            row.Status = result.Special switch
            {
                RouteSpecial.ServicePin => result.Recipe is { } pinRecipe
                    ? $"Записан пин сервиса + десинк ({pinRecipe})" + suffix
                    : "Записан пин сервиса" + suffix,
                RouteSpecial.RelayPin => string.IsNullOrWhiteSpace(result.PinSource)
                    ? "Записан пин посредника" + suffix
                    : $"Записан пин посредника ({result.PinSource})" + suffix,
                _ when result.Dns is { Length: > 0 } && applied == RoutingMode.Desync => result.Recipe is { } dnsRecipe
                    ? $"Записан DNS «{result.DnsLabel ?? result.Dns}» + десинк ({dnsRecipe})" + suffix
                    : $"Записан DNS «{result.DnsLabel ?? result.Dns}» + десинк" + suffix,
                _ when result.Dns is { Length: > 0 } => $"Записан DNS «{result.DnsLabel ?? result.Dns}»" + suffix,
                _ => applied switch
                {
                    RoutingMode.Direct => "Записан маршрут «напрямую»" + suffix,
                    RoutingMode.Desync => result.Recipe is { } r
                        ? $"Записан «десинк» ({r})" + suffix
                        : "Записан «десинк»" + suffix,
                    RoutingMode.Proxy => "Записан «через VPN»" + suffix,
                    _ => "Маршрут записан",
                },
            };
            return;
        }

        if (result.Dns is { Length: > 0 })
        {
            SetTone(row, "Warn", "Warn");
            row.Status = result.Advice is { Length: > 0 } advice
                ? advice
                : $"Открывается с DNS «{result.DnsLabel ?? result.Dns}» — включите DNS-движок";
            row.ActionLabel = "Повторить";
            return;
        }

        if (result.Pinned is { } spare)
        {
            row.CanFix = false;
            row.ActionShown = Visibility.Collapsed;
            SetTone(row, "Accent", "Accent");
            row.Status = $"Прибит к запасному адресу Cloudflare {spare}";
            return;
        }

        if (result.Ours is { } section)
        {
            SetTone(row, "Warn", "Warn");
            row.Status = $"Закрывает наш десинк ({section})";
            row.ActionLabel = "Повторить";
            return;
        }

        var lastReportStep = result.Steps.LastOrDefault(s => s.Report is not null);
        if (lastReportStep is { Works: true })
        {
            row.CanFix = false;
            row.ActionShown = Visibility.Collapsed;
            SetTone(row, "Accent", "Muted");
            row.Status = result.Steps.Count > 1 && !string.IsNullOrWhiteSpace(result.Summary)
                ? result.Summary
                : "Уже открывается";
            return;
        }

        if (result.Steps.Count == 0 && !string.IsNullOrWhiteSpace(result.Summary))
        {
            SetTone(row, "Warn", "Warn");
            row.Status = result.Summary;
            row.ActionLabel = "Повторить";
            return;
        }

        SetTone(row, "Danger", "Danger");
        row.Status = result.Advice is { Length: > 0 } adviceText
            ? adviceText
            : !string.IsNullOrWhiteSpace(result.Summary)
                ? result.Summary
                : "Не открылся ни одним путём";
        row.ActionLabel = "Повторить";
    }

    private void SetTone(ResourceItemRow row, string dotKey, string statusKey)
    {
        row.DotKey = dotKey;
        row.Dot = Brush(dotKey);
        SetStatusInk(row, statusKey);
    }

    private void SetStatusInk(ResourceItemRow row, string statusKey)
    {
        row.StatusKey = statusKey;
        row.StatusInk = Brush(statusKey);
    }

    private void SetButtonsEnabled(bool enabled)
    {
        FixAllButton.IsEnabled = enabled;
        foreach (var row in _rows)
            row.ActionEnabled = enabled;
    }

    private void UpdateFixAllButton()
    {
        int remaining = _rows.Count(r => r.CanFix);
        FixAllButton.Visibility = remaining >= 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private Brush Brush(string key) => TryFindResource(key) as Brush ?? Brushes.Gray;
}

/// <summary>Одна строка стороннего ресурса в <see cref="ResourceScanPanel"/>.</summary>
public sealed class ResourceItemRow : INotifyPropertyChanged
{
    private Brush _dot = Brushes.Gray;
    private string _status = string.Empty;
    private Brush _statusInk = Brushes.Gray;
    private string _actionLabel = "Починить";
    private bool _actionEnabled = true;
    private Visibility _actionShown = Visibility.Collapsed;

    public required string Host { get; init; }

    public required string Tip { get; init; }

    public bool CanFix { get; set; }

    internal string DotKey { get; set; } = "Muted";

    internal string StatusKey { get; set; } = "Muted";

    public Brush Dot
    {
        get => _dot;
        set => Set(ref _dot, value);
    }

    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    public Brush StatusInk
    {
        get => _statusInk;
        set => Set(ref _statusInk, value);
    }

    public string ActionLabel
    {
        get => _actionLabel;
        set => Set(ref _actionLabel, value);
    }

    public bool ActionEnabled
    {
        get => _actionEnabled;
        set => Set(ref _actionEnabled, value);
    }

    public Visibility ActionShown
    {
        get => _actionShown;
        set => Set(ref _actionShown, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
