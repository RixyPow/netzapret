using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using NetZapret.Zapret;

namespace NetZapret.Gui.Views;

/// <summary>Что выбрано в окне пути.</summary>
public enum PathPick
{
    /// <summary>Снять своё правило — как задано заводскими.</summary>
    Default,

    Direct,

    Desync,

    Proxy,

    /// <summary>Выключить часть целиком (<see cref="NetZapret.Core.Rules.RoutingRule.Off"/>).</summary>
    Off,

    /// <summary>Пин на адреса самого сервиса с десинком (<see cref="RouteSpecial.ServicePin"/>).</summary>
    ServicePin,

    /// <summary>Пин на посредника, напрямую (<see cref="RouteSpecial.RelayPin"/>).</summary>
    RelayPin,

    /// <summary>Приложение Telegram через свой прокси (<see cref="RouteSpecial.TgProxy"/>).</summary>
    TgProxy,
}

/// <summary>Какие особые пути есть у маршрута и что стоит сейчас.</summary>
/// <remarks>
/// Владелец 12.11: пины сервиса, пины посредников и прокси Telegram — особыми
/// режимами окна пути, а не разделом настроек, булавкой и вкладкой.
/// </remarks>
public sealed record PathSpecials
{
    /// <summary>Пин сервиса этой части (раздел «Напрямую» каталога Zapret GUI); <c>null</c> — нет.</summary>
    public PinSolution? Solution { get; init; }

    /// <summary>Почему пин сервиса нельзя поставить в этой сети; <c>null</c> — можно.</summary>
    public string? SolutionBlocked { get; init; }

    /// <summary>Окно подбора адреса посредника; <c>null</c> — части прибивать нечего (подсети).</summary>
    public Func<PinWindow>? RelayPicker { get; init; }

    /// <summary>Часть — приложение Telegram, и прокси есть в поставке.</summary>
    public bool TgProxy { get; init; }

    /// <summary>Особый путь, записанный сейчас.</summary>
    public RouteSpecial Current { get; init; }

    /// <summary>Чей пин записан сейчас.</summary>
    public string? CurrentPin { get; init; }

    /// <summary>Сколько имён записано у нынешнего пина посредника.</summary>
    public int CurrentNames { get; init; }

    /// <summary>Список маршрута — автоподбору: пин сервиса части и имена для пина посредника.</summary>
    public string? List { get; init; }
}

/// <summary>
/// Дополнительные сведения для окна пути единого правила программы (<see cref="MatchKind.Process"/>).
/// </summary>
public sealed record PathProgramOptions
{
    public required string Program { get; init; }

    /// <summary>Текущий режим — «Гибрид» (выборочный TUN без полного перехвата).</summary>
    public bool HybridMode { get; init; }

    /// <summary>Включён ли узкий перехват «Только сайты» (80/443) на вкладке «Десинк».</summary>
    public bool CaptureSitesOnly { get; init; }

    /// <summary>Включено ли автопополнение списков ETW при запуске программы.</summary>
    public bool AutoFill { get; init; }

    /// <summary>Сколько доменов сейчас в списке захвата программы.</summary>
    public int DomainCount { get; init; }

    /// <summary>Сколько адресов/подсетей сейчас в списке захвата программы.</summary>
    public int AddressCount { get; init; }

    /// <summary>Выбранный UDP- или игровой рецепт программы (<see cref="UdpRecipeCatalog"/>); <c>null</c> — по пресету.</summary>
    public string? UdpRecipe { get; init; }

    /// <summary>Переключение автопополнения ETW.</summary>
    public Action<bool>? OnAutoFillChanged { get; init; }

    /// <summary>Открыть файл доменов программы.</summary>
    public Action? OnOpenDomains { get; init; }

    /// <summary>Открыть файл адресов программы.</summary>
    public Action? OnOpenAddresses { get; init; }
}

/// <summary>
/// Дополнительные сведения для окна пути списка адресов (<see cref="MatchKind.IpSet"/>).
/// </summary>
public sealed record PathIpSetOptions
{
    /// <summary>Включён ли узкий перехват «Только сайты» (80/443) на вкладке «Десинк».</summary>
    public bool CaptureSitesOnly { get; init; }

    /// <summary>Выбранный UDP- или игровой рецепт списка адресов (<see cref="UdpRecipeCatalog"/>); <c>null</c> — по пресету.</summary>
    public string? UdpRecipe { get; init; }

    /// <summary>Предупреждение для особых списков адресов (например, широкий <c>ipset-discord.txt</c> или <c>discord-voice-net.txt</c>).</summary>
    public string? DesyncWarning { get; init; }
}

/// <summary>
/// Путь маршрута отдельным окном: выключено, напрямую, десинк с рецептом,
/// через VPN с пулом серверов.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 19.10 (идеи №6): «выбор пути — отдельным окном; десинк раскрывает
/// рецепты, через VPN — пулы». Пулов в меню пути было не вместить: их у
/// человека сколько угодно, и у каждого своё — сколько серверов, кто закреплён.
/// </para>
/// <para>
/// Рецепт выбирается прежним окном рецептов (<see cref="RecipeWindow"/>):
/// оно проверяет рецепты на живом имени, и переносить эту проверку сюда
/// значило бы держать её в двух местах. Отсюда оно открывается кнопкой
/// «Рецепт…» у десинка.
/// </para>
/// <para>
/// С 27.10 — «Автоподбор» (владелец: «я вижу это как кнопку автоподбор в выборе
/// маршрута»): подбор «Сайт не открывается?» на примере маршрута, без записи
/// (<see cref="SiteFixer.PickAsync"/>). Открывший путь отмечается здесь же,
/// пишет его «Готово» — в правило самого маршрута, а не новым правилом на имя.
/// «По умолчанию» — кнопкой между «Отмена» и «Готово» (владелец, тогда же):
/// это не путь, а снятие своего правила.
/// </para>
/// </remarks>
public partial class PathWindow : Window
{
    protected override AutomationPeer OnCreateAutomationPeer() => WindowAutomation.PeerFor(this);

    public PathPick Picked { get; private set; }

    /// <summary>Пул при «через VPN»; <c>null</c> — пул по умолчанию.</summary>
    public string? Pool { get; private set; }

    /// <summary>Выбранный DNS для этого маршрута (<c>direct</c>, <c>tunnel</c>, <c>router</c>, <c>direct:&lt;ip&gt;</c> или <c>tunnel:&lt;ip&gt;</c>); <c>null</c> — по режиму.</summary>
    public string? SelectedDns { get; private set; }

    /// <summary>Нажато «Рецепт…» — выбрать рецепт десинка следом.</summary>
    public bool RecipeWanted { get; private set; }

    /// <summary>Выбранный UDP- или игровой рецепт для программы (<see cref="UdpRecipeCatalog"/>); <c>null</c> — по пресету.</summary>
    public string? UdpRecipe { get; private set; }

    /// <summary>Рецепт, найденный автоподбором (идентификатор каталога); пишется при «десинке».</summary>
    public string? FoundRecipe { get; private set; }

    /// <summary>Автоподбор явно подобрал десинк (с рецептом или десинком пресета при <see cref="FoundRecipe"/> == <c>null</c>).</summary>
    public bool HasFoundRecipe { get; private set; }

    /// <summary>Адрес посредника, подобранный в этом окне; <c>null</c> — не подбирали (остаётся прежний пин).</summary>
    public PinPick? RelayChosen { get; private set; }

    /// <summary>Через «Проверить ресурсы страницы» записан новый маршрут или пин стороннего домена.</summary>
    public bool ResourcesChanged { get; private set; }

    /// <summary>Один из маршрутов сторонних доменов требует перезапуска движков.</summary>
    public bool ResourcesNeedRestart { get; private set; }

