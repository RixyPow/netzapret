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
            _status = _witness && _last.Receipt == null
                ? "Сервер не подтвердил обмен. Доступны только местные результаты."
                : _last.Speed?.Problem != null || _last.Speed == null || _last.Sites.Any(s => s.Status == "Не проверено")
                    ? "Часть проб не завершилась. Доступные результаты — ниже." : "Проверка завершена.";
        }
        catch (NoTunnelException) { _status = "Включите VPN в NetZapret и дождитесь запуска туннеля."; }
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
        root.Children.Add(ModUi.Caption("Проверка активного туннеля NetZapret. Маршруты и выбор сервера не меняются."));
        var settings = new StackPanel();
        var mode = ModUi.SegmentGroup(["Быстрый", "Полный"], _full ? 1 : 0, index =>
        {
            _full = index == 1;
            _refresh?.Invoke();
        }).Container;
        settings.Children.Add(mode);
        var detail = ModUi.Caption("");
        detail.Margin = new Thickness(0, 10, 0, 12);
        settings.Children.Add(detail);
        var toggle = ModUi.Switch(_witness, enabled => _witness = enabled);
        settings.Children.Add(ModUi.Row("Получить ссылку на замер", toggle,
            "Отдельный обмен с nz-bench.abaztu9.workers.dev. По ссылке видны время, страна выхода, режим, скорость и отклик. Без IP и названия VPN. Действует 30 дней."));
        var controls = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        var start = ModUi.PrimaryButton("Начать проверку", () => _ = RunAsync(), ModIcon.FromGlyph("\uE768"));
        var cancel = ModUi.DangerButton("Остановить", () => _active?.Cancel(), ModIcon.FromGlyph("\uE71A"));
        controls.Children.Add(start);
        controls.Children.Add(cancel);
        settings.Children.Add(controls);
        var bar = ModUi.ProgressBar();
        bar.Margin = new Thickness(0, 12, 0, 0);
        settings.Children.Add(bar);
        var message = ModUi.Caption("");
        message.Margin = new Thickness(0, 8, 0, 0);
        settings.Children.Add(message);
        AddCard(root, settings);

        var results = new StackPanel();
        root.Children.Add(results);
        BenchReport? rendered = null;
        void Refresh()
        {
            bool busy = _active != null;
            mode.IsEnabled = toggle.IsEnabled = !busy;
            start.Visibility = busy ? Visibility.Collapsed : Visibility.Visible;
            cancel.Visibility = bar.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            detail.Text = (_full ? "До 5 минут · 8 сайтов · 30 проб UDP · 10 МиБ в один поток"
                : "До 1 минуты · 3 сайта · 6 проб UDP · 1 МиБ в один поток")
                + $"\nДополнительно — 4 потока, по {(_full ? 7 : 3)} с на приём и отдачу. Возможен расход сотен мегабайт.";
            message.Text = _status;
            message.Visibility = _status.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (rendered == _last) return;
            results.Children.Clear();
            rendered = _last;
            if (rendered != null) Render(results, rendered);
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
        if (report.Receipt is { } r)
        {
            var verified = new StackPanel();
            verified.Children.Add(ModUi.SectionHeading("Канал до NZ Bench"));
            verified.Children.Add(ModUi.Caption($"Страна выхода по IP — {r.Country} · один сеанс WebSocket"));
            var metrics = new System.Windows.Controls.Primitives.UniformGrid { Columns = 3, Margin = new Thickness(0, 10, 0, 10) };
            foreach (var (label, value) in new[] { ("Приём, Мбит/с", r.Down), ("Отдача, Мбит/с", r.Up), ("Отклик, мс", (double)r.Ping) })
            {
                var cell = new StackPanel();
                cell.Children.Add(ModUi.Caption(label));
                cell.Children.Add(ModUi.SectionHeading(BenchReport.Value(value)));
                metrics.Children.Add(cell);
            }
            verified.Children.Add(metrics);
            verified.Children.Add(ModUi.Row("Проверка на сервере",
                ModUi.PrimaryButton("Скопировать ссылку", () => Copy(r.Link.AbsoluteUri)),
                "Только этот обмен. Сервер не подтверждает наличие VPN или результаты ниже."));
            AddCard(root, verified);
        }
        var local = new StackPanel();
        var title = report.Full ? "Полный" : "Быстрый";
        local.Children.Add(ModUi.SectionHeading($"Локальный замер · {title} · {report.Started.LocalDateTime:HH:mm}"));
        local.Children.Add(ModUi.Caption("Cloudflare и STUN · веб-страницы без входа. Прочерк означает, что данных нет."));
        foreach (var (label, value) in report.Rows())
        {
            var row = ModUi.Row(label, ModUi.Caption(value));
            row.Margin = new Thickness(0, 9, 0, 0);
            local.Children.Add(row);
        }
        var price = ModUi.TextBox("", "Целое число в рублях. Для бесплатного тарифа введите 0.");
        price.Width = 96;
        price.MaxLength = 6;
        var priceRow = ModUi.Row("Цена, ₽ в месяц", price, "По желанию, только для локальной сводки.");
        priceRow.Margin = new Thickness(0, 12, 0, 0);
        local.Children.Add(priceRow);
        var copy = ModUi.GhostButton("Скопировать локальную сводку", () =>
        {
            if (string.IsNullOrWhiteSpace(price.Text)) Copy(report.Summary());
            else if (uint.TryParse(price.Text, out uint rubles))
                Copy(report.Summary() + $"\nЦена со слов пользователя — {rubles} ₽/мес.");
            else Status("Введите целую цену в рублях или оставьте поле пустым.");
        });
        copy.HorizontalAlignment = HorizontalAlignment.Left;
        copy.Margin = new Thickness(0, 12, 0, 0);
        local.Children.Add(copy);
        AddCard(root, local);
    }
}
