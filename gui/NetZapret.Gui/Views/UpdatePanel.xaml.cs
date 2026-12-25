using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using NetZapret.Core;
using NetZapret.Core.Updates;

namespace NetZapret.Gui.Views;

/// <summary>
/// Установка обновления — на «Главной», с ходом закачки и ошибкой.
/// </summary>
/// <remarks>
/// Перенесено из «Ещё» 23.09 по просьбе владельца: карточка «Вышла новая
/// версия» не уводит в другой раздел, а зовёт установку здесь же —
/// <see cref="Install"/>. С 11.11 «Главная» двух видов (<see cref="ShowView"/>):
/// в подробном карточка стоит всегда с версией и «Проверить», в простом —
/// только во время установки и после сбоя. Проверка руками есть и в «Ещё →
/// Обслуживание» (MoreView) — тем же <see cref="AskAsync"/>.
/// </remarks>
public partial class UpdatePanel : UserControl
{
    /// <summary>Найденное обновление; <c>null</c> — ставить нечего.</summary>
    private ReleaseInfo? _release;

    private CancellationTokenSource? _work;

    /// <summary>Подробный вид «Главной»: карточка всегда, с «Проверить».</summary>
    private bool _advanced;

    /// <summary>Установка начата: карточка стоит в любом виде — ход закачки и ошибка здесь.</summary>
    private bool _installing;