    private readonly PathSpecials _specials;
    private readonly PathProgramOptions? _program;
    private readonly PathIpSetOptions? _ipSet;
    private bool _programAutoFill;

    private readonly bool _canRecipe;
    private string _desyncNote;
    private readonly IReadOnlyList<ServerPool> _pools;

    /// <summary>«Selective Routing» включён — под «через VPN» выбирается пул.</summary>
    private readonly bool _poolsOn;

    /// <summary>Имя-пример маршрута, на котором идёт автоподбор.</summary>
    private readonly string? _probe;

    private readonly string _title;

    /// <summary>Идущий автоподбор — гасится закрытием окна.</summary>
    private CancellationTokenSource? _picking;

    /// <param name="title">Имя маршрута.</param>
    /// <param name="current">Что стоит сейчас.</param>
    /// <param name="pool">Пул маршрута «через VPN»; <c>null</c> — пул по умолчанию.</param>
    /// <param name="defaultLabel">
    /// Куда маршрут шёл бы без своего правила; <c>null</c> — умолчания у него нет (свой маршрут).
    /// </param>
    /// <param name="canRecipe">Есть ли маршруту рецепт: у списков адресов его нет (владелец 19.10).</param>
    /// <param name="desyncNote">Подпись десинка: каким рецептом он идёт сейчас.</param>
    /// <param name="pools">
    /// Пулы серверов с вкладки VPN; <c>null</c> — «Selective Routing» выключен, и пул не выбирается.
    /// </param>
    /// <param name="probe">Имя-пример маршрута для автоподбора; <c>null</c> — подбирать не на чем.</param>
    /// <param name="specials">Особые пути маршрута; <c>null</c> — их нет.</param>
    public PathWindow(
        string title,
        PathPick current,
        string? pool,
        string? defaultLabel,
        bool canRecipe,
        string desyncNote,
        IReadOnlyList<ServerPool>? pools,
        string? probe = null,
        PathSpecials? specials = null,
        PathProgramOptions? program = null,
        string? dns = null,
        AppSettings? dnsSettings = null,
        RoutingMode? defaultRouteMode = null,
        string? routerAddress = null,
        PathIpSetOptions? ipSet = null)
    {
        InitializeComponent();
        TitleBarTheme.Follow(this);

        _specials = specials ?? new PathSpecials();
        _program = program;
        _ipSet = ipSet;
        _programAutoFill = program?.AutoFill ?? true;
        var initialUdp = program?.UdpRecipe ?? ipSet?.UdpRecipe;
        UdpRecipe = string.IsNullOrWhiteSpace(initialUdp) ? null : initialUdp.Trim();
        SelectedDns = program is null && ipSet is null ? DnsProfiles.NormalizeId(dns) : null;
        _dnsSettings = dnsSettings;
        _defaultRouteMode = defaultRouteMode;
        _routerAddress = InitialRouterAddress(dnsSettings, routerAddress);
        _shouldProbeRouter = string.IsNullOrWhiteSpace(routerAddress) && dnsSettings is not null;

        // Окно растёт по содержимому вниз от места, где открылось: ход
        // автоподбора добавляет строки, и 03.11 у владельца (экран 1080
        // при 125 % — 832 точки по высоте) низ окна с «Готово» ушёл за
        // панель задач — 860 по высоте больше экрана. Высота — не больше
        // рабочей области, а выросшее окно поднимается, чтобы низ остался
        // на экране; лишнее прокручивается внутри.
        MaxHeight = Math.Min(MaxHeight, SystemParameters.WorkArea.Height - 40);
        SizeChanged += (_, _) => KeepOnScreen();

        _pools = pools ?? [];
        _poolsOn = pools is not null;

        _title = title;
        Head.Text = $"Путь: {title}";
        Picked = current;
        Pool = ServerPools.Find(_pools, pool)?.Id;
        _canRecipe = canRecipe;
        _desyncNote = desyncNote;
        _probe = probe;

        if (defaultLabel is { } fallback)
        {
            DefaultButton.Visibility = Visibility.Visible;
            DefaultButton.ToolTip = $"Снять своё правило: маршрут пойдёт, как задано заводскими правилами, — {fallback}.";

            // Своего правила и так нет — снимать нечего.
            DefaultButton.IsEnabled = current != PathPick.Default;

            if (current == PathPick.Default)
            {
                DefaultNow.Text = $"Сейчас своего правила нет — по умолчанию: {fallback}.";
                DefaultNow.Visibility = Visibility.Visible;
            }
        }

        if (probe is { Length: > 0 })
        {
            PickRow.Visibility = Visibility.Visible;
            ResourcesButton.Visibility = Visibility.Visible;
            PickButton.ToolTip = $"Проверит {probe} — до минуты; движки должны быть запущены.";
        }
        else if (_specials.TgProxy)
        {
            // У приложения Telegram имени нет — подбор проверяет пути самого прокси.
            PickRow.Visibility = Visibility.Visible;
            PickButton.ToolTip = "Проверит пути прокси Telegram — прямой и через Cloudflare, несколько секунд.";
        }

        ResourcesPanel.Fixed += result =>
        {
            ResourcesChanged = true;
            if (result.NeedsRestart)
                ResourcesNeedRestart = true;
        };

        // В sing-box DNS маршрутизируется по доменам, не по имени процесса (MatchKind.Process)
        // и не по списку IP (MatchKind.IpSet), поэтому блок выбора DNS показывается только для доменов.
        if (canRecipe && _program is null && _ipSet is null)
        {
            InitDnsPicker();
            if (_shouldProbeRouter)
                Loaded += OnLoadedResolveRouter;
        }

        Rebuild();
    }

