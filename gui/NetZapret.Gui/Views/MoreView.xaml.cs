using NetZapret.Subscriptions;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Core.Themes;
using NetZapret.Core.Updates;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>
/// Всё, что не заслужило своего раздела, но нужно.
/// </summary>
/// <remarks>
/// Режим отсюда ушёл на «Главную», а подписки — в «VPN». Автозапуск
/// и проверка обновлений вернулись сюда 11.11, когда «Главную» упростили.
/// Здесь они и правда лежали по остаточному принципу: режим задаёт рамку,
/// внутри которой имеют смысл маршруты, и место ему рядом с кнопкой запуска,
/// а подписке — там, где видно, что она приносит.
/// </remarks>
public partial class MoreView : UserControl
{
    public MoreView()
    {
        InitializeComponent();

        ShowAbout();

        Loaded += (_, _) =>
        {
            Reload();
            ShowAutostart();
            _ = ShowDownloadsAsync();
        };
        Unloaded += (_, _) =>
        {
            CancelSafely(Interlocked.Exchange(ref _check, null));
            CancelSafely(Interlocked.Exchange(ref _rollback, null));
        };
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Открывает мастер первого запуска заново.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Только просит окно показать мастер — ничего из уже настроенного
    /// (подписку, режим, пресет) не трогает.
    /// </para>
    /// <para>
    /// Отметку «пройден» (<see cref="AppSettings.OnboardingDone"/>) не снимает.
    /// До 07.10 снимала, а ставилась она обратно только «Готово» или
    /// «Пропустить»: открыл мастер посмотреть, ушёл в другой раздел — и он
    /// встречал при каждом следующем запуске. Владелец 07.10: «почему опять
    /// запускается мастер первого запуска при билде» — три сборки подряд.
    /// </para>
    /// </remarks>
    private void OnRestartOnboarding(object sender, RoutedEventArgs e)
    {
        try
        {
            (Window.GetWindow(this) as MainWindow)?.RestartOnboarding();

            Status.Text = "Мастер открыт на «Главной».";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось открыть мастер: " + ex.GetBaseException().Message;
        }
    }

    private void Reload()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);

        ShowRoutes();

        ShowUpdates(settings);
        ShowCheckNotices(settings);
        ShowUiAutomation(settings);
        ShowOfferReportSend(settings);

        RootValue.Text = Path.GetFullPath(".");

        Status.Text = string.Empty;

