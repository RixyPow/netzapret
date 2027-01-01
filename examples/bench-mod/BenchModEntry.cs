using System.Windows;
using System.Windows.Controls;
using NetZapret.ModApi;

namespace NetZapret.BenchMod;

public sealed class BenchModEntry : IMod
{
    private IModAutomation? _api;
    private CancellationTokenSource? _active;
    private BenchReport? _last;
    private BenchSeries? _control;
    private bool _full;
    private bool _witness;
    private string _status = "";
    private Action? _refresh;

    public void Initialize(IModContext context)
    {
        _api = context.Automation;
        context.RegisterSingBoxHook(BenchRoute.Apply);
        context.RegisterTab(new ModTab("bench", "NZ Bench", "\uE9D9", BuildView)
        {
            Placement = new ModTabPlacement("speed", ModTabPosition.After),
            Tooltip = "Проверка активного туннеля и ссылка на замер канала"
        });
    }

    public void Shutdown()
    {
        _active?.Cancel();
        _refresh = null;
        _api = null;
    }

    private void Status(string text)
    {
        _status = text;
        _refresh?.Invoke();
    }

    private async Task RunAsync(bool control = false)
    {
        if (_active != null) return;
        if (_api is not { } api)
        {
            Status("Обновите NetZapret до 1.15.1 или новее.");
            return;
        }
        using var cts = new CancellationTokenSource();
        _active = cts;
        if (!control) _last = null;
        Status(control ? "Проверяем, что движки остановлены…" : "Проверяем туннель…");
        var progress = new Progress<string>(text =>
        {
            if (_active == cts && !cts.IsCancellationRequested) Status(text + "…");
        });
        try
        {
            var run = new BenchRun(api, progress);
            if (control)
            {
                var result = await Task.Run(() => run.ControlAsync(_full, cts.Token), cts.Token);
                cts.Token.ThrowIfCancellationRequested();
                _control = result;
                if (_last != null) _last = _last with { Control = result };
                _status = !result.Comparable ? "Недостаточно данных без движков. Сравнение недоступно."
                    : _last?.Paired == true ? "Оценка пересчитана. Можно снова включить движки."
                    : "Включите VPN и запустите проверку в том же режиме.";
                return;
            }
            var vpn = await Task.Run(() => run.RunAsync(_full, _witness, cts.Token), cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            SetReport(vpn with { Control = _control });
            _status = vpn.Speed?.DownMbps == null && vpn.Transfer?.Mbps == null
                ? "Нет данных о приёме от Cloudflare. Подробности — в разделе «Качество замера»."
                : _witness && vpn.Receipt == null
                ? "Сервер не подтвердил обмен. Доступны только местные результаты."
                : !vpn.Series.Complete || vpn.Sites.Any(s => s.Status == "Не проверено")
                    ? "Часть проб не завершилась. Доступные результаты — ниже." : "";
        }
        catch (ControlUnavailableException ex) { _status = ex.Message; }
        catch (MissingHookException) { _status = "Нет отдельного маршрута NZ Bench. Перезапустите движки после включения мода."; }
        catch (UnavailableExitException) { _status = "Выбранный сервер недоступен для замера. Проверьте выбор на вкладке «VPN»."; }
        catch (NoTunnelException) { _status = "Включите VPN в NetZapret и дождитесь выбора сервера."; }
        catch (OperationCanceledException) { _status = "Проверка остановлена."; }
        catch (Exception) { _status = "Проверка прервалась. Проверьте подключение и повторите."; }
        finally
        {
            _active = null;
            _refresh?.Invoke();
        }
    }

    internal void SetReport(BenchReport report)
    {
        _full = report.Full;
        _control = report.Control;
        _last = report;
    }

    internal FrameworkElement BuildView()
    {
        var root = new StackPanel();
        root.Children.Add(ModUi.Title("NZ Bench"));
        var settings = new StackPanel();
        var controls = new WrapPanel();
        var mode = ModUi.SegmentGroup(["Быстрый", "Полный"], _full ? 1 : 0, index =>
        {
            _full = index == 1;
            _refresh?.Invoke();
        }).Container;
        mode.Margin = new Thickness(0, 0, 20, 6);
        controls.Children.Add(mode);
        var start = ModUi.PrimaryButton("Проверить VPN", () => _ = RunAsync(), ModIcon.FromGlyph("\uE768"));
        var control = ModUi.GhostButton("Без движков", () =>
        {
            if (!ModUi.Confirm("Замер без движков",
                "Сначала остановите движки на «Главной» и отключите другие VPN. NZ Bench сам ничего не отключает.\n\n"
                + (_full ? "Прямые запросы к speed.cloudflare.com и fsn1-speed.hetzner.com. Оба узла увидят ваш IP. "
                    : "Прямые запросы к speed.cloudflare.com. Cloudflare увидит ваш IP. ")
                + "Сайты, UDP и сервер ссылок в этом замере не участвуют. "
                + (_full ? "Три повтора могут израсходовать несколько гигабайт." : "Возможен расход сотен мегабайт.")
                + "\n\nДля сравнения проверьте VPN до или после этого замера в том же режиме в течение 15 минут.",
                "Замерить напрямую", "Отмена", owner: root)) return;
            _ = RunAsync(true);
        });
        var cancel = ModUi.DangerButton("Остановить", () => _active?.Cancel(), ModIcon.FromGlyph("\uE71A"));
        start.Margin = cancel.Margin = control.Margin = new Thickness(0, 0, 14, 6);
        start.VerticalAlignment = cancel.VerticalAlignment = control.VerticalAlignment = VerticalAlignment.Center;
        controls.Children.Add(start);
        controls.Children.Add(control);
        controls.Children.Add(cancel);
        var toggle = ModUi.Switch(_witness, enabled => _witness = enabled);
        var share = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 6) };
        share.Children.Add(toggle);
        var label = BenchDashboard.Text("Ссылка на замер");
        label.Margin = new Thickness(8, 0, 8, 0);
        share.Children.Add(label);
        share.Children.Add(ModUi.Info("Отдельный обмен с nz-bench.abaztu9.workers.dev. По ссылке видны режим, время, страна выхода, скорость и отклик. Локальная оценка, IP и название VPN не передаются. Срок — 30 дней."));
        controls.Children.Add(share);
        settings.Children.Add(controls);
        var detail = ModUi.Caption("");
        detail.Margin = new Thickness(0, 3, 0, 0);
        settings.Children.Add(detail);
        var basis = ModUi.Caption("");
        basis.Margin = new Thickness(0, 5, 0, 0);
        settings.Children.Add(basis);
        var bar = ModUi.ProgressBar();
        bar.Margin = new Thickness(0, 12, 0, 0);
        settings.Children.Add(bar);
        var message = ModUi.Caption("");
        message.Margin = new Thickness(0, 8, 0, 0);
        settings.Children.Add(message);
        AddCard(root, settings);

