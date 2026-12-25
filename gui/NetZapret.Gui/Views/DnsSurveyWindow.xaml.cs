using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Proxy;

namespace NetZapret.Gui.Views;

/// <summary>Итог обзора резолверов, передаваемый вкладке DNS.</summary>
public sealed record DnsSurveyFinished(
    IReadOnlyList<DnsSurveyRow> Rows,
    IReadOnlyList<DnsCryptLatency> Crypt,
    string Status,
    DateTime At,
    IReadOnlyDictionary<string, ResolverVerdict>? Verdicts,
    bool Cancelled);

/// <summary>
/// Обзор DNS-резолверов отдельным окном: задержки DoH/DoT/UDP, реальный резолвер и подмена.
/// </summary>
/// <remarks>
/// Одно на программу, как <see cref="LogWindow"/>: повторный клик «Проверить» или «Таблица»
/// поднимает уже открытое окно, а не плодит параллельные прогоны.
/// </remarks>
public partial class DnsSurveyWindow : Window
{
    private const int SurveyBatch = 12;

    private static DnsSurveyWindow? _open;

    private CancellationTokenSource? _work;
    private int _fillGen;
    private bool _closed;
    private ObservableCollection<SurveyRow>? _rows;
    private ICollectionView? _rowsView;
    private string _query = string.Empty;

    /// <summary>Текущее открытое окно обзора, если есть.</summary>
    public static DnsSurveyWindow? Current => _open;

    /// <summary>Идёт ли сейчас замер резолверов.</summary>
    public bool IsRunning => _work is not null;

    /// <summary>Старт нового обзора.</summary>
    public event Action? Started;

    /// <summary>Пришёл ответ очередного провайдера.</summary>
    public event Action<DnsSurveyRow>? RowMeasured;

    /// <summary>Пришёл замер режима dnscrypt-proxy.</summary>
    public event Action<DnsCryptLatency>? CryptMeasured;

    /// <summary>Обзор завершён (или остановлен с частичными результатами).</summary>
    public event Action<DnsSurveyFinished>? Finished;

    /// <summary>Обзор оборвался ошибкой.</summary>
    public event Action<string>? Failed;

    /// <summary>Пользователь кликнул строку таблицы, чтобы выбрать резолвера для DNS движка.</summary>
    public event Action<DnsProvider>? ResolverChosen;

    public DnsSurveyWindow()
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        StatusText.Text = "Нажмите «Проверить», чтобы замерить резолверы мимо туннеля.";

        Loaded += (_, _) =>
        {
            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;
        };

        Closed += (_, _) =>
        {
            _closed = true;
            _fillGen++;
            Themes.Changed -= OnThemeChanged;
            CancelSafely(Interlocked.Exchange(ref _work, null));

            if (ReferenceEquals(_open, this))
                _open = null;
        };
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private void OnThemeChanged()
    {
        if (_closed || !Dispatcher.CheckAccess() || _rows is null)
            return;

        foreach (var row in _rows)
            row.RefreshTheme();
    }

    private void AttachRows(ObservableCollection<SurveyRow> collection)
    {
        _rows = collection;
        Survey.ItemsSource = collection;
        _rowsView = CollectionViewSource.GetDefaultView(collection);
        _rowsView.Filter = MatchesSearch;
        UpdateEmptyState();
    }

    private bool MatchesSearch(object item)
    {
        if (string.IsNullOrEmpty(_query) || item is not SurveyRow row)
            return true;

        return row.Name.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || row.Real.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || row.Doh.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || row.Dot.Contains(_query, StringComparison.OrdinalIgnoreCase)
            || row.Udp.Contains(_query, StringComparison.OrdinalIgnoreCase);
    }

    private void OnSearch(object sender, TextChangedEventArgs e)
    {
        _query = SearchBox.Text.Trim();
        _rowsView?.Refresh();
        UpdateEmptyState();
    }

