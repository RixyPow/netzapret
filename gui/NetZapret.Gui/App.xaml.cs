using System.IO;
using System.Windows;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

public partial class App : Application
{
    /// <summary>
    /// Ключи, которые программа понимает.
    /// </summary>
    /// <remarks>
    /// Перечислены в одном месте намеренно, хотя разбираются в трёх разных:
    /// два здесь, один у значка в трее, пять у супервизора. Проверка
    /// на незнакомый ключ обязана видеть их все сразу, иначе она объявляет
    /// незнакомым то, до чего разбор просто ещё не дошёл.
    ///
    /// Так и ломался автозапуск. Задача в планировщике зовёт программу
    /// с <c>--tray</c>, а он разбирается ниже проверки — и программа отвечала
    /// «ключ не поддерживается» на собственный ключ, выходя с кодом 2.
    /// Увидеть это можно было только в планировщике: окно с жалобой в сеансе
    /// автозапуска показывать некому.
    /// </remarks>
    /// <summary>Ключ: дождаться выхода прежнего процесса окна при перезапуске после правки модов.</summary>
    internal const string WaitExitSwitch = "--wait-exit";

    /// <summary>Ключ: сразу открыть указанный раздел окна после запуска.</summary>
    internal const string OpenSectionSwitch = "--open";

    private static readonly HashSet<string> Known = new(StringComparer.Ordinal)
    {
        SupervisorHost.Switch,      // --supervisor
        SupervisorHost.StopSwitch,  // --stop
        SingleInstance.QuitSwitch,  // --quit
        TrayIcon.Switch,            // --tray
        Headless.StartSwitch,       // --start
        Views.UpdateApplyWindow.Switch, // --apply-update: окно подмены файлов
        Mods.ModRuntime.NoModsSwitch,   // --no-mods: безопасный запуск без модов
        WaitExitSwitch,                 // --wait-exit=<pid>: дождаться закрытия прежнего окна
        OpenSectionSwitch,              // --open=<раздел>: открыть раздел после запуска

        // Разбираются супервизором: он получает ту же командную строку.
        "--no-proxy",
        "--verify-traffic",
        "--proxy-config",
        "--preset",
        "--log",
    };

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Mods.GuiEngineModBridge.Install();
        Mods.ModUiBridge.Install();

        // Ставится первым делом, до всего остального. Окно без консоли,
        // упавшее до появления, просто исчезает: спросили права — и тишина.
        // Ровно это и случилось на первом запуске, и полчаса ушло на то,
        // чтобы узнать причину, которую программа знала сразу.
        DispatcherUnhandledException += ShowAndKeepRunning;

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            Show(args.ExceptionObject as Exception, fatal: true);

        static bool Unknown(string argument) =>
            argument.StartsWith("--", StringComparison.Ordinal)
            && !Known.Contains(argument.Split('=')[0]);

        // Окно подмены файлов (UpdateApplyWindow) — раньше всего прочего:
        // оно запущено копией из runtime\update\updater, прежняя программа
        // ещё закрывается, и ни переход в корень установки, ни один экземпляр,
        // ни чтение настроек ему не нужны — только заменить файлы.
        if (e.Args.Contains(Views.UpdateApplyWindow.Switch))
        {
            RunApply(e.Args);
            return;
        }

        // Тот же поиск, что делает консоль: все пути в настройках, правилах
        // и списках заданы относительно корня установки. У программы,
        // запущенной с повышением прав, рабочим каталогом оказывается
        // System32, и без перехода окно читало бы конфиг оттуда.
        MoveToInstallDirectory();

        // Роли без окна: супервизор и остановка.
        //
        // Окно открывается здесь, а не через StartupUri в разметке. Снять
        // StartupUri для безоконных ролей нельзя: свойство не принимает null
        // и бросает ArgumentNullException прямо отсюда — а обработчик сбоев
        // выше её проглатывал, и процесс оставался жить пустым, ничего
        // не запустив. Каждое нажатие «Запустить» плодило такого зомби.
        if (e.Args.Contains(SupervisorHost.Switch))
        {
            _headless = true;
            RunAsSupervisor(e.Args);

            return;
        }

        if (e.Args.Contains(SupervisorHost.StopSwitch))
        {
            _headless = true;
            RunStop();

            return;
        }

        // Всё целиком: движки и интерфейс с треем. Для build.cmd — см. QuitSwitch.
        if (e.Args.Contains(SingleInstance.QuitSwitch))
        {
            _headless = true;
            RunQuit();

            return;
        }

        // Поднять движки из командной строки — тем же кодом, что и кнопкой.
        // Нужно для разбора неисправностей: поднять и погасить, не открывая
        // окна. Своей логики у ключа нет ни строки — см. Headless.
        //
        // Спросить состояние здесь нечем, и намеренно: окно требует прав
        // администратора, и такой вопрос дёргал бы UAC каждый раз. Читать
        // состояние прав не нужно вовсе — для этого есть tools/nz.
        if (e.Args.Contains(Headless.StartSwitch))
        {
            _headless = true;
            bool noModsStart = e.Args.Contains("--no-mods", StringComparer.OrdinalIgnoreCase);
            RunStart(noModsStart);

            return;
        }