        var results = new StackPanel();
        var intro = BenchDashboard.Introduction();
        results.Children.Add(intro);
        root.Children.Add(results);
        BenchReport? rendered = null;
        void Refresh()
        {
            bool busy = _active != null;
            mode.IsEnabled = toggle.IsEnabled = !busy;
            start.Visibility = control.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            cancel.Visibility = bar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            detail.Text = _full ? "До 5 мин · 3 повтора · 2 площадки · 8 сайтов · 100 проб UDP · возможен расход нескольких гигабайт."
                : "До 1 мин · 1 прогон · 3 сайта · 20 проб UDP · возможен расход сотен мегабайт.";
            basis.Text = _control is { } c
                ? $"Без движков · {(c.Full ? "полный" : "быстрый")} · {c.Started.LocalDateTime:HH:mm}   ↓ {BenchReport.Value(c.Speed?.DownMbps)}   ↑ {BenchReport.Value(c.Speed?.UpMbps)} Мбит/с   ·   {BenchReport.Value(c.Speed?.PingMs)} мс"
                    + (c.Full != _full ? "   ·   другой режим"
                        : (DateTimeOffset.UtcNow - c.Started).TotalMinutes > BenchSeries.Minutes ? "   ·   обновите перед следующей проверкой" : "")
                    + (c.Missing is { } gaps ? "\n" + gaps : "")
                : "Для сравнения отдельно измерьте скорость без движков. Между стартами — до 15 минут, режим один и тот же.";
            message.Text = _status;
            message.Visibility = _status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (rendered == _last) return;
            rendered = _last;
            if (rendered != null) Render(results, rendered);
            else
            {
                results.Children.Clear();
                results.Children.Add(intro);
            }
        }
        // При повторном открытии вкладки показываем тот же прогон.
        _refresh = Refresh;
        Refresh();
        var page = ModUi.PageScroll(root);
        page.Unloaded += (_, _) => { if (_refresh == Refresh) _refresh = null; };
        page.Loaded += (_, _) => { _refresh = Refresh; Refresh(); };
        return page;
    }

    private static void AddCard(StackPanel root, UIElement content)
    {
        var card = ModUi.Card(content);
        card.Margin = new Thickness(0, 12, 0, 0);
        root.Children.Add(card);
    }

    private void Copy(string text)
    {
        try { Clipboard.SetText(text); Status("Скопировано в буфер обмена."); }
        catch (Exception) { Status("Буфер обмена занят. Повторите попытку."); }
    }

    private void Render(StackPanel root, BenchReport report)
    {
        root.Children.Clear();
        root.Children.Add(BenchDashboard.Overview(report));
        root.Children.Add(BenchDashboard.Metrics(report));
        if (report.Paired) root.Children.Add(BenchDashboard.Comparison(report));
        root.Children.Add(BenchDashboard.Sites(report));

        if (report.Receipt is { } r)
        {
            var link = ModUi.PrimaryButton("Скопировать ссылку", () => Copy(r.Link.AbsoluteUri));
            AddCard(root, ModUi.Row($"Серверный замер · {r.Country}", link,
                $"↓ {r.Down:0.#}   ↑ {r.Up:0.#} Мбит/с   ·   {r.Ping} мс. По ссылке только этот обмен, без локальной оценки."));
        }
        var footer = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        var price = ModUi.TextBoxWithHint("", "—", clearable: false, tooltip: "По желанию. Цена не влияет на оценку.");
        price.Width = 118;
        price.MaxLength = 6;
        price.Margin = new Thickness(0, 0, 14, 6);
        var copy = ModUi.GhostButton("Скопировать сводку", () =>
        {
            if (string.IsNullOrWhiteSpace(price.Text)) Copy(report.Summary());
            else if (uint.TryParse(price.Text, out uint rubles))
                Copy(report.Summary() + $"\nЦена со слов пользователя — {rubles} ₽/мес.");
            else Status("Введите целую цену в рублях или оставьте поле пустым.");
        }, ModIcon.FromGlyph("\uE8C8"));
        copy.Margin = new Thickness(0, 0, 16, 6);
        footer.Children.Add(copy);
        var label = BenchDashboard.Text("Цена, ₽/мес.", 12, "Muted");
        label.Margin = new Thickness(0, 0, 8, 6);
        footer.Children.Add(label);
        footer.Children.Add(price);
        var method = ModUi.GhostButton("Как считается оценка", () =>
        {
            ModUi.Confirm("NZ Score · шкала 2 · " + report.Scale, string.Join("\n\n", BenchScore.Breakdown(report.Paired).Select(p => $"{p.Name} · {p.Maximum}\n{p.Method}"))
                + "\n\nВ полном режиме нужны хотя бы 2 из 3 значений каждого показателя. Пропуски дают диапазон от нуля до максимума за недостающие данные. Цена, история VPN и дополнительные проверки на баллы не влияют.",
                "Понятно", "Закрыть", owner: root);
        });
        method.Margin = new Thickness(0, 0, 0, 6);
        footer.Children.Add(method);
        root.Children.Add(footer);
        root.Children.Add(BenchDashboard.Stability(report));
        root.Children.Add(BenchDashboard.Details(report));
    }
}