    private void Rebuild()
    {
        Options.Children.Clear();

        if (_program is not null)
        {
            Options.Children.Add(Card(PathPick.Direct, "Напрямую", null,
                tip: "Мимо VPN и мимо десинка, без списков: программа выводится из туннеля (sing-box) и из перехвата десинка (winws2 --applist, весь TCP и UDP) нативно по имени процесса."));

            var udpInfo = UdpRecipeCatalog.Find(UdpRecipe);
            var progDesyncNote = _desyncNote;

            if (udpInfo is not null)
                progDesyncNote += $"\nUDP и игры: {udpInfo.Title}";

            if (_program.CaptureSitesOnly && udpInfo?.IsGameFilter != true)
            {
                progDesyncNote += "\nПерехват «Только сайты» (80/443) — нестандартные порты TCP в десинк не попадут.";
            }

            Options.Children.Add(Card(PathPick.Desync, "Десинк", progDesyncNote,
                Picked == PathPick.Desync ? ProgramDesyncInside() : null,
                tip: "Выводит программу из VPN.\n\nTCP: без рецепта работают секции пресета; свой рецепт применяется ко всему TCP программы (кроме российских сетей) через --applist.\n\nUDP и игры: точечный Game Filter (Flowseal ALT11, TCP+UDP 1024–65535), игровой UDP-десинк, QUIC/HTTP3 или щит «Не трогать UDP» только для этой программы."));
        }
        else if (_ipSet is not null)
        {
            Options.Children.Add(Card(PathPick.Direct, "Напрямую", null,
                tip: "Мимо VPN и без десинка: адресные секции пресета для этого списка выключаются."));

            var udpInfo = UdpRecipeCatalog.Find(UdpRecipe);
            var ipSetDesyncNote = _desyncNote;

            if (udpInfo is not null)
                ipSetDesyncNote += $"\nUDP и игры: {udpInfo.Title}";

            if (_ipSet.CaptureSitesOnly && udpInfo?.IsGameFilter != true)
            {
                ipSetDesyncNote += "\nПерехват «Только сайты» (80/443) — нестандартные порты TCP в десинк не попадут.";
            }

            Options.Children.Add(Card(PathPick.Desync, "Десинк", ipSetDesyncNote,
                Picked == PathPick.Desync ? ProgramDesyncInside() : null,
                tip: "Применяет выбранный рецепт к подсетям этого списка через --ipset.\n\n"
                    + "TCP и активные UDP-профили стоят ниже доменных секций пресета (не мешают YouTube/Discord) и выше глобального Game Filter; "
                    + "«Не трогать UDP» защищает UDP этих подсетей от пресета и Game Filter.\n\n"
                    + "Для отдельной игры на общем облаке (Cloudflare/OVH/AWS) точечнее правило на программу (*.exe)."));
        }
        else
        {
            Options.Children.Add(Card(PathPick.Direct, "Напрямую", null, tip: "Мимо VPN и без десинка — как без программы."));

            Options.Children.Add(Card(PathPick.Desync, "Десинк", _desyncNote,
                Picked == PathPick.Desync && _canRecipe ? RecipeButton() : null));
        }

        // Особые пути — между десинком и VPN: дешевле туннеля (ни трафика
        // подписки, ни выхода в другой стране), но пишут системный hosts.
        if (_specials.Solution is { } solution)
        {
            var card = Card(PathPick.ServicePin, "Пин сервиса",
                _specials.SolutionBlocked ?? $"{solution.Name} · {Names(solution.Names.Count)}",
                tip: (solution.Note is { } note ? note + " " : string.Empty)
                    + "Имена прибиваются в hosts к адресам самого сервиса (раздел «Напрямую» каталога Zapret GUI), "
                    + "а рецепт десинка чинит их по имени. Строки остаются в hosts и после выхода из программы.");

            card.IsEnabled = _specials.SolutionBlocked is null || Picked == PathPick.ServicePin;
            Options.Children.Add(card);
        }

        if (_specials.RelayPicker is not null)
        {
            Options.Children.Add(Card(PathPick.RelayPin, "Пин посредника", RelayNote(),
                Picked == PathPick.RelayPin ? RelayButton() : null,
                tip: "Имена прибиваются в hosts к прокси посредника по DoH — Zapret DNS, Comss и других: сайт видит "
                    + "чужую страну без VPN. Идёт напрямую, мимо рецептов; адрес раз в 6 часов сверяет автозамена."));
        }

        if (_specials.TgProxy)
        {
            Options.Children.Add(Card(PathPick.TgProxy, "TG Proxy", null,
                tip: "Включает прокси Telegram (tg-ws-proxy) третьим движком на этой машине. Telegram Desktop ходит через него, "
                    + "когда прокси добавлен в нём один раз — ссылкой с вкладки «TG Proxy»."));
        }

        if (_program is not null)
        {
            var proxyTip = _program.HybridMode
                ? "Через серверы подписок (автоподбор или выбранный на вкладке VPN). В «Гибриде» без полного перехвата TUN: домены и адреса программы дописываются при её запуске (ETW), а в VPN уходит только трафик этой программы.\n\nДля полного захвата всех соединений без списков переключите режим на «Туннель» или используйте локальный прокси."
                : "Через серверы подписок (автоподбор или выбранный на вкладке VPN). В режиме «Туннель» работает нативно по процессу в sing-box (весь трафик программы поверх *.ru, без списков).";

            Options.Children.Add(Card(PathPick.Proxy, "Через VPN", ProxyNote(),
                Picked == PathPick.Proxy ? ProgramProxyInside() : null,
                tip: proxyTip));

            Options.Children.Add(Card(PathPick.Off, "Выключено", null,
                tip: "Правило программы сохранено, но не действует — её трафик идёт по общим правилам и пресету."));
        }
        else
        {
            Options.Children.Add(Card(PathPick.Proxy, "Через VPN", ProxyNote(),
                Picked == PathPick.Proxy && _poolsOn ? PoolList() : null,
                tip: "Через серверы подписок: автоподбор или выбранный на вкладке VPN. При включённом Selective Routing можно выбрать отдельный пул серверов."));

            Options.Children.Add(Card(PathPick.Off, "Выключено", null,
                tip: "Не действует ни этот маршрут, ни заводское правило на тот же список — имена решают другие правила."));
        }

        if (_dnsSupported)
        {
            bool dnsApplies = Picked is not (PathPick.ServicePin or PathPick.RelayPin or PathPick.TgProxy or PathPick.Off);
            DnsRuleRow.Visibility = dnsApplies ? Visibility.Visible : Visibility.Collapsed;
            if (dnsApplies)
                RefreshDnsResolverForCurrentMode();
        }
    }

    private UIElement? ProgramProxyInside()
    {
        if (_program is null)
            return _poolsOn ? PoolList() : null;

        if (!_poolsOn && !_program.HybridMode)
            return null;

        var panel = new StackPanel();

        if (_poolsOn)
            panel.Children.Add(PoolList());

        if (_program.HybridMode)
        {
            var hybridBox = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };

            var autoFill = new CheckBox
            {
                Content = "Автопополнение списков при запуске программы (ETW)",
                IsChecked = _programAutoFill,
                Margin = new Thickness(0, 0, 0, 8),
            };
            autoFill.Click += (_, e) =>
            {
                e.Handled = true;
                _programAutoFill = autoFill.IsChecked == true;
                _program.OnAutoFillChanged?.Invoke(_programAutoFill);
            };
            hybridBox.Children.Add(autoFill);

            var buttons = new WrapPanel { Orientation = Orientation.Horizontal };

            var domainsBtn = new Button
            {
                Content = $"Домены ({_program.DomainCount})…",
                Margin = new Thickness(0, 0, 8, 0),
            };
            domainsBtn.SetResourceReference(StyleProperty, "Ghost");
            domainsBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _program.OnOpenDomains?.Invoke();
            };

            var addressesBtn = new Button
            {
                Content = $"Адреса ({_program.AddressCount})…",
            };
            addressesBtn.SetResourceReference(StyleProperty, "Ghost");
            addressesBtn.Click += (_, e) =>
            {
                e.Handled = true;
                _program.OnOpenAddresses?.Invoke();
            };

            buttons.Children.Add(domainsBtn);
            buttons.Children.Add(addressesBtn);
            hybridBox.Children.Add(buttons);

