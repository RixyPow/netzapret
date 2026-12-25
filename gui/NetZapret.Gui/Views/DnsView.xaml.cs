using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Diagnostics;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;

namespace NetZapret.Gui.Views;

/// <summary>Резолвер в списке выбора.</summary>
/// <remarks>
/// Извещает окно о смене полей на месте (<see cref="INotifyPropertyChanged"/>):
/// до 27.11 каждое изменение значка, задержки, пометки или выбора сносило весь
/// список через <c>ItemsSource = null</c> — при ~44 резолверах одно такое
/// пересоздание занимало ~0,7–0,8 с потока окна, а за обзор накапливалось
/// десятки подвисаний до 2,2 с.
/// </remarks>
public sealed class ResolverRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private string _address = string.Empty;
    private string _latency = "—";
    private string _key = "Faint";
    private bool _chosen;
    private BitmapSource? _icon;
    private string? _badge;
    private string _badgeKey = "Danger";
    private string? _badgeTip;
    private IReadOnlyList<BitmapSource> _serviceIcons = [];
    private IReadOnlyList<string>? _tags;

    public required string Name { get; init; }

    /// <summary>Ключ выбора: адрес DoH либо <c>dnscrypt:режим</c> (<see cref="DnsView.CryptTag"/>).</summary>
    public required string Address
    {
        get => _address;
        set
        {
            if (string.Equals(_address, value, StringComparison.Ordinal))
                return;

            _address = value;
            Notify(nameof(Address));
            Notify(nameof(Shown));
        }
    }

    /// <summary>Что написать под именем; <c>null</c> — сам адрес.</summary>
    public string? Display { get; init; }

    public string Shown => Display ?? _address;

    public required string Note { get; init; }

    /// <summary>Отклик либо причина молчания; до замера — прочерк.</summary>
    public string Latency
    {
        get => _latency;
        set
        {
            if (string.Equals(_latency, value, StringComparison.Ordinal))
                return;

            _latency = value;
            Notify(nameof(Latency));
        }
    }

    public string Key
    {
        get => _key;
        set
        {
            if (string.Equals(_key, value, StringComparison.Ordinal))
                return;

            _key = value;
            Notify(nameof(Key));
            Notify(nameof(Color));
        }
    }

    public bool Chosen
    {
        get => _chosen;
        set
        {
            if (_chosen == value)
                return;

            _chosen = value;
            Notify(nameof(Chosen));
            Notify(nameof(Edge));
            Notify(nameof(MarkShown));
        }
    }

    /// <summary>Свой резолвер (<see cref="CustomDns"/>) — его можно убрать.</summary>
    public bool Own { get; init; }

    /// <summary>Годится ли в апстрим туннеля: у своего без DoH — нет.</summary>
    public bool Choosable { get; init; } = true;

    /// <summary>Адрес обычного DNS — по нему свой резолвер и убирается.</summary>
    public string Udp { get; init; } = string.Empty;

    public Visibility RemoveShown => Own ? Visibility.Visible : Visibility.Collapsed;

    public Brush Color => (Brush)Application.Current.FindResource(_key);

    public Brush Edge => (Brush)Application.Current.FindResource(_chosen ? "Accent" : "Border");

    internal void RefreshTheme()
    {
        Notify(nameof(Color));
        Notify(nameof(Edge));
        Notify(nameof(BadgeBrush));
    }

    public Visibility MarkShown => _chosen ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Ярлыки из пояснения провайдера: «надёжный, без фильтрации» — два ярлыка.
    /// </summary>
    public IReadOnlyList<string> Tags => _tags ??= Note
        .Split(", ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(tag => char.ToUpper(tag[0]) + tag[1..])
        .ToList();

    /// <summary>Логотип с сайта резолвера; <c>null</c> — вместо него буква.</summary>
    public BitmapSource? Icon
    {
        get => _icon;
        set
        {
            if (ReferenceEquals(_icon, value))
                return;

            _icon = value;
            Notify(nameof(Icon));
            Notify(nameof(IconShown));
            Notify(nameof(LetterShown));
        }
    }

    /// <summary>Сайт, с которого берётся логотип; <c>null</c> — брать неоткуда.</summary>
    public string? Site { get; init; }

    public string Letter => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "·";

    public Visibility IconShown => _icon is null ? Visibility.Collapsed : Visibility.Visible;

    public Visibility LetterShown => _icon is null ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>
    /// Пометка по обзору у этого человека: «блокируется» — DoH не прошёл,
    /// «UDP подменяют» — открытый DNS подменяет ответы, «не тронут» — ни того ни
    /// другого; <c>null</c> — нечего сказать (<see cref="ResolverVerdicts.Judge"/>).
    /// </summary>
    /// <remarks>
    /// Zapret GUI ставит такие пометки списком (04.11: Cloudflare и Google —
    /// «блокируется»), а у владельца 20.10 те же 8.8.4.4 и 1.1.1.1 по DoH
    /// отвечали честно, подменялся только UDP. Поэтому — по замеру, а не
    /// заранее: туннелю важен DoH, системе Windows с этим адресом — UDP.
    /// </remarks>
    public string? Badge
    {
        get => _badge;
        set
        {
            if (string.Equals(_badge, value, StringComparison.Ordinal))
                return;

            _badge = value;
            Notify(nameof(Badge));
            Notify(nameof(BadgeShown));
        }
    }

    public string BadgeKey
    {
        get => _badgeKey;
        set
        {
            if (string.Equals(_badgeKey, value, StringComparison.Ordinal))
                return;

            _badgeKey = value;
            Notify(nameof(BadgeKey));
            Notify(nameof(BadgeBrush));
        }
    }

    public string? BadgeTip
    {
        get => _badgeTip;
        set
        {
            if (string.Equals(_badgeTip, value, StringComparison.Ordinal))
                return;

            _badgeTip = value;
            Notify(nameof(BadgeTip));
        }
    }

    public Brush BadgeBrush => (Brush)Application.Current.FindResource(_badgeKey);

    public Visibility BadgeShown => _badge is null ? Visibility.Hidden : Visibility.Visible;

    /// <summary>Сайты сервисов посредника (<see cref="DnsProvider.Services"/>).</summary>
    public IReadOnlyList<string> ServiceSites { get; init; } = [];

    /// <summary>Значки этих сервисов — из кэша значков сайтов, по мере загрузки.</summary>
    public IReadOnlyList<BitmapSource> ServiceIcons
    {
        get => _serviceIcons;
        set
        {
            if (ReferenceEquals(_serviceIcons, value)
                || (_serviceIcons.Count == value.Count && _serviceIcons.SequenceEqual(value)))
            {
                return;
            }

            _serviceIcons = value;
            Notify(nameof(ServiceIcons));
            Notify(nameof(ServiceIconsShown));
        }
    }

    public Visibility ServiceIconsShown => _serviceIcons.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>Раздел списка резолверов (<see cref="DnsGroup"/>) со сворачиванием и фильтрацией.</summary>
public sealed class ResolverGroup : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool _isExpanded;
    private int? _shownCount;

    public required string Title { get; init; }

    public string Caption { get; init; } = string.Empty;

    /// <summary>Полное число резолверов раздела — известно сразу, пока строки достраиваются порциями.</summary>
    public required int TotalCount { get; init; }

    public ObservableCollection<ResolverRow> Rows { get; } = [];

    /// <summary>Обратный вызов при ручном сворачивании/разворачивании категории пользователем.</summary>
    internal Action<string, bool>? OnExpandedToggled { get; init; }

    private bool _suppressExpandCallback;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value)
                return;

            _isExpanded = value;
            Notify(nameof(IsExpanded));

            if (!_suppressExpandCallback)
                OnExpandedToggled?.Invoke(Title, value);
        }
    }

    internal void SetExpandedSilently(bool expanded)
    {
        _suppressExpandCallback = true;
        IsExpanded = expanded;
        _suppressExpandCallback = false;
    }

    internal int? ShownCount
    {
        get => _shownCount;
        set
        {
            if (_shownCount == value)
                return;

            _shownCount = value;
            Notify(nameof(Count));
            Notify(nameof(GroupVisibility));
        }
    }

    public string Count => (_shownCount ?? TotalCount).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public Visibility GroupVisibility => (_shownCount ?? TotalCount) > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility CaptionShown => Caption.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    public static (string Title, string Caption) Describe(DnsGroup group) => group switch
    {
        DnsGroup.Intermediary => ("Посредники", "закрытые по стране сервисы отдают на свои прокси; автовыбор их не берёт"),
        DnsGroup.Popular => ("Популярные", string.Empty),
        DnsGroup.Open => ("Без фильтрации", "и малоизвестные — реже попадают под блокировки"),
        DnsGroup.Filtering => ("С фильтрацией", "отсекают рекламу, вредоносное или сайты 18+"),
        DnsGroup.Encrypted => ("Шифрованные", "DNSCrypt и ODoH: запрос не подменить и не закрыть по имени"),
        DnsGroup.Mod => ("От модов", "резолверы, добавленные установленными модами"),
        _ => ("Свои", string.Empty),
    };
}

/// <summary>Строка обзора резолверов.</summary>
/// <remarks>
/// Цвета — по смыслу, как на снимке владельца: зелёное прошло, красное
/// перехвачено или подменено, серое не мерилось.
/// </remarks>
public sealed class SurveyRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    private SurveyRow(DnsSurveyRow row, bool pending = false)
    {
        Source = row;
        Pending = pending;
    }

    public void RefreshTheme()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DohColor)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DotColor)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UdpColor)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(RealColor)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SpoofColor)));
    }

    public DnsSurveyRow Source { get; }

    /// <summary>
    /// Строка-заготовка: провайдер ещё не ответил.
    /// </summary>
    /// <remarks>
    /// Таблица с первого мгновения обзора — во весь список провайдеров, ответ
    /// меняет строку на месте. Прежде строки дописывались по мере ответов, и
    /// таблица, а с ней всё ниже неё, росла на каждом ответе.
    /// </remarks>
    public bool Pending { get; }

    public static SurveyRow Waiting(DnsProvider provider) => new(new DnsSurveyRow { Provider = provider }, pending: true);

    public string Name => Source.Provider.Name;

    public string Doh => Pending ? "…" : Ms(Source.DohMs, Source.DohFailure);

    public string Dot => Pending ? "…" : Ms(Source.DotMs, Source.DotFailure);

    public string Udp
    {
        get
        {
            if (Pending)
                return "…";

            var text = Ms(Source.UdpMs, Source.UdpFailure);

            return Source.UdpMs is not null && Source.UdpAnswered < Source.Provider.Udp.Count
                ? $"{text} {Source.UdpAnswered}/{Source.Provider.Udp.Count}"
                : text;
        }
    }

    public string Real => Pending ? "…" : Source.RealResolver is null
        ? "—"
        : $"{Source.RealResolver} → {Source.RealNetwork ?? "?"}";

    public string Spoof => Pending ? "…" : Source.SpoofChecked == 0 ? "—" : $"{Source.Spoofed}/{Source.SpoofChecked}";

    public Brush DohColor => Paint(Source.DohMs, Source.DohFailure);

    public Brush DotColor => Paint(Source.DotMs, Source.DotFailure);

    public Brush UdpColor => Paint(Source.UdpMs, Source.UdpFailure);

    public Brush RealColor => Brush(Source.RealResolver is null ? "Faint" : Source.Intercepted ? "Danger" : "Accent");

    public Brush SpoofColor => Brush(Source.SpoofChecked == 0 ? "Faint" : Source.Spoofed > 0 ? "Danger" : "Accent");

    public static SurveyRow From(DnsSurveyRow row) => new(row);

    private static string Ms(double? ms, string failure) =>
        ms is { } value ? $"{value:0.0} мс" : failure.Length > 0 ? failure : "—";

    private static Brush Paint(double? ms, string failure) =>
        Brush(ms is not null ? "Accent" : failure.Length > 0 ? "Danger" : "Faint");

    private static Brush Brush(string key) => (Brush)Application.Current.FindResource(key);
}

/// <summary>
/// Апстрим DNS туннеля.
/// </summary>
/// <remarks>
/// <para>
/// Речь только о том резолвере, которого спрашивает sing-box. Настройки DNS
/// самой Windows не трогаются ни здесь, ни где-либо ещё: подмена системного
/// резолвера ломает то, что от него зависит — корпоративные имена, принтеры,
/// сетевые диски, — и переживает удаление программы.
/// </para>
/// <para>
/// Замер — один, обзор резолверов (<see cref="DnsSurvey"/>): настоящими
/// запросами DoH, DoT и UDP через адаптер, мимо туннеля. Прежде рядом
/// стояла вторая кнопка «Проверить» с замером одного DoH по шести
/// резолверам — обзор меряет то же и больше, и две кнопки только путали.
/// </para>
/// </remarks>
public partial class DnsView : UserControl, IConfigRefreshable
{
    void IConfigRefreshable.RefreshFromConfig() => Reload(clearStatus: false);
    private DnsSurveyWindow? _surveyWindow;

    /// <summary>Последний обзор за сеанс: строки, итог словами и время.</summary>
    private sealed record LastSurvey(IReadOnlyList<DnsSurveyRow> Rows, string Status, DateTime At)
    {
        /// <summary>Замеры шифрованных (<see cref="DnsCryptProbe"/>) — свои, обзор их не знает.</summary>
        public List<DnsCryptLatency> Crypt { get; init; } = [];
    }

    /// <summary>
    /// Последний обзор — общий для всех заходов на вкладку.
    /// </summary>
    /// <remarks>
    /// Вкладка пересоздаётся при каждом заходе, и задержки, намеренные
    /// обзором, пропадали, стоило уйти на другую вкладку и вернуться
    /// (владелец, 04.10). Только на время работы окна: задержка с прошлого
    /// запуска уже ни о чём не говорит.
    /// </remarks>
    private static LastSurvey? _last;

    /// <summary>Запоминает итог обзора из <see cref="DnsSurveyWindow"/>, даже если вкладка DNS сейчас не открыта.</summary>
    internal static void RecordSurveyOutcome(
        IReadOnlyList<DnsSurveyRow> rows,
        IReadOnlyList<DnsCryptLatency> crypt,
        string status,
        DateTime at,
        bool cancelled,
        bool applyAutoPickWhenDetached)
    {
        _last = new LastSurvey(rows, status, at) { Crypt = [.. crypt] };

        if (!cancelled && applyAutoPickWhenDetached
            && TryApplyAutoPickSettings(rows, out var changed, out var best, out _)
            && changed is not null && best is not null)
        {
            RestartOffer.NotifyBackgroundSetting($"Резолвер сменён на {best.Name}");

            if (changed.AdapterDns == AdapterDnsMode.Resolver && !EngineControl.Coming)
            {
                _ = Task.Run(async () =>
                {
                    try { await AdapterDns.ApplyAsync(changed).ConfigureAwait(false); }
                    catch (Exception) { }
                });
            }
        }
    }

