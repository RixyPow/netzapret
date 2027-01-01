using System.Windows;
using System.Windows.Controls;
using NetZapret.ModApi;

namespace NetZapret.BenchMod;

public sealed class BenchModEntry : IMod
{
    private IModAutomation? _api;
    private CancellationTokenSource? _active;
    private BenchReport? _last;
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

    private async Task RunAsync()
    {
        if (_active != null) return;
        if (_api is not { } api)
        {
            Status("Обновите NetZapret до 1.15.1 или новее.");
            return;
        }
        using var cts = new CancellationTokenSource();
        _active = cts;
        _last = null;
        Status("Проверяем туннель…");
        var progress = new Progress<string>(text =>
        {
            if (_active == cts && !cts.IsCancellationRequested) Status(text + "…");
        });
        try
        {
            var run = new BenchRun(api, progress);
            _last = await Task.Run(() => run.RunAsync(_full, _witness, cts.Token), cts.Token);
            if (cts.IsCancellationRequested) throw new OperationCanceledException();
            _status = _last.Speed?.DownMbps == null && _last.Transfer?.Mbps == null
                ? "Сбой передачи через выбранный сервер. Переход на другой выход запрещён."
                : _witness && _last.Receipt == null
                ? "Сервер не подтвердил обмен. Доступны только местные результаты."
                : _last.Speed?.Problem != null || _last.Speed == null || _last.Sites.Any(s => s.Status == "Не проверено")
                    ? "Часть проб не завершилась. Доступные результаты — ниже." : "";
        }
        catch (MissingHookException) { _status = "Нет отдельного маршрута NZ Bench. Перезапустите движки после включения мода."; }
        catch (UnavailableExitException) { _status = "Выбранный сервер недоступен для замера. Проверьте выбор на вкладке «VPN»."; }
        catch (NoTunnelException) { _status = "Включите VPN в NetZapret и дождитесь выбора сервера."; }
        catch (OperationCanceledException) { _last = null; _status = "Проверка остановлена."; }
        catch (Exception) { _status = "Проверка прервалась. Проверьте подключение и повторите."; }
        finally
        {
            _active = null;
            _refresh?.Invoke();
        }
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
        var start = ModUi.PrimaryButton("Начать проверку", () => _ = RunAsync(), ModIcon.FromGlyph("\uE768"));
        var cancel = ModUi.DangerButton("Остановить", () => _active?.Cancel(), ModIcon.FromGlyph("\uE71A"));
        start.Margin = cancel.Margin = new Thickness(0, 0, 22, 6);
        start.VerticalAlignment = cancel.VerticalAlignment = VerticalAlignment.Center;
        controls.Children.Add(start);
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
            start.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            cancel.Visibility = bar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            detail.Text = (_full ? "До 5 мин · 8 сайтов · 30 проб UDP" : "До 1 мин · 3 сайта · 6 проб UDP")
                + "   /   Один сервер на весь тест. Возможен расход сотен мегабайт.";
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

    internal void Render(StackPanel root, BenchReport report)
    {
        root.Children.Clear();
        root.Children.Add(BenchDashboard.Overview(report));
        root.Children.Add(BenchDashboard.Metrics(report));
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
            ModUi.Confirm("NZ Score · шкала 1", string.Join("\n\n", BenchScore.Breakdown().Select(p => $"{p.Name} · {p.Maximum}\n{p.Method}"))
                + "\n\nШкала линейная. Округляем каждый раздел. Цена, география и серверный замер не влияют на сумму. Сравнивайте прогоны только в одном режиме.",
                "Понятно", "Закрыть", owner: root);
        });
        method.Margin = new Thickness(0, 0, 0, 6);
        footer.Children.Add(method);
        root.Children.Add(footer);
    }
}