            panel.Children.Add(hybridBox);
        }

        return panel;
    }

    private string? RelayNote() =>
        RelayChosen is { } chosen
            ? $"Выбрано: {chosen.Source} — {Names(chosen.Hosts.Count)}, {string.Join(", ", chosen.Hosts.Values.Distinct().Take(2))}. Запишется по «Готово»."
            : _specials.Current == RouteSpecial.RelayPin
                ? $"Сейчас: {_specials.CurrentPin ?? "посредник"} — {Names(_specials.CurrentNames)}."
                : null;

    private static string Names(int count) => Ru.Count(count, "имя", "имени", "имён");

    /// <summary>«Подобрать адрес…» у пина посредника: окно подбора, выбранное — в карточку.</summary>
    private UIElement RelayButton()
    {
        var button = new Button
        {
            Content = RelayChosen is null && _specials.Current != RouteSpecial.RelayPin ? "Подобрать адрес…" : "Подобрать заново…",
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 10, 0, 0),
        };
        button.SetResourceReference(StyleProperty, "Ghost");
        button.Click += (_, e) =>
        {
            e.Handled = true;
            AskRelay();
        };

        return button;
    }

    /// <summary>Подбор адреса посредника; закрыли без выбора — путь остаётся прежним.</summary>
    /// <returns>Выбран ли адрес.</returns>
    private bool AskRelay()
    {
        if (_specials.RelayPicker is not { } make)
            return false;

        var window = make();
        window.Owner = this;
        window.ShowDialog();

        if (window.Chosen is not { } chosen)
            return false;

        RelayChosen = chosen;
        Picked = PathPick.RelayPin;
        Rebuild();
        return true;
    }

    private string? ProxyNote() => ServerPools.Find(_pools, Pool) is { } pool
        ? $"Пул «{pool.Name}»."
        : _pools.Count == 0
            ? null
            : "Пул по умолчанию.";

    private Button Card(PathPick pick, string head, string? note, UIElement? inside = null, string? tip = null)
    {
        bool chosen = Picked == pick;

        var text = new StackPanel();
        var title = new StackPanel { Orientation = Orientation.Horizontal };
        title.Children.Add(new TextBlock { Text = head, FontWeight = FontWeights.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center });

        if (tip is not null)
        {
            // Отрицательный отступ по высоте: «i» не растит строку выше соседних без него.
            var info = new ContentControl { Content = tip, Margin = new Thickness(2, -4, 0, -4) };
            info.SetResourceReference(StyleProperty, "Info");
            title.Children.Add(info);
        }

        text.Children.Add(title);

        if (note is not null)
        {
            var caption = new TextBlock { Text = note, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
            caption.SetResourceReference(StyleProperty, "Caption");
            text.Children.Add(caption);
        }

        if (inside is not null)
            text.Children.Add(inside);

        var mark = new TextBlock
        {
            Text = chosen ? "" : string.Empty,
            FontSize = 16,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(12, 2, 0, 0),
        };
        mark.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        mark.SetResourceReference(TextBlock.ForegroundProperty, "Accent");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(text);
        Grid.SetColumn(mark, 1);
        grid.Children.Add(mark);

        var button = new Button { Content = grid };
        button.SetResourceReference(StyleProperty, "Choice");
        button.SetResourceReference(BorderBrushProperty, chosen ? "Accent" : "Border");

        button.Click += (_, e) =>
        {
            // Нажатие внутри раскрытого (пул, «Рецепт…») — их дело.
            if (e.OriginalSource != button)
                return;

            // Пин посредника без адреса — не путь: адрес подбирается сразу,
            // закрыли подбор — выбор остаётся прежним.
            if (pick == PathPick.RelayPin && RelayChosen is null && _specials.Current != RouteSpecial.RelayPin)
            {
                AskRelay();
                return;
            }

            Picked = pick;
            HasFoundRecipe = false;
            FoundRecipe = null;
            Rebuild();
        };

        return button;
    }

    private UIElement RecipeButton()
    {
        var button = new Button { Content = "Рецепт…", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 10, 0, 0) };
        button.SetResourceReference(StyleProperty, "Ghost");
        button.Click += (_, e) =>
        {
            e.Handled = true;
            Picked = PathPick.Desync;
            RecipeWanted = true;
            DialogResult = true;
        };

        return button;
    }

    /// <summary>Кнопки внутри карточки «Десинк» для программы: рецепт TCP и выбор UDP-/игрового рецепта.</summary>
    private UIElement ProgramDesyncInside()
    {
        var panel = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 0) };

        if (_canRecipe)
        {
            var tcpBtn = new Button { Content = "Рецепт TCP…", Margin = new Thickness(0, 0, 8, 4) };
            tcpBtn.SetResourceReference(StyleProperty, "Ghost");
            tcpBtn.Click += (_, e) =>
            {
                e.Handled = true;
                Picked = PathPick.Desync;
                RecipeWanted = true;
                DialogResult = true;
            };
            panel.Children.Add(tcpBtn);
        }

        var currentUdp = UdpRecipeCatalog.Find(UdpRecipe);
        var udpLabel = currentUdp is not null ? $"UDP и игры: {currentUdp.ShortTitle}" : "UDP и игры: по пресету";

        var udpBtn = new Button
        {
            Content = udpLabel,
            Margin = new Thickness(0, 0, 0, 4),
            ToolTip = currentUdp?.What ?? "Выбрать точечный Game Filter, игровой UDP-рецепт, QUIC или «Не трогать UDP» только для этой программы.",
        };
        udpBtn.SetResourceReference(StyleProperty, "Ghost");
        ButtonGlyph.SetMenu(udpBtn, true);
        udpBtn.Click += (_, e) =>
        {
            e.Handled = true;
            OpenUdpRecipeMenu(udpBtn);
        };

        panel.Children.Add(udpBtn);

        if (!string.IsNullOrWhiteSpace(_ipSet?.DesyncWarning))
        {
            var wrapper = new StackPanel();
            wrapper.Children.Add(panel);

            var warn = new TextBlock
            {
                Text = _ipSet.DesyncWarning,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6, 0, 0),
            };
            warn.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            wrapper.Children.Add(warn);
            return wrapper;
        }

        return panel;
    }

    private void OpenUdpRecipeMenu(Button anchor)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = anchor,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };

        var iconFont = (System.Windows.Media.FontFamily)FindResource("IconFont");
        var accent = (System.Windows.Media.Brush)FindResource("Accent");

        MenuItem MakeItem(string title, string? tip, bool selected, Action onPick)
        {
            var item = new MenuItem { Header = title, ToolTip = tip };
            if (selected)
                item.Icon = new TextBlock { Text = "\uE73E", FontFamily = iconFont, Foreground = accent };
            item.Click += (_, _) => onPick();
            return item;
        }

        menu.Items.Add(MakeItem(
            "По пресету",
            "Отдельный UDP-профиль не создаётся — действуют секции выбранного пресета.",
            string.IsNullOrWhiteSpace(UdpRecipe),
            () =>
            {
                UdpRecipe = null;
                Picked = PathPick.Desync;
                Rebuild();
            }));

        menu.Items.Add(new Separator { Style = (Style)FindResource("MenuLine") });

        foreach (var recipe in UdpRecipeCatalog.All)
        {
            bool selected = string.Equals(UdpRecipe, recipe.Id, StringComparison.OrdinalIgnoreCase);
            menu.Items.Add(MakeItem(
                recipe.Title,
                recipe.What,
                selected,
                () =>
                {
                    UdpRecipe = recipe.Id;
                    Picked = PathPick.Desync;
                    Rebuild();
                }));
        }

        menu.IsOpen = true;
    }

    /// <summary>Пулы под «через VPN»: пул по умолчанию и свои.</summary>
    private UIElement PoolList()
    {
        var list = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };

        list.Children.Add(PoolCard(null, "Пул по умолчанию", "Все серверы подписок в работе."));

        foreach (var pool in _pools)
        {
            var note = pool.Servers.Count == 0
                ? "Пуст — пока в нём нет серверов, маршрут пойдёт в пул по умолчанию."
                : $"{Servers(pool.Servers.Count)} · " + (pool.Preferred is { } pinned ? $"закреплён «{pinned}»" : "автоподбор");

            list.Children.Add(PoolCard(pool.Id, pool.Name, note));
        }

        if (_pools.Count == 0)
        {
            var hint = new TextBlock
            {
                Text = "Свои пулы заводятся на вкладке VPN.",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(2, 2, 0, 0),
            };
            hint.SetResourceReference(StyleProperty, "Caption");
            list.Children.Add(hint);
        }

        return list;
    }

    private Button PoolCard(string? id, string head, string note)
    {
        bool chosen = Pool == id;

        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = head, FontWeight = FontWeights.SemiBold });

        var caption = new TextBlock { Text = note, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
        caption.SetResourceReference(StyleProperty, "Caption");
        text.Children.Add(caption);

        var button = new Button { Content = text, Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(0, 0, 0, 6) };
        button.SetResourceReference(StyleProperty, "Choice");
        button.SetResourceReference(BorderBrushProperty, chosen ? "Accent" : "Border");

        button.Click += (_, e) =>
        {
            e.Handled = true;
            Pool = id;
            Picked = PathPick.Proxy;
            Rebuild();
        };

        return button;
    }

    private static string Servers(int count) => Ru.Count(count, "сервер", "сервера", "серверов");

    /// <summary>
    /// Автоподбор на имени-примере: подбор без записи, открывший путь — отметкой.
    /// </summary>
    private async void OnPick(object sender, RoutedEventArgs e)
    {
        if (_picking is not null)
            return;

        if (_probe is not { Length: > 0 } probe)
        {
            if (_specials.TgProxy)
            {
                try
                {
                    await PickTelegramAsync();
                }
                catch (Exception ex)
                {
                    if (IsLoaded)
                        Fix.Outcome(FixProgress.Glyphs.No, "Warn", "Подбор для Telegram сорвался", ex.GetBaseException().Message);
                }
            }

            return;
        }

        _picking = new CancellationTokenSource();
        var token = _picking.Token;

        PickButton.IsEnabled = false;
        ResourcesButton.IsEnabled = false;
        PickButton.Content = "Проверяю…";
        Fix.Start();

        var progress = new Progress<string>(text =>
        {
            if (IsLoaded && !token.IsCancellationRequested)
                Fix.Now(text);
        });
        var stepDone = new Progress<SiteFixStep>(step =>
        {
            if (IsLoaded && !token.IsCancellationRequested)
                Fix.Add(step);
        });

        try
        {
            var list = _specials.List;
            var result = await Task.Run(() => SiteFixer.PickAsync(probe, _canRecipe, progress, token, stepDone, list), token);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            Fix.Finish(result.Steps);
            ShowPick(result);

            Journal.Write("автоподбор", $"«{_title}» на {probe}: "
                + string.Join("; ", result.Steps.Select(s => $"{s.Path} — {(s.Works ? "да" : "нет")}, {s.Detail}"))
                + (result.Found is { } found
                    ? $" → отмечен путь {(result.Special != RouteSpecial.None ? RouteSpecials.Describe(result.Special, result.PinSource) : found.ToString())}"
                      + (result.RecipeId is { } id ? $", рецепт {id}" : string.Empty)
                      + (result.Dns is { Length: > 0 } dns ? $", dns {dns}" : string.Empty)
                    : " → путь не найден"));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Окно закрыто посреди подбора — показывать некому.
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Fix.Outcome(FixProgress.Glyphs.Warning, "Warn", "Подбор не удался", ex.GetBaseException().Message);
        }
        finally
        {
            _picking?.Dispose();
            _picking = null;

            if (IsLoaded)
            {
                PickButton.IsEnabled = true;
                ResourcesButton.IsEnabled = true;
                PickButton.Content = "Автоподбор";
            }
        }
    }

    /// <summary>Проверяет сторонние домены (картинки, скрипты, стили, фреймы) на главной странице примера.</summary>
    private async void OnScanResources(object sender, RoutedEventArgs e)
    {
        if (_picking is not null || _probe is not { Length: > 0 } probe)
            return;

        _picking = new CancellationTokenSource();
        var token = _picking.Token;

        PickButton.IsEnabled = false;
        ResourcesButton.IsEnabled = false;
        ResourcesButton.Content = "Проверяю…";
        ResourcesPanel.Start($"Загружаю страницу {probe}…");

        var progress = new Progress<string>(text =>
        {
            if (IsLoaded && !token.IsCancellationRequested)
                ResourcesPanel.Now(text);
        });

        try
        {
            var report = await Task.Run(() => SiteFixer.ScanResourcesAsync(probe, progress, token), token);

            if (IsLoaded && !token.IsCancellationRequested)
            {
                ResourcesPanel.Show(report);
                KeepOnScreen();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                ResourcesPanel.Show(new PageResourcesReport(probe, probe, [], 0, 0, ex.GetBaseException().Message));
        }
        finally
        {
            _picking?.Dispose();
            _picking = null;

            if (IsLoaded)
            {
                PickButton.IsEnabled = true;
                ResourcesButton.IsEnabled = true;
                ResourcesButton.Content = "Проверить ресурсы страницы";
            }
        }
    }

    /// <summary>Автоподбор приложения Telegram: дотянется ли прокси до Telegram.</summary>
    private async Task PickTelegramAsync()
    {
        _picking = new CancellationTokenSource();
        var token = _picking.Token;

        PickButton.IsEnabled = false;
        ResourcesButton.IsEnabled = false;
        PickButton.Content = "Проверяю…";
        Fix.Start();

        try
        {
            var progress = new Progress<string>(text =>
            {
                if (IsLoaded && !token.IsCancellationRequested)
                    Fix.Now(text);
            });
            var stepDone = new Progress<SiteFixStep>(step =>
            {
                if (IsLoaded && !token.IsCancellationRequested)
                    Fix.Add(step);
            });

            var result = await Task.Run(() => SiteFixer.PickTelegramAsync(progress, token, stepDone), token);

            if (!IsLoaded || token.IsCancellationRequested)
                return;

            Fix.Finish(result.Steps);

            Journal.Write("автоподбор", $"«{_title}»: "
                + string.Join("; ", result.Steps.Select(s => $"{s.Path} — {(s.Works ? "да" : "нет")}, {s.Detail}"))
                + (result.Special == RouteSpecial.TgProxy ? " → отмечен TG Proxy" : " → путь не найден"));

            if (result.Special == RouteSpecial.TgProxy)
            {
                Picked = PathPick.TgProxy;
                ClearPickedDns();
                Fix.Outcome(FixProgress.Glyphs.Ok, "Accent", "Прокси Telegram дотягивается до Telegram",
                    "Отмечено ниже — запишется по «Готово». Сам Telegram Desktop не проверялся: прокси добавляется в нём ссылкой с вкладки «TG Proxy».");
                Rebuild();
            }
            else
            {
                Fix.Outcome(FixProgress.Glyphs.No, "Danger", "Прокси Telegram не дотянулся", result.Summary);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (IsLoaded)
                Fix.Outcome(FixProgress.Glyphs.Warning, "Warn", "Подбор не удался", ex.GetBaseException().Message);
        }
        finally
        {
            _picking?.Dispose();
            _picking = null;

            if (IsLoaded)
            {
                PickButton.IsEnabled = true;
                ResourcesButton.IsEnabled = true;
                PickButton.Content = "Автоподбор";
            }
        }
    }

    /// <summary>Поднимает окно, если его низ ушёл за рабочую область.</summary>
    private void KeepOnScreen()
    {
        var area = SystemParameters.WorkArea;
        double bottom = area.Bottom - 20;

        if (Top + ActualHeight > bottom)
            Top = Math.Max(area.Top + 20, bottom - ActualHeight);
    }

    /// <summary>Итог автоподбора: открывший путь отмечается, записывает его «Готово».</summary>
    internal void ShowPick(SiteFixResult result)
    {
        const string apply = "Отмечено ниже — запишется по «Готово», заработает после перезапуска движков.";

        HasFoundRecipe = false;
        FoundRecipe = null;

        if (result.Steps.Count == 0)
        {
            Fix.Outcome(FixProgress.Glyphs.Warning, "Warn", result.Summary, null);
            return;
        }

        // Особый путь — своей отметкой: пин сервиса и пин посредника.
        if (result.Special == RouteSpecial.ServicePin)
        {
            if (_specials.Solution is null)
            {
                Fix.Outcome(FixProgress.Glyphs.Warning, "Warn",
                    "Подошёл пин сервиса — в этом маршруте он недоступен",
                    result.Advice ?? result.Summary);
                KeepOnScreen();
                return;
            }

            Picked = PathPick.ServicePin;
            HasFoundRecipe = true;
            FoundRecipe = result.RecipeId;
            ClearPickedDns();
            if (result.Recipe is { } pinRecipe)
                _desyncNote = $"рецепт «{pinRecipe}» — подобран автоподбором";

            Fix.Outcome(FixProgress.Glyphs.Ok, "Accent",
                result.Recipe is { } r ? $"Открывается с пином сервиса и рецептом «{r}»" : "Открывается с пином сервиса",
                apply);
            Rebuild();
            KeepOnScreen();
            return;
        }

        if (result.Special == RouteSpecial.RelayPin)
        {
            if (result.PinHosts is not { Count: > 0 } hosts || _specials.RelayPicker is null)
            {
                Fix.Outcome(FixProgress.Glyphs.Warning, "Warn",
                    "Подошёл пин посредника — в этом маршруте он недоступен",
                    result.Advice ?? result.Summary);
                KeepOnScreen();
                return;
            }

            Picked = PathPick.RelayPin;
            RelayChosen = new PinPick(hosts, null, result.PinSource ?? "автоподбор");
            ClearPickedDns();
            Fix.Outcome(FixProgress.Glyphs.Ok, "Accent", $"Открывается через посредника {result.PinSource}",
                "Отмечено ниже — пин встанет в hosts по «Готово», действует сразу.");
            Rebuild();
            return;
        }

        if (result.Dns is { Length: > 0 } pickedDns)
        {
            if (result.Found is { } dnsRoute && _dnsSupported)
            {
                bool withDesync = dnsRoute == RoutingMode.Desync
                    && result.Steps.Any(s => s.Works && s.Try is RouteTry.Preset or RouteTry.Recipes);

                Picked = dnsRoute switch
                {
                    RoutingMode.Proxy => PathPick.Proxy,
                    RoutingMode.Desync => PathPick.Desync,
                    _ => PathPick.Direct,
                };
                if (dnsRoute == RoutingMode.Desync)
                {
                    HasFoundRecipe = true;
                    FoundRecipe = result.RecipeId;

                    if (withDesync)
                    {
                        _desyncNote = result.Recipe is { } title
                            ? $"рецепт «{title}» — подобран автоподбором"
                            : "десинк пресета — подобран автоподбором";
                    }
                }

                ApplyPickedDns(pickedDns);
                var head = withDesync
                    ? $"Открывается с DNS «{result.DnsLabel ?? pickedDns}» + десинк"
                        + (result.Recipe is { } r ? $" («{r}»)" : string.Empty)
                    : $"Открывается с DNS «{result.DnsLabel ?? pickedDns}»";
                Fix.Outcome(FixProgress.Glyphs.Ok, "Accent", head, apply);
                Rebuild();
                KeepOnScreen();
                return;
            }

            Fix.Outcome(FixProgress.Glyphs.Warning, "Warn",
                $"С DNS «{result.DnsLabel ?? pickedDns}» сайт открывается",
                result.Advice ?? result.Summary);
            KeepOnScreen();
            return;
        }

        if (result.Found is null && result.Ours is { } section)
        {
            Fix.Outcome(FixProgress.Glyphs.Warning, "Warn",
                $"{result.Host} закрывает наш десинк — секция «{section}»",
                result.Advice ?? result.Summary);
            KeepOnScreen();
            return;
        }

        switch (result.Found)
        {
            case RoutingMode.Direct:
                Picked = PathPick.Direct;
                ClearPickedDns();
                Fix.Outcome(FixProgress.Glyphs.Ok, "Accent", "Открывается напрямую — десинк ему мешал", apply);
                break;

            case RoutingMode.Desync:
                Picked = PathPick.Desync;
                HasFoundRecipe = true;
                FoundRecipe = result.RecipeId;
                ClearPickedDns();
                _desyncNote = result.Recipe is { } title ? $"рецепт «{title}» — подобран автоподбором" : "десинк пресета — подобран автоподбором";

                Fix.Outcome(FixProgress.Glyphs.Ok, "Accent",
                    result.Recipe is { } recipe ? $"Открывается с рецептом «{recipe}»" : "Открывается с десинком пресета", apply);
                break;

            case RoutingMode.Proxy:
                Picked = PathPick.Proxy;
                ClearPickedDns();
                Fix.Outcome(FixProgress.Glyphs.Ok, "Accent", "Открывается через VPN", apply);
                break;

            default:
                var firstReport = result.Steps[0].Report;
                bool open = result.Steps[0].Works;

                if (open)
                {
                    Fix.Outcome(FixProgress.Glyphs.Ok, "Accent",
                        $"{result.Host} открывается как есть — менять нечего",
                        result.Advice);
                }
                else if (firstReport is { ServerUnresponsive: true })
                {
                    var head = firstReport.Data.StatusCode is { } sc
                        ? $"{result.Host} отвечает ошибкой сервера ({sc}) — маршрут не менял"
                        : $"{result.Host} не отвечает на HTTP — похоже, лежит сам сайт";
                    Fix.Outcome(FixProgress.Glyphs.Warning, "Warn", head, result.Advice ?? result.Summary);
                }
                else if (firstReport is { BehindBotWall: true })
                {
                    Fix.Outcome(FixProgress.Glyphs.Warning, "Warn",
                        $"{result.Host} отвечает проверкой на робота — маршрут не менял",
                        result.Advice ?? result.Summary);
                }
                else
                {
                    Fix.Outcome(FixProgress.Glyphs.No, "Danger",
                        $"{result.Host} не открылся ни одним путём",
                        result.Advice);
                }
                return;
        }

        Rebuild();
    }

    private void OnClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        _picking?.Cancel();
        ResourcesPanel.Cancel();
    }

    private const string DnsModeDefaultTag = "";
    private const string DnsModeCustomTag = "custom";

    private readonly AppSettings? _dnsSettings;
    private readonly RoutingMode? _defaultRouteMode;
    private readonly bool _shouldProbeRouter;
    private string? _routerAddress;

    private IReadOnlyList<DnsProvider> _dnsCatalog = [];
    private bool _fillingDns;
    private string _selectedDnsMode = DnsModeDefaultTag;
    private string? _shownResolverAddress;
    private string? _customResolverAddress;
    private bool _customViaTunnel;

    private static string? InitialRouterAddress(AppSettings? settings, string? explicitAddress)
    {
        if (RouterDnsSettings.TryNormalize(explicitAddress, out var cleanExplicit))
            return cleanExplicit;

        if (settings is not null && RouterDnsSettings.TryNormalize(settings.RouterDnsAddress, out var configured))
            return configured;

        return null;
    }

    /// <summary>Определяет LAN-адрес роутера в фоне после показа окна, не блокируя UI-поток конструктора.</summary>
    private async void OnLoadedResolveRouter(object sender, RoutedEventArgs e)
    {
        Loaded -= OnLoadedResolveRouter;
        var settings = _dnsSettings;
        if (settings is null)
            return;

        string? found = null;
        try
        {
            found = await Task.Run(() => RouterDnsConnection.TryFindLocalZonesRouter(settings)?.Address);
        }
        catch (Exception)
        {
        }

        if (!IsLoaded || string.IsNullOrWhiteSpace(found) || string.Equals(found, _routerAddress, StringComparison.Ordinal))
            return;

        try
        {
            _routerAddress = found;
            RefreshDnsChoiceLabels();
            UpdateDnsSummary();
        }
        catch (Exception)
        {
        }
    }

    private void InitDnsPicker()
    {
        _dnsCatalog = DnsSurvey.All.Where(p => p.Choosable && !string.IsNullOrWhiteSpace(p.TlsAddress)).ToList();

        _fillingDns = true;
        DnsRuleChoice.Items.Clear();
        DnsRuleChoice.Items.Add(new ComboBoxItem { Tag = DnsModeDefaultTag });
        DnsRuleChoice.Items.Add(new ComboBoxItem { Tag = DnsProfiles.Direct });
        DnsRuleChoice.Items.Add(new ComboBoxItem { Tag = DnsProfiles.Tunnel });
        DnsRuleChoice.Items.Add(new ComboBoxItem { Tag = DnsProfiles.Router });
        DnsRuleChoice.Items.Add(new ComboBoxItem { Content = "свой резолвер…", Tag = DnsModeCustomTag });

        // Определяем начальный режим из сохранённого значения dns: в правиле.
        var current = SelectedDns;
        if (current is null)
        {
            _selectedDnsMode = DnsModeDefaultTag;
        }
        else if (current is DnsProfiles.Direct or DnsProfiles.Tunnel or DnsProfiles.Router)
        {
            _selectedDnsMode = current;
        }
        else if (DnsProfiles.TryParseCustom(current, out var customServer, out var customViaTunnel))
        {
            _selectedDnsMode = DnsModeCustomTag;
            _customResolverAddress = CanonicalResolverAddress(customServer);
            _customViaTunnel = customViaTunnel;
        }
        else if (DnsProfiles.Find(_dnsSettings?.DnsProfiles, current) is { } legacyProfile)
        {
            // Совместимость со старыми именованными профилями из AppSettings.DnsProfiles.
            _selectedDnsMode = DnsModeCustomTag;
            _customResolverAddress = CanonicalResolverAddress(legacyProfile.Server);
            _customViaTunnel = legacyProfile.ViaTunnel;
        }
        else
        {
            _selectedDnsMode = DnsModeCustomTag;
            _customResolverAddress = CanonicalResolverAddress(current);
            _customViaTunnel = false;
        }

        RefreshDnsChoiceLabels();
        SelectDnsModeItem(_selectedDnsMode);
        _dnsSupported = true;
        DnsRuleRow.Visibility = Picked is PathPick.ServicePin or PathPick.RelayPin or PathPick.TgProxy or PathPick.Off
            ? Visibility.Collapsed
            : Visibility.Visible;
        // Сворачиваем блок по умолчанию: у большинства маршрутов DNS общий,
        // а при уже заданном точечном DNS сразу показываем его раскрытым.
        DnsRuleExpander.IsExpanded = SelectedDns is not null;
        DnsIgnoreWarning.Visibility = _dnsSettings?.IgnoreRouteDns == true ? Visibility.Visible : Visibility.Collapsed;
        _fillingDns = false;

        ApplyDnsUi(preserveSelectedDns: true);
    }

    private bool _dnsSupported;

    private void ClearPickedDns()
    {
        SelectedDns = null;
        if (!_dnsSupported)
            return;

        _selectedDnsMode = DnsModeDefaultTag;
        _fillingDns = true;
        SelectDnsModeItem(DnsModeDefaultTag);
        DnsRuleExpander.IsExpanded = false;
        _fillingDns = false;
        ApplyDnsUi(preserveSelectedDns: true);
    }

    private void RefreshDnsChoiceLabels()
    {
        var (defAddr, _) = EffectiveDefaultResolver();
        var (dirAddr, _) = ActiveResolverForMode(DnsProfiles.Direct);
        var (tunAddr, _) = ActiveResolverForMode(DnsProfiles.Tunnel);
        var routerText = _routerAddress is { Length: > 0 } ip
            ? $"DNS роутера · {ip}"
            : "DNS роутера (локальная сеть)";

        foreach (var item in DnsRuleChoice.Items.OfType<ComboBoxItem>())
        {
            item.Content = (item.Tag as string) switch
            {
                DnsModeDefaultTag => $"по умолчанию · {FormatCompactResolver(defAddr)}",
                DnsProfiles.Direct => $"прямой DNS · {FormatCompactResolver(dirAddr)}",
                DnsProfiles.Tunnel => $"туннельный DNS · {FormatCompactResolver(tunAddr)}",
                DnsProfiles.Router => routerText,
                _ => item.Content,
            };
        }
    }

    private string FormatCompactResolver(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return string.Empty;

        var provider = _dnsCatalog.FirstOrDefault(p =>
            string.Equals(p.TlsAddress, address, StringComparison.OrdinalIgnoreCase)
            || p.Udp.Any(u => string.Equals(u, address, StringComparison.OrdinalIgnoreCase)));
        return provider is not null ? $"{provider.Name} ({provider.TlsAddress})" : address;
    }

    private void UpdateDnsSummary()
    {
        if (DnsRuleExpander.IsExpanded)
        {
            DnsRuleSummary.Visibility = Visibility.Collapsed;
            return;
        }

        DnsRuleSummary.Visibility = Visibility.Visible;
        DnsRuleSummary.Text = _selectedDnsMode switch
        {
            DnsModeDefaultTag => $"по умолчанию · {FormatCompactResolver(EffectiveDefaultResolver().Address)}",
            DnsProfiles.Direct => $"прямой · {FormatCompactResolver(ActiveResolverForMode(DnsProfiles.Direct).Address)}",
            DnsProfiles.Tunnel => $"туннель · {FormatCompactResolver(ActiveResolverForMode(DnsProfiles.Tunnel).Address)}",
            DnsProfiles.Router => _routerAddress is { Length: > 0 } ip ? $"роутер · {ip}" : "DNS роутера",
            DnsModeCustomTag => $"{FormatCompactResolver(_customResolverAddress)} · {(_customViaTunnel ? "VPN" : "прям.")}",
            _ => "по умолчанию",
        };
        DnsRuleSummary.SetResourceReference(
            TextBlock.ForegroundProperty,
            _selectedDnsMode == DnsModeDefaultTag ? "Muted" : "Accent");
    }

    /// <summary>Выставляет в блоке DNS окна найденный автоподбором резолвер и раскрывает спойлер.</summary>
    internal void ApplyPickedDns(string dns)
    {
        var normalized = DnsProfiles.NormalizeId(dns);
        if (normalized is null)
            return;

        SelectedDns = normalized;

        if (normalized is DnsProfiles.Direct or DnsProfiles.Tunnel or DnsProfiles.Router)
        {
            _selectedDnsMode = normalized;
        }
        else if (DnsProfiles.TryParseCustom(normalized, out var customServer, out var customViaTunnel))
        {
            _selectedDnsMode = DnsModeCustomTag;
            _customResolverAddress = CanonicalResolverAddress(customServer);
            _customViaTunnel = customViaTunnel;
        }
        else
        {
            _selectedDnsMode = DnsModeCustomTag;
            _customResolverAddress = CanonicalResolverAddress(normalized);
            _customViaTunnel = false;
        }

        _fillingDns = true;
        SelectDnsModeItem(_selectedDnsMode);
        DnsRuleExpander.IsExpanded = true;
        _fillingDns = false;

        ApplyDnsUi(preserveSelectedDns: true);
    }

    private void OnDnsExpanderToggled(object sender, RoutedEventArgs e)
    {
        if (_fillingDns)
            return;

        UpdateDnsSummary();
        KeepOnScreen();
    }

    private void SelectDnsModeItem(string modeTag)
    {
        DnsRuleChoice.SelectedItem = DnsRuleChoice.Items.OfType<ComboBoxItem>()
            .FirstOrDefault(i => string.Equals(i.Tag as string, modeTag, StringComparison.OrdinalIgnoreCase))
            ?? DnsRuleChoice.Items[0];
    }

    private string CanonicalResolverAddress(string? address)
    {
        var raw = string.IsNullOrWhiteSpace(address) ? AppSettings.GoogleDns : address.Trim();
        var match = _dnsCatalog.FirstOrDefault(p =>
            string.Equals(p.TlsAddress, raw, StringComparison.OrdinalIgnoreCase)
            || p.Udp.Any(u => string.Equals(u, raw, StringComparison.OrdinalIgnoreCase)));
        return match?.TlsAddress ?? raw;
    }

    private (string Address, bool ViaTunnel) EffectiveDefaultResolver()
    {
        var settings = _dnsSettings ?? new AppSettings { PresetName = string.Empty };
        bool isDesyncOnly = !settings.NeedsProxy && settings.NeedsDesync;

        if (!isDesyncOnly && settings.EffectiveDnsMode == DnsMode.Tunnel)
            return (CanonicalResolverAddress(settings.EffectiveTunnelDnsServer), true);

        if (isDesyncOnly || settings.EffectiveDnsMode == DnsMode.Direct)
            return (CanonicalResolverAddress(settings.EffectiveDirectDnsServer), false);

        // Режим Split-DNS: определяем фактический резолвер по выбранному пути маршрута.
        var routeMode = Picked switch
        {
            PathPick.Proxy => RoutingMode.Proxy,
            PathPick.Desync or PathPick.ServicePin => RoutingMode.Desync,
            PathPick.Direct or PathPick.RelayPin or PathPick.TgProxy => RoutingMode.Direct,
            _ => _defaultRouteMode ?? RoutingMode.Direct,
        };

        return routeMode switch
        {
            RoutingMode.Proxy => (CanonicalResolverAddress(settings.EffectiveTunnelDnsServer), true),
            RoutingMode.Desync when settings.DesyncDnsVia == DesyncDnsRoute.Tunnel
                => (CanonicalResolverAddress(settings.EffectiveTunnelDnsServer), true),
            _ => (CanonicalResolverAddress(settings.EffectiveDirectDnsServer), false),
        };
    }

    private (string Address, bool ViaTunnel) ActiveResolverForMode(string modeTag)
    {
        var settings = _dnsSettings ?? new AppSettings { PresetName = string.Empty };
        return modeTag switch
        {
            DnsProfiles.Direct => (CanonicalResolverAddress(settings.EffectiveDirectDnsServer), false),
            DnsProfiles.Tunnel => (CanonicalResolverAddress(settings.EffectiveTunnelDnsServer), true),
            _ => EffectiveDefaultResolver(),
        };
    }

    private IReadOnlyList<ResolverPickerItem> BuildResolverPickerItems(string? currentAddress)
    {
        var items = new List<ResolverPickerItem>(_dnsCatalog.Count + 1);

        if (!string.IsNullOrWhiteSpace(currentAddress)
            && !_dnsCatalog.Any(p => string.Equals(p.TlsAddress, currentAddress, StringComparison.OrdinalIgnoreCase)))
        {
            items.Add(new ResolverPickerItem(currentAddress, currentAddress, currentAddress));
        }

        foreach (var provider in _dnsCatalog)
        {
            var search = string.Join(' ',
                provider.Name,
                provider.TlsAddress ?? string.Empty,
                provider.TlsName ?? string.Empty,
                string.Join(' ', provider.Udp),
                provider.Note ?? string.Empty);
            items.Add(new ResolverPickerItem(provider.TlsAddress!, $"{provider.Name} · {provider.TlsAddress}", search));
        }

        return items;
    }

    private void OnDnsResolverPicked(object? sender, string chosen)
    {
        if (_fillingDns)
            return;

        SelectResolverFromPopup(chosen);
    }

    internal void FilterResolverList(string query) => DnsResolverPicker.Filter(query);

    internal void SelectResolverFromPopup(string chosen)
    {
        if (_selectedDnsMode == DnsProfiles.Router)
            return;

        // Если пользователь выбрал тот же самый резолвер — верхний список не меняется.
        if (string.Equals(chosen, _shownResolverAddress, StringComparison.OrdinalIgnoreCase))
            return;

        if (_selectedDnsMode != DnsModeCustomTag)
        {
            var (_, prevViaTunnel) = ActiveResolverForMode(_selectedDnsMode);
            _selectedDnsMode = DnsModeCustomTag;
            _customResolverAddress = chosen;
            _customViaTunnel = prevViaTunnel;

            _fillingDns = true;
            SelectDnsModeItem(DnsModeCustomTag);
            _fillingDns = false;

            ApplyDnsUi();
            KeepOnScreen();
            return;
        }

        _customResolverAddress = chosen;
        _shownResolverAddress = chosen;
        DnsResolverPicker.SelectTagSilently(chosen);
        SelectedDns = DnsProfiles.MakeCustom(_customResolverAddress, _customViaTunnel);
        UpdateDnsSummary();
    }

    private void ApplyDnsUi(bool preserveSelectedDns = false)
    {
        _fillingDns = true;
        RefreshDnsChoiceLabels();

        if (_selectedDnsMode == DnsProfiles.Router)
        {
            DnsCustomRow.Visibility = Visibility.Collapsed;
            _shownResolverAddress = DnsProfiles.Router;

            if (!preserveSelectedDns)
                SelectedDns = DnsProfiles.Router;
        }
        else if (_selectedDnsMode == DnsModeCustomTag)
        {
            var address = string.IsNullOrWhiteSpace(_customResolverAddress)
                ? EffectiveDefaultResolver().Address
                : _customResolverAddress;
            _customResolverAddress = address;
            _shownResolverAddress = address;

            DnsResolverPicker.SetItems(BuildResolverPickerItems(address), address);
            DnsCustomRow.Visibility = Visibility.Visible;
            DnsCustomDirectRadio.IsChecked = !_customViaTunnel;
            DnsCustomTunnelRadio.IsChecked = _customViaTunnel;

            if (!preserveSelectedDns)
                SelectedDns = DnsProfiles.MakeCustom(_customResolverAddress, _customViaTunnel);
        }
        else
        {
            var (address, _) = ActiveResolverForMode(_selectedDnsMode);
            _shownResolverAddress = address;

            DnsResolverPicker.SetItems(BuildResolverPickerItems(address), address);
            DnsCustomRow.Visibility = Visibility.Collapsed;

            if (!preserveSelectedDns)
                SelectedDns = DnsProfiles.NormalizeId(_selectedDnsMode);
        }

        UpdateDnsSummary();
        _fillingDns = false;
    }

    private void RefreshDnsResolverForCurrentMode()
    {
        RefreshDnsChoiceLabels();
        if (_selectedDnsMode != DnsModeDefaultTag)
        {
            UpdateDnsSummary();
            return;
        }

        ApplyDnsUi(preserveSelectedDns: true);
    }

    private void OnDnsChoiceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingDns || DnsRuleChoice.SelectedItem is not ComboBoxItem { Tag: string tag })
            return;

        var previousMode = _selectedDnsMode;
        _selectedDnsMode = tag;

        if (tag == DnsModeCustomTag)
        {
            // При переходе в «свой…» во втором списке автоматически ставится тот резолвер,
            // что уже был активен до переключения (а при переходе с «DNS роутера» — резолвер по умолчанию).
            var (addr, viaTunnel) = previousMode == DnsProfiles.Router
                ? EffectiveDefaultResolver()
                : ActiveResolverForMode(previousMode);
            _customResolverAddress = addr;
            _customViaTunnel = viaTunnel;
        }

        ApplyDnsUi();
        KeepOnScreen();
    }

    private void OnDnsCustomRouteChanged(object sender, RoutedEventArgs e)
    {
        if (_fillingDns || _selectedDnsMode != DnsModeCustomTag)
            return;

        _customViaTunnel = DnsCustomTunnelRadio.IsChecked == true;
        SelectedDns = DnsProfiles.MakeCustom(_customResolverAddress, _customViaTunnel);
        UpdateDnsSummary();
    }

    private void OnDefault(object sender, RoutedEventArgs e)
    {
        Picked = PathPick.Default;
        SelectedDns = null;
        DialogResult = true;
    }

    private void OnDone(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