    /// <summary>Показывает последний обзор: задержки в каталоге и итог в карточке.</summary>
    private void ShowLast(bool updateStatus = true)
    {
        if (_last is not { } last)
            return;

        var choices = _rows;

        foreach (var row in last.Rows)
            Fill(choices, row);

        foreach (var crypt in last.Crypt)
            FillCrypt(choices, crypt);

        SaySurvey(string.Empty);

        if (updateStatus)
            Status.Text = $"Задержка — из обзора в {last.At:HH:mm}.";
    }

    /// <summary>Две строки под итогом обзора: когда мерилось и кто быстрее всех по DoH.</summary>
    private void ShowSurveyWhen()
    {
        SurveyTableButton.Visibility = _last is not null || DnsSurveyWindow.Current is not null
            ? Visibility.Visible
            : Visibility.Collapsed;
        SurveyButton.IsEnabled = DnsSurveyWindow.Current?.IsRunning != true;

        if (_last is not { } last)
        {
            SurveyWhen.Text = _verdictsAt is { } verdictsAt
                ? $"Пометки — с проверки {When(verdictsAt)}."
                : "Ещё не проверялось.";
            SurveyBest.Text = string.Empty;
            SurveyWhen.ToolTip = SurveyBest.ToolTip = null;
            return;
        }

        int answered = last.Rows.Count(r => r.DohMs is not null);
        int asked = last.Rows.Count(r => r.Provider.TlsAddress is not null);
        int spoofed = last.Rows.Count(r => r.Spoofed > 0);

        SurveyWhen.Text = spoofed > 0
            ? $"Обзор в {last.At:HH:mm}: по DoH {answered} из {asked} · подмена UDP у {spoofed}."
            : $"Обзор в {last.At:HH:mm}: по DoH ответили {answered} из {asked}.";

        var best = last.Rows
            .Where(r => r.Provider.Choosable && r.DohMs is not null)
            .OrderBy(r => r.DohMs)
            .FirstOrDefault();

        SurveyBest.Text = best is null
            ? "Ни один резолвер, годный туннелю, по DoH не ответил."
            : $"Быстрее всех — {best.Provider.Name}, {best.DohMs:0} мс.";

        SurveyWhen.ToolTip = last.Status.Length > 0 ? $"{SurveyWhen.Text}\n\n{last.Status}" : SurveyWhen.Text;
        SurveyBest.ToolTip = SurveyBest.Text;
    }

    private CancellationTokenSource? _logos;

    /// <summary>Приставка ключа выбора у шифрованных (<see cref="DnsCrypt"/>).</summary>
    public const string CryptTag = "dnscrypt:";

    /// <summary>Приставка ключа выбора у DNS-резолверов от модов (<see cref="CustomDnsResolvers"/>).</summary>
    public const string ModDnsTag = "moddns:";

    private readonly Action _onModsChanged;

    /// <summary>Все карточки резолверов подряд — разделы только для показа.</summary>
    private IReadOnlyList<ResolverRow> _rows = [];

