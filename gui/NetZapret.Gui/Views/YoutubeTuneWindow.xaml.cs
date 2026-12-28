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
/// Автонастройка YouTube отдельным окном: шаги «Симптомы → Замер → Решение → Проверка»
/// и таблицы шага — решения, страница и превью, узлы видео, было и стало.
/// </summary>
public partial class YoutubeTuneWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    private static readonly string[] Steps = ["Симптомы", "Замер", "Решение", "Проверка"];

    private sealed record SymptomItem(YoutubeSymptoms Flag, string Title, string Hint, string Glyph);

    private static readonly SymptomItem[] SymptomItems =
    [
        new(
            YoutubeSymptoms.SiteBroken,
            "Не открывается сайт YouTube или поиск",
            "Главная страница, поиск, комментарии или каналы не грузятся (www.youtube.com)",
            "\uE774"),
        new(
            YoutubeSymptoms.ThumbnailsBroken,
            "Не грузятся превью роликов или аватарки",
            "Серые или пустые обложки видео и значки каналов (i.ytimg.com, yt3.ggpht.com)",
            "\uEB9F"),
        new(
            YoutubeSymptoms.PopularStall,
            "Популярные видео висят или бесконечно крутятся",
            "Даже свежие и популярные ролики долго стартуют (кэш провайдера, QUIC)",
            "\uE768"),
        new(
            YoutubeSymptoms.RareOrSlow,
            "Редкие ролики не грузятся или низкая скорость",
            "Старые видео, перемотка или 1080p/4K тормозят (зарубежные узлы googlevideo, nz_first2)",
            "\uEC4A"),
        new(
            YoutubeSymptoms.StreamsFreeze,
            "Стримы долго запускаются или подвисают",
            "Прямые трансляции стартуют с задержкой или подфризивают (QUIC, сброс соединений)",
            "\uE93E"),
    ];

    private YoutubeSymptoms _symptoms;
    private VideoNodesReport? _before;
    private YoutubeDecision? _decision;
    private readonly TuneRollbackSession<YoutubeTune> _session = new();
    private bool _busy;
    private bool _onSymptomsStep = true;
    private CancellationTokenSource? _work;

    /// <summary>Настройку записали или сняли — «Десинку» обновить карточку.</summary>
    public event Action? Changed;

    /// <summary>Текущие выбранные симптомы (для тестов и отладки).</summary>
    internal YoutubeSymptoms SelectedSymptoms => _symptoms;

    /// <summary>Накопленная история отката текущей открытой сессии окна (для тестов).</summary>
    internal TuneRollbackSession<YoutubeTune> RollbackSession => _session;

    public YoutubeTuneWindow()
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        try
        {
            var saved = AppSettings.Load(AppSettings.DefaultPath).Youtube;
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
        }
        else if (IsLoaded)
        {
            BackSymptoms.IsEnabled = true;
            Remeasure.IsEnabled = true;
            Rollback.IsEnabled = true;
            ShowRollback();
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

        Status.Text = "Отметьте, что именно не работает в YouTube, и нажмите «Проверить» — или оставьте пустым для полной проверки всех частей и узлов видео.";

        Body.Children.Add(Head("Что происходит с YouTube?"));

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
        Status.Text = "Проверяю страницу, превью, аватарки, кэш провайдера и десять зарубежных узлов видео. Около 20 секунд…";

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
                return VideoNodesRun.TuneAsync(settings, symptoms, progress, token, "окно");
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
    internal void ShowMeasureOutcome(VideoNodesReport? report, YoutubeDecision? decision, string? why)
    {
        _onSymptomsStep = false;
        SetDoneState(false);
        Body.Children.Clear();
        BackSymptoms.Visibility = Visibility.Visible;
        Remeasure.Visibility = Visibility.Visible;
        ShowRollback();

        if (decision?.Tune is not { } tune || report is null)
        {
            if (decision is { Choices.Count: > 0 })
            {
                Body.Children.Add(Head("Что выяснилось"));
                Body.Children.Add(ChoicesTable(decision.Choices));
            }

            if (report is { Parts.Count: > 0 })
            {
                Body.Children.Add(Head("Страница и превью", top: Body.Children.Count > 0 ? 22 : 0));
                Body.Children.Add(PartsTable(report.Parts));
            }

            if (report is not null)
            {
                Body.Children.Add(Head("Узлы видео", top: Body.Children.Count > 0 ? 22 : 0));
                Body.Children.Add(NodesTable(report));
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

        if (report.Parts.Count > 0)
        {
            Body.Children.Add(Head("Страница и превью", top: 22));
            Body.Children.Add(PartsTable(report.Parts));
        }

        Body.Children.Add(Head("Узлы видео", top: 22));
        Body.Children.Add(NodesTable(report));

        bool hasChanges = tune.Active || decision.ServicePin is { Found: true } || decision.HasCleanupFixes;
        bool sameAsCurrent = false;
        if (hasChanges && decision.ServicePin is not { Found: true } && !decision.HasCleanupFixes)
        {
            var current = AppSettings.Load(AppSettings.DefaultPath);
            var info = VideoNodesRun.InspectPreset(current);
            sameAsCurrent = YoutubeAddon.SameLine(current.Youtube, tune, info.HasRecipe, info.HasQuicUpgrade);
        }

        bool effectiveChanges = hasChanges && !sameAsCurrent;
        bool siteFailed = report.Parts.Any(p => p.Kind == YoutubePartKind.Site && p.Measured && !p.Healthy);
        bool hasUnresolvedFailure = decision.Choices.Any(c => c.EffectiveTone == YoutubeChoiceTone.Danger)
            || report.Parts.Any(p => p.Measured && !p.Healthy)
            || report.ForeignHttpOk == false
            || report.CacheHttpOk == false;

        if (effectiveChanges)
        {
            Status.Text = $"Итог: {DescribeAll(tune, decision)}. «Применить» — запишет, перезапустит движки и перемерит.";
            PrimaryAction.Content = "Применить";
            PrimaryAction.IsEnabled = true;
        }
        else if (decision.NothingLeft)
        {
            Status.Text = siteFailed
                ? "Десинк не пробил блокировку YouTube: страница не открылась. Перемерьте позже (возможен временный сбой) либо переведите YouTube в «Маршрутах» на «через VPN»."
                : "Десинк для YouTube сделал, что мог: узлы не открываются и с рецептом. Дальше — «Маршруты», YouTube через VPN.";
            PrimaryAction.Content = "Применить";
            PrimaryAction.IsEnabled = false;
        }
        else if (decision.SuggestThumbnailsVpn)
        {
            Status.Text = "Превью (i.ytimg.com) не пробились десинком — переведите только «Превью видео» YouTube в «Маршрутах» на «через VPN».";
            PrimaryAction.Content = "Применить";
            PrimaryAction.IsEnabled = false;
        }
        else if (hasUnresolvedFailure)
        {
            Status.Text = "Часть проверок YouTube не прошла, а в десинке менять нечего — см. таблицу выше и попробуйте «Перемерить».";
            PrimaryAction.Content = "Применить";
            PrimaryAction.IsEnabled = false;
        }
        else if (sameAsCurrent)
        {
            Status.Text = $"Текущая автонастройка уже работает ({DescribeAll(tune, decision)}) — менять в десинке нечего.";
            PrimaryAction.Content = "Обновить замер";
            PrimaryAction.IsEnabled = true;
        }
        else
        {
            Status.Text = "Все проверенные части YouTube уже работают. «Записать» отметит это — пресет останется как есть.";
            PrimaryAction.Content = "Записать";
            PrimaryAction.IsEnabled = true;
        }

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
            var info = VideoNodesRun.InspectPreset(currentSettings);
            var stepPrevious = currentSettings.Youtube;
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
                    YoutubeTuneLog.Failed("не удалось убрать помехи: " + cleanupResult.Error, "окно");
                    if (IsLoaded)
                        Status.Text = "Не удалось убрать помехи: " + cleanupResult.Error;
                    return;
                }

                stepCleanup = cleanupResult.Applied;
                if (!IsLoaded || token.IsCancellationRequested)
                    return;
            }

            if (decision.ServicePin is { Found: true } pin)
            {
                Status.Text = $"Записываю пин «{pin.SolutionName}» в hosts и «Маршруты»…";
                bool haveIpV6 = await HostsEditor.HasIpV6Async(token);
                var pinResult = await Task.Run(() => VideoNodesRun.ApplyServicePin(pin, haveIpV6), token);

                if (!IsLoaded || token.IsCancellationRequested)
                    return;

                if (!pinResult.Ok)
                {
                    if (stepCleanup.Any)
                        await Task.Run(() => TuneCleanup.RollbackForeignHostsAndRules(stepCleanup), CancellationToken.None);

                    YoutubeTuneLog.Failed("пин сервиса не записался: " + pinResult.Error, "окно");
                    Status.Text = "Не удалось записать пин сервиса: " + pinResult.Error;
                    return;
                }

                stepPins = pinResult.Applied;
                stepHaveIpV6 = haveIpV6;
            }

            var appliedPinId = stepPins.FirstOrDefault()?.SolutionId;
            _ = TuneCleanup.RemoveFakeSwaps(currentSettings.FakeSwaps, decision.ClearFakeSwaps, out var expectedRemovedSwaps);
            var cleanupSummary = (stepCleanup with { RemovedFakeSwaps = expectedRemovedSwaps }).Describe();
            var (_, removedSwaps) = VideoNodesRun.SaveWithRemovedSwaps(
                tune,
                who: "окно",
                appliedPin: appliedPinId,
                clearFakeSwaps: decision.ClearFakeSwaps,
                cleanupSummary: cleanupSummary);
            stepCleanup = stepCleanup with { RemovedFakeSwaps = removedSwaps };

            // Запоминаем состояние сессии до этого шага: автооткат при неудачном перезамере
            // вернёт только текущий шаг, а ручная кнопка «Откатить» — всю накопленную сессию.
            var sessionBeforeStep = _session.CaptureSnapshot();
            _session.RecordStep(stepPrevious, stepPreviousCapture: null, stepChangedCapture: false, stepPins, stepHaveIpV6, stepCleanup);
            Changed?.Invoke();

            // Строка winws2 та же, пин не ставился и помехи не правились — движки не трогаем и не перемеряем.
            if (stepPins.Count == 0
                && !stepCleanup.Any
                && YoutubeAddon.SameLine(stepPrevious, tune, info.HasRecipe, info.HasQuicUpgrade))
            {
                ShowSteps(4);
                Status.Text = "Записано. В работе десинка ничего не меняется — движки не перезапускались.";
                SetDoneState(true);
                return;
            }

            Status.Text = "Записано. Перезапускаю движки…";
            // Не отменяем перезапуск при закрытии окна, чтобы не оставлять движки остановленными.
            var restarted = await EngineControl.RestartAsync("автонастройка YouTube", CancellationToken.None);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            if (!restarted.Ok)
            {
                YoutubeTuneLog.Failed("движки не перезапустились: " + restarted.Message, "окно");
                Status.Text = "Движки не перезапустились: " + restarted.Message + " Настройка записана — подействует со следующего запуска.";
                return;
            }

            Status.Text = "Жду, пока десинк поднимется…";

            if (!await VideoNodesRun.WaitDesyncAsync(TimeSpan.FromSeconds(40), token))
            {
                if (!IsLoaded)
                    return;

                YoutubeTuneLog.Failed("десинк не поднялся за 40 с после перезапуска — перезамер не делался", "окно");
                Status.Text = "Десинк не поднялся за 40 секунд — перемерить нечем. Настройка записана; проверьте «Перемерить», когда движки поднимутся.";
                return;
            }

            if (!IsLoaded)
                return;

            Status.Text = "Перемеряю страницу, превью и узлы видео, около 20 секунд…";
            var (after, _) = await Task.Run(() => VideoNodesRun.MeasureAsync(AppSettings.Load(AppSettings.DefaultPath), token), token);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            if (after is null)
            {
                Status.Text = "Перезамер не вышел — настройка остаётся.";
                return;
            }

            var (worse, said) = VideoNodesRun.Compare(before, after);
            YoutubeTuneLog.Compared(after, said, worse, "окно");

            Body.Children.Clear();
            Body.Children.Add(Head("Было и стало"));
            Body.Children.Add(CompareTable(before, after));
            if (after.Parts.Count > 0)
            {
                Body.Children.Add(Head("Страница и превью после применения", top: 22));
                Body.Children.Add(PartsTable(after.Parts));
            }

            Body.Children.Add(Head("Узлы видео после применения", top: 22));
            Body.Children.Add(NodesTable(after));
            BodyScroll.ScrollToTop();

            if (!worse)
            {
                ShowSteps(4);
                bool anyPartFailed = after.Parts.Any(p => p.Measured && !p.Healthy);
                Status.Text = stepCleanup.Any && anyPartFailed
                    ? "Помехи сняты и настройка применена, но часть служб YouTube ещё не ответила — нажмите «Перемерить», чтобы подобрать рецепт уже по чистой сети."
                    : after.Tcp >= before.Tcp
                        ? "Готово: не хуже, чем было, — настройка остаётся."
                        : $"Настройка остаётся: TCP {before.Tcp} → {after.Tcp} из {after.Tries} — в пределах разброса одинаковых прогонов (до {VideoNodesRun.Spread}), "
                            + "отличить от случайности нельзя. Узлы без фильтра в таблице показывают, теряет ли сейчас сама сеть.";
                SetDoneState(true);
                return;
            }

            // Автооткат снимает только правки текущего шага, не возвращая назад битые hosts/правила,
            // успешно снятые на предыдущем проходе в этой же сессии окна.
            if (stepPins.Count > 0)
            {
                var pinErr = await Task.Run(() => VideoNodesRun.RollbackServicePin(stepPins, stepHaveIpV6), CancellationToken.None);
                if (pinErr is not null)
                    YoutubeTuneLog.Failed("не удалось снять пин сервиса при откате: " + pinErr, "окно");
            }

            if (stepCleanup.Any)
            {
                var cleanErr = await Task.Run(() => TuneCleanup.RollbackForeignHostsAndRules(stepCleanup), CancellationToken.None);
                if (cleanErr is not null)
                    YoutubeTuneLog.Failed("не удалось вернуть снятые помехи при откате: " + cleanErr, "окно");
            }

            VideoNodesRun.Save(
                stepPrevious,
                who: "окно, откат после перезамера",
                restoreFakeSwaps: stepCleanup.RemovedFakeSwaps);
            if (stepPins.Count > 0 || stepCleanup.Any)
            {
                YoutubeTuneLog.RolledBack(
                    stepPrevious,
                    "окно, откат после перезамера",
                    stepPins.FirstOrDefault()?.SolutionId,
                    stepCleanup.Any ? stepCleanup.Describe() : null);
            }
            _session.Restore(sessionBeforeStep);
            Changed?.Invoke();
            Status.Text = "Стало хуже — возвращаю прежнее и перезапускаю движки…";
            var back = await EngineControl.RestartAsync("автонастройка YouTube: откат", CancellationToken.None);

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

    /// <summary>«Откатить» видно, пока настройка стоит или её только что применили.</summary>
    private void ShowRollback()
    {
        YoutubeTune? saved = null;
        try
        {
            saved = AppSettings.Load(AppSettings.DefaultPath).Youtube;
        }
        catch (Exception)
        {
        }

        ShowRollback(saved);
    }

    internal void ShowRollback(YoutubeTune? saved)
    {
        Rollback.Visibility = _session.HasApplied
            || _session.Pins.Count > 0
            || _session.Cleanup.Any
            || saved is { Active: true }
            || !string.IsNullOrWhiteSpace(saved?.AppliedServicePin)
                ? Visibility.Visible
                : Visibility.Collapsed;
        UpdateLeftFooterMargins();
    }

    private void UpdateLeftFooterMargins()
    {
        bool anyBefore = false;
        foreach (var btn in new[] { BackSymptoms, Remeasure, Rollback })
        {
            if (btn.Visibility != Visibility.Visible)
                continue;

            btn.Margin = anyBefore ? new Thickness(8, 0, 0, 0) : new Thickness(0);
            anyBefore = true;
        }
    }

    private async void OnRollback(object sender, RoutedEventArgs e)
    {
        if (_busy)
            return;

        var snapshot = _session.CaptureSnapshot();
        var back = snapshot.HasApplied ? snapshot.InitialTune : null;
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
            string? removedPinId = null;

            if (rollbackPins.Count > 0)
            {
                pinErr = await Task.Run(() => VideoNodesRun.RollbackServicePin(rollbackPins, rollbackIpV6));
                removedPinId = rollbackPins[0].SolutionId;
            }
            else if (!snapshot.HasApplied && !string.IsNullOrWhiteSpace(current.Youtube?.AppliedServicePin))
            {
                removedPinId = current.Youtube.AppliedServicePin;
                pinErr = await Task.Run(() => VideoNodesRun.RollbackStoredServicePin(removedPinId));
            }

            string? cleanErr = null;
            if (rollbackCleanup.Any)
                cleanErr = await Task.Run(() => TuneCleanup.RollbackForeignHostsAndRules(rollbackCleanup));

            var info = VideoNodesRun.InspectPreset(current);
            VideoNodesRun.Save(
                back,
                who: "окно, кнопка «Откатить»",
                restoreFakeSwaps: rollbackCleanup.RemovedFakeSwaps);
            if (removedPinId is not null || rollbackCleanup.Any)
            {
                YoutubeTuneLog.RolledBack(
                    back,
                    "окно, кнопка «Откатить»",
                    removedPinId,
                    rollbackCleanup.Any ? rollbackCleanup.Describe() : null);
            }
            _session.Reset();
            Changed?.Invoke();

            var said = back is { Active: true }
                ? $"возвращено прежнее: {YoutubeAddon.Describe(back)}"
                : "автонастройка снята — пресет как есть";
            if (removedPinId is not null)
                said += pinErr is null ? "; пин сервиса снят" : $"; пин сервиса не снялся ({pinErr})";
            if (rollbackCleanup.Any)
                said += cleanErr is null ? "; прежние hosts/правила/подмены возвращены" : $"; часть помех не вернулась ({cleanErr})";

            if (removedPinId is null
                && !rollbackCleanup.Any
                && YoutubeAddon.SameLine(current.Youtube, back, info.HasRecipe, info.HasQuicUpgrade))
            {
                Status.Text = $"Откат: {said}. В работе десинка ничего не меняется — движки не перезапускались.";
                return;
            }

            Status.Text = $"Откат: {said}. Перезапускаю движки…";

            var restarted = await EngineControl.RestartAsync("автонастройка YouTube: откат кнопкой", CancellationToken.None);

            if (IsLoaded)
                Status.Text = restarted.Ok ? $"Откат: {said}." : $"Откат записан ({said}), но движки не перезапустились: {restarted.Message}";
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

    private static string DescribeAll(YoutubeTune tune, YoutubeDecision decision)
    {
        var parts = new List<string>();
        if (decision.RemoveForeignHosts.Count > 0)
            parts.Add($"убрать чужие hosts ({decision.RemoveForeignHosts.Count})");
        if (decision.RuleFixes.Count > 0)
            parts.Add($"исправить правила ({decision.RuleFixes.Count})");
        if (decision.ClearFakeSwaps.Count > 0)
            parts.Add($"сбросить подмены секций ({decision.ClearFakeSwaps.Count})");
        if (tune.Active)
            parts.Add(YoutubeAddon.Describe(tune));
        if (decision.ServicePin is { Found: true } pin)
            parts.Add($"пин: «{pin.SolutionName}»");
        return parts.Count == 0 ? "ничего не меняется" : string.Join("; ", parts);
    }

    private static TextBlock Head(string text, double top = 0) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        FontSize = 15,
        Margin = new Thickness(2, top, 0, 8),
    };

    /// <summary>Таблица: заголовок бледным, строки через черту; ширины колонок — звёздочками.</summary>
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

    private static string ToneBrush(YoutubeChoiceTone tone) => tone switch
    {
        YoutubeChoiceTone.Accent => "Accent",
        YoutubeChoiceTone.Warn => "Warn",
        YoutubeChoiceTone.Danger => "Danger",
        _ => "Muted",
    };

    private static Grid ChoicesTable(IReadOnlyList<YoutubeChoice> choices) => Table(
        [0, 0, 1],
        ["Что", "Решение", "Почему"],
        choices.Select(c => new (string, string?)[] { (c.What, null), (c.Verdict, ToneBrush(c.EffectiveTone)), (c.Why, "Muted") }));

    private static Grid PartsTable(IReadOnlyList<YoutubePartResult> parts)
    {
        var rows = new List<(string, string?)[]>();

        foreach (var p in parts)
        {
            if (p.Tunnelled)
            {
                rows.Add([(p.Label, null), (p.Address ?? "—", "Muted"), ("через VPN", "Muted"), ("—", "Muted"), (p.Detail, "Muted")]);
                continue;
            }

            if (p.Address is null)
            {
                rows.Add([(p.Label, null), ("нет DNS", "Danger"), ("—", "Muted"), ("—", "Muted"), (p.Detail, "Danger")]);
                continue;
            }

            var tcpTls = p.Healthy
                ? $"ок ({p.TlsOk}/{p.Tries}, {p.BestTlsMs} мс)"
                : p.ServerError
                    ? $"ошибка сервера ({p.ServerStatus})"
                    : p.HttpThrottled
                        ? "TLS ок, троттлинг"
                        : p.HttpStalled
                            ? "TLS ок, поток замер"
                            : p.TcpOk > 0
                                ? (p.TcpOk == p.Tries ? $"TCP ок, TLS {p.TlsOk}/{p.Tries}" : $"TCP {p.TcpOk}/{p.Tries}, TLS {p.TlsOk}/{p.Tries}")
                                : "TCP нет";
            var tcpBrush = p.Healthy ? "Accent" : p.ServerError || p.HttpStalled || p.TcpOk > 0 ? "Warn" : "Danger";

            rows.Add(
            [
                (p.Label, null),
                ($"{p.Host} · {p.Address}", "Muted"),
                (tcpTls, tcpBrush),
                (Share(p.QuicOk, p.QuicTries), Shade(p.QuicOk, p.QuicTries)),
                (p.Detail, p.Healthy ? "Muted" : "Warn"),
            ]);
        }

        return Table([0, 0, 0, 0, 1], ["Часть", "Адрес", "TCP / TLS", "QUIC", "Состояние"], rows);
    }

    private static string Share(int ok, int tries) => tries == 0 ? "—" : $"{ok} из {tries}";

    private static string? Shade(int ok, int tries) => tries == 0 ? "Muted" : ok == tries ? null : ok == 0 ? "Danger" : "Warn";

    private static string Filter(NodeFilter filter) => filter switch
    {
        NodeFilter.Open => "отвечает любому имени",
        NodeFilter.GoogleOnly => "только имени Google",
        NodeFilter.Closed => "не отвечает никому",
        _ => "—",
    };

    private static Grid NodesTable(VideoNodesReport report)
    {
        var rows = new List<(string, string?)[]>();

        if (report.CacheNode is { } cache)
        {
            var cacheNote = report.CacheHttpOk == false
                ? "HTTPS /generate_204 замер после TLS"
                : cache.GoogleSite
                    ? "своего кэша нет: всё видео — с зарубежных узлов"
                    : "с него идёт популярное";

            rows.Add(
            [
                (cache.GoogleSite ? $"{cache.Short.Replace("rr1---", string.Empty)} · площадка Google" : $"{cache.Short.Replace("rr1---", string.Empty)} · кэш провайдера", cache.GoogleSite ? "Warn" : "Accent"),
                (cache.PingMs is { } p ? $"{p} мс" : "—", null),
                (Share(cache.Tcp, cache.Tries), Shade(cache.Tcp, cache.Tries)),
                (Share(cache.Quic, cache.QuicTries), Shade(cache.Quic, cache.QuicTries)),
                ("—", "Muted"),
                ("—", "Muted"),
                (cacheNote, report.CacheHttpOk == false ? "Warn" : "Muted"),
            ]);
        }

        foreach (var node in report.Nodes)
        {
            if (!node.Measured)
            {
                rows.Add([(node.Short, "Muted"), ("—", "Muted"), ("—", "Muted"), ("—", "Muted"), ("—", "Muted"), ("—", "Muted"), (node.Describe(), "Muted")]);
                continue;
            }

            rows.Add(
            [
                (node.Short.Replace("rr1---", string.Empty), null),
                (node.PingMs is { } p ? $"{p} мс" : "—", node.PingMs is null ? "Danger" : null),
                (Share(node.Tcp, node.Tries), Shade(node.Tcp, node.Tries)),
                (Share(node.Quic, node.QuicTries), Shade(node.Quic, node.QuicTries)),
                (node.Lagged > 0 ? $"{node.Lagged}" : "—", node.Lagged > 0 ? "Accent" : "Muted"),
                (node.CeilingMbit is { } m ? $"~{m:0} Мбит/с" : "—", "Muted"),
                (Filter(node.Filter), node.Filter == NodeFilter.Closed ? "Danger" : node.Filter == NodeFilter.Open ? null : "Muted"),
            ]);
        }

        return Table([0, 0, 0, 0, 0, 0, 1],
            ["Узел", "Пинг", "TCP", "QUIC", "Малое окно", "Потолок 64 КБ", "Мимо обхода"], rows);
    }

    private static Grid CompareTable(VideoNodesReport before, VideoNodesReport after)
    {
        int lagBefore = before.Measured.Sum(n => n.Lagged), lagAfter = after.Measured.Sum(n => n.Lagged);

        var rows = new List<(string, string?)[]>
        {
            new (string, string?)[]
            {
                ("TCP узлов видео", null),
                (Share(before.Tcp, before.Tries), null),
                (Share(after.Tcp, after.Tries), after.Tcp < before.Tcp - VideoNodesRun.Spread ? "Danger" : after.Tcp >= before.Tcp ? "Accent" : null),
                ($"одинаковые прогоны расходятся до {VideoNodesRun.Spread} из 30 — меньше этого не в счёт", "Muted"),
            },
            new (string, string?)[]
            {
                ("QUIC", null),
                (Share(before.Quic, before.QuicTries), null),
                (Share(after.Quic, after.QuicTries), null),
                (after.QuicTries > 0 && after.Quic == 0 ? "ноль после «выбросить QUIC» — так и задумано" : string.Empty, "Muted"),
            },
            new (string, string?)[]
            {
                ("С малым окном", null),
                ($"{lagBefore}", null),
                ($"{lagAfter}", null),
                ("ответы на 0,2 с позже обычного — рецепт включил малое окно; сразу после перезапуска модуль ещё не помнит срезанные узлы, их меньше", "Muted"),
            },
        };

        if (before.Parts.Any(p => p.Measured) && after.Parts.Any(p => p.Measured))
        {
            int pb = before.Parts.Count(p => p.Healthy), tb = before.Parts.Count(p => p.Measured);
            int pa = after.Parts.Count(p => p.Healthy), ta = after.Parts.Count(p => p.Measured);
            rows.Insert(0,
            [
                ("Страница и превью", null),
                ($"{pb} из {tb}", null),
                ($"{pa} из {ta}", pa < pb ? "Danger" : pa >= pb ? "Accent" : null),
                ("www.youtube.com, i.ytimg.com, yt3.ggpht.com (TLS и загрузка HTTPS)", "Muted"),
            ]);
        }

        return Table([0, 0, 0, 1], ["", "Было", "Стало", ""], rows);
    }
}