        // Незнакомый ключ не открывает окно. Скрипт сборки однажды позвал
        // программу с ключом, которого она не знает, — та открылась обычным
        // окном, а cmd остался ждать, пока его закроют: сборка висела на строке
        // остановки, запустив ровно то, что просила остановить.
        //
        // Проверяется только то, что похоже на ключ. Путь к файлу аргументом
        // быть законно может — например, когда пресет перетаскивают на значок.
        //
        // Перечень нужен весь и до проверки. Прежде здесь стояли только те
        // два ключа, что разбираются выше, а --tray разбирается ниже — и
        // проверка успевала объявить его незнакомым раньше, чем до него
        // доходило дело. Ровно так и ломался автозапуск: задача в планировщике
        // зовёт программу с --tray, программа отвечает «ключ не поддерживается»
        // и выходит с кодом 2. В планировщике это выглядит как «последний
        // результат: 2» — и больше нигде, потому что окно с жалобой в сеансе
        // автозапуска показать некому.
        if (e.Args.FirstOrDefault(Unknown) is { } unknown)
        {
            _headless = true;

            Show(new ArgumentException($"Ключ {unknown} не поддерживается."), fatal: true);
            Shutdown(2);

            return;
        }

        // Проверка целостности папки установки до создания config\ и runtime\ (отчёт NZ-749961, 27.12):
        // если вытащили один NetZapret.exe на Рабочий стол или запустили его прямо из .zip,
        // сразу объясняем причину и выходим, не захламляя папку служебными файлами.
        var installDir = Directory.GetCurrentDirectory();
        if (InstallRoot.IsIncomplete(installDir))
        {
            if (!e.Args.Contains(TrayIcon.Switch))
            {
                MessageBox.Show(
                    InstallRoot.DescribeIncomplete(installDir),
                    "NetZapret",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }

            Shutdown(2);
            return;
        }

        // Перезапуск окна (например, после удаления или обновления загруженного мода):
        // ждём, пока прежнее окно освободит мьютекс и выгрузит .dll, не трогая движки.
        WaitForPreviousWindowIfRequested(e.Args);

        // Интерфейс — в одном экземпляре. Автозапуск и запуск руками иначе
        // дают две иконки в трее и два окна, каждое со своим опросом
        // состояния и своими кнопками к одним и тем же движкам.
        if (!SingleInstance.Claim())
        {
            SingleInstance.RequestShow();
            Shutdown(0);

            return;
        }

        // При --no-mods отключаем контент модов (правила, темы, пресеты) сразу,
        // до первых чтений правил (ProgramRoutes.Prune) и до применения темы (Themes.Apply).
        bool noMods = e.Args.Contains(Mods.ModRuntime.NoModsSwitch);
        if (noMods)
            Core.Mods.ModContent.Disabled = true;

        // Остатки прошлого обновления и разбор журнала неудачной подмены —
        // в фоне: удаление ~110 МБ отстойника не должно задерживать показ окна.
        // Сценарий подмены не может стереть свой каталог, поэтому убирает его
        // следующий запуск; журнал подмены лежит отдельно (runtime\update.log)
        // и при ошибках откладывается в update-failed.log для отчёта.
        _ = Task.Run(() =>
        {
            Core.Updates.UpdateInstaller.CleanUp();

            try
            {
                var failed = Core.Updates.UpdateInstaller.FailedFiles();

                if (failed.Count > 0)
                {
                    Journal.Write("обновление", $"прошлая подмена не заменила файлы ({failed.Count}): "
                        + string.Join(" | ", failed.Take(5)));

                    File.Move(Core.Updates.UpdateInstaller.LogFile, Core.Updates.UpdateInstaller.FailedLogFile, overwrite: true);

                    var notice = ProblemDetector.FromUpdateFailure(failed);
                    _ = Task.Delay(TimeSpan.FromSeconds(2)).ContinueWith(_ =>
                    {
                        if (!Exiting && !Dispatcher.HasShutdownStarted)
                            ProblemOffer.Notify(notice);
                    }, TaskContinuationOptions.OnlyOnRanToCompletion);
                }
            }
            catch (Exception)
            {
                // Журнал подмены не прочитался — это не повод не запускаться.
            }
        });

        // Одноразовый перевод прежних TunnelBypassPrograms и однозначных папок
        // ProgramRoutes на единые правила по процессу (MatchKind.Process, 17.12).
        // Выполняется до окна и до движков, чтобы автозапуск сразу поднялся с новыми правилами.
        try
        {
            var migrated = Core.Rules.ProgramRoutesMigration.MigrateOnce(
                AppSettings.DefaultPath, Core.Rules.UserRulesFile.DefaultPath);

            if (migrated.AnyChanged || migrated.KeptMixed.Count > 0)
            {
                var parts = new List<string>();
                if (migrated.MigratedBypass.Count > 0)
                    parts.Add("из «Программ мимо VPN» → напрямую: " + string.Join(", ", migrated.MigratedBypass));
                if (migrated.MigratedFolders.Count > 0)
                    parts.Add("из папок программ → единое правило: " + string.Join(", ", migrated.MigratedFolders));
                if (migrated.KeptMixed.Count > 0)
                    parts.Add("оставлены папками (разные режимы доменов/адресов): " + string.Join(", ", migrated.KeptMixed));

                if (parts.Count > 0)
                    Journal.Write("маршруты", "перенос правил по программам: " + string.Join("; ", parts));
            }
        }
        catch (Exception ex)
        {
            Journal.Write("маршруты", "перенести правила по программам не вышло: " + ex.GetBaseException().Message);
        }

        // Часть «Звук голоса (адреса)» получила отдельную IP-секцию десинка (09.12):
        // прежний «десинк» в rules.user.yaml разово переводим на «напрямую», чтобы
        // поведение у пользователей не менялось само.
        try
        {
            if (Core.Rules.DiscordVoiceDirectOnce.MigrateOnce(AppSettings.DefaultPath, Core.Rules.UserRulesFile.DefaultPath))
                Journal.Write("маршруты", "«Звук голоса (адреса)» переведён с прежнего десинка на «напрямую»");
        }
        catch (Exception ex)
        {
            Journal.Write("маршруты", "перевести «Звук голоса (адреса)» на «напрямую» не вышло: " + ex.GetBaseException().Message);
        }

        // Настройки при запуске читаются один раз и переиспользуются ниже —
        // без трёх лишних чтений JSON с диска до показа окна.
        var startupSettings = AppSettings.TryLoad(AppSettings.DefaultPath, out var startupSettingsRead);
        AppSettings? readableStartupSettings = startupSettingsRead == AppSettings.ReadResult.Unreadable ? null : startupSettings;

        // Закрытие окна больше не закрывает программу: крестик прячет её
        // в трей. Выход остаётся явным — пунктом в меню значка.
        ShutdownMode = ShutdownMode.OnExplicitShutdown;

        UiStallWatch.Start(Dispatcher);

        // Правый щелчок по тексту — «Копировать», во всех вкладках сразу.
        TextCopy.Register();

        // Тёмный/светлый заголовок DWM и UseLayoutRounding — единым путём для всех окон.
        TitleBarTheme.RegisterGlobal();

        SingleInstance.OnShowRequested(TrayIcon.Show);

        // Выход по просьбе --quit — тем же путём, что пункт меню трея:
        // признак Exiting, иначе крестик окна отменил бы закрытие.
        SingleInstance.OnQuitRequested(() =>
        {
            try
            {
                if (Dispatcher.HasShutdownStarted)
                    return;

                Dispatcher.Invoke(() =>
                {
                    Exiting = true;
                    Shutdown(0);
                });
            }
            catch (Exception)
            {
                // Окно уже закрывается.
            }
        });

        // Фаза 1 модов — ДО применения темы: выполняем отложенные удаления/обновления
        // (до того, как Themes.Apply откроет файлы тем модов) и проверяем предохранитель
        // прошлого сбоя, чтобы при сбое или --no-mods темы модов не применялись.
        Mods.ModRuntime.AttachApplicationHost(
            openSection: section =>
            {
                if (Exiting || Dispatcher.HasShutdownStarted)
                    return;

                _ = Dispatcher.BeginInvoke(() =>
                {
                    if (Exiting)
                        return;

                    TrayIcon.Show();
                    Windows.OfType<MainWindow>().FirstOrDefault()?.Open(section);
                });
            },
            offerRestartNotice: notice =>
            {
                if (Exiting || Dispatcher.HasShutdownStarted)
                    return;

                RestartOffer.ShowExternal(
                    notice.Key,
                    Core.PendingChanges.PendingChangesDiff.CategoryMods,
                    notice.Label,
                    notice.OldValue,
                    notice.NewValue,
                    notice.BalloonTitle);
            });
        Mods.ModRuntime.Current.Prepare(noMods);

        // До создания окна и значка трея: иначе окно мигнёт тёмным, а трей
        // дважды перерисует эмблему (сначала цветами по умолчанию, затем темы).
        //
        // И до ветки трея, а не после. Прежде тема ставилась ниже неё, и при
        // автозапуске (--tray) её не ставил никто: окно, открытое из трея,
        // выходило в палитре по умолчанию, какую бы тему человек ни выбрал.
        // Найдено 24.09, когда меню трея стало брать цвета темы.
        // Картинка/размытие фона откладываются, чтобы не фризить старт и --tray
        // синхронным декодированием обоев на UI-потоке (личный отчёт 20.12: 5,8 с).
        Themes.ApplyForStartup(readableStartupSettings?.Theme, readableStartupSettings);

        _tray = new TrayIcon();

        // Снимок запущенного конфига для виджета «Неприменённые изменения»:
        // восстанавливается или фиксируется в фоне, чтобы не задерживать первый кадр окна.
        _ = Task.Run(() =>
        {
            try
            {
                PendingChangesService.Current.InitializeOnStartup();
            }
            catch (Exception ex)
            {
                Journal.Write("изменения", "не удалось инициализировать снимок конфига: " + ex.GetBaseException().Message);
            }
        });

        // Фаза 2 модов — ПОСЛЕ темы и ДО создания окна: IsDarkTheme уже актуален,
        // а зарегистрированные вкладки и кнопки сразу попадают в боковое меню.
        Themes.Changed += Mods.ModRuntime.Current.NotifyThemeChanged;
        Mods.ModRuntime.Current.LoadEnabledMods();

        bool isTray = e.Args.Contains(TrayIcon.Switch);

        if (isTray)
        {
            StartBackgroundServices(readableStartupSettings, isTray: true);

            // Автозапуск: окна нет, движки поднимаются сами. Иначе задача
            // в планировщике только показывала бы значок, а обход ждал бы,
            // пока человек откроет окно и нажмёт кнопку.
            _ = StartOnLogonThenUpdateAsync(readableStartupSettings);

            return;
        }

        // Чистим маршруты программ в фоне параллельно с построением окна, чтобы
        // разбор правил не задерживал первый кадр.
        if (readableStartupSettings is { ProgramRoutes.Count: > 0 } pruneTarget)
            _ = Task.Run(() => PruneProgramRoutes(pruneTarget));

        var main = new MainWindow(startupSettings, startupSettingsRead);

        // Фоновые службы и прогрев запускаем после первого отрисованного кадра,
        // чтобы не отбирать процессор и диск у холодного показа окна.
        EventHandler? onRendered = null;
        onRendered = (_, _) =>
        {
            main.ContentRendered -= onRendered;
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                StartBackgroundServices(readableStartupSettings, isTray: false));
        };
        main.ContentRendered += onRendered;