    /// <summary>
    /// Сайт, чей значок — логотип резолвера.
    /// </summary>
    /// <remarks>
    /// Значок берётся у самого сайта (SiteIcons), как у сервисов в «Маршрутах».
    /// Имя DoH для этого годится не всегда: у dns.quad9.net и
    /// common.dot.dns.yandex.net значка нет, он на главном сайте. Неизвестным
    /// и своим — по имени DoH без первой части; нет и его — буква.
    /// Буква и у XBOX DNS (значок только SVG, окно его не рисует) — замер 05.10.
    /// </remarks>
    private static string? LogoSite(DnsProvider provider)
    {
        var name = provider.Name;

        if (name.StartsWith("Google", StringComparison.OrdinalIgnoreCase)) return "dns.google";
        if (name.StartsWith("Cloudflare", StringComparison.OrdinalIgnoreCase)) return "one.one.one.one";
        if (name.StartsWith("Quad9", StringComparison.OrdinalIgnoreCase)) return "quad9.net";
        if (name.StartsWith("AdGuard", StringComparison.OrdinalIgnoreCase)) return "adguard-dns.io";
        if (name.StartsWith("Yandex", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("Яндекс", StringComparison.OrdinalIgnoreCase)) return "dns.yandex.ru";
        // С www: голый opendns.com переадресует на http://www… — с https на http
        // загрузчик не идёт, и логотипа не было (05.10).
        if (name.StartsWith("OpenDNS", StringComparison.OrdinalIgnoreCase)) return "www.opendns.com";
        if (name.StartsWith("CleanBrowsing", StringComparison.OrdinalIgnoreCase)) return "cleanbrowsing.org";
        if (name.StartsWith("NextDNS", StringComparison.OrdinalIgnoreCase)) return "nextdns.io";
        if (name.StartsWith("Control", StringComparison.OrdinalIgnoreCase)) return "controld.com";
        if (name.StartsWith("Alibaba", StringComparison.OrdinalIgnoreCase)) return "alidns.com";
        if (name.StartsWith("DNS.SB", StringComparison.OrdinalIgnoreCase)) return "dns.sb";
        if (name.StartsWith("Gcore", StringComparison.OrdinalIgnoreCase)) return "gcore.com";
        if (name.StartsWith("Surfshark", StringComparison.OrdinalIgnoreCase)) return "surfshark.com";
        if (name.StartsWith("Wikimedia", StringComparison.OrdinalIgnoreCase)) return "wikimedia.org";
        if (name.StartsWith("StormyCloud", StringComparison.OrdinalIgnoreCase)) return "stormycloud.org";

        if (provider.TlsName is not { } tls)
            return null;

        var labels = tls.Split('.');

        return labels.Length > 2 ? string.Join('.', labels[^2..]) : tls;
    }

    /// <summary>
    /// Докачка отсутствующих логотипов в фоне, по одному.
    /// Кэшированные уже прочитаны в фоновом <see cref="ReadSnapshot"/> до показа списка;
    /// пришедшие из сети меняют свойства одной строки на месте без перестройки списка.
    /// </summary>
    private static void CancelSafely(CancellationTokenSource? cts)
    {
        try { cts?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    private static AppSettings? TryLoadSettings()
    {
        try { return AppSettings.Load(AppSettings.DefaultPath); }
        catch (Exception) { return null; }
    }

    private void StartLogos()
    {
        var logos = new CancellationTokenSource();
        CancelSafely(Interlocked.Exchange(ref _logos, logos));

        var token = logos.Token;
        var rows = _rows;

        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var row in rows)
                {
                    if (token.IsCancellationRequested)
                        return;

                    foreach (var service in row.ServiceSites)
                    {
                        if (token.IsCancellationRequested || SiteIcons.Known(service))
                            continue;

                        if (await SiteIcons.ForAsync(service, token) is null || token.IsCancellationRequested)
                            continue;

                        var icons = ServiceIconsOf(row);

                        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                        {
                            if (token.IsCancellationRequested)
                                return;

                            row.ServiceIcons = icons;
                        });
                    }

                    if (row.Site is not { } site || SiteIcons.Known(site))
                        continue;

                    var icon = await SiteIcons.ForAsync(site, token);

                    if (icon is null || token.IsCancellationRequested)
                        continue;

                    _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
                    {
                        if (token.IsCancellationRequested)
                            return;

                        row.Icon = icon;
                    });
                }
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                Interlocked.CompareExchange(ref _logos, null, logos);
                logos.Dispose();
            }
        });
    }

    private static IReadOnlyList<BitmapSource> ServiceIconsOf(ResolverRow row) =>
        row.ServiceSites.Select(SiteIcons.Cached).OfType<BitmapSource>().ToList();

    public DnsView()
    {
        InitializeComponent();

        Resolvers.ItemsSource = _groups;

        _dnsNowTimer.Tick += (_, _) => _ = ShowDnsNowAsync();

        // Опрос «Сейчас» идёт, только пока вкладка на экране (не в свёрнутом окне).
        OnScreen.Watch(this, visible =>
        {
            if (visible)
            {
                _ = Dispatcher.BeginInvoke(() => _ = ShowDnsNowAsync());
                _dnsNowTimer.Start();
            }
            else
            {
                _dnsNowTimer.Stop();
            }
        });

        _onModsChanged = () => _ = Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded)
                Reload(clearStatus: false);
        });

        Loaded += (_, _) =>
        {
            DnsAdvancedExpander.IsExpanded = _rememberedAdvancedExpanded;
            Mods.ModRuntime.Current.Changed -= _onModsChanged;
            Mods.ModRuntime.Current.Changed += _onModsChanged;
            Themes.Changed -= OnThemeChanged;
            Themes.Changed += OnThemeChanged;
            AttachSurveyWindow(DnsSurveyWindow.Current);
            Reload();
        };
        Unloaded += (_, _) =>
        {
            Mods.ModRuntime.Current.Changed -= _onModsChanged;
            Themes.Changed -= OnThemeChanged;
            _resolverSearchDebounce.Stop();
            DetachSurveyWindow();
            _loadGen++;
            _fillGen++;
            CancelSafely(Interlocked.Exchange(ref _routerCheckCts, null));
            CancelSafely(Interlocked.Exchange(ref _life, null));
            CancelSafely(Interlocked.Exchange(ref _logos, null));
        };

        _resolverSearchDebounce.Tick += (_, _) =>
        {
            _resolverSearchDebounce.Stop();
            if (IsLoaded && _fullPlan.Count > 0)
                ApplyResolverFilter(ResolverSearch.Text);
        };
    }

    private readonly DispatcherTimer _resolverSearchDebounce = new() { Interval = TimeSpan.FromMilliseconds(90) };

    private void OnThemeChanged()
    {
        if (!Dispatcher.CheckAccess() || !IsLoaded)
            return;

        foreach (var row in _rows)
            row.RefreshTheme();
    }

    private CancellationTokenSource? _life;

    private CancellationToken LifeToken()
    {
        _life ??= new CancellationTokenSource();
        return _life.Token;
    }

    /// <summary>
    /// Строка «Сейчас» (<see cref="DnsNow"/>) — раз в 3 с, пока вкладка на экране:
    /// ступень DNS надзор меняет сам, не спрашивая окно.
    /// </summary>
    private readonly DispatcherTimer _dnsNowTimer = new() { Interval = TimeSpan.FromSeconds(3) };

    private bool _dnsNowBusy;

    private sealed record EngineResolverCache(DateTime Written, DnsLiveConfig? Live);

    /// <summary>Снимок DNS из конфига движка по времени записи файла: в «Туннеле» конфиг ~1 МБ, разбирать его раз в 3 с незачем.</summary>
    private static volatile EngineResolverCache? _engineResolver;

    /// <summary>Запомненное состояние раскрытия блока «Дополнительно» в рамках сеанса.</summary>
    private static bool _rememberedAdvancedExpanded;

    private void OnAdvancedToggled(object sender, RoutedEventArgs e)
    {
        if (IsInitialized)
            _rememberedAdvancedExpanded = DnsAdvancedExpander.IsExpanded;
    }

    /// <remarks>Чтение — не в потоке окна: настройки, состояние надзора и конфиг движка — три файла.</remarks>
    private async Task ShowDnsNowAsync()
    {
        if (_dnsNowBusy)
            return;

        _dnsNowBusy = true;

        try
        {
            var line = await Task.Run(() =>
            {
                var settings = AppSettings.Load(AppSettings.DefaultPath);
                var config = settings.ProxyConfigPath;
                var written = System.IO.File.Exists(config) ? System.IO.File.GetLastWriteTimeUtc(config) : default;

                var cached = _engineResolver;
                if (cached is null || written != cached.Written)
                {
                    cached = new EngineResolverCache(written, DnsUpstream.ReadLiveConfig(config));
                    _engineResolver = cached;
                }

                return DnsNow.DescribeLive(settings, SupervisorState.Load(SupervisorState.DefaultPath), cached.Live);
            });

            if (IsLoaded)
                DnsNowLine.Text = line;
        }
        catch (Exception)
        {
            // Файл занят записью — покажем на следующем такте.
        }
        finally
        {
            _dnsNowBusy = false;
        }
    }

    /// <summary>Показанные группы резолверов — наполняются порциями (<see cref="FillLater"/>).</summary>
    private readonly ObservableCollection<ResolverGroup> _groups = [];

    /// <summary>Полный план групп последнего снимка — для мгновенной фильтрации поиска.</summary>
    private IReadOnlyList<(ResolverGroup Group, IReadOnlyList<ResolverRow> Rows)> _fullPlan = [];

    /// <summary>Запомненное состояние свёрнутости категорий на время сеанса.</summary>
    private static readonly Dictionary<string, bool> RememberedExpanded = new(StringComparer.Ordinal);

    /// <summary>Номер фоновой загрузки и порционной достройки: новый вход или уход с вкладки отменяют прежнюю.</summary>
    private int _loadGen;
    private int _fillGen;

    /// <summary>Последний снимок системных резолверов и списка провайдеров, чтобы не дёргать адаптеры повторно на клике.</summary>
    private IReadOnlyList<string> _systemResolvers = [];
    private IReadOnlyList<DnsProvider> _allProviders = [];
    private IReadOnlyDictionary<string, ResolverVerdict> _verdicts = new Dictionary<string, ResolverVerdict>();
    private string? _spareKey;

    /// <summary>Сколько карточек резолверов строить сразу — верх вкладки занят шестью карточками.</summary>
    private const int FirstRows = 4;

    /// <summary>Сколько карточек достраивать за один фоновый тик очереди окна.</summary>
    private const int LaterRows = 5;

    private sealed record DnsSnapshot(
        AppSettings Settings,
        IReadOnlyList<DnsProvider> AllProviders,
        IReadOnlyList<string>? SystemResolvers,
        string? SystemError,
        IReadOnlyList<BrowserDnsBypass> BrowserBypasses,
        PinWatch PinWatch,
        IReadOnlyDictionary<string, ResolverVerdict> Verdicts,
        IReadOnlyList<ResolverRow> Rows,
        IReadOnlyList<(ResolverGroup Group, IReadOnlyList<ResolverRow> Rows)> Plan,
        int RouteDnsCount);

    private int _routeDnsCount;

    private void Reload(bool clearStatus = true)
    {
        int gen = ++_loadGen;
        _fillGen++;
        CancelSafely(Interlocked.Exchange(ref _logos, null));

        if (clearStatus)
        {
            Status.ClearValue(TextBlock.ForegroundProperty);
            Status.Text = string.Empty;
        }

        _ = ReloadAsync(gen, clearStatus);
    }

    /// <summary>
    /// Читает настройки, адаптеры, браузеры, hosts, пометки и кэш значков в фоне,
    /// затем применяет в потоке окна и достраивает карточки резолверов порциями.
    /// </summary>
    /// <remarks>
    /// Замер 27.11: синхронное чтение (SystemResolvers дважды, BrowserDns, PinRefresh,
    /// ResolverVerdicts, DnsSurvey.All шесть раз, ~40 файлов кэша иконок) плюс
    /// одновременная раскладка всех 44 карточек держали поток окна 733–1359 мс на заходе.
    /// </remarks>
    private async Task ReloadAsync(int gen, bool clearStatus)
    {
        DnsSnapshot snapshot;

        try
        {
            snapshot = await Task.Run(ReadSnapshot);
        }
        catch (Exception ex)
        {
            if (gen == _loadGen)
                Status.Text = "Не удалось прочитать настройки DNS: " + ex.GetBaseException().Message;

            return;
        }

        if (gen != _loadGen || !IsLoaded)
            return;

        ApplySnapshot(snapshot, clearStatus);
    }

    private static DnsSnapshot ReadSnapshot()
    {
        var settings = AppSettings.Load(AppSettings.DefaultPath);
        var all = DnsSurvey.All;

        IReadOnlyList<string>? systemResolvers = null;
        string? systemError = null;

        try
        {
            systemResolvers = SystemResolvers.Discover();
        }
        catch (Exception ex)
        {
            systemError = ex.GetBaseException().Message;
        }

        IReadOnlyList<BrowserDnsBypass> browserBypasses;

        try
        {
            browserBypasses = BrowserDns.Scan();
        }
        catch (Exception)
        {
            browserBypasses = [];
        }

        var pinWatch = PinRefresh.Watch();
        var verdicts = ResolverVerdicts.Load();

        var activeAddress = ActiveSimpleResolverAddress(settings);

        // Те же провайдеры, что в обзоре, — все, кого sing-box может
        // спрашивать по DoH. Свои — и без DoH тоже, чтобы их можно было убрать.
        var shown = all
            .Where(p => p.Choosable || p.Own)
            .Select(p => (Group: p.Own ? DnsGroup.Own : p.Group, Row: new ResolverRow
            {
                Name = p.Name,
                Address = p.TlsAddress ?? p.Udp[0],
                Note = p.Note ?? string.Empty,
                Chosen = !settings.UseRouterDns && settings.DnsCryptActive is null && settings.ModDnsActive is null
                    && p.Choosable
                    && DnsProviderAddresses.Matches(p, activeAddress),
                Own = p.Own,
                Choosable = p.Choosable,
                Udp = p.Udp.Count > 0 ? p.Udp[0] : string.Empty,
                Site = LogoSite(p),
                ServiceSites = p.Services ?? [],
            }))
            .ToList();

        // Шифрованные — dnscrypt-proxy на петле (DnsCrypt): обзор их не меряет,
        // это не адрес DoH, а свой движок рядом с sing-box.
        var crypt = settings.DnsCryptActive;

        shown.AddRange(DnsCrypt.Modes.Select(mode =>
        {
            var (title, note) = DnsCrypt.Describe(mode);

            return (Group: DnsGroup.Encrypted, Row: new ResolverRow
            {
                Name = title,
                Address = CryptTag + DnsCrypt.Key(mode),
                Display = $"{DnsCrypt.Address}:{DnsCrypt.Port}",
                Note = note,
                Chosen = crypt == mode,
                Latency = "своим движком",
            });
        }));

        // Пользовательские DNS-резолверы, зарегистрированные активными модами.
        var activeModDns = settings.ModDnsActive;

        foreach (var custom in CustomDnsResolvers.All)
        {
            shown.Add((Group: DnsGroup.Mod, Row: new ResolverRow
            {
                Name = custom.Name,
                Address = ModDnsTag + custom.Id,
                Display = $"{custom.ProtocolLabel} · {custom.EndpointDisplay}",
                Note = string.IsNullOrWhiteSpace(custom.Note) ? $"мод {custom.ModId}" : custom.Note,
                Chosen = activeModDns is not null
                    && string.Equals(activeModDns.Id, custom.Id, StringComparison.OrdinalIgnoreCase),
                Latency = custom.IsLoopback ? "модом" : custom.ProtocolLabel,
            }));
        }

        var rows = shown.Select(x => x.Row).ToList();

        // Пометки и уже закэшированные на диске значки — до показа списка в окне:
        // Decode в SiteIcons замораживает BitmapSource, так что чтение потокобезопасно.
        foreach (var row in rows)
        {
            ShowVerdict(row, verdicts.GetValueOrDefault(row.Address));
            row.Icon = row.Site is { } site ? SiteIcons.Cached(site) : null;
            row.ServiceIcons = ServiceIconsOf(row);
        }

        // Разделами, как у Zapret GUI: посредники наверху, свои внизу.
        var plan = shown
            .GroupBy(x => x.Group)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                var (title, caption) = ResolverGroup.Describe(g.Key);
                // Посредник со своими сервисами (Zapret DNS) — первым, как «сервер проекта» у Zapret GUI.
                var groupRows = g.OrderBy(x => x.Row.ServiceSites.Count == 0).Select(x => x.Row).ToList();
                var group = new ResolverGroup
                {
                    Title = title,
                    Caption = caption,
                    TotalCount = groupRows.Count,
                    OnExpandedToggled = (groupTitle, expanded) => RememberedExpanded[groupTitle] = expanded,
                };
                if (RememberedExpanded.TryGetValue(title, out bool saved))
                    group.SetExpandedSilently(saved);
                return (Group: group, Rows: (IReadOnlyList<ResolverRow>)groupRows);
            })
            .ToList();

        int routeDnsCount = CountCustomRouteDnsRules();
        return new DnsSnapshot(settings, all, systemResolvers, systemError, browserBypasses, pinWatch, verdicts, rows, plan, routeDnsCount);
    }

    private void ApplySnapshot(DnsSnapshot snapshot, bool clearStatus)
    {
        _allProviders = snapshot.AllProviders;
        _systemResolvers = snapshot.SystemResolvers ?? [];
        _verdicts = snapshot.Verdicts;
        _routeDnsCount = snapshot.RouteDnsCount;

        ShowChosen(snapshot.Settings, snapshot.AllProviders, _systemResolvers);
        ShowSystem(snapshot.SystemResolvers, snapshot.SystemError);
        ShowBrowserDoh(snapshot.BrowserBypasses);
        ShowAutoRepin(snapshot.Settings);
        ShowPinWatch(snapshot.Settings.AutoRepin, snapshot.PinWatch);

        _rows = snapshot.Rows;
        _verdictsAt = snapshot.Verdicts.Count == 0 ? null : snapshot.Verdicts.Values.Max(v => v.At);

        ShowLast(updateStatus: clearStatus);
        ShowSurveyWhen();

        // Первую маленькую порцию кладём сразу, остальные — фоновыми тиками очереди:
        // верхние 6 карточек показываются мгновенно, без секундного фриза на раскладке 44 строк.
        _fullPlan = snapshot.Plan;
        int fillGen = ++_fillGen;
        _groups.Clear();

        var activeQuery = ResolverSearch?.Text;
        if (!string.IsNullOrWhiteSpace(activeQuery))
        {
            ApplyResolverFilter(activeQuery);
        }
        else
        {
            ResolverSearchEmpty.Visibility = Visibility.Collapsed;
            int groupIndex = 0;
            int rowIndex = 0;

            if (StepGroups(snapshot.Plan, ref groupIndex, ref rowIndex, FirstRows))
                FillLater(snapshot.Plan, groupIndex, rowIndex, fillGen);
        }

        StartLogos();
    }

    private void OnResolverSearch(object sender, TextChangedEventArgs e)
    {
        if (_fullPlan.Count == 0)
            return;

        if (string.IsNullOrWhiteSpace(ResolverSearch.Text))
        {
            _resolverSearchDebounce.Stop();
            ApplyResolverFilter(ResolverSearch.Text);
            return;
        }

        _resolverSearchDebounce.Stop();
        _resolverSearchDebounce.Start();
    }

    internal static bool MatchesResolverRow(ResolverRow row, string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return true;

        var tokens = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var token in tokens)
        {
            bool hit = row.Name.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Shown.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Address.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Udp.Contains(token, StringComparison.OrdinalIgnoreCase)
                || row.Note.Contains(token, StringComparison.OrdinalIgnoreCase)
                || (row.Badge is not null && row.Badge.Contains(token, StringComparison.OrdinalIgnoreCase))
                || row.Tags.Any(t => t.Contains(token, StringComparison.OrdinalIgnoreCase));

            if (!hit)
                return false;
        }

        return true;
    }

    internal void ApplyResolverFilter(string? query)
    {
        // Отменяем отложенную порционную достройку — при фильтрации (и сбросе) строим актуальное состояние сразу.
        ++_fillGen;

        bool filtering = !string.IsNullOrWhiteSpace(query);
        int totalShown = 0;

        foreach (var (group, allRows) in _fullPlan)
        {
            if (!_groups.Contains(group))
                _groups.Add(group);

            var target = filtering
                ? allRows.Where(r => MatchesResolverRow(r, query)).ToList()
                : allRows;

            group.Rows.Clear();
            foreach (var row in target)
                group.Rows.Add(row);

            group.ShownCount = filtering ? target.Count : null;
            if (filtering)
            {
                if (target.Count > 0)
                    group.SetExpandedSilently(true);
            }
            else
            {
                bool restored = RememberedExpanded.TryGetValue(group.Title, out bool saved) && saved;
                group.SetExpandedSilently(restored);
            }

            totalShown += target.Count;
        }

        ResolverSearchEmpty.Visibility = filtering && totalShown == 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private bool StepGroups(
        IReadOnlyList<(ResolverGroup Group, IReadOnlyList<ResolverRow> Rows)> plan,
        ref int groupIndex,
        ref int rowIndex,
        int budget)
    {
        while (groupIndex < plan.Count && budget > 0)
        {
            var (group, groupRows) = plan[groupIndex];

            if (!_groups.Contains(group))
                _groups.Add(group);

            while (rowIndex < groupRows.Count && budget > 0)
            {
                group.Rows.Add(groupRows[rowIndex++]);
                budget--;
            }

            if (rowIndex >= groupRows.Count)
            {
                groupIndex++;
                rowIndex = 0;
            }
        }

        return groupIndex < plan.Count;
    }

    private void FillLater(
        IReadOnlyList<(ResolverGroup Group, IReadOnlyList<ResolverRow> Rows)> plan,
        int groupIndex,
        int rowIndex,
        int generation)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (generation != _fillGen || !IsLoaded)
                return;

            if (StepGroups(plan, ref groupIndex, ref rowIndex, LaterRows))
                FillLater(plan, groupIndex, rowIndex, generation);
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Адрес резолвера, который реально применяется движком в простом режиме
    /// (в «Напрямую»/«Десинке» — <see cref="AppSettings.EffectiveDirectDnsServer"/>,
    /// в «Через туннель» — <see cref="AppSettings.EffectiveTunnelDnsServer"/>,
    /// в «Раздельном» — базовый <see cref="AppSettings.DnsServer"/> каталога).
    /// </summary>
    internal static string ActiveSimpleResolverAddress(AppSettings settings)
    {
        bool isDesyncOnly = !settings.NeedsProxy && settings.NeedsDesync;
        if (isDesyncOnly || settings.EffectiveDnsMode == DnsMode.Direct)
            return settings.EffectiveDirectDnsServer;

        if (settings.EffectiveDnsMode == DnsMode.Tunnel)
            return settings.EffectiveTunnelDnsServer;

        return settings.DnsServer;
    }

    /// <summary>
    /// Применяет клик по обычному резолверу из каталога: в простых режимах
    /// синхронизирует также явный <see cref="AppSettings.DirectDnsServer"/> /
    /// <see cref="AppSettings.TunnelDnsServer"/>, если он ранее задавался в Split-DNS,
    /// иначе компилятор продолжал бы читать старый переопределённый адрес.
    /// </summary>
    internal static AppSettings ApplyCatalogResolverChoice(AppSettings settings, string address, bool sameAsSpare)
    {
        bool isDesyncOnly = !settings.NeedsProxy && settings.NeedsDesync;
        var mode = isDesyncOnly ? DnsMode.Direct : settings.EffectiveDnsMode;

        return settings with
        {
            DnsServer = address,
            DirectDnsServer = mode == DnsMode.Direct && !string.IsNullOrWhiteSpace(settings.DirectDnsServer)
                ? address
                : settings.DirectDnsServer,
            TunnelDnsServer = mode == DnsMode.Tunnel && !string.IsNullOrWhiteSpace(settings.TunnelDnsServer)
                ? address
                : settings.TunnelDnsServer,
            DnsCrypt = null,
            ModDns = null,
            DnsAuto = false,
            UseRouterDns = false,
            SpareDnsServer = sameAsSpare ? null : settings.SpareDnsServer,
        };
    }

    private void ShowChosen(
        AppSettings settings,
        IReadOnlyList<DnsProvider>? all = null,
        IReadOnlyList<string>? systemResolvers = null)
    {
        var providers = all ?? (_allProviders.Count > 0 ? _allProviders : DnsSurvey.All);
        var activeAddress = ActiveSimpleResolverAddress(settings);
        var known = FindProviderByAddress(providers, activeAddress);

        ChosenName.Text = known is null
            ? activeAddress
            : $"{known.Name} · {known.TlsAddress}";

        if (settings.UseRouterDns)
            ChosenName.Text = $"Роутер · {settings.RouterDnsAddress}:53 · UDP/LAN";
        else if (settings.DnsCryptActive is { } crypt)
            ChosenName.Text = $"{DnsCrypt.Describe(crypt).Title} · dnscrypt-proxy {DnsCrypt.Address}:{DnsCrypt.Port}";
        else if (settings.ModDnsActive is { } modDns)
            ChosenName.Text = $"{modDns.Name} · {modDns.ProtocolLabel} {modDns.EndpointDisplay} · мод";
        else if (settings.DnsAuto)
            ChosenName.Text += " · автовыбор";
        var fallback = RouterDnsConnection.ConfigWarning(settings);
        if (fallback is not null)
        {
            ChosenName.Text = "Запасной DoH · DNS роутера не применяется в текущем конфиге";
            ShowRouterStatus(fallback, RouterDnsFit.Unknown);
        }
        else if (!settings.UseRouterDns)
        {
            ShowRouterStatus(string.Empty, null);
        }
        else if (_lastCheck is { } last && last.Address == settings.RouterDnsAddress)
        {
            ShowRouterStatus(Enabled(last.Check), last.Check.Fit);
        }
        else
        {
            // Включён до этого запуска окна: проверить заново, чтобы предупреждение
            // о подмене не пропадало с перезапуском. Раз на адрес за запуск.
            ShowRouterStatus("Включён. Действует после перезапуска движков.", null);
            _lastCheck = null;
            if (_recheckedFor != settings.RouterDnsAddress)
            {
                _recheckedFor = settings.RouterDnsAddress;
                _ = CheckRouterAsync(settings.RouterDnsAddress, enabled: true);
            }
        }
        RouterDnsSwitch.IsChecked = settings.UseRouterDns;
        RouterDnsWord.Text = settings.UseRouterDns ? "вкл." : "выкл.";
        RouterDnsIp.Text = settings.RouterDnsAddress;
        bool isDesyncOnly = !settings.NeedsProxy && settings.NeedsDesync;
        bool customUpstream = settings.UseRouterDns
            || settings.DnsCryptActive is not null
            || settings.ModDnsActive is { IsLoopback: true };

        bool engineOff = isDesyncOnly && !settings.NeedsDnsEngine;
        // Без двойного приглушения Opacity поверх IsEnabled=False плиток режимов (0.45 * 0.45 = 0.20):
        // плитки приглушают себя триггером IsEnabled=False (0.58), а строку резолвера приглушаем отдельно.
        DnsEngineBody.Opacity = 1.0;
        DnsEngineBody.IsEnabled = !engineOff;
        SimpleResolverRow.Opacity = engineOff ? 0.58 : 1.0;

        const string needVpnTip = "Нужен VPN-туннель (режим «Гибрид» или «Туннель»).";
        DnsModeDirectTile.IsEnabled = !customUpstream && (!isDesyncOnly || settings.NeedsDnsEngine);
        DnsModeDirectTile.ToolTip = null;
        DnsModeTunnelTile.IsEnabled = !customUpstream && !isDesyncOnly;
        DnsModeTunnelTile.ToolTip = isDesyncOnly ? needVpnTip : null;
        DnsModeSplitTile.IsEnabled = !customUpstream && !isDesyncOnly;
        DnsModeSplitTile.ToolTip = isDesyncOnly ? needVpnTip : null;

        // Автовыбор при DNS роутера хранится, но не действует (RouterDnsSettings.Select).
        AutoDnsSwitch.IsChecked = settings.DnsAuto && !settings.UseRouterDns;
        AutoDnsWord.Text = AutoDnsSwitch.IsChecked == true ? "вкл." : "выкл.";

        // Заполняем, не поднимая события выбора: иначе показ состояния
        // тут же записал бы его обратно в настройки и позвал уведомление
        // о перезапуске — при каждом заходе на вкладку.
        _filling = true;
        var displayedMode = isDesyncOnly ? DnsMode.Direct : settings.EffectiveDnsMode;
        DnsModeDirectTile.IsChecked = displayedMode == DnsMode.Direct;
        DnsModeTunnelTile.IsChecked = displayedMode == DnsMode.Tunnel;
        DnsModeSplitTile.IsChecked = displayedMode == DnsMode.Split;
        _filling = false;

        // Подпись «выбранного резолвера» зависит от выбора в списке ниже —
        // показывается здесь же, где и сам выбор.
        ShowAdapterDns(settings, systemResolvers ?? _systemResolvers);
        ShowSpareDns(settings, providers);
        ShowSplitDnsControls(settings, providers);
        ShowDnsLeakGuard(settings);
        SyncChosenRows(settings);

        if (IsLoaded)
            _ = ShowDnsNowAsync();
    }

    private void SyncChosenRows(AppSettings settings)
    {
        if (_rows.Count == 0)
            return;

        if (settings.UseRouterDns)
        {
            foreach (var row in _rows)
                row.Chosen = false;
            return;
        }

        string selectedKey = settings.DnsCryptActive is { } crypt
            ? CryptTag + crypt
            : settings.ModDnsActive is { } modDns
                ? ModDnsTag + modDns.Id
                : ActiveSimpleResolverAddress(settings);

        foreach (var row in _rows)
            row.Chosen = string.Equals(row.Address, selectedKey, StringComparison.OrdinalIgnoreCase);
    }

    private static DnsProvider? FindProviderByAddress(IReadOnlyList<DnsProvider> providers, string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return null;

        return providers.FirstOrDefault(p => p.Choosable && string.Equals(p.TlsAddress, address, StringComparison.Ordinal))
            ?? providers.FirstOrDefault(p => p.Choosable && DnsProviderAddresses.Matches(p, address));
    }

    /// <summary>Выбор запасного резолвера (<see cref="AppSettings.SpareDnsServer"/>).</summary>
    private void ShowSpareDns(AppSettings settings, IReadOnlyList<DnsProvider>? all = null)
    {
        var providers = all ?? (_allProviders.Count > 0 ? _allProviders : DnsSurvey.All);
        var primaryAddress = !settings.UseRouterDns && settings.DnsCryptActive is null && settings.ModDnsActive is null
            ? FindProviderByAddress(providers, settings.EffectiveDirectDnsServer)?.TlsAddress ?? settings.EffectiveDirectDnsServer
            : null;

        var auto = DnsSpare.AutoFor(primaryAddress, _verdicts);
        var selected = !string.IsNullOrWhiteSpace(settings.SpareDnsServer)
            && FindProviderByAddress(providers, settings.SpareDnsServer) is { Choosable: true } chosen
            && !string.Equals(chosen.TlsAddress, primaryAddress, StringComparison.Ordinal)
                ? chosen.TlsAddress
                : string.Empty;

        var listKey = $"{primaryAddress}|{auto.TlsAddress}|{providers.Count}";

        _filling = true;

        if (!string.Equals(_spareKey, listKey, StringComparison.Ordinal) || SpareDnsMode.ItemCount == 0)
        {
            _spareKey = listKey;
            var items = new List<ResolverPickerItem>
            {
                new(string.Empty, $"авто ({auto.Name} · {auto.TlsAddress})", $"авто {auto.Name} {auto.TlsAddress} {auto.TlsName} {auto.Note}"),
            };

            foreach (var provider in providers.Where(p => p.Choosable
                && !string.Equals(p.TlsAddress, primaryAddress, StringComparison.Ordinal)))
            {
                items.Add(BuildPickerItem(provider));
            }

            SpareDnsMode.SetItems(items, selected);
        }
        else
        {
            SpareDnsMode.SelectTagSilently(selected);
        }

        SpareDnsMode.IsEnabled = !settings.UseRouterDns
            && settings.DnsCryptActive is null
            && settings.ModDnsActive is not { IsLoopback: true }
            && settings.EffectiveDnsMode != DnsMode.Tunnel;
        _filling = false;
    }

    private static ResolverPickerItem BuildPickerItem(DnsProvider provider)
    {
        var search = string.Join(' ',
            provider.Name,
            provider.TlsAddress ?? string.Empty,
            provider.TlsName ?? string.Empty,
            string.Join(' ', provider.Udp),
            provider.Note ?? string.Empty);
        return new ResolverPickerItem(provider.TlsAddress!, $"{provider.Name} · {provider.TlsAddress}", search);
    }

    private string? _splitUpstreamsKey;

    private void ShowSplitDnsControls(AppSettings settings, IReadOnlyList<DnsProvider>? all = null)
    {
        var providers = all ?? (_allProviders.Count > 0 ? _allProviders : DnsSurvey.All);
        bool isDesyncOnly = !settings.NeedsProxy && settings.NeedsDesync;
        bool customUpstream = settings.UseRouterDns
            || settings.DnsCryptActive is not null
            || settings.ModDnsActive is { IsLoopback: true };

        _filling = true;

        // Тумблер DNS-движка показывается ТОЛЬКО в «Десинке», где его реально можно переключать.
        DnsEngineTogglePanel.Visibility = isDesyncOnly ? Visibility.Visible : Visibility.Collapsed;
        if (isDesyncOnly)
        {
            bool forcedByAddon = settings.UseRouterDns || settings.DnsCryptActive is not null
                || settings.ModDnsActive is not null || CustomDnsResolvers.AnyModRequiresDnsEngine;
            DnsEngineSwitch.IsChecked = settings.NeedsDnsEngine;
            DnsEngineSwitch.IsEnabled = !forcedByAddon;
            DnsEngineWord.Text = settings.NeedsDnsEngine
                ? (forcedByAddon ? "вкл. (мод)" : "вкл.")
                : "выкл.";
        }

        bool showSplitUpstreams = !customUpstream && !isDesyncOnly && settings.EffectiveDnsMode == DnsMode.Split;
        SplitUpstreamsGrid.Visibility = showSplitUpstreams ? Visibility.Visible : Visibility.Collapsed;
        SimpleResolverRow.Visibility = showSplitUpstreams ? Visibility.Collapsed : Visibility.Visible;

        var baseKnown = FindProviderByAddress(providers, settings.DnsServer);
        var baseLabel = baseKnown is null ? settings.DnsServer : $"{baseKnown.Name} · {baseKnown.TlsAddress}";
        var key = $"{baseLabel}|{providers.Count}";

        var directSelected = FindProviderByAddress(providers, settings.DirectDnsServer)?.TlsAddress ?? settings.DirectDnsServer ?? string.Empty;
        var tunnelSelected = FindProviderByAddress(providers, settings.TunnelDnsServer)?.TlsAddress ?? settings.TunnelDnsServer ?? string.Empty;

        if (!string.Equals(_splitUpstreamsKey, key, StringComparison.Ordinal)
            || DirectDnsMode.ItemCount == 0
            || TunnelDnsMode.ItemCount == 0)
        {
            _splitUpstreamsKey = key;
            var items = BuildSplitUpstreamItems($"из каталога ({baseLabel})", baseKnown, providers);
            DirectDnsMode.SetItems(items, directSelected);
            TunnelDnsMode.SetItems(items, tunnelSelected);
        }
        else
        {
            DirectDnsMode.SelectTagSilently(directSelected);
            TunnelDnsMode.SelectTagSilently(tunnelSelected);
        }

        DesyncDnsMode.SelectedIndex = settings.DesyncDnsVia == DesyncDnsRoute.Tunnel ? 1 : 0;

        DirectDnsMode.IsEnabled = showSplitUpstreams;
        TunnelDnsMode.IsEnabled = showSplitUpstreams;
        DesyncDnsMode.IsEnabled = showSplitUpstreams;

        AutoDesyncDohSwitch.IsChecked = settings.AutoDesyncDirectDoh;
        AutoDesyncDohSwitch.IsEnabled = !customUpstream && settings.NeedsDesync;
        AutoDesyncDohWord.Text = settings.AutoDesyncDirectDoh ? "вкл." : "выкл.";

        LocalZonesRouterSwitch.IsChecked = settings.UseRouterForLocalZones;
        LocalZonesRouterSwitch.IsEnabled = !customUpstream;
        LocalZonesRouterWord.Text = settings.UseRouterForLocalZones ? "вкл." : "выкл.";

        IgnoreRouteDnsSwitch.IsChecked = settings.IgnoreRouteDns;
        IgnoreRouteDnsSwitch.IsEnabled = !customUpstream;
        IgnoreRouteDnsWord.Text = settings.IgnoreRouteDns ? "вкл." : "выкл.";
        RouteDnsCountWord.Text = $"(правил: {_routeDnsCount})";

        PlaintextTcpFallbackSwitch.IsChecked = settings.AllowPlaintextTcpFallback;
        PlaintextTcpFallbackSwitch.IsEnabled = !customUpstream;
        PlaintextTcpFallbackWord.Text = settings.AllowPlaintextTcpFallback ? "вкл." : "выкл.";

        var notes = new List<string>();
        if (settings.IgnoreRouteDns)
            notes.Add("DNS маршрутов игнорируются");
        if (settings.AllowPlaintextTcpFallback)
            notes.Add("откат TCP:53");
        if (settings.AdapterDns != AdapterDnsMode.Keep)
            notes.Add("адаптеры Windows");

        if (notes.Count > 0)
        {
            DnsAdvancedSummary.Text = string.Join(" · ", notes);
            DnsAdvancedSummary.Visibility = Visibility.Visible;
        }
        else
        {
            DnsAdvancedSummary.Text = string.Empty;
            DnsAdvancedSummary.Visibility = Visibility.Collapsed;
        }

        _filling = false;
    }

    private static int CountCustomRouteDnsRules()
    {
        try
        {
            return UserRulesFile.Load().Entries.Count(e => e.Enabled && !e.Off && !string.IsNullOrWhiteSpace(e.Dns));
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static IReadOnlyList<ResolverPickerItem> BuildSplitUpstreamItems(
        string defaultLabel,
        DnsProvider? baseKnown,
        IReadOnlyList<DnsProvider> providers)
    {
        var baseSearch = baseKnown is null
            ? defaultLabel
            : string.Join(' ', defaultLabel, baseKnown.Name, baseKnown.TlsAddress ?? string.Empty, baseKnown.TlsName ?? string.Empty);
        var list = new List<ResolverPickerItem> { new(string.Empty, defaultLabel, baseSearch) };
        foreach (var provider in providers.Where(p => p.Choosable))
            list.Add(BuildPickerItem(provider));
        return list;
    }

    private void OnDnsEngineToggle(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _filling)
            return;

        bool on = DnsEngineSwitch.IsChecked == true;
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            var next = settings with { DnsEngineInDesync = on };
            next.Save(AppSettings.DefaultPath);
            ShowChosen(next);
            Status.Text = (on
                ? "DNS-движок NetZapret в «Десинке» включён: запросы пойдут через TUN + DoH и WFP-защиту от утечек."
                : "DNS-движок NetZapret в «Десинке» выключен: имена будет разрешать ОС (WFP-защита неактивна).")
                + " Применится при следующем запуске движков.";
            this.Offer(on ? "DNS-движок в «Десинке» включён" : "DNS-движок в «Десинке» выключен");
        }
        catch (Exception ex)
        {
            if (TryLoadSettings() is { } saved) ShowChosen(saved);
            Status.Text = "Настройка не сохранилась: " + ex.GetBaseException().Message;
        }
    }

    private void OnDirectDns(object? sender, string tag)
    {
        if (!IsInitialized || _filling)
            return;

        var chosen = string.IsNullOrEmpty(tag) ? null : tag;
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            if (string.Equals(settings.DirectDnsServer, chosen, StringComparison.Ordinal))
                return;

            var next = settings with { DirectDnsServer = chosen };
            next.Save(AppSettings.DefaultPath);
            ShowChosen(next);
            Status.Text = $"Прямой DNS: {(chosen is null ? "из каталога" : DnsSpare.Describe(chosen))}. Применится при следующем запуске движков.";
            this.Offer("Изменён прямой DNS");
        }
        catch (Exception ex)
        {
            Status.Text = "Настройка не сохранилась: " + ex.GetBaseException().Message;
        }
    }

    private void OnTunnelDns(object? sender, string tag)
    {
        if (!IsInitialized || _filling)
            return;

        var chosen = string.IsNullOrEmpty(tag) ? null : tag;
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            if (string.Equals(settings.TunnelDnsServer, chosen, StringComparison.Ordinal))
                return;

            var next = settings with { TunnelDnsServer = chosen };
            next.Save(AppSettings.DefaultPath);
            ShowChosen(next);
            Status.Text = $"Туннельный DNS: {(chosen is null ? "из каталога" : DnsSpare.Describe(chosen))}. Применится при следующем запуске движков.";
            this.Offer("Изменён туннельный DNS");
        }
        catch (Exception ex)
        {
            Status.Text = "Настройка не сохранилась: " + ex.GetBaseException().Message;
        }
    }

    private void OnDesyncDns(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _filling
            || DesyncDnsMode.SelectedItem is not ComboBoxItem { Tag: string tag }
            || !Enum.TryParse<DesyncDnsRoute>(tag, out var route))
        {
            return;
        }

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            if (settings.DesyncDnsVia == route)
                return;

            var next = settings with { DesyncDnsVia = route };
            next.Save(AppSettings.DefaultPath);
            ShowChosen(next);
            Status.Text = $"DNS для десинка: {DnsModes.DesyncWord(route)}. Применится при следующем запуске движков.";
            this.Offer($"DNS для десинка: {DnsModes.DesyncWord(route)}");
        }
        catch (Exception ex)
        {
            Status.Text = "Настройка не сохранилась: " + ex.GetBaseException().Message;
        }
    }

    private void OnAutoDesyncDoh(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _filling)
            return;

        bool on = AutoDesyncDohSwitch.IsChecked == true;
        try
        {
            var next = AppSettings.Load(AppSettings.DefaultPath) with { AutoDesyncDirectDoh = on };
            next.Save(AppSettings.DefaultPath);
            ShowChosen(next);
            Status.Text = (on
                ? "Авто-десинк прямого зарубежного DoH (runtime/desync-doh.txt) включён."
                : "Авто-десинк прямого DoH выключен.") + " Применится при следующем запуске движков.";
            this.Offer(on ? "Авто-десинк DoH включён" : "Авто-десинк DoH выключен");
        }
        catch (Exception ex)
        {
            if (TryLoadSettings() is { } saved) ShowChosen(saved);
            Status.Text = "Настройка не сохранилась: " + ex.GetBaseException().Message;
        }
    }

    private void OnLocalZonesRouter(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _filling)
            return;

        bool on = LocalZonesRouterSwitch.IsChecked == true;
        try
        {
            var next = AppSettings.Load(AppSettings.DefaultPath) with { UseRouterForLocalZones = on };
            next.Save(AppSettings.DefaultPath);
            ShowChosen(next);
            Status.Text = (on
                ? "Локальные зоны (.lan/.local) будут отправляться в роутер LAN."
                : "Локальные зоны (.lan/.local) будут получать NXDOMAIN без обращения к роутеру.") + " Применится при следующем запуске движков.";
            this.Offer("Настройка локальных зон обновлена");
        }
        catch (Exception ex)
        {
            if (TryLoadSettings() is { } saved) ShowChosen(saved);
            Status.Text = "Настройка не сохранилась: " + ex.GetBaseException().Message;
        }
    }

    private void OnIgnoreRouteDns(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _filling)
            return;

        bool on = IgnoreRouteDnsSwitch.IsChecked == true;
        try
        {
            var next = AppSettings.Load(AppSettings.DefaultPath) with { IgnoreRouteDns = on };
            next.Save(AppSettings.DefaultPath);
            ShowChosen(next);
            Status.Text = (on
                ? "Персональные настройки DNS в «Маршрутах» временно игнорируются — действует только глобальный режим."
                : "Персональные настройки DNS в «Маршрутах» снова активны.") + " Применится при следующем запуске движков.";
            this.Offer(on ? "DNS в маршрутах игнорируются" : "DNS в маршрутах включены");
        }
        catch (Exception ex)
        {
            if (TryLoadSettings() is { } saved) ShowChosen(saved);
            Status.Text = "Настройка не сохранилась: " + ex.GetBaseException().Message;
        }
    }

    private void OnPlaintextTcpFallback(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _filling)
            return;

        bool on = PlaintextTcpFallbackSwitch.IsChecked == true;
        try
        {
            var next = AppSettings.Load(AppSettings.DefaultPath) with { AllowPlaintextTcpFallback = on };
            next.Save(AppSettings.DefaultPath);
            ShowChosen(next);
            Status.Text = (on
                ? "Откат на открытый TCP:53 разрешён вручную (запросы видны провайдеру при отказе DoH)."
                : "Откат на открытый TCP:53 отключён: сторож использует только шифрованный резерв.") + " Применится при следующем запуске движков.";
            this.Offer(on ? "Откат на TCP:53 разрешён" : "Откат на TCP:53 запрещён");
        }
        catch (Exception ex)
        {
            if (TryLoadSettings() is { } saved) ShowChosen(saved);
            Status.Text = "Настройка не сохранилась: " + ex.GetBaseException().Message;
        }
    }

    private void OnSpareDns(object? sender, string tag)
    {
        if (!IsInitialized || _filling)
            return;

        var chosen = string.IsNullOrEmpty(tag) ? null : tag;

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);

            if (string.Equals(settings.SpareDnsServer, chosen, StringComparison.Ordinal))
                return;

            var next = settings with { SpareDnsServer = chosen };
            next.Save(AppSettings.DefaultPath);
            ShowSpareDns(next);

            var name = chosen is null
                ? "автоматически"
                : DnsSpare.Describe(chosen);

            Status.Text = $"Запасной резолвер: {name}. Применится при следующем запуске движков.";
            this.Offer("Запасной резолвер изменён");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Выбор DNS адаптеров (<see cref="AppSettings.AdapterDns"/>) и что он значит сейчас.</summary>
    private void ShowAdapterDns(AppSettings settings, IReadOnlyList<string>? systemResolvers = null)
    {
        var addresses = AdapterDns.ResolverAddresses(settings, out var refusal);

        AdapterDnsResolverItem.Content = refusal is null
            ? $"Выбранный резолвер — {string.Join(", ", addresses)}"
            : "Выбранный резолвер";

        // Как у пути DNS: показ состояния не должен записывать его обратно.
        _filling = true;
        AdapterDnsChoice.SelectedItem = AdapterDnsChoice.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(item => item.Tag is string tag && tag == settings.AdapterDns.ToString());
        _filling = false;

        // Строкой — только отказ или предупреждение о перехвате IPv6 роутером в «Десинке».
        if (settings.AdapterDns == AdapterDnsMode.Resolver && refusal is not null)
        {
            SayAdapterDns(refusal, warn: false);
        }
        else if (AdapterDns.RouterIpv6Warning(settings, systemResolvers ?? _systemResolvers) is { } warning)
        {
            SayAdapterDns(warning, warn: true);
        }
        else
        {
            SayAdapterDns(string.Empty, warn: false);
        }
    }

    private async void OnAdapterDns(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || _filling
            || AdapterDnsChoice.SelectedItem is not ComboBoxItem { Tag: string tag }
            || !Enum.TryParse<AdapterDnsMode>(tag, out var mode))
        {
            return;
        }

        AppSettings next;

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);

            // Выбор того же самого — не выбор.
            if (settings.AdapterDns == mode)
                return;

            next = settings with { AdapterDns = mode };
            next.Save(AppSettings.DefaultPath);
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
            return;
        }

        ShowAdapterDns(next);
        if (EngineControl.Coming)
        {
            this.Offer("DNS адаптеров Windows");
            return;
        }

        try
        {
            await ApplyAdapterDnsAsync(next);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                SayAdapterDns("DNS адаптеров не записался: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>
    /// Пишет DNS адаптеров по выбору — не в потоке окна: netsh и сброс кэша
    /// идут до секунд.
    /// </summary>
    /// <remarks>
    /// Резолверы Windows движок читает при запуске и заводит их адреса в TUN
    /// (<see cref="SystemResolvers"/>). Сменились адреса — при работающих
    /// движках новые мимо туннеля, пока их не перезапустить; отсюда и
    /// предложение перезапуска.
    /// </remarks>
    private readonly SemaphoreSlim _adapterDnsGate = new(1, 1);
    private int _adapterDnsGen;

    private async Task ApplyAdapterDnsAsync(AppSettings settings)
    {
        if (settings.AdapterDns == AdapterDnsMode.Keep)
            return;

        // Пока движки работают, адаптеры Windows не трогаем сразу — netsh
        // выполнится синхронно внутри EngineControl.StartCoreAsync перед сборкой TUN,
        // чтобы не оставлять Windows с адресами мимо туннеля и сохранить честный откат.
        if (EngineControl.Coming)
            return;

        int gen = Interlocked.Increment(ref _adapterDnsGen);

        await _adapterDnsGate.WaitAsync();
        try
        {
            // Пока ждали прежнюю запись адаптеров, человек уже выбрал другое значение.
            if (gen != Volatile.Read(ref _adapterDnsGen))
                return;

            AdapterDnsResult result;

            try
            {
                result = await Task.Run(() => AdapterDns.ApplyAsync(settings));
            }
            catch (Exception ex)
            {
                if (IsLoaded && gen == Volatile.Read(ref _adapterDnsGen))
                    SayAdapterDns("DNS адаптеров не записался: " + ex.GetBaseException().Message);
                return;
            }

            var said = result.Describe(settings.AdapterDns);

            if (result.Changed.Count > 0 || result.Failed.Count > 0)
                Journal.Write("DNS", "адаптеры: " + said);

            if (!IsLoaded || gen != Volatile.Read(ref _adapterDnsGen))
                return;

            try
            {
                var found = await Task.Run(SystemResolvers.Discover);

                if (!IsLoaded || gen != Volatile.Read(ref _adapterDnsGen))
                    return;

                _systemResolvers = found;
                ShowSystem(found, error: null);
            }
            catch (Exception ex)
            {
                if (IsLoaded && gen == Volatile.Read(ref _adapterDnsGen))
                    ShowSystem(null, ex.GetBaseException().Message);
            }

            if (!IsLoaded || gen != Volatile.Read(ref _adapterDnsGen))
                return;

            if (result.Changed.Count > 0)
            {
                SayAdapterDns(said);
            }
            else if (result.Refused is not null || result.Failed.Count > 0)
            {
                SayAdapterDns(said);
            }
        }
        finally
        {
            _adapterDnsGate.Release();
        }
    }

    /// <summary>Строка под выбором DNS адаптеров: пустая не занимает места.</summary>
    private void SayAdapterDns(string text, bool warn = false)
    {
        AdapterDnsHint.Text = text;
        AdapterDnsHint.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (warn)
            AdapterDnsHint.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
        else
            AdapterDnsHint.ClearValue(TextBlock.ForegroundProperty);
    }

    private void ShowDnsLeakGuard(AppSettings settings)
    {
        DnsLeakGuardSwitch.IsChecked = settings.DnsLeakGuard;

        if (!settings.DnsLeakGuard)
        {
            DnsLeakGuardSwitch.Opacity = 1.0;
            DnsLeakGuardWord.Text = "выкл.";
            DnsLeakGuardWord.ClearValue(TextBlock.ForegroundProperty);
            DnsLeakGuardHint.Text = string.Empty;
            DnsLeakGuardHint.Visibility = Visibility.Collapsed;
            return;
        }

        bool active = settings.DnsLeakGuardActive;
        DnsLeakGuardSwitch.Opacity = active ? 1.0 : 0.50;
        DnsLeakGuardWord.Text = active ? "вкл." : "неактивно";
        if (active)
        {
            DnsLeakGuardWord.ClearValue(TextBlock.ForegroundProperty);
            DnsLeakGuardHint.Text = string.Empty;
            DnsLeakGuardHint.Visibility = Visibility.Collapsed;
        }
        else
        {
            DnsLeakGuardWord.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            DnsLeakGuardHint.Text = "Защита от утечки неактивна: DNS-движок выключен, запросы идут через ОС (возможен перехват провайдером / НСДИ).";
            DnsLeakGuardHint.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            DnsLeakGuardHint.Visibility = Visibility.Visible;
        }
    }

    private void OnDnsLeakGuard(object sender, RoutedEventArgs e)
    {
        bool on = DnsLeakGuardSwitch.IsChecked == true;

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath) with { DnsLeakGuard = on };
            settings.Save(AppSettings.DefaultPath);
            ShowDnsLeakGuard(settings);

            Status.Text = (on
                ? "Защита от утечки DNS включена: открытые запросы на порт 53 мимо туннеля будут блокироваться."
                : "Защита от утечки DNS выключена.") + " Применится при следующем запуске движков.";
            this.Offer(on ? "Защита от утечки DNS включена" : "Защита от утечки DNS выключена");
        }
        catch (Exception ex)
        {
            if (TryLoadSettings() is { } saved) ShowDnsLeakGuard(saved);
            Status.Text = "Настройка не сохранилась: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>Напоминает прямо на вкладке DNS, если в браузере включён свой безопасный DNS мимо системы.</summary>
    private void ShowBrowserDoh(IReadOnlyList<BrowserDnsBypass> found)
    {
        if (found.Count == 0)
        {
            BrowserDohWarning.Text = string.Empty;
            BrowserDohWarning.Visibility = Visibility.Collapsed;
            return;
        }

        var names = string.Join(", ", found.Select(f =>
            string.IsNullOrWhiteSpace(f.Provider) ? f.Browser : $"{f.Browser} ({f.Provider})"));

        BrowserDohWarning.Text = $"В браузере включён свой шифрованный DNS мимо системы: {names}. "
            + "В «Гибриде» такие запросы обходят наш DNS и маршруты VPN.";
        BrowserDohWarning.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Последняя проверка роутера за этот запуск окна — чтобы предупреждение
    /// стояло и при новом заходе на вкладку (вкладка создаётся заново).
    /// </summary>
    private static (string Address, RouterDnsCheck Check)? _lastCheck;

    /// <summary>Адрес, который уже перепроверялся при показе вкладки.</summary>
    private static string? _recheckedFor;

    /// <summary>Подпись под карточкой: жёлтая — предупреждение, красная — отказ.</summary>
    private void ShowRouterStatus(string text, RouterDnsFit? fit)
    {
        RouterDnsStatus.Text = text;
        RouterDnsStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        if (fit is RouterDnsFit.Spoofs or RouterDnsFit.Unknown)
            RouterDnsStatus.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
        else if (fit is RouterDnsFit.Silent)
            RouterDnsStatus.SetResourceReference(TextBlock.ForegroundProperty, "Danger");
        else
            RouterDnsStatus.ClearValue(TextBlock.ForegroundProperty);
    }

    /// <summary>Итог проверки для включённого DNS роутера.</summary>
    private static string Enabled(RouterDnsCheck check) => check.Fit switch
    {
        RouterDnsFit.Spoofs => check.Text + " DNS роутера всё равно включён: если сайты под десинком или напрямую перестанут открываться, выключите его.",
        RouterDnsFit.Silent => check.Text + " DNS роутера включён, но сейчас не отвечает.",
        _ => check.Text + " DNS роутера включён — действует после перезапуска движков.",
    };

    /// <summary>Проверить роутер и включить его DNS — с предупреждением, если он подменяет.</summary>
    /// <remarks>
    /// Включение идёт через проверку: роутер, подменяющий закрытые имена,
    /// молча закрыл бы сайты под десинком (замер 15.10 у владельца,
    /// <see cref="RouterDnsConnection.CheckAsync"/>). Не запрещает — только
    /// молчащий роутер (<see cref="RouterDnsCheck.Allows"/>).
    /// </remarks>
    private async Task<bool> SaveRouterDnsAsync()
    {
        if (!RouterDnsSettings.TryNormalize(RouterDnsIp.Text, out var address))
        {
            ShowRouterStatus("Введите адрес роутера в домашней сети, например 192.168.1.1. IPv6, имена и публичные DNS здесь не подходят.", RouterDnsFit.Silent);
            return false;
        }

        var check = await CheckRouterAsync(address, enabled: false);
        if (!IsLoaded || check is null || !check.Allows)
            return false;

        try
        {
            var settings = RouterDnsSettings.Select(AppSettings.Load(), address);
            settings.Save(AppSettings.DefaultPath);
            ShowChosen(settings);
            Status.Text = check.Warns
                ? "DNS роутера включён с предупреждением — смотрите карточку. Перезапустите движки."
                : "DNS роутера включён. Перезапустите движки.";
            this.Offer("DNS роутера включён");
            return true;
        }
        catch (Exception ex)
        {
            ShowRouterStatus("Не удалось сохранить: " + ex.GetBaseException().Message, RouterDnsFit.Silent);
            return false;
        }
    }

    private int _routerCheckGen;
    private CancellationTokenSource? _routerCheckCts;

    /// <summary>Проверка роутера с запертыми на её время кнопками; <c>null</c> — сорвалась.</summary>
    /// <param name="enabled">DNS роутера уже включён — подпись говорит о включённом.</param>
    private async Task<RouterDnsCheck?> CheckRouterAsync(string address, bool enabled)
    {
        int gen = ++_routerCheckGen;
        using var current = CancellationTokenSource.CreateLinkedTokenSource(LifeToken());
        CancelSafely(Interlocked.Exchange(ref _routerCheckCts, current));

        var token = current.Token;
        RouterDnsSwitch.IsEnabled = RouterDnsUse.IsEnabled = RouterDnsTest.IsEnabled = false;
        ShowRouterStatus("Проверяю роутер: отвечает ли он и не подменяет ли заблокированные имена…", null);
        try
        {
            var check = await RouterDnsConnection.CheckAsync(address, token);

            if (token.IsCancellationRequested || !IsLoaded || gen != _routerCheckGen)
                return null;

            _lastCheck = (address, check);
            ShowRouterStatus(enabled ? Enabled(check) : check.Allows ? check.Text : check.Text + " DNS роутера не включён.", check.Fit);
            return check;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            if (IsLoaded && gen == _routerCheckGen)
                ShowRouterStatus("Проверка не выполнена: " + ex.GetBaseException().Message, RouterDnsFit.Silent);
            return null;
        }
        finally
        {
            Interlocked.CompareExchange(ref _routerCheckCts, null, current);

            if (IsLoaded && gen == _routerCheckGen)
                RouterDnsSwitch.IsEnabled = RouterDnsUse.IsEnabled = RouterDnsTest.IsEnabled = true;
        }
    }

    private async void OnRouterDnsUse(object sender, RoutedEventArgs e)
    {
        try
        {
            if (await SaveRouterDnsAsync() && IsLoaded)
            {
                RouterDnsSwitch.IsChecked = true;
                RouterDnsWord.Text = "вкл.";
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowRouterStatus("Не удалось включить DNS роутера: " + ex.GetBaseException().Message, RouterDnsFit.Silent);
        }
    }

    private async void OnRouterDnsToggle(object sender, RoutedEventArgs e)
    {
        if (RouterDnsSwitch.IsChecked == true)
        {
            // Выключатель встаёт сам, только когда проверка пропустила.
            RouterDnsSwitch.IsChecked = false;
            RouterDnsWord.Text = "выкл.";
            try
            {
                bool ok = await SaveRouterDnsAsync();
                if (IsLoaded)
                {
                    RouterDnsSwitch.IsChecked = ok;
                    RouterDnsWord.Text = ok ? "вкл." : "выкл.";
                }
            }
            catch (Exception ex)
            {
                if (IsLoaded)
                    ShowRouterStatus("Не удалось включить DNS роутера: " + ex.GetBaseException().Message, RouterDnsFit.Silent);
            }
            return;
        }
        try
        {
            var settings = AppSettings.Load() with { UseRouterDns = false };
            settings.Save(AppSettings.DefaultPath);
            RouterDnsWord.Text = "выкл.";
            ShowChosen(settings);
            if (settings.AdapterDns == AdapterDnsMode.Resolver)
                _ = ApplyAdapterDnsAsync(settings);
            ShowRouterStatus($"DNS роутера выключен. Вернулись прежние: {ChosenName.Text}, путь — {DnsRoutes.Word(settings.DnsVia)}. Перезапустите движки.", null);
            this.Offer("DNS роутера выключен");
        }
        catch (Exception ex)
        {
            RouterDnsSwitch.IsChecked = true;
            RouterDnsWord.Text = "вкл.";
            ShowRouterStatus("Не удалось сохранить: " + ex.GetBaseException().Message, RouterDnsFit.Silent);
        }
    }

    private async void OnRouterDnsTest(object sender, RoutedEventArgs e)
    {
        if (!RouterDnsSettings.TryNormalize(RouterDnsIp.Text, out var address))
        { ShowRouterStatus("Введите адрес роутера в домашней сети, например 192.168.1.1.", RouterDnsFit.Silent); return; }

        try
        {
            var enabled = AppSettings.Load() is { UseRouterDns: true } now && now.RouterDnsAddress == address;
            await CheckRouterAsync(address, enabled);
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ShowRouterStatus("Проверка роутера не удалась: " + ex.GetBaseException().Message, RouterDnsFit.Silent);
        }
    }

    /// <summary>Показывает, кого спрашивает сама Windows.</summary>
    private void ShowSystem(IReadOnlyList<string>? found, string? error)
    {
        if (error is not null)
        {
            SystemValue.Text = "не читаются: " + error;
            return;
        }

        SystemValue.Text = found is null || found.Count == 0
            ? "не нашлись"
            : string.Join(", ", found);
    }

    /// <summary>Задержка шифрованного режима (<see cref="DnsCryptProbe"/>) — в его строку.</summary>
    private static void FillCrypt(IReadOnlyList<ResolverRow> rows, DnsCryptLatency result)
    {
        var row = rows.FirstOrDefault(r => r.Address == CryptTag + DnsCrypt.Key(result.Mode));

        if (row is null)
            return;

        if (result.Ms is { } ms)
        {
            row.Latency = $"{ms:0} мс";
            row.Key = ms < 500 ? "Accent" : "Warn";
            return;
        }

        row.Latency = result.Failure;
        row.Key = "Danger";
    }

    /// <summary>Задержка DoH из обзора — в строку списка выбора.</summary>
    private static void Fill(IReadOnlyList<ResolverRow> rows, DnsSurveyRow result)
    {
        var row = rows.FirstOrDefault(r => r.Address == result.Provider.TlsAddress)
            ?? rows.FirstOrDefault(r => !r.Address.StartsWith(CryptTag, StringComparison.Ordinal)
                && !r.Address.StartsWith(ModDnsTag, StringComparison.Ordinal)
                && string.Equals(r.Name, result.Provider.Name, StringComparison.Ordinal));

        if (row is null)
            return;

        // Адрес провайдера мог обновиться по имени DoH во время обзора — обновляем карточку.
        if (result.Provider.TlsAddress is { } address && !string.Equals(row.Address, address, StringComparison.Ordinal))
            row.Address = address;

        if (result.DohMs is { } ms)
        {
            row.Latency = $"{ms:0} мс";

            // Порог не про качество связи, а про ощущение: до полусекунды
            // задержка резолвера теряется в открытии страницы, дальше уже
            // заметна на каждом новом имени.
            row.Key = ms < 500 ? "Accent" : "Warn";

            return;
        }

        row.Latency = result.DohFailure.Length > 0 ? result.DohFailure : "не отвечает";
        row.Key = "Danger";
    }

    /// <summary>Когда проверены пометки, которые сейчас видны; <c>null</c> — пометок нет.</summary>
    private DateTime? _verdictsAt;

    /// <summary>Пометки по обзору — в строки списка, по ключу резолвера.</summary>
    private void ShowVerdicts(IReadOnlyDictionary<string, ResolverVerdict> verdicts)
    {
        _verdicts = verdicts;

        foreach (var row in _rows)
            ShowVerdict(row, verdicts.GetValueOrDefault(row.Address));

        _verdictsAt = verdicts.Count == 0 ? null : verdicts.Values.Max(v => v.At);
    }

    /// <summary>
    /// Пометка резолвера: «блокируется», «UDP подменяют» или «не тронут»;
    /// <c>null</c> — снять.
    /// </summary>
    /// <remarks>
    /// Судит библиотека (<see cref="ResolverVerdicts.Judge"/>) и она же их помнит
    /// между запусками — в подсказке поэтому всегда сказано, когда проверено.
    /// </remarks>
    private static void ShowVerdict(ResolverRow row, ResolverVerdict? verdict)
    {
        var checkedAt = verdict is null ? string.Empty : $" Проверено {When(verdict.At)}.";

        (row.Badge, row.BadgeKey, row.BadgeTip) = verdict?.Kind switch
        {
            ResolverVerdictKind.Blocked => ("блокируется", "Danger",
                $"DoH к нему у вас не проходит ({verdict.Detail}): туннель через него имён не узнает.{checkedAt}"),
            ResolverVerdictKind.UdpSpoofed => ("UDP подменяют", "Warn",
                $"Открытый DNS к нему у вас отвечает на закрытые имена подменой ({verdict.Detail}). "
                + "Обычно это перехват по дороге: туннелю, который спрашивает по DoH, он не мешает, "
                + $"а Windows, у которой этот адрес записан резолвером, получает подменённые ответы.{checkedAt}"),
            ResolverVerdictKind.Untouched => ("не тронут", "Accent",
                (row.Udp.Length == 0
                    ? "Провайдер его у вас не трогает: DoH проходит, открытого DNS у резолвера нет."
                    : "Провайдер его у вас не трогает: DoH проходит, открытый DNS отвечает без подмены.")
                + checkedAt),
            _ => ((string?)null, "Danger", (string?)null),
        };
    }

    /// <summary>«сегодня в 10:40», «вчера в 18:05», «03.11 в 21:13».</summary>
    private static string When(DateTime at) =>
        at.Date == DateTime.Today ? $"сегодня в {at:HH:mm}"
        : at.Date == DateTime.Today.AddDays(-1) ? $"вчера в {at:HH:mm}"
        : $"{at:dd.MM} в {at:HH:mm}";

    private void OnChoose(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string address })
            return;

        if (sender is FrameworkElement { DataContext: ResolverRow { Choosable: false } refused })
        {
            Status.Text = $"{refused.Name} без DoH, а туннель спрашивает только по DoH — выбрать его нельзя. "
                + "Уберите и добавьте заново с именем DoH, если резолвер его умеет.";
            return;
        }

        ChooseResolver(address);
    }

    private void ChooseResolver(string address)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);

            // Шифрованный — режим dnscrypt-proxy, адрес DoH при этом хранится:
            // выбор обычного резолвера вернёт DoH. Если выбранный совпал с
            // запасным, запасной сбрасывается на авто.
            var providers = _allProviders.Count > 0 ? _allProviders : DnsSurvey.All;
            bool isCrypt = address.StartsWith(CryptTag, StringComparison.Ordinal);
            bool isModDns = address.StartsWith(ModDnsTag, StringComparison.Ordinal);
            var sameAsSpare = !isCrypt && !isModDns
                && FindProviderByAddress(providers, address) is { } primaryProvider
                && settings.SpareDnsServer is not null
                && DnsProviderAddresses.Matches(primaryProvider, settings.SpareDnsServer);

            settings = isCrypt
                ? settings with { DnsCrypt = address[CryptTag.Length..], ModDns = null, DnsAuto = false, UseRouterDns = false }
                : isModDns
                    ? settings with { ModDns = address[ModDnsTag.Length..], DnsCrypt = null, DnsAuto = false, UseRouterDns = false }
                : ApplyCatalogResolverChoice(settings, address, sameAsSpare);
            settings.Save(AppSettings.DefaultPath);

            ShowChosen(settings, providers);

            var activeAddress = ActiveSimpleResolverAddress(settings);
            foreach (var row in _rows)
            {
                row.Chosen = isCrypt || isModDns
                    ? row.Address == address
                    : row.Address == activeAddress;
            }

            var name = _rows.FirstOrDefault(r => r.Address == address)?.Name ?? address;
            bool splitOverridesBoth = IsSplitOverridingBoth(settings, isCrypt, isModDns);

            Status.Text = FormatChooseStatus(settings, name, isCrypt, isModDns);
            if (splitOverridesBoth)
            {
                Status.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            }
            else
            {
                Status.ClearValue(TextBlock.ForegroundProperty);
                this.Offer($"Резолвер сменён на {name}");
            }

            // В адаптерах вписан выбранный — сменился выбранный, сменить и там.
            if (settings.AdapterDns == AdapterDnsMode.Resolver)
                _ = ApplyAdapterDnsAsync(settings);
        }
        catch (Exception ex)
        {
            Status.ClearValue(TextBlock.ForegroundProperty);
            Status.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    internal static bool IsSplitOverridingBoth(AppSettings settings, bool isCrypt, bool isModDns) =>
        !isCrypt && !isModDns
        && settings.EffectiveDnsMode == DnsMode.Split
        && !string.IsNullOrWhiteSpace(settings.DirectDnsServer)
        && !string.IsNullOrWhiteSpace(settings.TunnelDnsServer);

    internal static string FormatChooseStatus(AppSettings settings, string name, bool isCrypt, bool isModDns)
    {
        if (IsSplitOverridingBoth(settings, isCrypt, isModDns))
        {
            return $"Базовый резолвер каталога обновлён: {name}. В «Раздельном» режиме сейчас явно заданы оба DNS («Прямой» и «Туннельный») — чтобы применить {name}, выберите «из каталога» в нужном списке выше.";
        }

        return $"DNS движка: {name}. Применится при следующем запуске движков.";
    }

    /// <summary>
    /// Проверяет введённый резолвер обзором и, если он ответил, записывает.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Меряется до записи, а не после: резолвер, не ответивший ничем, в списке
    /// выглядел бы исправным, пока его не выберут и туннель не встанет.
    /// Ответил хоть чем-то — пишется, с тем, что показал замер.
    /// </para>
    /// <para>
    /// Подменяющий по UDP не отвергается: подмену делает оператор по дороге,
    /// а не сам резолвер, и по DoH он может отвечать честно. Но сказано
    /// об этом прямо.
    /// </para>
    /// </remarks>
    private async void OnAddOwn(object sender, RoutedEventArgs e)
    {
        var (provider, problem) = CustomDns.Build(
            OwnName.Text, OwnAddress.Text, OwnDoh.Text, dohPath: null, OwnSecondary.Text,
            intermediary: OwnIntermediary.IsChecked == true);

        OwnStatus.Visibility = Visibility.Visible;

        if (provider is null)
        {
            OwnStatus.Text = problem;
            return;
        }

        var token = LifeToken();
        OwnAddButton.IsEnabled = false;
        OwnStatus.Text = $"Проверяю {provider.Name}: UDP{(provider.TlsName is null ? string.Empty : ", DoT и DoH")}…";

        try
        {
            var row = (await DnsSurvey.SurveyAllAsync([provider], cancellationToken: token)).Single();

            if (token.IsCancellationRequested || !IsLoaded)
                return;

            bool doh = row.DohMs is not null;
            bool udp = row.UdpMs is not null;

            if (!doh && !udp && row.DotMs is null)
            {
                OwnStatus.Text = $"{provider.Name} не ответил ничем: UDP — {Why(row.UdpFailure)}"
                    + (provider.TlsName is null ? string.Empty : $", DoH — {Why(row.DohFailure)}")
                    + ". Не добавлен.";
                return;
            }

            CustomDns.Save(provider);
            ResolverVerdicts.Remember([row], DateTime.Now);

            var parts = new List<string>();

            if (udp)
                parts.Add($"UDP {row.UdpMs:0} мс");

            if (provider.TlsName is not null)
                parts.Add(doh ? $"DoH {row.DohMs:0} мс" : $"DoH не ответил ({Why(row.DohFailure)})");

            var verdict = provider.TlsName is null
                ? "Для туннеля не годится — нет DoH; в обзоре будет."
                : doh
                    ? provider.Intermediary
                        ? "Добавлен в список посредников («Маршруты» → «Пин посредника»); общий DNS не менялся."
                        : "Можно выбрать строкой в списке выше."
                    : provider.Intermediary
                        ? "В список попал, но DoH не ответил — «Пин посредника» через него не заработает, пока DoH молчит."
                        : "В список попал, но DoH не ответил — туннель через него не заработает, пока DoH молчит.";

            if (row.Spoofed > 0)
                verdict += $" По UDP ответы подменены ({row.Spoofed}/{row.SpoofChecked}) — это оператор по дороге; пользуйтесь DoH.";

            OwnStatus.Text = $"Добавлен {provider.Name}: {string.Join(", ", parts)}. {verdict}";

            OwnName.Clear();
            OwnAddress.Clear();
            OwnSecondary.Clear();
            OwnDoh.Clear();
            OwnIntermediary.IsChecked = false;

            Reload();
        }
        catch (OperationCanceledException)
        {
            // Ушли со вкладки — тихо прекращаем проверку.
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                OwnStatus.Text = "Проверка не удалась: " + ex.GetBaseException().Message;
        }
        finally
        {
            if (IsLoaded)
                OwnAddButton.IsEnabled = true;
        }
    }

    private static string Why(string failure) => failure.Length > 0 ? failure : "нет ответа";

    private void OnRemoveOwn(object sender, RoutedEventArgs e)
    {
        // Кнопка внутри строки-кнопки: без этого нажатие дошло бы до строки
        // и выбрало бы убираемый резолвер апстримом.
        e.Handled = true;

        if (sender is not Button { Tag: string udp, DataContext: ResolverRow row } || udp.Length == 0)
            return;

        try
        {
            CustomDns.Remove(udp);

            // Выбранный туннелю — остаётся в настройках адресом без имени,
            // и DoH к нему не поднимется. Сказать, а не молчать.
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            bool wasSpare = string.Equals(settings.SpareDnsServer, row.Address, StringComparison.Ordinal);

            if (wasSpare)
                (settings with { SpareDnsServer = null }).Save(AppSettings.DefaultPath);

            Reload(clearStatus: false);

            Status.Text = row.Chosen || settings.DnsServer == row.Address
                ? $"Убран {row.Name}. Он был выбран туннелю — выберите другой, иначе DoH не поднимется."
                : wasSpare
                    ? $"Убран {row.Name}. Он был выбран запасным — запасной возвращён на авто."
                    : $"Убран {row.Name}.";
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось убрать: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Включает и выключает автовыбор; включённый сразу запускает обзор.
    /// </summary>
    private void OnAutoDns(object sender, RoutedEventArgs e)
    {
        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            // При DNS роутера выключатель показан выключенным, хотя автовыбор
            // мог сохраниться включённым: щелчок по нему — «включить», а не
            // переворот сохранённого.
            var next = settings with { DnsAuto = settings.UseRouterDns || !settings.DnsAuto, UseRouterDns = false };

            // Автовыбор меряет только DoH — шифрованный режим и DNS мода он снимает.
            if (next.DnsAuto)
                next = next with { DnsCrypt = null, ModDns = null };

            next.Save(AppSettings.DefaultPath);
            ShowChosen(next);
            ShowSurveyWhen();

            if (next.AdapterDns == AdapterDnsMode.Resolver && (settings.UseRouterDns || settings.DnsCryptActive is not null || settings.ModDnsActive is not null))
                _ = ApplyAdapterDnsAsync(next);

            if (next.DnsAuto)
            {
                Status.Text = "Автовыбор включён — замеряю резолверы…";
                OnSurvey(sender, e);
            }
            else
            {
                Status.Text = "Автовыбор выключен: остаётся " + ChosenName.Text + ".";
            }
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// После обзора, при включённом автовыборе, ставит быстрейший резолвер.
    /// </summary>
    /// <remarks>
    /// Решает библиотека (<see cref="DnsSurvey.Fastest"/>): окно только
    /// записывает выбор и отмечает строку. Тот же — не выбор: без смены
    /// не зовём и перезапуск.
    /// </remarks>
    /// <summary>Применяет автовыбор к настройкам, если он включён; возвращает обновлённые настройки при смене.</summary>
    private static bool TryApplyAutoPickSettings(
        IReadOnlyList<DnsSurveyRow> all,
        out AppSettings? changed,
        out DnsProvider? best,
        out string? message)
    {
        changed = null;
        best = null;
        message = null;

        var settings = TryLoadSettings();
        if (settings is null)
            return false;

        if (!settings.DnsAuto || settings.UseRouterDns || settings.DnsCryptActive is not null || settings.ModDnsActive is not null)
            return false;

        if (DnsSurvey.Fastest(all) is not { TlsAddress: { } address } fastest)
        {
            message = "Автовыбор: ни один резолвер для туннеля не ответил по DoH — выбор не менялся.";
            return false;
        }

        best = fastest;

        if (string.Equals(ActiveSimpleResolverAddress(settings), address, StringComparison.OrdinalIgnoreCase))
        {
            message = $"Автовыбор: быстрейший и так стоит — {fastest.Name}.";
            return false;
        }

        var sameAsSpare = settings.SpareDnsServer is not null
            && DnsProviderAddresses.Matches(fastest, settings.SpareDnsServer);
        var next = ApplyCatalogResolverChoice(settings, address, sameAsSpare) with { DnsAuto = true };
        try
        {
            next.Save(AppSettings.DefaultPath);
        }
        catch (Exception ex)
        {
            message = "Автовыбор: не удалось записать выбор — " + ex.GetBaseException().Message;
            return false;
        }

        changed = next;
        message = $"Автовыбор: {fastest.Name} · {address}. Применится при следующем запуске движков.";
        return true;
    }

    private static void TryApplyAutoPickSettings(IReadOnlyList<DnsSurveyRow> all, out AppSettings? changed, out DnsProvider? best) =>
        TryApplyAutoPickSettings(all, out changed, out best, out _);

    private void PickFastest(IReadOnlyList<DnsSurveyRow> all, IReadOnlyList<ResolverRow> choices)
    {
        bool switched = TryApplyAutoPickSettings(all, out var next, out var best, out var message);

        if (message is not null)
            Status.Text = message;

        if (!switched || next is null || best?.TlsAddress is not { } address)
            return;

        foreach (var row in choices)
            row.Chosen = row.Address == address;

        ShowChosen(next);
        this.Offer($"Резолвер сменён на {best.Name}");

        if (next.AdapterDns == AdapterDnsMode.Resolver)
            _ = ApplyAdapterDnsAsync(next);
    }

    /// <summary>
    /// Идёт заполнение списка, а не выбор человека.
    /// </summary>
    /// <remarks>
    /// Список пишет выбор привязкой и поднимает событие при каждом показе
    /// вкладки. Без этой заслонки заход на вкладку записывал бы настройку
    /// обратно и звал уведомление о перезапуске — на ровном месте.
    /// </remarks>
    private bool _filling;

    private void OnDnsModeTileClick(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized || _filling
            || sender is not RadioButton { Tag: string tag }
            || !Enum.TryParse<DnsMode>(tag, out var mode))
        {
            return;
        }

        try
        {
            var settings = AppSettings.Load(AppSettings.DefaultPath);
            if (settings.UseRouterDns)
                return;

            // Выбор того же самого — не выбор.
            if (settings.EffectiveDnsMode == mode && settings.DnsMode == mode)
                return;

            var next = settings.WithDnsMode(mode);

            next.Save(AppSettings.DefaultPath);

            ShowChosen(next);

            Status.Text = (next.NeedsDnsEngine
                ? "Имена будет разрешать движок без выхода, по DoH."
                : mode switch
                {
                    DnsMode.Tunnel => "Все DNS-запросы будут идти внутри VPN-туннеля.",
                    DnsMode.Direct => "Все DNS-запросы будут идти напрямую по DoH.",
                    _ => "Раздельный DNS (Split-DNS): прямые домены — напрямую, проксируемые — через туннель.",
                }) + " Применится при следующем запуске движков.";

            this.Offer($"DNS: {DnsModes.Word(mode)}");
        }
        catch (Exception ex)
        {
            Status.Text = "Не удалось записать выбор: " + ex.GetBaseException().Message;
        }
    }

    /// <summary>
    /// Обзор резолверов отдельным окном (<see cref="DnsSurveyWindow"/>).
    /// </summary>
    private void OnSurvey(object sender, RoutedEventArgs e) => OpenSurveyWindow(startNow: true);

    private void OnShowSurveyTable(object sender, RoutedEventArgs e) => OpenSurveyWindow(startNow: false);

    private void OpenSurveyWindow(bool startNow)
    {
        _ = DnsSurveyWindow.Open(
            Window.GetWindow(this),
            _last?.Rows,
            _last?.Status,
            _last?.At,
            startNow,
            beforeStart: AttachSurveyWindow);

        ShowSurveyWhen();
    }

    private void AttachSurveyWindow(DnsSurveyWindow? window)
    {
        if (ReferenceEquals(_surveyWindow, window))
            return;

        DetachSurveyWindow();
        _surveyWindow = window;

        if (window is null)
            return;

        window.Started += OnSurveyStarted;
        window.RowMeasured += OnSurveyRowMeasured;
        window.CryptMeasured += OnSurveyCryptMeasured;
        window.Finished += OnSurveyFinished;
        window.Failed += OnSurveyFailed;
        window.ResolverChosen += OnSurveyResolverChosen;
        window.Closed += OnSurveyWindowClosed;
    }

    private void DetachSurveyWindow()
    {
        if (_surveyWindow is not { } window)
            return;

        window.Started -= OnSurveyStarted;
        window.RowMeasured -= OnSurveyRowMeasured;
        window.CryptMeasured -= OnSurveyCryptMeasured;
        window.Finished -= OnSurveyFinished;
        window.Failed -= OnSurveyFailed;
        window.ResolverChosen -= OnSurveyResolverChosen;
        window.Closed -= OnSurveyWindowClosed;
        _surveyWindow = null;
    }

    private void OnSurveyResolverChosen(DnsProvider provider)
    {
        if (!IsLoaded || string.IsNullOrWhiteSpace(provider.TlsAddress))
            return;

        ChooseResolver(provider.TlsAddress);
    }

    private void OnSurveyWindowClosed(object? sender, EventArgs e)
    {
        DetachSurveyWindow();

        if (IsLoaded)
            ShowSurveyWhen();
    }

    private void OnSurveyStarted()
    {
        if (!IsLoaded)
            return;

        SurveyButton.IsEnabled = false;
        SurveyTableButton.Visibility = Visibility.Visible;
        SaySurvey(string.Empty);
        SurveyWhen.Text = "Проверяю… Подробности в окне обзора.";
        SurveyBest.Text = string.Empty;

        foreach (var choice in _rows)
        {
            if (choice.Address.StartsWith(ModDnsTag, StringComparison.Ordinal))
                continue;

            choice.Latency = "…";
            choice.Key = "Faint";
        }
    }

    private void OnSurveyRowMeasured(DnsSurveyRow row)
    {
        if (!IsLoaded)
            return;

        var choices = _rows;
        Fill(choices, row);

        var choice = choices.FirstOrDefault(r => r.Address == ResolverVerdicts.Key(row.Provider))
            ?? choices.FirstOrDefault(r => !r.Address.StartsWith(CryptTag, StringComparison.Ordinal)
                && !r.Address.StartsWith(ModDnsTag, StringComparison.Ordinal)
                && string.Equals(r.Name, row.Provider.Name, StringComparison.Ordinal));

        if (choice is not null)
            ShowVerdict(choice, ResolverVerdicts.Judge(row, DateTime.Now));
    }

    private void OnSurveyCryptMeasured(DnsCryptLatency result)
    {
        if (IsLoaded)
            FillCrypt(_rows, result);
    }

    private void OnSurveyFinished(DnsSurveyFinished result)
    {
        if (!IsLoaded)
            return;

        if (!result.Cancelled)
            PickFastest(result.Rows, _rows);

        ShowLast(updateStatus: false);
        SaySurvey(string.Empty);

        if (result.Verdicts is not null)
            ShowVerdicts(result.Verdicts);

        if (TryLoadSettings() is { } saved)
            ShowSpareDns(saved);
        ShowSurveyWhen();
    }

    private void OnSurveyFailed(string message)
    {
        if (!IsLoaded)
            return;

        SaySurvey("Обзор не удался: " + message);
        ShowSurveyWhen();
    }

    /// <summary>
    /// Проверяет адреса пинов и меняет умершие на те, что посредники отдают сейчас.
    /// </summary>
    /// <remarks>
    /// Не прерывается уходом с вкладки: посреди неё может идти запись hosts,
    /// а итог всё равно ляжет в журнал. Токен поэтому не раздела, а пустой.
    /// </remarks>
    private async void OnPins(object sender, RoutedEventArgs e)
    {
        PinsButton.IsEnabled = false;
        SayPins("Проверяю: по одному соединению на первый адрес каждого имени и вопрос посредникам…");

        try
        {
            // Кнопка — тоже проверка: плановая после неё начнёт отсчёт заново
            // (отметку ставит сама проверка, под своим замком).
            var (engines, result) = await Task.Run(async () =>
            {
                var state = SupervisorState.Load(SupervisorState.DefaultPath);
                bool alive = state is not null && state.IsSupervisorAlive();
                var refresh = await PinRefresh.RunAsync(CancellationToken.None, byHand: true).ConfigureAwait(false);
                return (alive, refresh);
            });

            PinRefreshWatch.Write("кнопкой", result);

            if (IsLoaded)
            {
                SayPins(Describe(result)
                    + (engines ? string.Empty : " Движки не подняты — часть посредников без десинка не отвечает, и мёртвыми могли показаться живые."));
            }
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                SayPins("Проверка не удалась: " + ex.GetBaseException().Message);
            Journal.Write("пин", "проверка адресов не удалась: " + ex.GetBaseException().Message);
        }
        finally
        {
            if (IsLoaded)
            {
                PinsButton.IsEnabled = true;
                try
                {
                    var (autoRepin, watch) = await Task.Run(() =>
                        (AppSettings.Load(AppSettings.DefaultPath).AutoRepin, PinRefresh.Watch()));

                    if (IsLoaded)
                        ShowPinWatch(autoRepin, watch);
                }
                catch (Exception)
                {
                }
            }
        }
    }

    /// <summary>
    /// Итог в поле постоянной высоты: не влезший в три строки виден подсказкой целиком
    /// (и лежит в журнале — <see cref="PinRefreshWatch.Write"/>).
    /// </summary>
    private void SayPins(string text)
    {
        PinsStatus.Text = text;
        PinsStatus.ToolTip = text;
        PinsStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Итог обзора — в поле постоянной высоты, целиком — подсказкой.
    /// </summary>
    /// <remarks>
    /// Поле прежде росло от строки «Проверяю…» до трёх строк итога, и карточку не
    /// раздвигало лишь потому, что соседняя в том же ряду выше, — защита держалась
    /// на чужой высоте.
    /// </remarks>
    private void SaySurvey(string text)
    {
        SurveyStatus.Text = text;
        SurveyStatus.ToolTip = text;
        SurveyStatus.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Строки состояния автозамены: когда проверялось, кто под подозрением и под присмотром.</summary>
    private void ShowPinWatch(bool auto, PinWatch watch)
    {
        PinsWhen.Text = WhenLine(watch, auto, DateTimeOffset.Now);
        // Строка режется многоточием на узком окне — подсказка несёт её целиком.
        PinsWhen.ToolTip = PinsWhen.Text + (watch.Suspects.Count > 0
            ? "\n\nНе ответили в прошлой проверке: " + string.Join(", ", watch.Suspects)
              + ". Промолчат и в следующей — пин заменится живым адресом."
            : string.Empty);

        PinsWatched.Text = WatchedLine(watch);
        PinsWatched.ToolTip = PinsWatched.Text;
    }

    /// <summary>«Проверено в 14:05, следующая около 20:05 · под подозрением: 2 (…)».</summary>
    internal static string WhenLine(PinWatch watch, bool auto, DateTimeOffset now)
    {
        string text;

        if (watch.Last is not { } last)
        {
            text = auto
                ? "Ещё не проверялось — первая проверка, когда движки проработают 10 минут"
                : "Ещё не проверялось, автозамена выключена";
        }
        else
        {
            var local = last.ToLocalTime();
            var today = now.ToLocalTime().Date;
            string when = local.Date == today ? $"в {local:HH:mm}" : $"{local:dd.MM} в {local:HH:mm}";

            if (!auto)
            {
                text = $"Проверено {when}, автозамена выключена";
            }
            else
            {
                // Сторож проверяет только при поднятых движках и раз в 5 минут: «около»,
                // а просроченная ждёт движков, а не названного часа.
                var next = (last + PinRefresh.Every).ToLocalTime();
                text = next <= now
                    ? $"Проверено {when}, следующая — как только движки поработают 10 минут"
                    : $"Проверено {when}, следующая около {(next.Date == today ? string.Empty : $"{next:dd.MM} ")}{next:HH:mm}";
            }
        }

        if (watch.Suspects.Count > 0)
        {
            text += $" · под подозрением: {watch.Suspects.Count} ({string.Join(", ", watch.Suspects.Take(3))}"
                + (watch.Suspects.Count > 3 ? $" и ещё {watch.Suspects.Count - 3})" : ")");
        }

        return text;
    }

    /// <summary>«Под присмотром: Comss DNS 30, Zapret DNS 21, без посредника 1».</summary>
    internal static string WatchedLine(PinWatch watch) =>
        watch.Groups.Count == 0
            ? "Пинов к посредникам в hosts нет — присматривать не за чем"
            : "Под присмотром: " + string.Join(", ", watch.Groups.Select(g => $"{g.Intermediary ?? "без посредника"} {g.Count}"));

    private void ShowAutoRepin(AppSettings settings)
    {
        AutoRepinSwitch.IsChecked = settings.AutoRepin;
        AutoRepinWord.Text = settings.AutoRepin ? "вкл." : "выкл.";
    }

    private int _autoRepinGen;

    /// <summary>Выключатель автозамены раз в 6 часов; сторож читает его на каждом круге.</summary>
    private async void OnAutoRepin(object sender, RoutedEventArgs e)
    {
        bool on = AutoRepinSwitch.IsChecked == true;
        int gen = ++_autoRepinGen;
        var token = LifeToken();

        try
        {
            var (settings, watch) = await Task.Run(() =>
            {
                var updated = AppSettings.Load(AppSettings.DefaultPath) with { AutoRepin = on };
                updated.Save(AppSettings.DefaultPath);
                return (updated, PinRefresh.Watch());
            }, token);

            if (!IsLoaded || gen != _autoRepinGen)
                return;

            ShowAutoRepin(settings);
            ShowPinWatch(on, watch);

            SayPins(on
                ? "Мёртвые пины будут меняться сами раз в 6 часов, пока движки работают."
                : "Сама программа пины больше не меняет — только кнопкой «Проверить».");
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (!IsLoaded || gen != _autoRepinGen)
                return;

            try { ShowAutoRepin(AppSettings.Load(AppSettings.DefaultPath)); }
            catch (Exception) { }
            SayPins("Настройка не сохранилась: " + ex.GetBaseException().Message);
        }
    }

    /// <summary>Итог проверки словами — что сделано и чего не сделано.</summary>
    internal static string Describe(PinRefreshResult result)
    {
        if (result.Checked == 0 && result.Error is null)
            return "В hosts нет пинов к адресам посредников — проверять нечего.";

        var parts = new List<string>();

        if (result.Error is { } error)
            parts.Add($"Ничего не заменено: {error}.");

        if (result.Changes.Count > 0)
            parts.Add($"Заменено: {string.Join("; ", result.Changes)}.");

        if (result.Moved.Count > 0)
            parts.Add($"Посредник переехал: {string.Join("; ", result.Moved)}.");

        if (result.Reordered.Count > 0)
            parts.Add($"Живой адрес поставлен первым: {string.Join("; ", result.Reordered)}.");

        if (result.Dead.Count > 0)
            parts.Add($"Живой замены не нашлось: {string.Join(", ", result.Dead.Take(6))}"
                + (result.Dead.Count > 6 ? $" и ещё {result.Dead.Count - 6}." : "."));

        if (result.Silent.Count > 0)
            parts.Add($"Не ответили: {string.Join(", ", result.Silent)}.");

        if (result.Changes.Count == 0 && result.Moved.Count == 0 && result.Reordered.Count == 0
            && result.Dead.Count == 0 && result.Error is null)
        {
            parts.Add($"Проверено адресов: {result.Checked}, все отвечают — менять нечего.");
        }

        return string.Join(" ", parts);
    }

    private bool? _narrowLayout;
    private bool? _narrowTopCards;

    /// <summary>
    /// Адаптивная перестройка на узком окне: верхние карточки («Обзор резолверов» +
    /// «Адреса в hosts») складываются ниже 900 пкс, чтобы кнопки «Таблица» и «Проверить»
    /// не теснили заголовок на окне 1080×720; остальной макет перестраивается ниже 780 пкс.
    /// </summary>
    private void OnPageSize(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width <= 0)
            return;

        bool narrowTop = e.NewSize.Width < 900;
        if (_narrowTopCards != narrowTop)
        {
            _narrowTopCards = narrowTop;
            TopGapCol.Width = narrowTop ? new GridLength(0) : new GridLength(14);
            TopRightCol.Width = narrowTop ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            TopGapRow.Height = narrowTop ? new GridLength(12) : new GridLength(0);
            Grid.SetRow(PinsCard, narrowTop ? 2 : 0);
            Grid.SetColumn(PinsCard, narrowTop ? 0 : 2);
            Grid.SetColumnSpan(PinsCard, narrowTop ? 3 : 1);
        }

        bool narrow = e.NewSize.Width < 780;
        if (_narrowLayout == narrow)
            return;

        _narrowLayout = narrow;

        // Шапка DNS движка: переносим тумблеры под заголовок.
        EngineTogglesCol.Width = narrow ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(DnsEngineToggles, narrow ? 1 : 0);
        Grid.SetColumn(DnsEngineToggles, narrow ? 0 : 2);
        Grid.SetColumnSpan(DnsEngineToggles, narrow ? 3 : 1);
        DnsEngineToggles.Margin = narrow ? new Thickness(0, 12, 0, 0) : new Thickness(0);

        // Три плитки режимов DNS.
        ModeGapCol1.Width = narrow ? new GridLength(0) : new GridLength(10);
        ModeCol2.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ModeGapCol2.Width = narrow ? new GridLength(0) : new GridLength(10);
        ModeCol3.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        ModeGapRow1.Height = narrow ? new GridLength(8) : new GridLength(0);
        ModeGapRow2.Height = narrow ? new GridLength(8) : new GridLength(0);
        Grid.SetRow(DnsModeTunnelTile, narrow ? 2 : 0);
        Grid.SetColumn(DnsModeTunnelTile, narrow ? 0 : 2);
        Grid.SetRow(DnsModeSplitTile, narrow ? 4 : 0);
        Grid.SetColumn(DnsModeSplitTile, narrow ? 0 : 4);

        // Три выбора раздельных апстримов.
        SplitGapCol1.Width = narrow ? new GridLength(0) : new GridLength(12);
        SplitCol2.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        SplitGapCol2.Width = narrow ? new GridLength(0) : new GridLength(12);
        SplitCol3.Width = narrow ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
        SplitGapRow1.Height = narrow ? new GridLength(10) : new GridLength(0);
        SplitGapRow2.Height = narrow ? new GridLength(10) : new GridLength(0);
        Grid.SetRow(SplitTunnelBox, narrow ? 2 : 0);
        Grid.SetColumn(SplitTunnelBox, narrow ? 0 : 2);
        Grid.SetRow(SplitDesyncBox, narrow ? 4 : 0);
        Grid.SetColumn(SplitDesyncBox, narrow ? 0 : 4);

        // Запасной DNS и адаптеры Windows в «Дополнительно».
        AdvGapCol.Width = narrow ? new GridLength(0) : new GridLength(16);
        AdvRightCol.Width = narrow ? new GridLength(0) : new GridLength(1.2, GridUnitType.Star);
        AdvGapRow.Height = narrow ? new GridLength(12) : new GridLength(0);
        Grid.SetRow(AdapterDnsBox, narrow ? 2 : 0);
        Grid.SetColumn(AdapterDnsBox, narrow ? 0 : 2);
        Grid.SetColumnSpan(AdapterDnsBox, narrow ? 3 : 1);

        // Форма «Свой резолвер»: убираем кнопку на вторую строку, чтобы поля не схлопывались.
        OwnBtnCol.Width = narrow ? new GridLength(0) : GridLength.Auto;
        Grid.SetRow(OwnAddButton, narrow ? 1 : 0);
        Grid.SetColumn(OwnAddButton, narrow ? 0 : 2);
        Grid.SetColumnSpan(OwnAddButton, narrow ? 2 : 1);
        OwnAddButton.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        OwnAddButton.Margin = narrow ? new Thickness(0, 8, 0, 0) : new Thickness(0);
        OwnDoh.Margin = narrow ? new Thickness(0) : new Thickness(0, 0, 8, 0);
    }
}