    public UpdatePanel()
    {
        InitializeComponent();

        Loaded += (_, _) =>
        {
            // Loaded приходит и повторно при смене темы — снимаем прежнюю подписку,
            // чтобы не копить обработчики на статическом событии.
            UpdateRun.StateChanged -= OnRunStateChanged;
            UpdateRun.StateChanged += OnRunStateChanged;
            SyncRunState();
        };

        Unloaded += (_, _) =>
        {
            UpdateRun.StateChanged -= OnRunStateChanged;
            CancelSafely(Interlocked.Exchange(ref _work, null));
        };
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void OnRunStateChanged() => Dispatcher.InvokeAsync(() =>
    {
        if (IsLoaded)
            SyncRunState();
    });

    /// <summary>
    /// Подхватывает идущую или завершившуюся ошибкой установку из <see cref="UpdateRun"/>:
    /// при уходе с «Главной» и возврате раздел создаётся заново, и без этого прогресс
    /// пропадал, а кнопка «Обновить» снова становилась кликабельной (issue #78).
    /// </summary>
    internal void SyncRunState()
    {
        if (UpdateRun.Busy)
        {
            _installing = true;
            Visibility = Visibility.Visible;

            var active = UpdateRun.ActiveRelease ?? _release;
            var version = active?.Version ?? string.Empty;
            bool rollback = active is not null && UpdateRollback.IsDowngrade(UpdateCheck.Current, active.Version);
            VersionValue.Text = version.Length > 0
                ? $"{UpdateCheck.Current} → {version}"
                : "Текущая версия: " + UpdateCheck.Current;

            SetMessage(UpdateRun.StatusText ?? (rollback ? "Скачиваю версию…" : "Скачиваю обновление…"), failed: false);
            InstallButton.Visibility = Visibility.Visible;
            InstallButton.IsEnabled = false;
            InstallButton.Content = UpdateRun.Fraction is { } share ? $"{share * 100:0} %" : rollback ? "Откат…" : "Обновляется…";
            CancelButton.Visibility = UpdateRun.CanCancel ? Visibility.Visible : Visibility.Collapsed;
            CancelButton.IsEnabled = UpdateRun.CanCancel;
            UpdateButton.IsEnabled = false;
            return;
        }

        if (UpdateRun.LastError is { } error)
        {
            _installing = true;
            Visibility = Visibility.Visible;

            if (_release is null)
                _release = UpdateRun.LastFailedRelease ?? UpdateNotice.Available;

            bool rollback = _release is not null && UpdateRollback.IsDowngrade(UpdateCheck.Current, _release.Version);

            if (_release is not null)
                VersionValue.Text = $"{UpdateCheck.Current} → {_release.Version}";

            SetMessage((rollback ? "Откатиться не вышло: " : "Обновиться не вышло: ") + error, failed: true);
            InstallButton.Content = rollback ? "Откатиться" : "Обновить";
            InstallButton.Visibility = _release is null ? Visibility.Collapsed : Visibility.Visible;
            InstallButton.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
            UpdateButton.IsEnabled = true;
            return;
        }

        if (_installing)
        {
            _installing = false;
            InstallButton.Content = "Обновить";
            InstallButton.IsEnabled = true;
            CancelButton.Visibility = Visibility.Collapsed;
            UpdateButton.IsEnabled = true;
            ShowView(_advanced);
        }
    }

    /// <summary>Вид «Главной»: в подробном карточка всегда, в простом — только при установке.</summary>
    public void ShowView(bool advanced, AppSettings? settings = null)
    {
        _advanced = advanced;
        UpdateButton.Visibility = advanced ? Visibility.Visible : Visibility.Collapsed;

        if (UpdateRun.Busy || UpdateRun.LastError is not null)
        {
            SyncRunState();
            return;
        }

        if (advanced && !_installing)
            ShowVersion(settings ?? AppSettings.Load(AppSettings.DefaultPath));

        Visibility = advanced || _installing ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Версия и что известно об обновлении — для подробного вида.</summary>
    private void ShowVersion(AppSettings settings)
    {
        VersionValue.Text = "Текущая версия: " + UpdateCheck.Current;

        // Найденное при запуске окна (UpdateNotice) показывается сразу —
        // вместе с кнопкой установки, без повторного вопроса GitHub.
        if (UpdateNotice.Available is { } found)
        {
            _release = found;
            InstallButton.Visibility = Visibility.Visible;
            UpdateValue.Text = $"Есть новее: {found.Version}.";
        }
        else
        {
            InstallButton.Visibility = Visibility.Collapsed;
            UpdateValue.Text = string.Empty;
        }
    }

    /// <summary>
    /// Спрашивает GitHub о последнем выпуске и запоминает ответ (UpdateNotice).
    /// </summary>
    /// <returns>Ответ GitHub (может быть и не новее) и итог словами.</returns>
    /// <remarks>
    /// Одно на «Проверить» здесь и «Проверить сейчас» в «Ещё»: найденное
    /// запоминается, и «Главная» показывает карточку «Вышла …».
    /// </remarks>
    internal static async Task<(ReleaseInfo? Found, string Text, bool Failed)> AskAsync(CancellationToken cancellationToken)
    {
        try
        {
            var release = await UpdateCheck.LatestAsync(cancellationToken, UpdateRun.TunnelForDownload);

            UpdateNotice.Remember(release);

            return (release, release is null
                ? "Не удалось узнать: GitHub не ответил."
                : UpdateCheck.IsNewer(release.Version, UpdateCheck.Current)
                    ? $"Есть новее: {release.Version}."
                    : "Установлена последняя.", false);
        }
        catch (OperationCanceledException)
        {
            return (null, "Проверка прервана.", false);
        }
        catch (Exception ex)
        {
            return (null, "Не удалось узнать: " + ex.GetBaseException().Message, true);
        }
    }

    /// <summary>
    /// Спрашивает GitHub и открывает окно обновления — и когда ставить нечего.
    /// </summary>
    /// <remarks>
    /// Владелец 06.10: кнопка «Проверить» открывает окно обновления с тем же
    /// чейнджлогом, только «Обновить» в нём неактивна. Строка под версией
    /// остаётся: окно закрыли — итог проверки виден и так. GitHub не ответил —
    /// окна нет, открывать его не с чем.
    /// </remarks>
    private async void OnCheckUpdate(object sender, RoutedEventArgs e)
    {
        using var work = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _work, work));
        var token = work.Token;

        UpdateButton.IsEnabled = false;
        Say("Спрашиваю GitHub…");

        try
        {
            var (found, text, failed) = await AskAsync(token);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            _release = found is not null && UpdateCheck.IsNewer(found.Version, UpdateCheck.Current) ? found : null;
            InstallButton.Visibility = _release is null ? Visibility.Collapsed : Visibility.Visible;
            Say(text, failed);

            if (found is not null)
                (Window.GetWindow(this) as MainWindow)?.ShowUpdateWindow(found);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Say("Не удалось проверить: " + ex.GetBaseException().Message, failed: true);
        }
        finally
        {
            Interlocked.CompareExchange(ref _work, null, work);
            if (IsLoaded)
                UpdateButton.IsEnabled = !UpdateRun.Busy;
        }
    }

    /// <summary>Установка с карточки «Вышла новая версия» или из окна обновления — та же.</summary>
    /// <param name="askFirst">
    /// <c>false</c> — из окна «Доступно обновление»: «Обновить» там и есть
    /// согласие, а что произойдёт, сказано в его «Подробностях».
    /// </param>
    public void Install(bool askFirst = true)
    {
        if (_release is null && UpdateNotice.Available is { } found)
            _release = found;

        _ = InstallAsync(askFirst);
    }

    /// <summary>Установка конкретной версии (в том числе отката из «Ещё»).</summary>
    public void Install(ReleaseInfo release, bool askFirst = true)
    {
        _release = release;
        _ = InstallAsync(askFirst);
    }