        // Декодируем обои темы в фоне параллельно с показом окна, чтобы первый кадр
        // не ждал BitmapImage.FinalizeCreation на UI-потоке.
        _ = Themes.EnsurePendingBackdropLoadedAsync(Dispatcher);

        main.Show();

        if (ArgValue(e.Args, OpenSectionSwitch) is { Length: > 0 } initialSection)
            main.Open(initialSection);
    }

    private bool _backgroundStarted;

    private void StartBackgroundServices(AppSettings? startupSettings, bool isTray)
    {
        if (_backgroundStarted || Exiting || Dispatcher.HasShutdownStarted)
            return;

        _backgroundStarted = true;

        // DNS адаптеров по выбору человека (AdapterDns, 08.11): новый адаптер
        // или правка руками снова получают выбранное. В фоне: без расхождения
        // команд нет вовсе, а с ним netsh и сброс кэша идут до секунд.
        // Если движки уже работают, а смена AdapterDns отложена до перезапуска
        // в виджете — не применяем черновик раньше перезапуска движков.
        var adapterDnsSettings = PendingChangesService.Current.EffectiveAdapterDnsSettings(startupSettings);
        if (adapterDnsSettings is { AdapterDns: not AdapterDnsMode.Keep } dns)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var result = await Proxy.AdapterDns.ApplyAsync(dns);

                    if (result.Changed.Count > 0 || result.Failed.Count > 0)
                        Journal.Write("DNS", "адаптеры при запуске: " + result.Describe(dns.AdapterDns));
                }
                catch (Exception ex)
                {
                    Journal.Write("DNS", "адаптеры при запуске: " + ex.GetBaseException().Message);
                }
            });
        }

        // Прокси Telegram без движков (вкладка «TG Proxy», 12.10) — с окном,
        // в том числе в трее после автозапуска.
        EngineControl.SyncTelegramProxy();

        // Новые адреса голоса Discord и игровых серверов Roblox — в списки «через VPN».
        LogLearnWatch.StartAll();

        // Мёртвые пины к посредникам — на живые: с 03.11 раз в сутки, с 05.11 раз в 6 часов.
        PinRefreshWatch.Start();

        // Объявления разработчика и ответы по отправленным отчётам (раз в 4 часа).
        NotificationsWatch.Start();

        // «Маршруты» читаются заранее только при открытом окне: в --tray разбор всех правил,
        // списков и значков в фоне держал бы десятки мегабайт памяти, пока человек не откроет окно.
        // При открытии окна из трея прогрев запускается после первого кадра (TrayIcon.Show).
        if (!isTray)
            Views.RoutesView.Prepare();

        // Автопополнение маршрутов программ видит соединения только через
        // наблюдение (13.10). С 19.10 оно идёт, пока программа запущена,
        // а не с запуска окна до выхода (AutoFillWatch).
        AutoFillWatch.Start(Dispatcher);

        // Просьбы nz start, stop и restart: у неё прав нет, у окна есть (11.11).
        EngineRequestWatch.Start();

        // «Замерить все» само через минуту — если включено в «Настройках
        // туннеля» (владелец 07.10). И при запуске в трей, и с окном.
        StartupSweep.Start();

        // Память замеров серверов — стирается по сроку (владелец 07.10, неделя).
        ServerMemoryClock.Start();

        // Значок программы сменился с прошлого запуска (обновлением) — Windows
        // перечитывает свой кеш значков, иначе закреплённый на панели задач
        // ярлык показывал бы прежний (владелец 21.10, IconCache). В фоне,
        // чтобы GDI+ и SHA-256 не задерживали появление окна.
        _ = Task.Run(() =>
        {
            try
            {
                IconCache.RefreshIfChanged(ProgramIconStamp(), AppSettings.DefaultPath);
            }
            catch (Exception)
            {
                // Удобство: не вышло — значок сменится, когда Windows сочтёт кеш устаревшим.
            }
        });

        // Закреплённая на панели задач кнопка — в цветах темы, а не значок
        // из exe (владелец 21.10, TaskbarPin).
        TaskbarPin.Start(Dispatcher);

        if (!isTray)
            _ = StartupUpdate.RunAsync(tray: false);
    }

    private static void PruneProgramRoutes(AppSettings? settings)
    {
        if (settings is not { ProgramRoutes.Count: > 0 })
            return;

        // Из доменов программ — имена, о которых решил человек (ProgramRoutes.Prune,
        // 08.11). Только у кого программы есть — разбор правил со списками стоит
        // десятых долей секунды.
        try
        {
            var (engine, _) = Zapret.RuleSetExpander.LoadFor(settings);
            var pruned = Core.Rules.ProgramRoutes.Prune(engine, AppSettings.DefaultPath);

            if (pruned.Count > 0)
            {
                Journal.Write("маршруты", "из маршрутов программ убраны имена со своим решением человека: "
                    + string.Join(", ", pruned.Select(p => $"{p.Name} ({p.Program})")));
            }
        }
        catch (Exception ex)
        {
            Journal.Write("маршруты", "почистить маршруты программ не вышло: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Автозапуск: сперва движки, потом обновление — закачка пойдёт с обходом,
    /// а обновлённая программа вернётся в трей и поднимет их снова.
    /// </summary>
    private static async Task StartOnLogonThenUpdateAsync(AppSettings? startupSettings)
    {
        // Ожидание и повторные проверки процессов/файлов — целиком в фоне,
        // чтобы цикл до 75 с не дёргал поток окна. Чистка маршрутов программ
        // идёт до подъёма движков, чтобы конфиг не собрался с выученным лишним.
        await Task.Run(() =>
        {
            PruneProgramRoutes(startupSettings);
            return StartOnLogonAsync();
        });
        await StartupUpdate.RunAsync(tray: true);

        if (!Exiting)
            _ = Task.Run(ReconcileAutostartResolversAsync);
    }

    /// <summary>
    /// Отпечаток значка, вшитого в exe: сменился с прошлого запуска — значит, обновлением.
    /// </summary>
    /// <remarks>
    /// По самим точкам значка, а не по номеру версии: версия меняется каждым
    /// выпуском, а кеш значков стоит перечитывать, только когда сменился значок.
    /// </remarks>
    private static string ProgramIconStamp()
    {
        using var icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)!;
        using var bitmap = icon.ToBitmap();
        using var png = new MemoryStream();

        bitmap.Save(png, System.Drawing.Imaging.ImageFormat.Png);

        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(png.ToArray()))[..16];
    }

    /// <summary>
    /// Поднимает движки при входе в систему.
    /// </summary>
    /// <remarks>
    /// <para>
    /// С повторами и с записью в журнал, и то и другое по делу. Прежде вызов
    /// стоял брошенной задачей — <c>_ = StartAsync(...)</c>, — и его исход
    /// не проверял никто: значок появлялся, движки не поднимались, и узнать
    /// причину было негде. Окна в этот момент нет, сказать человеку нечем,
    /// поэтому исход пишется туда же, куда пишет супервизор.
    /// </para>
    /// <para>
    /// Повторы нужны из-за того, когда именно это происходит. Задача срабатывает
    /// по входу в систему, а сеть к этому моменту поднимается не всегда:
    /// адаптер ещё договаривается, DNS не отвечает, подписка не читается.
    /// Через полминуты то же самое обычно проходит.
    /// </para>
    /// <para>
    /// <b>Успехом считается поднявшийся движок, а не запустившийся супервизор.</b>
    /// Это исправление жалобы 19.09: «трей запускается, программа запускается,
    /// а движки нужно поднимать кнопкой». <see cref="EngineControl.StartAsync"/>
    /// отвечает «Движки поднимаются» сразу, как только порождён процесс
    /// супервизора, — дальше тот может пять раз не поднять sing-box и сдаться,
    /// а в журнале уже стоит «движки подняты с попытки 1». Ровно это и стояло
    /// там семь раз подряд, и повторы, заведённые ради неготовой сети,
    /// не срабатывали ни разу: первая попытка всегда «удавалась».
    /// </para>
    /// </remarks>
    private static async Task StartOnLogonAsync()
    {
        TimeSpan[] waits = [TimeSpan.Zero, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(45)];

        long manualBefore = EngineControl.ManualGeneration;
        bool TakenOverManually() => EngineControl.ManualGeneration != manualBefore;

        for (int attempt = 0; attempt < waits.Length; attempt++)
        {
            if (Exiting || TakenOverManually())
            {
                if (TakenOverManually())
                    Note("автозапуск: управление движками взято вручную — автозапуск завершён");
                return;
            }

            if (waits[attempt] > TimeSpan.Zero)
                await Task.Delay(waits[attempt]).ConfigureAwait(false);

            if (Exiting || TakenOverManually())
            {
                if (TakenOverManually())
                    Note("автозапуск: управление движками взято вручную — автозапуск завершён");
                return;
            }

            try
            {
                // Кто-то мог успеть поднять их руками, пока мы ждали.
                //
                // Мерка — «работают», а не «здоровы». Дело автозапуска
                // поднять движки, а не починить чужую подписку: служба,
                // чей процесс жив, поднята, даже если наружу не доходит.
                var state = State();

                if (EngineHealth.Running(state))
                {
                    Note($"автозапуск: движки уже работают (попытка {attempt + 1})");
                    return;
                }

                // Недоподнятое надо снять: второй супервизор поверх первого
                // дерётся с ним за TUN и WinDivert, и проигрывают оба.
                // Драйвер WinDivert при повторе не выгружаем (Vanguard).
                if (state?.IsSupervisorAlive() == true)
                    await EngineControl.StopAsync("автозапуск при входе: прежние движки", CancellationToken.None, unloadDriver: false).ConfigureAwait(false);

                if (Exiting || TakenOverManually())
                {
                    if (TakenOverManually())
                        Note("автозапуск: управление движками взято вручную — автозапуск завершён");
                    return;
                }

                // На холодном входе USB Wi-Fi / DHCP поднимаются позже задачи планировщика:
                // если собрать конфиг гибрида до появления системных DNS, они не попадут
                // в route_address TUN, а защита от утечки DNS (WFP) потом заблокирует
                // прямые запросы к ним (отчёт 06.12). Если сеть уже готова — 0 мс ожидания.
                if (attempt == 0)
                {
                    var currentSettings = AppSettings.Load(AppSettings.DefaultPath);
                    if (currentSettings.NeedsProxy || currentSettings.NeedsDnsEngine)
                    {
                        var waited = System.Diagnostics.Stopwatch.StartNew();
                        var discovered = await Proxy.SystemResolvers.WaitForAnyAsync(
                            TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(1), CancellationToken.None).ConfigureAwait(false);

                        if (discovered.Count > 0 && waited.Elapsed >= TimeSpan.FromMilliseconds(500))
                            Note($"автозапуск: дождался резолверов системы ({discovered.Count}) за {waited.Elapsed.TotalSeconds:0.#} с");
                        else if (discovered.Count == 0)
                            Note("автозапуск: за 15 с резолверы системы не появились — запускаю как есть");
                    }
                }

                if (Exiting || TakenOverManually())
                {
                    if (TakenOverManually())
                        Note("автозапуск: управление движками взято вручную — автозапуск завершён");
                    return;
                }

                var outcome = await EngineControl.StartAsync("автозапуск при входе", CancellationToken.None).ConfigureAwait(false);

                if (Exiting || TakenOverManually())
                {
                    if (TakenOverManually())
                        Note("автозапуск: управление движками взято вручную — автозапуск завершён");
                    return;
                }

                if (!outcome.Ok)
                {
                    Note($"автозапуск, попытка {attempt + 1} из {waits.Length}: {outcome.Message}");
                    continue;
                }

                var waitResult = await WaitUntilHealthyAsync(manualBefore).ConfigureAwait(false);
                if (waitResult == AutostartWait.Running)
                {
                    Note($"автозапуск: движки подняты с попытки {attempt + 1}");
                    return;
                }

                if (waitResult == AutostartWait.HandedOver)
                {
                    Note("автозапуск: управление движками взято вручную — автозапуск завершён");
                    return;
                }

                Note($"автозапуск, попытка {attempt + 1} из {waits.Length}: "
                    + EngineHealth.Complaint(State()));
            }
            catch (Exception ex)
            {
                if (Exiting || TakenOverManually())
                {
                    if (TakenOverManually())
                        Note("автозапуск: управление движками взято вручную — автозапуск завершён");
                    return;
                }

                Note($"автозапуск, попытка {attempt + 1} из {waits.Length}: "
                    + ex.GetBaseException().Message);
            }
        }

        if (Exiting || TakenOverManually())
            return;

        Note("автозапуск: движки поднять не удалось. Откройте окно и запустите руками.");
        ProblemOffer.Notify(ProblemDetector.FromEngineStartFailure(
            "Автозапуск не смог поднять движки",
            EngineHealth.Complaint(State())));
    }

    /// <summary>
    /// Однократная допроверка после автозапуска: если медленный адаптер (USB Wi-Fi,
    /// ZeroTier) получил свои DNS уже после сборки <c>singbox.json</c>, пересобирает
    /// маршруты TUN одним мягким перезапуском (без выгрузки драйвера Monkey).
    /// </summary>
    private static async Task ReconcileAutostartResolversAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(20)).ConfigureAwait(false);

            if (Exiting || UpdateRun.Busy || StartupUpdate.Holding)
                return;

            if (!EngineHealth.Running(State()))
                return;

            var settings = AppSettings.Load(AppSettings.DefaultPath);
            if (!settings.NeedsProxy && !settings.NeedsDnsEngine)
                return;

            var missed = Proxy.SystemResolvers.MissedByConfig(settings.ProxyConfigPath);
            if (missed.Count == 0)
                return;

            var vanguard = Core.Diagnostics.VanguardScan.Detect();
            if (vanguard.Active)
            {
                Note($"автозапуск: появились резолверы системы мимо туннеля ({string.Join(", ", missed)}), "
                    + $"но активен Riot Vanguard ({vanguard.GameProcess ?? "vgc.exe"}) — перезапуск отложен");
                return;
            }

            Note($"автозапуск: после старта появились резолверы системы мимо туннеля ({string.Join(", ", missed)}) — "
                + "перезапускаю движки для пересборки маршрутов DNS");
            await EngineControl.RestartAsync("автозапуск: новые резолверы системы", CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Note("автозапуск: проверка резолверов после старта не вышла: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Сколько ждать, пока движки поднимутся, прежде чем счесть попытку неудачной.
    /// </summary>
    /// <remarks>
    /// С запасом: супервизор перезапускает упавшую службу пять раз с растущим
    /// ожиданием — 2, 4, 8, 16, 32 секунды, — и ровно такая лесенка вытянула
    /// sing-box 19.09 в 11:17, когда первый запуск завершился кодом 1. Срок
    /// короче этой лесенки объявлял бы неудачей то, что само чинится.
    /// </remarks>
    private static readonly TimeSpan HealthyWithin = TimeSpan.FromSeconds(75);

    /// <summary>
    /// Ждёт, пока службы не поднимутся.
    /// </summary>
    /// <remarks>
    /// Именно поднимутся, а не станут здоровыми. Ждать здоровья значит
    /// ждать живой подписки — а её может не быть неделями, и всё это время
    /// автозапуск сносил бы исправные движки и поднимал заново.
    /// </remarks>
    private enum AutostartWait
    {
        Running,
        TimedOutOrDead,
        HandedOver,
    }

    private static async Task<AutostartWait> WaitUntilHealthyAsync(long manualBefore)
    {
        var until = DateTime.UtcNow + HealthyWithin;

        while (DateTime.UtcNow < until)
        {
            if (Exiting)
                return AutostartWait.TimedOutOrDead;

            if (EngineControl.ManualGeneration != manualBefore)
                return AutostartWait.HandedOver;

            await Task.Delay(TimeSpan.FromSeconds(2)).ConfigureAwait(false);

            if (Exiting)
                return AutostartWait.TimedOutOrDead;

            if (EngineControl.ManualGeneration != manualBefore)
                return AutostartWait.HandedOver;

            var state = State();

            if (EngineHealth.Running(state))
                return AutostartWait.Running;

            // Супервизор сдался — ждать больше нечего, его лесенка кончилась.
            if (state is not null && !state.IsSupervisorAlive())
                return EngineControl.ManualGeneration != manualBefore
                    ? AutostartWait.HandedOver
                    : AutostartWait.TimedOutOrDead;
        }

        return EngineControl.ManualGeneration != manualBefore
            ? AutostartWait.HandedOver
            : AutostartWait.TimedOutOrDead;
    }

    /// <summary>Состояние, оставленное супервизором.</summary>
    private static SupervisorState? State() => SupervisorState.Load(SupervisorState.DefaultPath);

    /// <summary>Строка в общий журнал: при автозапуске окна нет.</summary>
    /// <remarks>
    /// С датой, а не только со временем. Журнал общий, и супервизор пишет
    /// в него полную дату; строки автозапуска без неё невозможно отнести
    /// к дню — при разборе 19.09 пришлось искать их по соседним строкам,
    /// чтобы узнать, сегодняшние они или недельной давности.
    /// </remarks>
    private static void Note(string message)
    {
        try
        {
            using var log = Supervisor.SharedLogWriter.TryOpen(
                Path.Combine("runtime", "supervisor.log"));

            log?.WriteLine($"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}");
        }
        catch (Exception)
        {
            // Потеря строки журнала не должна ронять то, о чём она.
        }
    }

    /// <summary>Выход по-настоящему, а не прятки в трей.</summary>
    /// <remarks>
    /// Крестик отменяет закрытие и прячет окно; без этого признака выход
    /// из меню значка отменялся бы тем же обработчиком, и программа
    /// не закрывалась бы вовсе.
    /// </remarks>
    internal static bool Exiting;

    private TrayIcon? _tray;

    protected override void OnExit(ExitEventArgs e)
    {
        Themes.Changed -= Mods.ModRuntime.Current.NotifyThemeChanged;
        Mods.ModRuntime.Current.ShutdownAll();
        TaskbarPin.Stop();

        // Замер при запуске мог ещё идти — его пробник не должен пережить окно.
        StartupSweep.Stop();

        // Прокси Telegram без движков держит окно — гасим штатно, чтобы
        // успеть почистить файл состояния и не ждать только Job-объекта.
        TgWsProxyKeeper.Stop();
        BackdropVideo.Stop();

        _tray?.Dispose();
        SingleInstance.Release();

        base.OnExit(e);
    }

    /// <summary>
    /// Перезапускает только процесс окна, не останавливая супервизор и движки.
    /// Нужно для полной выгрузки, удаления или обновления загруженных сборок модов.
    /// </summary>
    internal static bool RestartWindow(string? openSection = "mods")
    {
        try
        {
            var exe = Environment.ProcessPath;

            if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
                return false;

            var psi = new System.Diagnostics.ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = Environment.CurrentDirectory,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add($"{WaitExitSwitch}={Environment.ProcessId}");

            if (!string.IsNullOrWhiteSpace(openSection))
                psi.ArgumentList.Add($"{OpenSectionSwitch}={openSection.Trim()}");

            System.Diagnostics.Process.Start(psi)?.Dispose();

            Exiting = true;
            Current.Shutdown(0);
            return true;
        }
        catch (Exception ex)
        {
            Journal.Write("моды", "перезапустить окно не вышло: " + ex.GetBaseException().Message);
            return false;
        }
    }

    private static string? ArgValue(string[] args, string key)
    {
        var prefix = key + "=";

        foreach (var arg in args)
        {
            if (arg.StartsWith(prefix, StringComparison.Ordinal))
                return arg[prefix.Length..];
        }

        return null;
    }

    private static void WaitForPreviousWindowIfRequested(string[] args)
    {
        if (ArgValue(args, WaitExitSwitch) is not { } raw || !int.TryParse(raw, out int pid) || pid <= 0)
            return;

        try
        {
            using var previous = System.Diagnostics.Process.GetProcessById(pid);
            previous.WaitForExit(10_000);
        }
        catch (Exception)
        {
            // Прежний процесс уже вышел.
        }
    }

    /// <summary>
    /// Поднимает движки без окна — ровно как кнопка «Запустить».
    /// </summary>
    /// <remarks>
    /// Через <see cref="EngineControl"/>, как и кнопка. Свой запуск
    /// процессов отличался бы рабочим каталогом, правами или ключами,
    /// и разбор вёлся бы не над тем, что у человека.
    /// </remarks>
    private async void RunStart(bool noMods)
    {
        int code = 1;
        bool modsLoaded = false;

        try
        {
            // При запуске планировщиком / --start транспортные моды и их службы
            // должны быть подняты и записаны в mods-services.json так же, как в окне.
            Mods.ModRuntime.Current.Prepare(noMods);
            Mods.ModRuntime.Current.LoadEnabledMods();
            modsLoaded = true;

            code = await Headless.StartAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Show(ex, fatal: true);
        }
        finally
        {
            if (modsLoaded)
            {
                try { Mods.ModRuntime.Current.ShutdownAll(); }
                catch (Exception) { }
            }

            Shutdown(code);
        }
    }

    /// <summary>Окно подмены файлов после закрытия прежней версии.</summary>
    private void RunApply(string[] args)
    {
        if (Views.ApplyOptions.Parse(args) is not { } options)
        {
            Shutdown(2);
            return;
        }

        Themes.ApplyBuiltIn();
        ShutdownMode = ShutdownMode.OnMainWindowClose;

        var window = new Views.UpdateApplyWindow(options);
        MainWindow = window;
        window.Show();
    }

    private async void RunStop()
    {
        int code = 0;
        try
        {
            Journal.Write("движки", "остановка — ключ --stop");
            await SupervisorHost.StopAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            Show(ex, fatal: true);
            code = 1;
        }
        finally
        {
            Shutdown(code);
        }
    }

    /// <summary>
    /// Гасит движки и закрывает работающий интерфейс.
    /// </summary>
    /// <remarks>
    /// Движки первыми: интерфейс, ушедший раньше, ничего не решает, а движки,
    /// оставшиеся без него, держат TUN и WinDivert. Код 1 — интерфейс
    /// не вышел за десять секунд, и build.cmd скажет об этом сам.
    /// </remarks>
    private async void RunQuit()
    {
        int code = 1;
        try
        {
            Journal.Write("движки", "остановка и выход окна — ключ --quit (build.cmd)");
            await SupervisorHost.StopAsync(CancellationToken.None);

            bool gone = await Task.Run(() => SingleInstance.RequestQuit(TimeSpan.FromSeconds(10)));
            code = gone ? 0 : 1;
        }
        catch (Exception ex)
        {
            Show(ex, fatal: true);
        }
        finally
        {
            Shutdown(code);
        }
    }

    /// <summary>
    /// Работает супервизором вместо показа окна.
    /// </summary>
    /// <remarks>
    /// Ctrl+C у процесса без консоли нет: останавливает его само окно, убивая
    /// по PID из файла состояния. Поэтому отмены здесь нет — выход только
    /// по завершению работы супервизора.
    /// </remarks>
    private async void RunAsSupervisor(string[] args)
    {
        int code = 1;
        try
        {
            // Окно просит остановиться событием, а не только убивает (SupervisorStop):
            // тогда службы гасятся своим порядком, sing-box — штатно.
            code = await SupervisorHost.RunAsync(args, NetZapret.Supervisor.SupervisorStop.Listen());
        }
        catch (Exception ex)
        {
            Show(ex, fatal: true);
        }
        finally
        {
            Shutdown(code);
        }
    }

    /// <summary>Показывать сбои некому: процесс работает без окна.</summary>
    private static bool _headless;

    /// <summary>
    /// Показывает сбой и продолжает работу, если это возможно.
    /// </summary>
    /// <remarks>
    /// Сбой в одном разделе не повод закрывать окно: остальные пять работают,
    /// и человек, у которого не читается подписка, вправе дойти до проверки
    /// блокировок. Необработанное исключение при этом не замалчивается —
    /// оно названо, с местом в коде.
    /// </remarks>
    private void ShowAndKeepRunning(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Show(e.Exception, fatal: _headless);
        e.Handled = true;

        // Безоконному процессу (--supervisor, --start, --stop, --quit) незачем
        // оставаться пустым зомби в памяти после необработанного сбоя.
        if (_headless)
            Shutdown(1);
    }

    /// <summary>О чём уже сказали.</summary>
    /// <remarks>
    /// Сбой при отрисовке повторяется на каждом кадре, и без этого набора
    /// окно с сообщением открывалось поверх предыдущего снова и снова:
    /// первый же отказ шрифта дал два окна подряд, и закрыть их получалось
    /// не сразу. Один и тот же сбой стоит показать один раз.
    /// </remarks>
    private static readonly HashSet<string> Told = [];

    private static void Show(Exception? error, bool fatal)
    {
        if (error is null)
            return;

        var secrets = SupportReport.CollectKnownSecrets();
        var safeMessage = SupportReport.Redact(error.Message, secrets);
        var presentation = ProblemDetector.DescribeGuiException(error, fatal, safeMessage);

        lock (Told)
        {
            if (!Told.Add(presentation.DeduplicationKey))
                return;
        }

        var text = presentation.DialogText;

        try
        {
            var log = Path.Combine("logs", "gui.log");
            Directory.CreateDirectory("logs");

            // Текст исключения бывает с куском конфига — ключи без значения, как во всех журналах.
            File.AppendAllText(log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {SupportReport.Redact(error.ToString(), secrets)}\n\n");
            text += $"\n\nЗаписано в {Path.GetFullPath(log)}";
        }
        catch (Exception)
        {
            // Не записалось — не беда, показать всё равно показали.
        }

        // В роли супервизора окна нет, и показывать сообщение некому: оно
        // повисло бы невидимым модальным окном у процесса, который держит
        // весь трафик машины. Запись в журнал выше уже сделана.
        if (_headless)
            return;

        MessageBox.Show(
            text,
            "NetZapret",
            MessageBoxButton.OK,
            fatal ? MessageBoxImage.Error : MessageBoxImage.Warning);

        if (presentation.OfferReport)
            ProblemOffer.Notify(ProblemDetector.FromUnhandledException(error), immediateUserAction: true);
    }

    /// <remarks>
    /// Не нашли — оставляем как есть. Разделы скажут об этом сами, каждый
    /// про своё: так понятнее, чем одно окно с ошибкой при запуске.
    /// Признак установки — см. <see cref="InstallRoot"/>: прежний, папка
    /// config, срабатывал в System32 и обрывал поиск (issue #3).
    /// </remarks>
    private static void MoveToInstallDirectory() => InstallRoot.MoveTo();
}
