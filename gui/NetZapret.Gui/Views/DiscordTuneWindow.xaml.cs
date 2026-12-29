using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using NetZapret.Core;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>
/// Автонастройка Discord отдельным окном (12.12): шаги «Симптомы → Замер → Решение → Проверка».
/// </summary>
public partial class DiscordTuneWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private static readonly string[] Steps = ["Симптомы", "Замер", "Решение", "Проверка"];

    private sealed record SymptomItem(DiscordSymptoms Flag, string Title, string Hint, string Glyph);

    private static readonly SymptomItem[] SymptomItems =
    [
        new(
            DiscordSymptoms.StartupOrUpdates,
            "Зависает на запуске или проверке обновлений",
            "Бесконечное «Starting» / «Checking for updates» (updates.discord.com)",
            "\uE895"),
        new(
            DiscordSymptoms.ChatOrGateway,
            "Не грузятся чаты, сообщения или сайт",
            "Пустые каналы, бесконечная загрузка, ошибки отправки (discord.com, gateway.discord.gg)",
            "\uE8BD"),
        new(
            DiscordSymptoms.MediaOrImages,
            "Не грузятся картинки, аватарки или вложения",
            "Чёрные/пустые превью, долгая загрузка медиа (CDN, media.discordapp.net, QUIC)",
            "\uEB9F"),
        new(
            DiscordSymptoms.VoiceConnect,
            "Не подключается к голосу (RTC_CONNECTING / NO_ROUTE)",
            "Зависает на входе в голосовой канал (discord.media 443 и 2083, UDP звука)",
            "\uE720"),
        new(
            DiscordSymptoms.VoiceUnstable,
            "Пинг 5000 мс или обрывы голоса через пару минут",
            "Скачки пинга, пропадает звук, переподключения в звонке (подделка и UDP-секция голоса)",
            "\uEC4A"),
    ];

    private DiscordSymptoms _symptoms;
    private DiscordProbeReport? _before;
    private DiscordDecision? _decision;
    private readonly TuneRollbackSession<DiscordTune> _session = new();
    private bool _busy;
    private bool _onSymptomsStep = true;
    private CancellationTokenSource? _work;

    /// <summary>Настройку записали или сняли — «Десинку» обновить карточку.</summary>
    public event Action? Changed;

    /// <summary>Текущие выбранные симптомы (для тестов и отладки).</summary>
    internal DiscordSymptoms SelectedSymptoms => _symptoms;

    /// <summary>Накопленная история отката текущей открытой сессии окна (для тестов).</summary>
    internal TuneRollbackSession<DiscordTune> RollbackSession => _session;

    public DiscordTuneWindow()
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        // Если раньше уже делали автонастройку — подставим прежние симптомы для удобства.
        try
        {
            var saved = AppSettings.Load(AppSettings.DefaultPath).Discord;
            if (saved is not null)
                _symptoms = saved.Symptoms;
        }
        catch (Exception)
        {
        }

        ShowSymptomsStep();

        Closed += (_, _) =>
        {
            CancelSafely(Interlocked.Exchange(ref _work, null));
        };
    }

    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        BusyBar.IsIndeterminate = busy;
        BusyBar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        if (busy)
        {
            PrimaryAction.IsEnabled = false;
            BackSymptoms.IsEnabled = false;
            Remeasure.IsEnabled = false;
            Rollback.IsEnabled = false;
            ClearCache.IsEnabled = false;
        }
        else if (IsLoaded)
        {
            BackSymptoms.IsEnabled = true;
            Remeasure.IsEnabled = true;
            Rollback.IsEnabled = true;
            ClearCache.IsEnabled = true;
            ShowRollback();
            ShowClearCache();
        }
    }

    /// <summary>На шаге 4 убирает неактивную «Применить» и делает «Готово» главным действием.</summary>
    internal void SetDoneState(bool done)
    {
        PrimaryAction.IsDefault = !done;
        CloseButton.IsDefault = done;

        if (done)
        {
            PrimaryAction.Visibility = Visibility.Collapsed;
            CloseButton.Style = (Style)Application.Current.Resources["Primary"];
            CloseButton.Margin = new Thickness(0, 0, 0, 4);
            CloseButton.Padding = new Thickness(18, 8, 18, 8);
            CloseButton.Content = "Готово";
        }
        else
        {
            PrimaryAction.Visibility = Visibility.Visible;
            CloseButton.Style = (Style)Application.Current.Resources["Ghost"];
            CloseButton.Margin = new Thickness(0, 0, 8, 4);
            CloseButton.Padding = new Thickness(14, 8, 14, 8);
            CloseButton.Content = "Закрыть";
        }
    }

    private int _shownStep = -1;

    /// <summary>Полоса шагов: до <paramref name="current"/> — пройдены.</summary>
    private void ShowSteps(int current)
    {
        bool stepChanged = _shownStep >= 0 && _shownStep != current;
        _shownStep = current;
        if (stepChanged && IsLoaded)
            Motion.Reveal(Body, dy: 8, ms: 160);

        StepBar.Children.Clear();

        for (int i = 0; i < Steps.Length; i++)
        {
            bool done = i < current, now = i == current;

            var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            string fgKey = now ? "Accent" : done ? "Text" : "Faint";

            if (done)
            {
                var check = new TextBlock
                {
                    Text = "\uE73E",
                    FontSize = 12,
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                check.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
                check.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
                row.Children.Add(check);
            }
            else
            {
                var num = new TextBlock
                {
                    Text = $"{i + 1}",
                    FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 7, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                num.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
                row.Children.Add(num);
            }

            var label = new TextBlock
            {
                Text = Steps[i],
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, fgKey);
            row.Children.Add(label);

            var pill = new Border
            {
                CornerRadius = new CornerRadius(14),
                BorderThickness = new Thickness(1.5),
                Padding = new Thickness(12, 6, 14, 6),
                Child = row,
            };
            pill.SetResourceReference(Border.BorderBrushProperty, now ? "Accent" : "Border");
            if (now)
                pill.SetResourceReference(Border.BackgroundProperty, "Raised");
            else
                pill.Background = Brushes.Transparent;

            StepBar.Children.Add(pill);

            if (i < Steps.Length - 1)
            {
                var line = new Border
                {
                    Width = 24,
                    Height = 1.5,
                    Margin = new Thickness(8, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                line.SetResourceReference(Border.BackgroundProperty, "Border");
                StepBar.Children.Add(line);
            }
        }
    }

    private void ShowSymptomsStep()
    {
        _onSymptomsStep = true;
        ShowSteps(0);
        Body.Children.Clear();

        Status.Text = BuildSymptomsStatus(LoadSavedDiscordTune());

        Body.Children.Add(Head("Что происходит с Discord?"));

        foreach (var item in SymptomItems)
        {
            bool selected = _symptoms.HasFlag(item.Flag);
            var toggle = new ToggleButton
            {
                Style = (Style)Application.Current.Resources["Switch"],
                IsChecked = selected,
                IsHitTestVisible = false,
                Focusable = false,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var iconGlyph = new TextBlock
            {
                Style = (Style)Application.Current.Resources["TileGlyph"],
                Text = item.Glyph,
            };
            iconGlyph.SetResourceReference(TextBlock.ForegroundProperty, "Accent");

            var iconBox = new Border
            {
                Style = (Style)Application.Current.Resources["IconTile"],
                Margin = new Thickness(0, 0, 14, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = iconGlyph,
            };

            var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
            texts.Children.Add(new TextBlock
            {
                Text = item.Title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 13.5,
                TextWrapping = TextWrapping.Wrap,
            });
            texts.Children.Add(new TextBlock
            {
                Text = item.Hint,
                Style = (Style)Application.Current.Resources["Caption"],
                Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            });

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            Grid.SetColumn(iconBox, 0);
            Grid.SetColumn(texts, 1);
            Grid.SetColumn(toggle, 2);
            grid.Children.Add(iconBox);
            grid.Children.Add(texts);
            grid.Children.Add(toggle);

            var tile = new Button
            {
                Style = (Style)Application.Current.Resources["Choice"],
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(14, 12, 14, 12),
                Content = grid,
            };
            tile.SetResourceReference(Control.BorderBrushProperty, selected ? "Accent" : "Border");

            tile.Click += (_, _) =>
            {
                if (_busy)
                    return;

                _symptoms ^= item.Flag;
                bool nowOn = _symptoms.HasFlag(item.Flag);
                toggle.IsChecked = nowOn;
                tile.SetResourceReference(Control.BorderBrushProperty, nowOn ? "Accent" : "Border");
            };

            Body.Children.Add(tile);
        }

        BackSymptoms.Visibility = Visibility.Collapsed;
        Remeasure.Visibility = Visibility.Collapsed;
        SetDoneState(false);
        PrimaryAction.Content = "Проверить";
        PrimaryAction.IsEnabled = true;
        ShowRollback();
        ShowClearCache();
        BodyScroll.ScrollToTop();
    }

    private void OnBackSymptoms(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        ShowSymptomsStep();
    }

    private void OnPrimary(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        if (_onSymptomsStep)
            OnMeasure(sender, e);
        else
            OnApply(sender, e);
    }

    private async void OnMeasure(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        using var work = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _work, work));
        var token = work.Token;

        _onSymptomsStep = false;
        SetDoneState(false);
        SetBusy(true);
        ShowSteps(1);
        Body.Children.Clear();
        BackSymptoms.Visibility = Visibility.Visible;
        Remeasure.Visibility = Visibility.Visible;
        ShowRollback();
        ShowClearCache();
        Status.Text = "Проверяю части Discord: обновления, сайт, шлюз, картинки (TCP и QUIC), голос (443, 2083, UDP) и журнал клиента…";

        var progress = new Progress<string>(msg =>
        {
            if (IsLoaded && !token.IsCancellationRequested)
                Status.Text = msg;
        });

        try
        {
            var symptoms = _symptoms;
            var (report, decision, why) = await Task.Run(() =>
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                return DiscordTuneRun.TuneAsync(settings, symptoms, progress, token, "окно");
            }, token);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            ShowMeasureOutcome(report, decision, why);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Замер не вышел: " + ex.GetBaseException().Message;
        }
        finally
        {
            Interlocked.CompareExchange(ref _work, null, work);
            SetBusy(false);
        }
    }

    /// <summary>Отображает результат замера и решения (используется также в тестах окна).</summary>
    internal void ShowMeasureOutcome(DiscordProbeReport? report, DiscordDecision? decision, string? why)
    {
        _onSymptomsStep = false;
        SetDoneState(false);
        Body.Children.Clear();
        BackSymptoms.Visibility = Visibility.Visible;
        Remeasure.Visibility = Visibility.Visible;
        ShowRollback();
        ShowClearCache();

        if (decision?.Tune is not { } tune || report is null)
        {
            if (report is not null)
            {
                Body.Children.Add(Head("Проверка частей Discord"));
                Body.Children.Add(TargetsTable(report));
            }

            if (decision is { Choices.Count: > 0 })
            {
                Body.Children.Insert(0, Head("Что выяснилось"));
                Body.Children.Insert(1, ChoicesTable(decision.Choices));
            }

            Status.Text = why ?? decision?.Reasons.FirstOrDefault() ?? "Судить не по чему.";
            PrimaryAction.IsEnabled = false;
            BodyScroll.ScrollToTop();
            return;
        }

        _before = report;
        _decision = decision;

        ShowSteps(2);
        Body.Children.Add(Head("Что поменять"));
        Body.Children.Add(ChoicesTable(decision.Choices));

        Body.Children.Add(Head("Проверка частей Discord", top: 22));
        Body.Children.Add(TargetsTable(report));

        if (report.Log.RecentAttempts.Count > 0)
        {
            Body.Children.Add(Head("Последние звонки из журнала Discord", top: 22));
            Body.Children.Add(AttemptsTable(report.Log.RecentAttempts));
        }

        bool hasChanges = tune.Active
            || decision.SuggestCapturePreset
            || decision.NewVoiceSubnets.Count > 0
            || decision.ServicePins.Count > 0
            || decision.HasCleanupFixes;
        bool sameAsCurrent = false;
        if (hasChanges
            && !decision.SuggestCapturePreset
            && decision.NewVoiceSubnets.Count == 0
            && decision.ServicePins.Count == 0
            && !decision.HasCleanupFixes)
        {
            var current = AppSettings.Load(AppSettings.DefaultPath);
            var (hasQuic, hasVoiceIp, _, _) = DiscordTuneRun.InspectPreset(current);
            sameAsCurrent = DiscordAddon.SameLine(current.Discord, tune, hasQuic, hasVoiceIp);
        }

        Status.Text = decision.NothingLeft && !hasChanges
            ? "Десинк для сломанных частей Discord не пробил блокировку — переведите их в «Маршрутах» → Discord на «через VPN»."
            : decision.VoiceNeedsVpn && !hasChanges
                ? "Все подделки голоса уже опробованы — для звука голоса переведите «Голос» и «Звук голоса (адреса)» в «Маршрутах» на «через VPN»."
                : sameAsCurrent
                    ? $"Текущая автонастройка уже работает ({DescribeAll(tune, decision)}) — менять в десинке нечего."
                    : hasChanges
                        ? $"Итог: {DescribeAll(tune, decision)}. «Применить» — запишет, перезапустит движки и перемерит."
                        : "Все проверенные части Discord уже работают. «Записать» отметит это — пресет останется как есть.";

        PrimaryAction.Content = sameAsCurrent ? "Обновить замер" : hasChanges ? "Применить" : "Записать";
        PrimaryAction.IsEnabled = true;
        BodyScroll.ScrollToTop();
    }

    private async void OnApply(object sender, RoutedEventArgs e)
    {
        if (_busy || _before is not { } before || _decision is not { Tune: { } tune } decision)
            return;

        using var work = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _work, work));
        var token = work.Token;

        SetBusy(true);
        ShowSteps(3);

        try
        {
            var currentSettings = AppSettings.Load(AppSettings.DefaultPath);
            var (hasQuic, hasVoiceIp, _, _) = DiscordTuneRun.InspectPreset(currentSettings);
            var stepPrevious = currentSettings.Discord;
            var stepPreviousCapture = currentSettings.Capture;
            CaptureWidth? newCapture = decision.SuggestCapturePreset ? CaptureWidth.Preset : null;
            bool stepChangedCapture = newCapture is not null && newCapture != stepPreviousCapture;

            IReadOnlyList<AppliedServicePin> stepPins = [];
            bool stepHaveIpV6 = false;
            var stepCleanup = TuneCleanupApplied.Empty;

            if (decision.RemoveForeignHosts.Count > 0 || decision.RuleFixes.Count > 0)
            {
                Status.Text = "Убираю чужие записи hosts и исправляю мешающие правила…";
                var cleanupResult = await Task.Run(
                    () => TuneCleanup.ApplyForeignHostsAndRules(decision.RemoveForeignHosts, decision.RuleFixes),
                    token);

                if (!cleanupResult.Ok)
                {
                    DiscordTuneLog.Failed("не удалось убрать помехи: " + cleanupResult.Error, "окно");
                    if (IsLoaded)
                        Status.Text = "Не удалось убрать помехи: " + cleanupResult.Error;
                    return;
                }

                stepCleanup = cleanupResult.Applied;
                if (!IsLoaded || token.IsCancellationRequested)
                    return;
            }

            if (decision.ServicePins.Count > 0)
            {
                Status.Text = "Записываю пин сервиса в hosts и «Маршруты»…";
                bool haveIpV6 = await HostsEditor.HasIpV6Async(token);
                var pinResult = await Task.Run(() => DiscordTuneRun.ApplyServicePins(decision.ServicePins, haveIpV6), token);

                if (!IsLoaded || token.IsCancellationRequested)
                    return;

                if (!pinResult.Ok)
                {
                    if (stepCleanup.Any)
                        await Task.Run(() => TuneCleanup.RollbackForeignHostsAndRules(stepCleanup), CancellationToken.None);

                    DiscordTuneLog.Failed("пины сервиса не записались: " + pinResult.Error, "окно");
                    Status.Text = "Не удалось записать пин сервиса: " + pinResult.Error;
                    return;
                }

                stepPins = pinResult.Applied;
                stepHaveIpV6 = haveIpV6;
            }

            // Не теряем ID пинов, уже записанных на более раннем шаге, чтобы кнопка «Снять» после
            // закрытия окна сняла все пины этой настройки; но в appliedServicePins передаём только
            // пины этого шага, чтобы журнал и флаг перезапуска не срабатывали повторно на старых пинах.
            var mergedPinIds = TuneSessionMerge.MergePinIds(stepPrevious?.AppliedServicePins, stepPins);
            var tuneToSave = mergedPinIds.Count > 0
                ? tune with { AppliedServicePins = mergedPinIds.ToList() }
                : tune;
            var stepPinIds = stepPins.Select(p => p.SolutionId).ToList();
            var plannedSwaps = TuneCleanup.RemoveFakeSwaps(currentSettings.FakeSwaps, decision.ClearFakeSwaps, out var expectedRemovedSwaps);
            _ = plannedSwaps;
            var cleanupSummary = (stepCleanup with { RemovedFakeSwaps = expectedRemovedSwaps }).Describe();
            var (_, removedSwaps) = DiscordTuneRun.SaveWithRemovedSwaps(
                tuneToSave,
                newCapture,
                decision.NewVoiceSubnets,
                who: "окно",
                appliedServicePins: stepPinIds,
                clearFakeSwaps: decision.ClearFakeSwaps,
                cleanupSummary: cleanupSummary);
            stepCleanup = stepCleanup with { RemovedFakeSwaps = removedSwaps };

            // Запоминаем состояние сессии до этого шага: автооткат при неудачном перезамере
            // вернёт только текущий шаг, а ручная кнопка «Откатить» — всю накопленную сессию.
            var sessionBeforeStep = _session.CaptureSnapshot();
            _session.RecordStep(stepPrevious, stepPreviousCapture, stepChangedCapture, stepPins, stepHaveIpV6, stepCleanup);
            Changed?.Invoke();

            bool sameLine = !stepChangedCapture
                && decision.NewVoiceSubnets.Count == 0
                && stepPins.Count == 0
                && !stepCleanup.Any
                && DiscordAddon.SameLine(stepPrevious, tune, hasQuic, hasVoiceIp);

            if (sameLine)
            {
                ShowSteps(4);
                Status.Text = "Записано. В работе десинка ничего не меняется — движки не перезапускались.";
                SetDoneState(true);
                return;
            }

            Status.Text = "Записано. Перезапускаю движки…";
            // Не отменяем перезапуск при закрытии окна: иначе StopAsync успевает погасить движки,
            // а StartTurnAsync отменяется, и пользователь остаётся без сети/десинка (отчёт NZ-2DCFFF, 13.12).
            var restarted = await EngineControl.RestartAsync("автонастройка Discord", CancellationToken.None);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            if (!restarted.Ok)
            {
                DiscordTuneLog.Failed("движки не перезапустились: " + restarted.Message, "окно");
                Status.Text = "Движки не перезапустились: " + restarted.Message + " Настройка записана — подействует со следующего запуска.";
                return;
            }

            Status.Text = "Жду, пока десинк поднимется…";

            if (!await VideoNodesRun.WaitDesyncAsync(TimeSpan.FromSeconds(40), token))
            {
                if (!IsLoaded)
                    return;

                DiscordTuneLog.Failed("десинк не поднялся за 40 с после перезапуска — перезамер не делался", "окно");
                Status.Text = "Десинк не поднялся за 40 секунд — перемерить нечем. Настройка записана; нажмите «Перемерить», когда движки поднимутся.";
                return;
            }

            if (!IsLoaded)
                return;

            Status.Text = "Перемеряю части Discord после применения…";
            var (after, _) = await Task.Run(() => DiscordTuneRun.MeasureAsync(AppSettings.Load(AppSettings.DefaultPath), token), token);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            if (after is null)
            {
                Status.Text = "Перезамер не вышел — настройка остаётся.";
                return;
            }

            var (worse, said) = DiscordTuneRun.Compare(before, after);
            DiscordTuneLog.Compared(after, said, worse, "окно");

            Body.Children.Clear();
            Body.Children.Add(Head("Было и стало"));
            Body.Children.Add(CompareTable(before, after));
            Body.Children.Add(Head("Части Discord после применения", top: 22));
            Body.Children.Add(TargetsTable(after));
            BodyScroll.ScrollToTop();

            if (!worse)
            {
                ShowSteps(4);
                bool touchedVoice = tune.VoiceIpFallback || !string.IsNullOrWhiteSpace(tune.VoiceFakeBlob);
                bool udpRegressed = before.Udp is { Responded: true } && after.Udp is { Responded: false, RouteReachable: false };
                Status.Text = stepCleanup.Any && after.HealthyCount < after.MeasuredCount
                    ? "Помехи сняты и настройка применена, но часть служб Discord ещё не ответила — нажмите «Перемерить», чтобы подобрать рецепт уже по чистой сети."
                    : udpRegressed
                        ? "TCP-части стали лучше, но проба UDP перестала отвечать — проверьте голос в Discord; если не работает, нажмите «Откатить»."
                        : touchedVoice && after.Udp is not { Responded: true }
                            ? BuildAppliedVoiceStatus(tune)
                            : "Готово: стало не хуже — настройка остаётся.";
                SetDoneState(true);
                return;
            }

            // Автооткат снимает только правки текущего шага, не возвращая назад битые hosts/правила,
            // успешно снятые на предыдущем проходе в этой же сессии окна.
            if (stepPins.Count > 0)
            {
                var pinErr = await Task.Run(() => DiscordTuneRun.RollbackServicePins(stepPins, stepHaveIpV6), CancellationToken.None);
                if (pinErr is not null)
                    DiscordTuneLog.Failed("не удалось снять пины сервиса при откате: " + pinErr, "окно");
            }

            if (stepCleanup.Any)
            {
                var cleanErr = await Task.Run(() => TuneCleanup.RollbackForeignHostsAndRules(stepCleanup), CancellationToken.None);
                if (cleanErr is not null)
                    DiscordTuneLog.Failed("не удалось вернуть снятые помехи при откате: " + cleanErr, "окно");
            }

            DiscordTuneRun.Save(
                stepPrevious,
                stepChangedCapture ? stepPreviousCapture : null,
                who: "окно, откат после перезамера",
                restoreFakeSwaps: stepCleanup.RemovedFakeSwaps);
            if (stepPins.Count > 0 || stepCleanup.Any)
            {
                DiscordTuneLog.RolledBack(
                    stepPrevious,
                    "окно, откат после перезамера",
                    stepPins.Select(p => p.SolutionId).ToList(),
                    stepCleanup.Any ? stepCleanup.Describe() : null);
            }
            _session.Restore(sessionBeforeStep);
            Changed?.Invoke();
            Status.Text = "Стало хуже — возвращаю прежнее и перезапускаю движки…";
            var back = await EngineControl.RestartAsync("автонастройка Discord: откат", CancellationToken.None);

            if (!IsLoaded)
                return;

            Status.Text = back.Ok
                ? "Стало хуже — прежнее возвращено."
                : "Стало хуже — прежнее записано, но движки не перезапустились: " + back.Message;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Не вышло: " + ex.GetBaseException().Message;
        }
        finally
        {
            Interlocked.CompareExchange(ref _work, null, work);
            SetBusy(false);
        }
    }

    private static DiscordTune? LoadSavedDiscordTune()
    {
        try
        {
            return AppSettings.Load(AppSettings.DefaultPath).Discord;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Подсказка на шаге 1: при активной голосовой подделке объясняет, как перейти к следующей без «Снять» (отчёт NZ-0B2CBA 29.12).</summary>
    internal static string BuildSymptomsStatus(DiscordTune? current)
    {
        if (current is { Active: true } && DiscordTuner.DescribeVoiceLadder(current.VoiceFakeBlob) is { } vp)
        {
            return vp.NextName is { } nextName
                ? $"Сейчас активна подделка голоса {vp.CurrentName} ({vp.Step} из {vp.Total}). Чтобы попробовать следующую ({nextName}), отметьте симптом голоса и нажмите «Проверить» — «Снять» / «Откатить» нажимать не нужно."
                : $"Сейчас активна последняя подделка голоса из набора ({vp.CurrentName}, {vp.Step} из {vp.Total}). Для голоса можно сменить регион канала или перевести его на VPN в «Маршрутах».";
        }

        return "Отметьте, что именно не работает в Discord, и нажмите «Проверить» — или оставьте пустым для полной проверки всех частей.";
    }

    /// <summary>Итоговая строка шага 4 после применения голосовой подделки, когда живого звонка для автопроверки UDP не было.</summary>
    internal static string BuildAppliedVoiceStatus(DiscordTune tune)
    {
        if (DiscordTuner.DescribeVoiceLadder(tune.VoiceFakeBlob) is { } vp)
        {
            return vp.NextName is { } nextName
                ? $"Готово: TCP-части не хуже, настройка остаётся ({vp.CurrentName}, {vp.Step} из {vp.Total}). Проверьте заход в голосовой канал (при необходимости перезапустите Discord). Если голос не завёлся — не нажимайте «Снять» / «Откатить», а нажмите «Перемерить» (или «Настроить» позже), чтобы попробовать {nextName}."
                : $"Готово: TCP-части не хуже, настройка остаётся ({vp.CurrentName}, {vp.Step} из {vp.Total} — последняя в наборе). Проверьте голосовой канал; если не помогло — смените регион канала или переведите голос на VPN в «Маршрутах».";
        }

        return "Готово: TCP-части не хуже, настройка остаётся. Проверьте заход в голосовой канал Discord (при необходимости перезапустите клиент Discord); если голос не завёлся — откройте автонастройку снова без «Снять» или нажмите «Откатить».";
    }

    private void ShowRollback()
    {
        DiscordTune? saved = null;
        try
        {
            saved = AppSettings.Load(AppSettings.DefaultPath).Discord;
        }
        catch (Exception)
        {
        }

        ShowRollback(saved);
    }

    internal void ShowRollback(DiscordTune? saved)
    {
        Rollback.Visibility = _session.HasApplied
            || _session.Pins.Count > 0
            || _session.Cleanup.Any
            || saved is { Active: true }
            || saved?.AppliedServicePins is { Count: > 0 }
                ? Visibility.Visible
                : Visibility.Collapsed;
        UpdateLeftFooterMargins();
    }

    private int _cacheCheckGen;

    private void ShowClearCache()
    {
        int gen = ++_cacheCheckGen;
        var dispatcher = Dispatcher;

        _ = Task.Run(() =>
        {
            bool hasCache;
            try
            {
                hasCache = DiscordCache.HasCache();
            }
            catch (Exception)
            {
                hasCache = false;
            }

            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            _ = dispatcher.BeginInvoke(() =>
            {
                if (!IsLoaded || gen != _cacheCheckGen)
                    return;

                ClearCache.Visibility = hasCache ? Visibility.Visible : Visibility.Collapsed;
                UpdateLeftFooterMargins();
            });
        });
    }

    private void UpdateLeftFooterMargins()
    {
        bool anyBefore = false;
        foreach (var btn in new[] { BackSymptoms, Remeasure, Rollback, ClearCache })
        {
            if (btn.Visibility != Visibility.Visible)
                continue;

            btn.Margin = anyBefore ? new Thickness(8, 0, 0, 0) : new Thickness(0);
            anyBefore = true;
        }
    }

    private async void OnClearCache(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        bool primaryWasEnabled = PrimaryAction.IsEnabled;
        SetBusy(true);
        Status.Text = "Очищаю кэш Discord и сбрасываю кэш DNS…";

        try
        {
            var result = await Task.Run(() => DiscordCache.Clear());
            if (!IsLoaded)
                return;

            if (result.Ok)
                DiscordTuneLog.Note("очистка кэша Discord: " + result.Message, "окно");

            Status.Text = result.Message;
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Очистить кэш не вышло: " + ex.GetBaseException().Message;
        }
        finally
        {
            SetBusy(false);
            if (IsLoaded)
                PrimaryAction.IsEnabled = primaryWasEnabled;
        }
    }

    private async void OnRollback(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var snapshot = _session.CaptureSnapshot();
        var back = snapshot.HasApplied ? snapshot.InitialTune : null;
        CaptureWidth? backCapture = snapshot.HasApplied && snapshot.CaptureChanged ? snapshot.InitialCapture : null;
        var rollbackPins = snapshot.Pins;
        var rollbackIpV6 = snapshot.HaveIpV6;
        var rollbackCleanup = snapshot.Cleanup;
        bool wasDone = PrimaryAction.Visibility != Visibility.Visible;
        bool primaryWasEnabled = PrimaryAction.IsEnabled;

        SetBusy(true);

        try
        {
            var current = AppSettings.Load(AppSettings.DefaultPath);
            string? pinErr = null;
            IReadOnlyList<string> removedPinIds = [];
            if (rollbackPins.Count > 0)
            {
                pinErr = await Task.Run(() => DiscordTuneRun.RollbackServicePins(rollbackPins, rollbackIpV6));
                removedPinIds = rollbackPins.Select(p => p.SolutionId).ToList();
            }
            else if (!snapshot.HasApplied && current.Discord?.AppliedServicePins is { Count: > 0 } storedPins)
            {
                removedPinIds = storedPins;
                pinErr = await Task.Run(() => DiscordTuneRun.RollbackStoredServicePins(storedPins));
            }

            string? cleanErr = null;
            if (rollbackCleanup.Any)
                cleanErr = await Task.Run(() => TuneCleanup.RollbackForeignHostsAndRules(rollbackCleanup));

            var (hasQuic, hasVoiceIp, _, _) = DiscordTuneRun.InspectPreset(current);
            DiscordTuneRun.Save(
                back,
                backCapture,
                who: "окно, кнопка «Откатить»",
                restoreFakeSwaps: rollbackCleanup.RemovedFakeSwaps);
            if (removedPinIds.Count > 0 || rollbackCleanup.Any)
            {
                DiscordTuneLog.RolledBack(
                    back,
                    "окно, кнопка «Откатить»",
                    removedPinIds,
                    rollbackCleanup.Any ? rollbackCleanup.Describe() : null);
            }
            _session.Reset();
            Changed?.Invoke();

            var said = back is { Active: true }
                ? $"возвращено прежнее: {DiscordAddon.Describe(back)}"
                : "автонастройка снята — пресет как есть";
            if (removedPinIds.Count > 0)
                said += pinErr is null ? "; пины сервиса сняты" : $"; часть пинов не снялась ({pinErr})";
            if (rollbackCleanup.Any)
                said += cleanErr is null ? "; прежние hosts/правила/подмены возвращены" : $"; часть помех не вернулась ({cleanErr})";

            if (backCapture is null
                && removedPinIds.Count == 0
                && !rollbackCleanup.Any
                && DiscordAddon.SameLine(current.Discord, back, hasQuic, hasVoiceIp))
            {
                Status.Text = $"Откат: {said}. В работе десинка ничего не меняется — движки не перезапускались.";
                return;
            }

            Status.Text = $"Откат: {said}. Перезапускаю движки…";
            var restarted = await EngineControl.RestartAsync("автонастройка Discord: откат кнопкой", CancellationToken.None);

            if (IsLoaded)
            {
                Status.Text = restarted.Ok
                    ? $"Откат: {said}."
                    : $"Откат записан ({said}), но движки не перезапустились: {restarted.Message}";
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Status.Text = "Откат не вышел: " + ex.GetBaseException().Message;
        }
        finally
        {
            SetBusy(false);
            if (IsLoaded)
            {
                if (wasDone)
                    SetDoneState(true);
                else
                    PrimaryAction.IsEnabled = primaryWasEnabled;
            }
        }
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();

    private static string DescribeAll(DiscordTune tune, DiscordDecision decision)
    {
        var parts = new List<string>();
        if (decision.RemoveForeignHosts.Count > 0)
            parts.Add($"убрать чужие hosts ({decision.RemoveForeignHosts.Count})");
        if (decision.RuleFixes.Count > 0)
            parts.Add($"исправить правила ({decision.RuleFixes.Count})");
        if (decision.ClearFakeSwaps.Count > 0)
            parts.Add($"сбросить подмены секций ({decision.ClearFakeSwaps.Count})");
        if (tune.Active)
            parts.Add(DiscordAddon.Describe(tune));
        if (decision.SuggestCapturePreset)
            parts.Add("перехват → «Как в пресете»");
        if (decision.NewVoiceSubnets.Count > 0)
            parts.Add($"дописать подсети голоса ({decision.NewVoiceSubnets.Count})");
        if (decision.ServicePins.Count > 0)
            parts.Add("пин: " + string.Join(", ", decision.ServicePins.Select(p => $"«{p.SolutionName}»")));
        return parts.Count == 0 ? "ничего не меняется" : string.Join("; ", parts);
    }

    private static TextBlock Head(string text, double top = 0) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        FontSize = 15,
        Margin = new Thickness(2, top, 0, 8),
    };

    private static Grid Table(double[] widths, string[] header, IEnumerable<(string Text, string? Brush)[]> rows)
    {
        var grid = new Grid();

        foreach (var w in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = w > 0 ? new GridLength(w, GridUnitType.Star) : GridLength.Auto });

        int row = 0;

        void Line(IReadOnlyList<(string Text, string? Brush)> cells, bool head)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            if (!head)
            {
                var rule = new Border { BorderThickness = new Thickness(0, 1, 0, 0) };
                rule.SetResourceReference(Border.BorderBrushProperty, "Border");
                Grid.SetRow(rule, row);
                Grid.SetColumnSpan(rule, widths.Length);
                grid.Children.Add(rule);
            }

            for (int c = 0; c < cells.Count; c++)
            {
                var cell = new TextBlock
                {
                    Text = cells[c].Text,
                    TextWrapping = c == cells.Count - 1 ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(2, head ? 0 : 8, 12, head ? 6 : 8),
                    FontSize = head ? 12 : 13,
                    FontWeight = head ? FontWeights.SemiBold : FontWeights.Normal,
                    ToolTip = head ? null : cells[c].Text,
                };
                cell.SetResourceReference(TextBlock.ForegroundProperty, head ? "Muted" : cells[c].Brush is { } b ? b : "Text");

                Grid.SetRow(cell, row);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }

            row++;
        }

        Line(header.Select(h => (h, (string?)null)).ToArray(), head: true);

        foreach (var cells in rows)
            Line(cells, head: false);

        return grid;
    }

    private static Grid ChoicesTable(IReadOnlyList<DiscordChoice> choices) => Table(
        [0, 0, 1],
        ["Что", "Решение", "Почему"],
        choices.Select(c => new (string, string?)[]
        {
            (c.What, null),
            (c.Verdict, ToneBrush(c.Tone)),
            (c.Why, "Muted"),
        }));

    private static string? ToneBrush(DiscordChoiceTone tone) => tone switch
    {
        DiscordChoiceTone.Accent => "Accent",
        DiscordChoiceTone.Warn => "Warn",
        DiscordChoiceTone.Danger => "Danger",
        _ => "Muted",
    };

    private static Grid TargetsTable(DiscordProbeReport report)
    {
        var rows = new List<(string, string?)[]>();

        foreach (var t in report.Targets)
        {
            if (t.Tunnelled)
            {
                rows.Add([(t.Label, null), (t.Address ?? "—", "Muted"), ("через VPN", "Accent"), ("—", "Muted"), (t.Detail, "Muted")]);
                continue;
            }

            if (t.Address is null)
            {
                rows.Add([(t.Label, null), ("нет DNS", "Danger"), ("—", "Muted"), ("—", "Muted"), (t.Detail, "Danger")]);
                continue;
            }

            string tcpTls = t.ServerError
                ? $"ошибка сервера ({t.ServerStatus})"
                : t.HttpThrottled
                    ? "TLS ок, троттлинг"
                    : t.HttpStalled
                        ? "TLS ок, заморозка"
                        : t.PartialIpBlock
                            ? $"пул {t.PoolHealthy}/{t.PoolTotal} (часть IP)"
                            : t.TlsOk > 0
                                ? $"ок ({t.TlsOk}/{t.Tries}, {t.BestTlsMs} мс)"
                                : t.TcpOk > 0
                                    ? (t.TcpOk == t.Tries ? $"TCP ок, TLS 0/{t.Tries}" : $"TCP {t.TcpOk}/{t.Tries}, TLS 0/{t.Tries}")
                                    : $"TCP 0/{t.Tries}";

            string? tcpBrush = t.ServerError
                ? "Warn"
                : t.HttpStalled
                    ? "Danger"
                    : t.PartialIpBlock
                        ? "Warn"
                        : t.TlsOk == t.Tries ? "Accent" : t.TlsOk > 0 ? "Warn" : "Danger";

            string quicText = t.QuicTries > 0 ? $"{t.QuicOk} из {t.QuicTries}" : "—";
            string? quicBrush = t.QuicTries == 0 ? "Muted" : t.QuicOk == t.QuicTries ? "Accent" : t.QuicOk == 0 ? "Danger" : "Warn";

            rows.Add([(t.Label, null), ($"{t.Address}:{t.Port}", "Muted"), (tcpTls, tcpBrush), (quicText, quicBrush), (t.Detail, "Muted")]);
        }

        if (report.Udp is { } udp)
        {
            rows.Add(
            [
                ("Звук голоса (UDP)", null),
                (udp.Target, "Muted"),
                ("—", "Muted"),
                (udp.Responded ? $"ок ({udp.ElapsedMs} мс)" : udp.RouteReachable ? "порт закрыт" : "тишина",
                    udp.Responded ? "Accent" : udp.RouteReachable ? "Muted" : "Danger"),
                (udp.Detail, "Muted"),
            ]);
        }
        else
        {
            rows.Add([("Звук голоса (UDP)", null), ("—", "Muted"), ("—", "Muted"), ("не проверялся", "Muted"), ("в журнале Discord нет недавнего звонка", "Muted")]);
        }

        return Table([0, 0, 0, 0, 1], ["Часть", "Адрес", "TCP / TLS", "QUIC / UDP", "Примечание"], rows);
    }

    private static Grid AttemptsTable(IReadOnlyList<NetZapret.Core.Services.DiscordVoiceLearn.VoiceAttempt> attempts) => Table(
        [0, 0, 0, 1],
        ["Время", "Сервер голоса", "Список", "Исход"],
        attempts.Reverse().Select(a => new (string, string?)[]
        {
            (a.Time ?? "—", "Muted"),
            ($"{a.Address}:{a.Port}", null),
            (a.CoveredBy ?? "вне списка", a.CoveredBy is null ? "Warn" : "Muted"),
            (FormatAttemptOutcome(a.Outcome), AttemptOutcomeBrush(a.Outcome)),
        }));

    internal static string FormatAttemptOutcome(string outcome) => outcome switch
    {
        "RTC_CONNECTED" or "CONNECTED" => "подключился",
        "NO_ROUTE" => "нет маршрута (NO_ROUTE)",
        "DISCONNECTED" or "RTC_DISCONNECTED" => "разорвано до входа",
        "RTC_CONNECTING" or "CONNECTING" or "AUTHENTICATING" => "завис на подключении",
        _ when outcome.StartsWith("закрыто (", StringComparison.Ordinal) => "обрыв " + outcome["закрыто ".Length..],
        _ => outcome,
    };

    private static string AttemptOutcomeBrush(string outcome) => outcome switch
    {
        "RTC_CONNECTED" or "CONNECTED" => "Accent",
        "NO_ROUTE" => "Danger",
        _ when outcome.StartsWith("закрыто (", StringComparison.Ordinal) => "Danger",
        "DISCONNECTED" or "RTC_DISCONNECTED" or "RTC_CONNECTING" or "CONNECTING" or "AUTHENTICATING" => "Warn",
        _ => "Muted",
    };

    private static Grid CompareTable(DiscordProbeReport before, DiscordProbeReport after)
    {
        var rows = new List<(string, string?)[]>
        {
            new (string, string?)[]
            {
                ("TCP / TLS частей", null),
                ($"{before.HealthyCount} из {before.MeasuredCount}", null),
                ($"{after.HealthyCount} из {after.MeasuredCount}",
                    after.HealthyCount < before.HealthyCount ? "Danger" : after.HealthyCount > before.HealthyCount ? "Accent" : null),
                ("учитываются части, идущие мимо VPN", "Muted"),
            },
        };

        if (before.QuicTries > 0 || after.QuicTries > 0)
        {
            rows.Add(
            [
                ("QUIC (CDN / картинки)", null),
                ($"{before.QuicOk} из {before.QuicTries}", null),
                ($"{after.QuicOk} из {after.QuicTries}", null),
                (after.QuicTries > 0 && after.QuicOk == 0 ? "ноль после «выбросить QUIC» — так и задумано" : string.Empty, "Muted"),
            ]);
        }

        if (before.Udp is not null || after.Udp is not null)
        {
            static string UdpWord(VoiceUdpResult? u) => u is null ? "—" : u.Responded ? $"ок ({u.ElapsedMs} мс)" : u.RouteReachable ? "порт закрыт" : "тишина";

            rows.Add(
            [
                ("UDP звука (IP Discovery)", null),
                (UdpWord(before.Udp), null),
                (UdpWord(after.Udp), after.Udp?.Responded == true ? "Accent" : null),
                ("старый порт звонка сервер закрывает после выхода из канала", "Muted"),
            ]);
        }

        return Table([0, 0, 0, 1], ["", "Было", "Стало", ""], rows);
    }
}