        StartDefenderCheck();
    }

    /// <summary>
    /// Спрашивает Defender, исключена ли наша папка.
    /// </summary>
    /// <remarks>
    /// В стороне от показа: <c>Get-MpPreference</c> поднимает PowerShell
    /// и отвечает секунду-полторы, а раздел должен открыться сразу.
    /// </remarks>
    private int _defenderGen;

    private void StartDefenderCheck()
    {
        int gen = ++_defenderGen;
        DefenderValue.Text = "спрашиваю…";
        DefenderButton.IsEnabled = false;

        var path = Path.GetFullPath(".");

        _ = Task.Run(() =>
        {
            bool excluded = IsExcluded(path);

            Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded || gen != _defenderGen)
                    return;

                DefenderValue.Text = excluded ? "есть" : "нет";
                DefenderButton.IsEnabled = !excluded;
            });
        });
    }

    private void OnExclude(object sender, RoutedEventArgs e)
    {
        int gen = ++_defenderGen;
        var path = Path.GetFullPath(".");

        DefenderButton.IsEnabled = false;
        Status.Text = "Прошу Defender об исключении…";

        _ = Task.Run(() =>
        {
            int code = RunAddDefenderExclusion(path);

            // Проверяем делом, а не кодом возврата: при включённой защите
            // от изменений команда проходит и не делает ничего.
            bool excluded = IsExcluded(path);

            Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded || gen != _defenderGen)
                    return;

                DefenderValue.Text = excluded ? "есть" : "нет";
                DefenderButton.IsEnabled = !excluded;

                Status.Text = excluded
                    ? $"В исключениях: {path}"
                    : code == 0
                        ? "Команда прошла, а исключение не появилось — включена защита от "
                          + "изменений. Добавьте вручную: Безопасность Windows → Защита от "
                          + "вирусов → Исключения."
                        : $"Не вышло, код {code}.";
            });
        });
    }

    /// <summary>
    /// Передаёт путь в <c>Add-MpPreference</c> через переменную среды, а не вставкой
    /// в текст команды: так пути с <c>'</c>, <c>$</c>, <c>`</c> и пробелами не ломают PowerShell.
    /// </summary>
    internal static ProcessStartInfo BuildAddExclusionStartInfo(string path)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "powershell",
            ArgumentList = { "-NoProfile", "-Command", "Add-MpPreference -ExclusionPath $env:NZ_EXCL_PATH" },
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.Environment["NZ_EXCL_PATH"] = path;
        return psi;
    }

    private static int RunAddDefenderExclusion(string path)
    {
        try
        {
            using var process = Process.Start(BuildAddExclusionStartInfo(path));

            if (process is null)
                return -1;

            if (!process.WaitForExit(30_000))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                return -1;
            }

            return process.ExitCode;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    internal static ProcessStartInfo BuildExclusionQueryStartInfo() => new()
    {
        FileName = "powershell",
        ArgumentList =
        {
            "-NoProfile",
            "-Command",
            // PowerShell 5.1 при перенаправленном stdout пишет пути в OEM (CP866),
            // а WinExe без консоли читает поток как UTF-8 — кириллица в пути
            // превращалась в знаки замены, и IsExcluded всегда возвращал false (09.12).
            "[Console]::OutputEncoding = [Text.Encoding]::UTF8; (Get-MpPreference).ExclusionPath -join [char]10",
        },
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        StandardOutputEncoding = new UTF8Encoding(false),
    };

    internal static bool ContainsExclusionPath(string output, string path)
    {
        var target = NormalizeExclusionPath(path);
        if (target.Length == 0)
            return false;

        foreach (var raw in output.Split('\n'))
        {
            var entry = NormalizeExclusionPath(raw);
            if (entry.Length == 0)
                continue;

            // Засчитывается и сама папка, и любая родительская папка (или корень диска),
            // потому что исключение Defender рекурсивно покрывает вложенные каталоги.
            if (string.Equals(entry, target, StringComparison.OrdinalIgnoreCase))
                return true;

            if (target.Length > entry.Length
                && target.StartsWith(entry, StringComparison.OrdinalIgnoreCase)
                && target[entry.Length] == '\\')
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeExclusionPath(string value) =>
        value.Trim().Replace('/', '\\').TrimEnd('\\');

    private static bool IsExcluded(string path)
    {
        try
        {
            using var process = Process.Start(BuildExclusionQueryStartInfo());

            if (process is null)
                return false;

            // Читаем stdout асинхронно и ограничиваем общим таймаутом 10 с:
            // синхронный ReadToEnd мог бы висеть вечно, если PowerShell завис.
            var readTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(10_000))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                return false;
            }

            if (!readTask.Wait(2_000))
                return false;

            return ContainsExclusionPath(readTask.Result, path);
        }
        catch (Exception)
        {
            // Defender может быть выключен, подменён другим антивирусом или
            // не отвечать вовсе. Ни один из случаев не повод не открыть раздел.
            return false;
        }
    }

    private void ShowRoutes()
    {
        try
        {
            var count = UserRulesFile.Load(UserRulesFile.DefaultPath).Entries.Count;

            // Что это за маршруты — в подсказке «i» у заголовка; здесь только счёт.
            RoutesValue.Text = count == 0 ? "Своих маршрутов нет." : $"Своих маршрутов: {count}.";

            ForgetRoutesButton.IsEnabled = count > 0;
        }
        catch (Exception ex)
        {
            RoutesValue.Text = "Файл своих маршрутов не читается: " + ex.GetBaseException().Message;
            ForgetRoutesButton.IsEnabled = false;
        }
    }

    /// <summary>
    /// Работает ли супервизор прямо сейчас.
    /// </summary>
    /// <remarks>
    /// Стереть рабочие файлы под живым супервизором значит потерять след
    /// запущенных процессов: остановить их станет нечем, а следующий запуск
    /// упрётся в занятый драйвер и осиротевший TUN.
    /// </remarks>
    private static bool EnginesRunning()
    {
        var state = SupervisorState.Load(SupervisorState.DefaultPath);

        return state is not null && state.IsSupervisorAlive();
    }

    private bool Confirm(string question) =>
        ConfirmDialog.Ask(this, "Подтверждение сброса", question, "Сбросить", "Отмена", ConfirmTone.Warn, destructive: true);

    /// <summary>
    /// Отодвигает файл в сторону вместо удаления.
    /// </summary>
    /// <remarks>
    /// Настройки и маршруты набираются руками и месяцами, а кнопка стоит
    /// в разделе, куда заходят посмотреть версию. Копия не стоит ничего
    /// и однажды окупается целиком.
    /// </remarks>
    private static void SetAside(string path)
    {
        if (!File.Exists(path))
            return;

        var backup = path + ".bak";

        // Затираем предыдущую копию: две правки подряд означают, что
        // разбираются прямо сейчас, и интересна последняя.
        if (File.Exists(backup))
            File.Delete(backup);

        File.Move(path, backup);
    }

    /// <summary>«Искать обновления при запуске» — тумблер и слово рядом; версия — над ним.</summary>
    private void ShowUpdates(AppSettings settings)
    {
        UpdatesSwitch.IsChecked = settings.CheckForUpdates;
        UpdatesWord.Text = settings.CheckForUpdates ? "вкл." : "выкл.";
        VersionTitle.Text = "Версия " + UpdateCheck.Current;
    }

    /// <summary>«Проверять объявления разработчика» — тумблер и слово рядом.</summary>
    private void ShowCheckNotices(AppSettings settings)
    {
        CheckNoticesSwitch.IsChecked = settings.CheckNotices;
        CheckNoticesWord.Text = settings.CheckNotices ? "вкл." : "выкл.";
    }

    private void OnCheckNoticesSwitch(object sender, RoutedEventArgs e)
    {
        try
        {
            var next = AppSettings.Load(AppSettings.DefaultPath) with
            {
                CheckNotices = CheckNoticesSwitch.IsChecked == true,
            };

            next.Save(AppSettings.DefaultPath);
            ShowCheckNotices(next);

            Status.Text = next.CheckNotices
                ? "Записано: объявления разработчика будут проверяться раз в 4 часа и показываться в колокольчике."
                : "Записано: загрузка общих объявлений отключена. Ответы по открытым отчётам продолжат проверяться.";

            if (next.CheckNotices)
                _ = NotificationsWatch.RefreshAsync(force: true);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
            ShowCheckNotices(AppSettings.Load(AppSettings.DefaultPath));
        }
    }

    /// <summary>«Поддержка экранного диктора (UI Automation)» — тумблер, слово рядом и авто-подпись при дикторе.</summary>
    private void ShowUiAutomation(AppSettings settings)
    {
        if (WindowAutomation.Enabled != settings.UiAutomation)
            WindowAutomation.Apply(settings.UiAutomation);

        bool screenReader = !settings.UiAutomation && WindowAutomation.ScreenReaderActive();

        UiAutomationSwitch.IsChecked = settings.UiAutomation;
        UiAutomationWord.Text = settings.UiAutomation ? "вкл." : screenReader ? "авто" : "выкл.";
        UiAutomationNote.Text = screenReader
            ? "Экранный диктор Windows активен — дерево окна открыто автоматически."
            : string.Empty;
        UiAutomationNote.Visibility = screenReader ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnUiAutomationSwitch(object sender, RoutedEventArgs e)
    {
        try
        {
            var next = AppSettings.Load(AppSettings.DefaultPath) with { UiAutomation = UiAutomationSwitch.IsChecked == true };

            next.Save(AppSettings.DefaultPath);
            WindowAutomation.Apply(next.UiAutomation);
            ShowUiAutomation(next);

            Status.Text = next.UiAutomation
                ? "Записано: дерево окна открыто для экранного диктора и программ UI Automation."
                : "Записано: обход дерева UI Automation отключён для ускорения окна (при активном экранном дикторе Windows включится сам).";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
            ShowUiAutomation(AppSettings.Load(AppSettings.DefaultPath));
        }
    }

    /// <summary>«Предлагать отправить отчёт разработчику» — тумблер и слово рядом.</summary>
    private void ShowOfferReportSend(AppSettings settings)
    {
        OfferReportSendSwitch.IsChecked = settings.OfferReportSend;
        OfferReportSendWord.Text = settings.OfferReportSend ? "вкл." : "выкл.";
    }

    private void OnOfferReportSendSwitch(object sender, RoutedEventArgs e)
    {
        try
        {
            var next = AppSettings.Load(AppSettings.DefaultPath) with
            {
                OfferReportSend = OfferReportSendSwitch.IsChecked == true,
            };

            next.Save(AppSettings.DefaultPath);
            ShowOfferReportSend(next);

            Status.Text = next.OfferReportSend
                ? "Записано: после сборки отчёта снова будет открываться окно отправки разработчику."
                : "Записано: окно отправки отчёта отключено — архив будет просто сохраняться в папку reports.";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
            ShowOfferReportSend(AppSettings.Load(AppSettings.DefaultPath));
        }
    }

    private CancellationTokenSource? _check;
    private CancellationTokenSource? _rollback;

    /// <summary>
    /// Спрашивает GitHub и открывает окно обновления — и когда ставить нечего.
    /// </summary>
    /// <remarks>
    /// С 11.11 здесь, а не кнопкой «Проверить» в карточке «Обновление» на
    /// «Главной» (та теперь только на время установки). Окно — как прежде
    /// (владелец 06.10): там чейнджлог, а «Обновить» неактивна, если ставить
    /// нечего. Найденное запоминается (UpdateNotice) — «Главная» покажет
    /// карточку «Вышла …». Итог строкой под версией: окно закрыли — он виден.
    /// </remarks>
    private async void OnCheckNow(object sender, RoutedEventArgs e)
    {
        using var check = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _check, check));
        var token = check.Token;

        CheckNowButton.IsEnabled = false;
        SayCheck("Спрашиваю GitHub…");

        try
        {
            // Та же проверка, что у «Проверить» в карточке обновления подробной «Главной».
            var (found, text, _) = await UpdatePanel.AskAsync(token);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            SayCheck(text);

            if (found is not null)
                (Window.GetWindow(this) as MainWindow)?.ShowUpdateWindow(found);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                SayCheck("Не удалось проверить: " + ex.GetBaseException().Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _check, null, check);
            if (IsLoaded)
                CheckNowButton.IsEnabled = true;
        }
    }

    private void SayCheck(string text)
    {
        CheckValue.Text = text;
        CheckValue.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Загружает список прошлых выпусков с GitHub (от 1.5.0, до 15 версий) и открывает окно выбора версии.
    /// </summary>
    private async void OnRollback(object sender, RoutedEventArgs e)
    {
        if (UpdateRun.Busy)
        {
            SayRollback("Установка другой версии уже идёт — ход на «Главной».");
            return;
        }

        using var rollback = new CancellationTokenSource();
        Interlocked.Exchange(ref _rollback, rollback)?.Cancel();
        var token = rollback.Token;

        RollbackButton.IsEnabled = false;
        SayRollback("Загружаю список версий с GitHub…");

        try
        {
            var releases = await UpdateCheck.ReleasesAsync(token, UpdateRun.TunnelForDownload);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            if (releases.Count == 0)
            {
                SayRollback("Не удалось получить список версий: GitHub не ответил.");
                return;
            }

            var candidates = UpdateCheck.RollbackCandidates(releases, UpdateCheck.Current);

            if (candidates.Count == 0)
            {
                SayRollback($"Подходящих прошлых версий (от {UpdateCheck.MinRollbackVersion}) не нашлось.");
                return;
            }

            RollbackValue.Text = string.Empty;
            RollbackValue.Visibility = Visibility.Collapsed;

            (Window.GetWindow(this) as MainWindow)?.ShowRollbackWindow(candidates);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                SayRollback("Не удалось загрузить список: " + ex.GetBaseException().Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _rollback, null, rollback);
            if (IsLoaded)
                RollbackButton.IsEnabled = true;
        }
    }

    private void SayRollback(string text)
    {
        RollbackValue.Text = text;
        RollbackValue.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Устанавливает обновление или откат из локально скачанного файла <c>.zip</c>
    /// без обращения к GitHub.
    /// </summary>
    private async void OnInstallLocalArchive(object sender, RoutedEventArgs e)
    {
        if (UpdateRun.Busy)
        {
            SayLocalUpdate("Установка другой версии уже идёт — ход на «Главной».");
            return;
        }

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Выберите архив выпуска NetZapret (.zip)",
            Filter = "Архив NetZapret (*.zip)|*.zip",
            CheckFileExists = true,
            Multiselect = false,
        };

        if (dialog.ShowDialog(Window.GetWindow(this)) != true)
            return;

        var fileName = Path.GetFileName(dialog.FileName);
        if (!ConfirmDialog.Ask(
                this,
                "Установка из файла .zip",
                $"Установить NetZapret из архива «{fileName}»?\n\n"
                + "Движки остановятся на время замены файлов — соединения на несколько секунд оборвутся. "
                + "Подписки, настройки, свои маршруты и пины сохранятся.",
                "Установить",
                "Отмена",
                ConfirmTone.Warn))
            return;

        LocalUpdateButton.IsEnabled = false;
        SayLocalUpdate("Проверяю и распаковываю архив…");

        try
        {
            await UpdateRun.InstallLocalArchiveAsync(
                dialog.FileName,
                new Progress<string>(text =>
                {
                    if (IsLoaded)
                        SayLocalUpdate(text);
                }));
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                SayLocalUpdate("Не удалось установить: " + ex.GetBaseException().Message);
        }
        finally
        {
            if (IsLoaded)
                LocalUpdateButton.IsEnabled = true;
        }
    }

    private void SayLocalUpdate(string text)
    {
        LocalUpdateValue.Text = text;
        LocalUpdateValue.Visibility = Visibility.Visible;
    }

    private void OnUpdatesSwitch(object sender, RoutedEventArgs e)
    {
        try
        {
            var next = AppSettings.Load(AppSettings.DefaultPath) with { CheckForUpdates = UpdatesSwitch.IsChecked == true };

            next.Save(AppSettings.DefaultPath);
            ShowUpdates(next);

            // Движкам безразлично: читается окном при его запуске.
            Status.Text = next.CheckForUpdates
                ? "Записано: обновления будут искаться при запуске программы."
                : "Записано: при запуске обновления не ищутся — проверить можно кнопкой «Проверить сейчас».";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать: " + ex.GetBaseException().Message;
            ShowUpdates(AppSettings.Load(AppSettings.DefaultPath));
        }
    }

    private async void OnResetSettings(object sender, RoutedEventArgs e)
    {
        if (EnginesRunning())
        {
            Status.Text = "Сначала остановите движки: под ними лежит состояние супервизора, "
                + "и без него остановить их станет нечем.";

            return;
        }

        if (!Confirm(
            "Сбросить настройки до заводских?\n\n"
            + "Режим, пресет, выбранный сервер и свои маршруты будут забыты, рабочие файлы "
            + "удалены. Ссылка подписки останется: её выдаёт поставщик, и восстановить её "
            + "программа не может.\n\n"
            + "Прежние настройки и маршруты лягут рядом с расширением .bak."))
        {
            return;
        }

        // Пока висело окно подтверждения, движки могли успеть запустить из трея.
        if (EnginesRunning())
        {
            Status.Text = "Движки сейчас запущены — сначала остановите их, потом сбрасывайте настройки.";
            return;
        }

        var button = sender as FrameworkElement;
        if (button is not null)
            button.IsEnabled = false;

        try
        {
            await Task.Run(() =>
            {
                var current = AppSettings.Load(AppSettings.DefaultPath);
                var subscription = current.SubscriptionUrl;
                bool hasKeys = SubscriptionBook.Load().PoolKeys.Count > 0;

                SetAside(AppSettings.DefaultPath);
                SetAside(UserRulesFile.DefaultPath);

                if (Directory.Exists("runtime"))
                    Directory.Delete("runtime", recursive: true);

                // Сохраняем флаг пройденного мастера и наличие отдельных ключей в
                // subscriptions.json, чтобы HasTunnel и Doctor не расходились с книгой.
                (AppSettings.Fresh with
                {
                    SubscriptionUrl = subscription,
                    KeysEnabled = hasKeys,
                    OnboardingDone = current.OnboardingDone,
                }).Save(AppSettings.DefaultPath);
            });

            if (!IsLoaded)
                return;

            Reload();
            Status.Text = "Настройки сброшены, подписка сохранена. Прежние лежат рядом с .bak.";
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не вышло: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (button is not null && IsLoaded)
                button.IsEnabled = true;
        }
    }

    private void OnForgetRoutes(object sender, RoutedEventArgs e)
    {
        if (!Confirm(
            "Забыть все свои маршруты?\n\n"
            + "Выборы «напрямую», «десинк» и «через VPN», сделанные руками, будут сняты — "
            + "решать станут общие правила.\n\n"
            + "Прежний файл ляжет рядом с расширением .bak."))
        {
            return;
        }

        try
        {
            SetAside(UserRulesFile.DefaultPath);

            ShowRoutes();
            Status.Text = "Свои маршруты забыты. Прежний файл лежит рядом с .bak.";

            // В отличие от сброса настроек, здесь движки могли остаться
            // работать — и работают они по прежним маршрутам, пока их
            // не перезапустить.
            this.Offer("свои маршруты");
        }
        catch (Exception ex)
        {
            Status.Text = "Не вышло: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Убирает журналы и конфиги прошлых запусков.
    /// </summary>
    /// <remarks>
    /// Повторяет отбор консольной команды clean: удаляются только json и log,
    /// действующий конфиг остаётся. Без него не запуститься, а собрать заново
    /// можно лишь с подпиской под рукой.
    /// </remarks>
    private async void OnClean(object sender, RoutedEventArgs e)
    {
        if (EnginesRunning())
        {
            Status.Text = "Супервизор работает и держит эти файлы. Сначала остановите движки.";
            return;
        }

        var button = sender as FrameworkElement;
        if (button is not null)
            button.IsEnabled = false;

        try
        {
            var result = await Task.Run<(bool Exists, int Removed, long Freed)>(() =>
            {
                const string runtime = "runtime";

                if (!Directory.Exists(runtime))
                    return (false, 0, 0);

                var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    Path.GetFullPath(Path.Combine(runtime, "singbox.json")),
                    Path.GetFullPath(Core.Notifications.NotificationStore.DefaultNotificationsPath),
                    Path.GetFullPath(Core.Notifications.NotificationStore.DefaultTicketsPath),
                };

                var removed = 0;
                long freed = 0;

                foreach (var file in Directory.EnumerateFiles(runtime, "*", SearchOption.AllDirectories))
                {
                    if (keep.Contains(Path.GetFullPath(file)))
                        continue;

                    var extension = Path.GetExtension(file);

                    bool removable = extension is ".json" or ".log"
                        || Path.GetFileName(file).Contains(".log.", StringComparison.OrdinalIgnoreCase);

                    if (!removable)
                        continue;

                    try
                    {
                        long size = new FileInfo(file).Length;
                        File.Delete(file);

                        removed++;
                        freed += size;
                    }
                    catch (Exception)
                    {
                        // Один занятый файл не повод бросать уборку на половине.
                    }
                }

                return (true, removed, freed);
            });

            if (!IsLoaded)
                return;

            Status.Text = !result.Exists
                ? "Каталог runtime пуст или не существует — убирать нечего."
                : $"Удалено файлов: {result.Removed}, освобождено {result.Freed / 1024.0:0.#} КБ. "
                  + "Действующий конфиг сохранён.";
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не вышло: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (button is not null && IsLoaded)
                button.IsEnabled = true;
        }
    }

    private void OnResetNetwork(object sender, RoutedEventArgs e)
    {
        if (!Confirm(
            "Сбросить сетевой стек Windows?\n\n"
            + "winsock и TCP/IP вернутся к исходным настройкам. Потребуется перезагрузка "
            + "компьютера: без неё сеть останется в переходном состоянии, то есть хуже "
            + "исходного."))
        {
            return;
        }

        ResetNetworkButton.IsEnabled = false;
        Status.Text = "Сбрасываю сетевой стек…";

        _ = Task.Run(() =>
        {
            string? failed = null;

            foreach (var arguments in new[] { "int ip reset", "winsock reset" })
            {
                int code = Run("netsh", arguments);

                if (code != 0)
                {
                    failed = $"netsh {arguments} завершился с кодом {code}. "
                        + "Обычно это значит, что не хватило прав администратора.";

                    break;
                }
            }

            Dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded)
                    return;

                ResetNetworkButton.IsEnabled = true;

                Status.Text = failed
                    ?? "Сетевой стек сброшен. Перезагрузите компьютер: без этого сеть "
                       + "останется в переходном состоянии.";
            });
        });
    }

    private static int Run(string file, string arguments)
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = file,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
            });

            if (process is null)
                return -1;

            if (!process.WaitForExit(30_000))
            {
                try { process.Kill(entireProcessTree: true); } catch (Exception) { }
                return -1;
            }

            return process.ExitCode;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    /// <summary>Карточка «О программе»: неизменна, заполняется один раз.</summary>
    private void ShowAbout()
    {
        AuthorValue.Text = $"NetZapret {UpdateCheck.Current}. Автор — {About.Author}; идеи и отчёты об ошибках "
            + "приносят участники обсуждений и issues на GitHub. Лицензия MIT, программа бесплатна.";

        // Открытая вики NetZapret на GitHub (с 04.12 вместо README).
        WikiLink.Tag = About.Wiki;
        RepositoryLink.Tag = About.Repository;
        MirrorLink.Tag = About.MirrorRepository;
        IssuesLink.Tag = About.Issues;
        DiscussionsLink.Tag = About.Discussions;
        TelegramLink.Tag = About.Telegram;
        SloykaLink.Tag = About.SloykaTelegram;
        SupportLink.Tag = About.Support;
        ClaudeHubLink.Tag = About.ClaudeHub;

        Components.ItemsSource = About.Components;
    }

    /// <summary>Скачиваний на GitHub — спрашиваем один раз за запуск окна.</summary>
    private static long? _downloads;
    private static Task<long?>? _downloadsTask;

    private async Task ShowDownloadsAsync()
    {
        if (_downloads is not { } total)
        {
            var pending = _downloadsTask ??= DownloadStats.TotalAsync(CancellationToken.None, UpdateRun.TunnelForDownload);
            long? fetched;

            try
            {
                fetched = await pending;
            }
            catch (Exception)
            {
                if (ReferenceEquals(_downloadsTask, pending))
                    _downloadsTask = null;
                return;
            }

            if (fetched is not { } value)
            {
                if (ReferenceEquals(_downloadsTask, pending))
                    _downloadsTask = null;
                return;
            }

            _downloads = value;
            total = value;
        }

        if (!IsLoaded)
            return;

        DownloadsValue.Text = $"Скачано с GitHub: {total:N0} раз — с обновлениями из программы. "
            + "Своего счётчика у программы нет: о вас она не сообщает никуда.";
        DownloadsValue.Visibility = Visibility.Visible;
    }

    // --- Автозапуск: с 11.11 здесь всегда, логика общая с подробной «Главной» (Autostart) ---

    /// <summary>Отказ планировщика — строкой под заголовком, а не наверху раздела, далеко от выключателя.</summary>
    private string? _autostartFailure;
    private int _autostartGen;

    private async void ShowAutostart()
    {
        int gen = ++_autostartGen;

        if (Autostart.Known is { } known)
        {
            ApplyAutostart(known);
        }
        else
        {
            AutostartValue.Text = Autostart.Asking;
            AutostartSwitch.IsEnabled = false;
        }

        try
        {
            var state = await Autostart.QueryAsync();

            if (gen != _autostartGen || !IsLoaded)
                return;

            ApplyAutostart(state);
        }
        catch (Exception ex)
        {
            if (gen != _autostartGen || !IsLoaded)
                return;

            AutostartValue.Text = "Планировщик не отвечает: " + ex.GetBaseException().Message;
            AutostartSwitch.IsEnabled = false;
        }
    }

    private void ApplyAutostart((bool Installed, bool Stale) state)
    {
        AutostartSwitch.IsChecked = state.Installed;
        AutostartWord.Text = state.Installed ? "вкл." : "выкл.";
        AutostartSwitch.IsEnabled = true;

        AutostartValue.Text = _autostartFailure
            ?? (state.Stale
                ? Autostart.StaleText
                : state.Installed
                    ? Autostart.Raises(AppSettings.Load(AppSettings.DefaultPath), atLogon: false)
                    : string.Empty);
        AutostartValue.Visibility = AutostartValue.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _autostartFailure = null;
    }

    private async void OnAutostart(object sender, RoutedEventArgs e)
    {
        int gen = ++_autostartGen;
        AutostartSwitch.IsEnabled = false;

        try
        {
            _autostartFailure = await Task.Run(Autostart.Toggle);

            if (gen == _autostartGen && IsLoaded)
                ShowAutostart();
        }
        catch (Exception ex)
        {
            if (gen == _autostartGen && IsLoaded)
            {
                AutostartValue.Text = "Планировщик не отвечает: " + ex.GetBaseException().Message;
                AutostartSwitch.IsEnabled = true;
            }
        }
    }

    private void OnLink(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string url })
            return;

        ShellOpen.Open(url, this,
            ex => Status.Text = "Не удалось открыть ссылку: " + ex.GetBaseException().Message);
    }

    private void OnOpen(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string folder })
            return;

        var target = Path.GetFullPath(folder);

        if (!Directory.Exists(target))
        {
            Status.Text = $"Папки ещё нет: {target}. Она заводится, когда в ней появляется первый файл.";
            return;
        }

        ShellOpen.Open(target, this,
            ex => Status.Text = "Не удалось открыть: " + ex.GetBaseException().Message);
    }

    private void OnFixKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.Enter)
            OnFix(sender, e);
    }

    /// <summary>Имя последнего подбора — для «Показать в «Маршрутах»».</summary>
    private string? _fixHost;

    /// <summary>
    /// «Сайт не открывается»: подбор маршрута по симптому, сработавший — в правила
    /// (SiteFixer). Ход и итог — общие с простой «Главной» (<see cref="SiteFix"/>).
    /// </summary>
    private async void OnFix(object sender, RoutedEventArgs e)
    {
        try
        {
            _fixHost = null;
            _fixHost = await SiteFix.RunAsync(FixSite.Text, Fix, FixButton, this);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Fix.Outcome(FixProgress.Glyphs.No, "Warn", "Подбор маршрута не удался", ex.GetBaseException().Message);
        }
    }

    /// <summary>«Маршруты» на части, чьё правило теперь решает это имя.</summary>
    private void OnFixReveal(object sender, RoutedEventArgs e) => SiteFix.ShowRoute(_fixHost, this);
}