    private void UpdateEmptyState()
    {
        if (_rows is null || _rows.Count == 0 || string.IsNullOrEmpty(_query))
        {
            EmptyText.Visibility = Visibility.Collapsed;
            return;
        }

        bool any = _rowsView is not null && !_rowsView.IsEmpty;
        EmptyText.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OnRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: SurveyRow row })
            return;

        var provider = row.Source?.Provider
            ?? DnsSurvey.All.FirstOrDefault(p => string.Equals(p.Name, row.Name, StringComparison.OrdinalIgnoreCase));

        if (provider is null || !provider.Choosable || string.IsNullOrWhiteSpace(provider.TlsAddress))
        {
            StatusText.Text = $"«{row.Name}» не подходит для выбора в DNS движка (нет адреса DoH).";
            return;
        }

        ResolverChosen?.Invoke(provider);
        StatusText.Text = $"Выбран резолвер «{provider.Name}» ({provider.TlsAddress}).";
    }

    /// <summary>
    /// Открывает окно обзора (или поднимает уже открытое).
    /// </summary>
    /// <param name="owner">Главное окно — чтобы всплывающее окно открывалось по его центру.</param>
    /// <param name="existing">Результаты прошлого обзора в этом сеансе, если уже есть.</param>
    /// <param name="existingStatus">Строка итога прошлого обзора.</param>
    /// <param name="existingAt">Время прошлого обзора.</param>
    /// <param name="startNow">Сразу запустить новый замер.</param>
    /// <param name="beforeStart">Подписка на события окна до запуска замера.</param>
    public static DnsSurveyWindow Open(
        Window? owner,
        IReadOnlyList<DnsSurveyRow>? existing,
        string? existingStatus,
        DateTime? existingAt,
        bool startNow,
        Action<DnsSurveyWindow>? beforeStart = null)
    {
        if (_open is { } shown && !shown._closed)
        {
            if (shown.WindowState == WindowState.Minimized)
                shown.WindowState = WindowState.Normal;

            beforeStart?.Invoke(shown);
            shown.Activate();

            if (startNow && !shown.IsRunning)
                shown.StartSurvey();

            return shown;
        }

        var window = new DnsSurveyWindow();

        if (owner is not null)
            window.Owner = owner;

        _open = window;
        beforeStart?.Invoke(window);

        if (!startNow && existing is { Count: > 0 })
            window.DisplaySnapshot(existing, existingStatus ?? string.Empty, existingAt);

        window.Show();

        if (startNow)
            window.StartSurvey();

        return window;
    }

    /// <summary>Показывает готовый снимок строк без запуска сети (для «Таблицы» и тестов).</summary>
    public void DisplaySnapshot(IReadOnlyList<DnsSurveyRow> rows, string status, DateTime? at)
    {
        var collection = new ObservableCollection<SurveyRow>();
        AttachRows(collection);
        StartTableFill(collection, rows.Select(SurveyRow.From).ToArray());

        StatusText.Text = at is { } when && status.Length > 0
            ? $"{status} Проверено в {when:HH:mm}."
            : status.Length > 0
                ? status
                : "Готово.";

        UpdateSummary(rows, at);
        ProgressWord.Text = rows.Count > 0 ? $"Провайдеров: {rows.Count}" : string.Empty;
        RunButton.Content = rows.Count > 0 ? "Проверить снова" : "Проверить";
        BusyBar.Visibility = Visibility.Collapsed;
        StopButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>Запускает живой обзор резолверов.</summary>
    public void StartSurvey() => _ = RunSurveyAsync();

    private void OnRun(object sender, RoutedEventArgs e) => StartSurvey();

    private void OnStop(object sender, RoutedEventArgs e) => CancelSafely(_work);

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private void StartTableFill(ObservableCollection<SurveyRow> target, SurveyRow[] planned)
    {
        int gen = ++_fillGen;
        int index = 0;

        void Step()
        {
            if (gen != _fillGen || _closed)
                return;

            int end = Math.Min(index + SurveyBatch, planned.Length);

            while (index < end)
                target.Add(planned[index++]);

            if (index < planned.Length)
                Dispatcher.BeginInvoke(Step, DispatcherPriority.Background);
        }

        Step();
    }

    private void UpdateSummary(IReadOnlyList<DnsSurveyRow> rows, DateTime? at)
    {
        if (rows.Count == 0)
        {
            SummaryText.Text = string.Empty;
            SummaryText.Visibility = Visibility.Collapsed;
            return;
        }

        int answered = rows.Count(r => r.DohMs is not null);
        int asked = rows.Count(r => r.Provider.TlsAddress is not null);
        var best = rows
            .Where(r => r.Provider.Choosable && r.DohMs is not null)
            .OrderBy(r => r.DohMs)
            .FirstOrDefault();

        var prefix = at is { } when ? $"Обзор в {when:HH:mm}: " : string.Empty;
        var bestPart = best is null
            ? "ни один годный туннелю резолвер по DoH не ответил"
            : $"быстрее всех — {best.Provider.Name} ({best.DohMs:0} мс)";

        SummaryText.Text = $"{prefix}по DoH ответили {answered} из {asked} · {bestPart}.";
        SummaryText.Visibility = Visibility.Visible;
    }

    private void SetRunningUi(bool running)
    {
        RunButton.IsEnabled = !running;
        StopButton.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        BusyBar.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task RunSurveyAsync()
    {
        using var work = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _work, work));

        var token = work.Token;
        var done = new List<DnsSurveyRow>();
        IReadOnlyList<DnsProvider> providers = [];

        SetRunningUi(running: true);
        BusyBar.IsIndeterminate = true;
        ProgressWord.Text = "Запускаю…";
        StatusText.Text = "Проверяю… Запросы идут мимо туннеля, через адаптер.";
        SummaryText.Visibility = Visibility.Collapsed;

        Started?.Invoke();

        try
        {
            var (loadedProviders, active) = await Task.Run(() =>
                (DnsSurvey.All, AppSettings.Load(AppSettings.DefaultPath).DnsCryptActive), token);

            if (!ReferenceEquals(_work, work) || _closed)
                return;

            providers = loadedProviders;

            var planned = providers.Select(SurveyRow.Waiting).ToArray();
            var rows = new ObservableCollection<SurveyRow>();
            var place = providers
                .Select((p, i) => (p, i))
                .GroupBy(x => x.p.Name, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);

            AttachRows(rows);
            StartTableFill(rows, planned);

            BusyBar.IsIndeterminate = false;
            BusyBar.Minimum = 0;
            BusyBar.Maximum = Math.Max(providers.Count, 1);
            BusyBar.Value = 0;
            ProgressWord.Text = $"0 из {providers.Count}";

            var measured = new List<DnsCryptLatency>();
            var crypt = Task.WhenAll(DnsCrypt.Modes.Select(async mode =>
            {
                try
                {
                    var result = await Task.Run(() => DnsCryptProbe.MeasureAsync(mode, mode == active, token), token);
                    lock (measured)
                        measured.Add(result);

                    if (ReferenceEquals(_work, work) && !_closed)
                        CryptMeasured?.Invoke(result);
                }
                catch (Exception)
                {
                    // Отмена обзора или сбой пробы dnscrypt-proxy не должны ронять обзор.
                }
            }));

            var progress = new Progress<DnsSurveyRow>(row =>
            {
                if (!ReferenceEquals(_work, work) || _closed)
                    return;

                if (place.TryGetValue(row.Provider.Name, out var at))
                {
                    var updated = SurveyRow.From(row);
                    planned[at] = updated;

                    if (at < rows.Count)
                        rows[at] = updated;
                }

                done.Add(row);
                BusyBar.Value = done.Count;
                ProgressWord.Text = $"{done.Count} из {providers.Count}";
                RowMeasured?.Invoke(row);
            });

            var all = await DnsSurvey.SurveyAllAsync(providers, progress, token);

            if (!ReferenceEquals(_work, work) || _closed)
                return;

            if (planned.Length == all.Count)
            {
                for (int i = 0; i < all.Count; i++)
                {
                    if (!ReferenceEquals(planned[i].Source, all[i]))
                    {
                        var updated = SurveyRow.From(all[i]);
                        planned[i] = updated;

                        if (i < rows.Count)
                            rows[i] = updated;
                    }
                }
            }
            else
            {
                var fresh = new ObservableCollection<SurveyRow>();
                AttachRows(fresh);
                StartTableFill(fresh, all.Select(SurveyRow.From).ToArray());
            }

            await crypt;

            if (!ReferenceEquals(_work, work) || _closed)
                return;

            var intercepted = all.Where(r => r.Spoofed > 0).Select(r => r.Provider.Name).ToList();
            var status = intercepted.Count == 0
                ? "Подмены по UDP не найдено."
                : $"По UDP подменяют ответы: {string.Join(", ", intercepted)}. "
                  + "Обычный DNS к ним перехвачен по дороге — пользуйтесь DoH или DoT.";
            var atNow = DateTime.Now;

            StatusText.Text = $"{status} Проверено в {atNow:HH:mm}.";
            UpdateSummary(all, atNow);
            ProgressWord.Text = $"Готово: {all.Count}";
            RunButton.Content = "Проверить снова";

            List<DnsCryptLatency> cryptSnapshot;
            lock (measured)
                cryptSnapshot = [.. measured];

            var verdicts = await Task.Run(() => ResolverVerdicts.Remember(all, atNow));

            // Снимаем признак активной работы ДО событий Finished/Failed, иначе обработчик
            // DnsView увидит IsRunning == true и оставит кнопку «Проверить» выключенной.
            FinishWorkUi(work);

            // Всегда обновляем общий снимок последнего обзора и автовыбор,
            // даже если пользователь уже ушёл со вкладки DNS в главном окне.
            DnsView.RecordSurveyOutcome(all, cryptSnapshot, status, atNow, cancelled: false, applyAutoPickWhenDetached: Finished is null);
            Finished?.Invoke(new DnsSurveyFinished(all, cryptSnapshot, status, atNow, verdicts, Cancelled: false));
        }
        catch (OperationCanceledException)
        {
            bool stillCurrent = ReferenceEquals(_work, work);

            if (stillCurrent && !_closed)
            {
                StatusText.Text = "Обзор остановлен.";
                ProgressWord.Text = done.Count > 0 ? $"Проверено {done.Count} из {providers.Count}" : string.Empty;
                RunButton.Content = "Проверить снова";
            }

            if (done.Count > 0 && (_work is null || stillCurrent))
            {
                try
                {
                    var snapshot = done.ToList();
                    var atNow = DateTime.Now;
                    var status = $"Обзор остановлен: проверено {snapshot.Count} из {providers.Count}.";
                    var verdicts = await Task.Run(() => ResolverVerdicts.Remember(snapshot, atNow));

                    DnsView.RecordSurveyOutcome(snapshot, [], status, atNow, cancelled: true, applyAutoPickWhenDetached: false);

                    if (!_closed && ReferenceEquals(_work, work))
                    {
                        StatusText.Text = status;
                        UpdateSummary(snapshot, atNow);
                    }

                    FinishWorkUi(work);
                    Finished?.Invoke(new DnsSurveyFinished(snapshot, [], status, atNow, verdicts, Cancelled: true));
                }
                catch (Exception ex)
                {
                    FinishWorkUi(work);
                    Journal.Write("DNS", "не удалось сохранить частичный итог обзора: " + ex.GetBaseException().Message);
                    Finished?.Invoke(new DnsSurveyFinished([], [], "Обзор остановлен.", DateTime.Now, null, Cancelled: true));
                }
            }
            else if (_work is null || stillCurrent)
            {
                FinishWorkUi(work);
                Finished?.Invoke(new DnsSurveyFinished([], [], "Обзор остановлен.", DateTime.Now, null, Cancelled: true));
            }
        }
        catch (Exception ex)
        {
            var message = ex.GetBaseException().Message;

            if (ReferenceEquals(_work, work) && !_closed)
            {
                StatusText.Text = "Обзор не удался: " + message;
                ProgressWord.Text = "Ошибка";
                RunButton.Content = "Проверить снова";
            }

            Journal.Write("DNS", "обзор резолверов не удался: " + message);
            FinishWorkUi(work);
            Failed?.Invoke(message);
        }
        finally
        {
            FinishWorkUi(work);
        }
    }

    private void FinishWorkUi(CancellationTokenSource work)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _work, null, work), work) && !_closed)
            SetRunningUi(running: false);
    }
}
