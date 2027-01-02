using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NetZapret.App.Services;
using NetZapret.App.Theme;
using NetZapret.Core.Updates;

namespace NetZapret.App.ViewModels;

/// <summary>
/// Главная ViewModel оболочки окна: навигация по разделам, переключение темы,
/// индикатор неприменённых изменений, строка состояния и команды управления движками.
/// </summary>
public sealed class MainWindowViewModel : ObservableObject
{
    private readonly IEngineAppService _service;
    private readonly Dictionary<string, PageViewModelBase> _pages;
    private PageViewModelBase _currentPage;
    private NavItem _selectedNavItem;
    private bool _isLightTheme;
    private bool _isRunning;
    private bool _isBusy;
    private int _pendingChangesCount;
    private string _statusLine = "Готово";

    public MainWindowViewModel(IEngineAppService service)
    {
        _service = service;

        Home = new HomeViewModel(service, RefreshShellState);
        Vpn = new VpnViewModel(service, RefreshShellState);
        Desync = new DesyncViewModel(service, RefreshShellState);
        Routes = new RoutesViewModel(service, RefreshShellState);
        Diagnostics = new DiagnosticsViewModel(service);
        Appearance = new AppearanceViewModel(service, OnThemeApplied);

        _pages = new Dictionary<string, PageViewModelBase>(StringComparer.Ordinal)
        {
            ["home"] = Home,
            ["vpn"] = Vpn,
            ["desync"] = Desync,
            ["routes"] = Routes,
            ["tgproxy"] = new SectionPlaceholderViewModel(
                "TG Proxy",
                "Волна 2",
                "IconTelegram",
                "Встроенный WebSocket-прокси для Telegram Desktop без включения полного VPN.",
                [
                    "Запуск и остановка tg-ws-proxy вместе с движками и в автономном режиме.",
                    "Настройка порта, секрета и быстрая ссылка подключения для Telegram Desktop.",
                ]),
            ["probe"] = new SectionPlaceholderViewModel(
                "Проверка блокировок",
                "Волна 2",
                "IconSearch",
                "Автоматическая проверка доступности сайтов и подбор рабочих рецептов десинка.",
                [
                    "Сводная диагностика типов блокировок (DNS, TLS SNI, IP, QUIC, геоблок).",
                    "Живой A/B-перебор рецептов без перезаписи пользовательских правил.",
                ]),
            ["speed"] = new SectionPlaceholderViewModel(
                "Замер скорости",
                "Волна 2",
                "IconSpeed",
                "Сравнение пропускной способности и задержек напрямую, через десинк и через туннель.",
                [
                    "Измерение задержки до серверов подписки и скорости загрузки.",
                    "Сравнение маршрутов без залповой нагрузки на панели продавцов.",
                ]),
            ["dns"] = new SectionPlaceholderViewModel(
                "DNS",
                "Волна 2",
                "IconDns",
                "Управление шифрованным DNS, режимом Split-DNS, профилями и автозаменой пинов.",
                [
                    "Переключение режимов Split-DNS, «через туннель» и «напрямую».",
                    "Проверка DoH/DoT/DNSCrypt-резолверов и управление профилями правил.",
                ]),
            ["hosts"] = new SectionPlaceholderViewModel(
                "Файл hosts",
                "Волна 2",
                "IconHosts",
                "Безопасное управление блоком пинов NetZapret в системном файле hosts.",
                [
                    "Просмотр прибитых адресов сервисов и посредников с проверкой доступности.",
                    "Атомарное обновление блока с резервной копией без затрагивания чужих строк.",
                ]),
            ["watch"] = new SectionPlaceholderViewModel(
                "Наблюдение",
                "Волна 3",
                "IconWatch",
                "Живой поток соединений приложений с определением сработавшего правила маршрута.",
                [
                    "Отображение доменов, адресов и процессов в реальном времени.",
                    "Добавление маршрута в один клик прямо из таблицы активных соединений.",
                ]),
            ["diagnostics"] = Diagnostics,
            ["appearance"] = Appearance,
            ["more"] = new SectionPlaceholderViewModel(
                "Ещё",
                "Волна 3",
                "IconMore",
                "Обновления программы, каталог модов, сбор отчёта о проблеме и общие параметры.",
                [
                    "Проверка и установка обновлений с проверкой SHA-256.",
                    "Управление расширениями (модами) и сбор диагностического архива.",
                ]),
        };

        NavigationItems =
        [
            new NavItem("home", string.Empty, "IconHome", "Главная", false, SelectNavItem),
            new NavItem("vpn", string.Empty, "IconVpn", "VPN", false, SelectNavItem),
            new NavItem("desync", string.Empty, "IconDesync", "Десинк", false, SelectNavItem),
            new NavItem("routes", string.Empty, "IconRoutes", "Маршруты", false, SelectNavItem),
            new NavItem("tgproxy", string.Empty, "IconTelegram", "TG Proxy", false, SelectNavItem),

            new NavItem("probe", "РАЗБОР", "IconSearch", "Проверка блокировок", true, SelectNavItem),
            new NavItem("speed", "РАЗБОР", "IconSpeed", "Замер скорости", false, SelectNavItem),
            new NavItem("dns", "РАЗБОР", "IconDns", "DNS", false, SelectNavItem),
            new NavItem("hosts", "РАЗБОР", "IconHosts", "Файл hosts", false, SelectNavItem),
            new NavItem("watch", "РАЗБОР", "IconWatch", "Наблюдение", false, SelectNavItem),
            new NavItem("diagnostics", "РАЗБОР", "IconDiagnostics", "Диагностика", false, SelectNavItem),

            new NavItem("appearance", "ПРОЧЕЕ", "IconAppearance", "Оформление", true, SelectNavItem),
            new NavItem("more", "ПРОЧЕЕ", "IconMore", "Ещё", false, SelectNavItem),
        ];

        _selectedNavItem = NavigationItems[0];
        _selectedNavItem.IsSelected = true;
        _currentPage = Home;

        SelectSectionCommand = new RelayCommand<string>(key =>
        {
            if (!string.IsNullOrWhiteSpace(key))
                SelectSection(key);
        });
        ToggleThemeCommand = new RelayCommand(ToggleTheme);
        StartCommand = new AsyncRelayCommand(StartEnginesAsync, () => !IsBusy && !IsRunning);
        StopCommand = new AsyncRelayCommand(StopEnginesAsync, () => !IsBusy && IsRunning);
        RestartCommand = new AsyncRelayCommand(RestartEnginesAsync, () => !IsBusy);
        RefreshStatusCommand = new RelayCommand(RefreshShellState);

        _isLightTheme = AppTheme.IsLight;
        RefreshShellState();
    }