    /// <summary>
    /// Ход обновления — строкой под номером версии, рядом с кнопками.
    /// </summary>
    /// <remarks>
    /// Прежде писался отдельной строкой внизу карточки, а карточка — внизу
    /// «Главной»: человек нажимал «Обновить», и загрузка шла там, куда он
    /// не смотрел, вместе с ошибками вроде 404 и 503 (отзыв пользователя
    /// на 0.8.1, 25.09). Теперь и строка у кнопок, и карточка прокручивается
    /// в видимое.
    /// </remarks>
    private void SetMessage(string text, bool failed)
    {
        UpdateValue.Text = text;

        if (failed)
            UpdateValue.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        else
            UpdateValue.ClearValue(TextBlock.ForegroundProperty);
    }

    private void Say(string text, bool failed = false)
    {
        SetMessage(text, failed);
        BringIntoView();
    }

    /// <summary>
    /// Ставит найденное обновление — общим путём <see cref="UpdateRun"/>.
    /// </summary>
    /// <remarks>
    /// Качаем при работающих движках, гасим — только перед подменой. До 04.10
    /// движки гасились первыми, и архив в 110 МБ шёл голой сетью без десинка
    /// и туннеля: у Максима (Telegram) за 5–10 минут — 2 %, и всё это время
    /// обхода не было.
    /// </remarks>
    private void OnInstallUpdate(object sender, RoutedEventArgs e) => _ = InstallAsync(askFirst: true);

    private void OnCancelUpdate(object sender, RoutedEventArgs e)
    {
        CancelButton.IsEnabled = false;
        UpdateRun.Cancel();
    }

    private async Task InstallAsync(bool askFirst)
    {
        if (_release is null || UpdateRun.Busy)
            return;

        bool rollback = UpdateRollback.IsDowngrade(UpdateCheck.Current, _release.Version);
        var vanguardWarning = VanguardGuard.CurrentWarning();

        if (askFirst)
        {
            var body = rollback
                ? $"Откатиться с {UpdateCheck.Current} на {_release.Version}?\n\n"
                    + "Сперва скачается архив с GitHub — обход в это время работает. Потом движки "
                    + "остановятся, программа закроется, файлы заменятся и она откроется снова.\n\n"
                    + "Настройки, подписки, свои маршруты и пины сохранятся, а рядом с netzapret.json "
                    + "ляжет копия netzapret.json.bak. Автообновление выключится, чтобы программа не "
                    + "обновилась обратно при следующем запуске."
                : $"Обновить до {_release.Version}?\n\n"
                    + "Сперва скачается архив — обход в это время работает. Потом движки "
                    + "остановятся, программа закроется, "
                    + "файлы заменятся и она откроется снова.\n\n"
                    + "Настройки, свои маршруты и подставленные адреса сохранятся.";

            if (vanguardWarning is not null)
                body += "\n\nВнимание: " + vanguardWarning;

            if (!ConfirmDialog.Ask(
                    this,
                    rollback ? "Подтверждение отката" : "Подтверждение обновления",
                    body,
                    "Продолжить",
                    "Отмена",
                    ConfirmTone.Warn))
                return;
        }
        else if (vanguardWarning is not null)
        {
            if (!ConfirmDialog.Ask(
                    this,
                    rollback ? "Подтверждение отката" : "Подтверждение обновления",
                    vanguardWarning + (rollback ? "\n\nПродолжить откат сейчас?" : "\n\nПродолжить установку обновления сейчас?"),
                    "Продолжить",
                    "Отмена",
                    ConfirmTone.Warn))
                return;
        }

        if (!IsLoaded)
            return;

        // Карточка встаёт на время установки в любом виде: ход закачки и ошибки — здесь.
        _installing = true;
        Visibility = Visibility.Visible;
        VersionValue.Text = $"{UpdateCheck.Current} → {_release.Version}";
        InstallButton.Visibility = Visibility.Visible;
        InstallButton.IsEnabled = false;
        CancelButton.Visibility = Visibility.Visible;
        CancelButton.IsEnabled = true;
        UpdateButton.IsEnabled = false;
        BringIntoView();

        try
        {
            // Прогресс обновляет текст и кнопку без повторных BringIntoView на каждый процент.
            bool started = await UpdateRun.InstallAsync(
                _release,
                new Progress<string>(text =>
                {
                    if (IsLoaded)
                        SetMessage(text, failed: false);
                }),
                new Progress<double>(share =>
                {
                    if (IsLoaded)
                        InstallButton.Content = $"{share * 100:0} %";
                }));

            if (!started && IsLoaded && !UpdateRun.Busy && UpdateRun.LastError is null)
                SyncRunState();
        }
        catch (Exception ex)
        {
            if (IsLoaded)
            {
                Say((rollback ? "Откатиться не вышло: " : "Обновиться не вышло: ") + ex.GetBaseException().Message, failed: true);
                InstallButton.Content = rollback ? "Откатиться" : "Обновить";
                InstallButton.IsEnabled = true;
                CancelButton.Visibility = Visibility.Collapsed;
                UpdateButton.IsEnabled = true;
            }
        }
    }
}