    public HomeViewModel Home { get; }

    public VpnViewModel Vpn { get; }

    public DesyncViewModel Desync { get; }

    public RoutesViewModel Routes { get; }

    public DiagnosticsViewModel Diagnostics { get; }

    public AppearanceViewModel Appearance { get; }

    public IReadOnlyList<NavItem> NavigationItems { get; }

    public string VersionText => $"версия {UpdateCheck.Current} · Avalonia";

    public PageViewModelBase CurrentPage
    {
        get => _currentPage;
        private set => SetProperty(ref _currentPage, value);
    }

    public NavItem SelectedNavItem
    {
        get => _selectedNavItem;
        private set => SetProperty(ref _selectedNavItem, value);
    }

    public bool IsLightTheme
    {
        get => _isLightTheme;
        private set
        {
            if (SetProperty(ref _isLightTheme, value))
            {
                OnPropertyChanged(nameof(ThemeToggleIconKey));
                OnPropertyChanged(nameof(ThemeToggleLabel));
            }
        }
    }

    public string ThemeToggleIconKey => IsLightTheme ? "IconMoon" : "IconSun";

    public string ThemeToggleLabel => IsLightTheme ? "Тёмная тема" : "Светлая тема";

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
                NotifyEngineCommands();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                NotifyEngineCommands();
        }
    }

    public int PendingChangesCount
    {
        get => _pendingChangesCount;
        private set
        {
            if (SetProperty(ref _pendingChangesCount, value))
            {
                OnPropertyChanged(nameof(HasPendingChanges));
                OnPropertyChanged(nameof(PendingChangesText));
            }
        }
    }

    public bool HasPendingChanges => PendingChangesCount > 0;

    public string PendingChangesText =>
        PendingChangesCount == 1
            ? "1 неприменённое изменение"
            : $"Неприменённых изменений: {PendingChangesCount}";

    public string StatusLine
    {
        get => _statusLine;
        private set => SetProperty(ref _statusLine, value);
    }

    public IRelayCommand<string> SelectSectionCommand { get; }

    public IRelayCommand ToggleThemeCommand { get; }

    public IAsyncRelayCommand StartCommand { get; }

    public IAsyncRelayCommand StopCommand { get; }

    public IAsyncRelayCommand RestartCommand { get; }

    public IRelayCommand RefreshStatusCommand { get; }

    public void SelectSection(string key)
    {
        var item = NavigationItems.FirstOrDefault(n => string.Equals(n.Key, key, StringComparison.OrdinalIgnoreCase));
        if (item is not null)
            SelectNavItem(item);
    }

    private void SelectNavItem(NavItem item)
    {
        if (!_pages.TryGetValue(item.Key, out var page))
            return;

        foreach (var nav in NavigationItems)
            nav.IsSelected = ReferenceEquals(nav, item);

        SelectedNavItem = item;
        CurrentPage = page;
        page.Refresh();
    }

    private void ToggleTheme()
    {
        var nextId = IsLightTheme ? AppTheme.DarkId : AppTheme.LightId;
        var applied = _service.ApplyTheme(nextId);

        var settings = _service.LoadSettings();
        _service.SaveSettings(settings with { Theme = applied.Id });

        OnThemeApplied(applied);
        Appearance.Refresh();
    }

    private void OnThemeApplied(ThemeChoice choice)
    {
        IsLightTheme = choice.IsLight;
        StatusLine = $"Тема оформления: {choice.Name}";
    }

    private async Task StartEnginesAsync()
    {
        IsBusy = true;
        StatusLine = "Запускаю движки…";

        try
        {
            var outcome = await _service.StartAsync();
            StatusLine = outcome.Message;
        }
        finally
        {
            IsBusy = false;
            RefreshShellState();
            Home.Refresh();
        }
    }

    private async Task StopEnginesAsync()
    {
        IsBusy = true;
        StatusLine = "Останавливаю движки…";

        try
        {
            StatusLine = await _service.StopAsync();
        }
        finally
        {
            IsBusy = false;
            RefreshShellState();
            Home.Refresh();
        }
    }

    private async Task RestartEnginesAsync()
    {
        IsBusy = true;
        StatusLine = "Перезапускаю движки…";

        try
        {
            var outcome = await _service.RestartAsync();
            StatusLine = outcome.Message;
        }
        finally
        {
            IsBusy = false;
            RefreshShellState();
            Home.Refresh();
        }
    }

    private void RefreshShellState()
    {
        var status = _service.GetStatus();
        IsRunning = status.IsRunning;
        IsBusy = status.IsBusy;
        PendingChangesCount = status.PendingChangesCount;

        var settings = _service.LoadSettings();
        StatusLine = status.IsRunning
            ? $"Движки работают · режим «{settings.DescribeMode()}»"
            : $"Остановлено · режим «{settings.DescribeMode()}»";
    }

    private void NotifyEngineCommands()
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
    }
}
