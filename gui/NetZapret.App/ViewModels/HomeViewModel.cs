using CommunityToolkit.Mvvm.Input;
using NetZapret.App.Services;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Supervisor;

namespace NetZapret.App.ViewModels;

/// <summary>
/// ViewModel раздела «Главная»: выбор режима работы, карточка состояния движков
/// и сводка активного пресета, подписок и DNS.
/// </summary>
public sealed class HomeViewModel : PageViewModelBase
{
    private readonly IEngineAppService _service;
    private readonly Action? _onStateChanged;

    private WorkMode _selectedMode = WorkMode.Route;
    private bool _isRunning;
    private bool _isBusy;
    private string _stateHeadline = "Остановлено";
    private string _stateDetail = "Движки не запущены.";
    private string _modeDescription = string.Empty;
    private string _presetName = AppSettings.DefaultPresetName;
    private string _presetDetail = string.Empty;
    private string _subscriptionsSummary = "нет";
    private string _dnsSummary = string.Empty;
    private string _serverSummary = string.Empty;
    private string _desyncStatusText = "остановлен";
    private string _tunnelStatusText = "остановлен";
    private bool _isDesyncRunning;
    private bool _isTunnelRunning;
    private string _lastActionMessage = string.Empty;

    public HomeViewModel(IEngineAppService service, Action? onStateChanged = null)
    {
        _service = service;
        _onStateChanged = onStateChanged;

        SelectDesyncModeCommand = new RelayCommand(() => ChooseMode(WorkMode.Desync));
        SelectTunnelModeCommand = new RelayCommand(() => ChooseMode(WorkMode.Tunnel));
        SelectHybridModeCommand = new RelayCommand(() => ChooseMode(WorkMode.Route));

        StartCommand = new AsyncRelayCommand(StartAsync, () => !IsBusy && !IsRunning);
        StopCommand = new AsyncRelayCommand(StopAsync, () => !IsBusy && IsRunning);
        RestartCommand = new AsyncRelayCommand(RestartAsync, () => !IsBusy);
        RefreshCommand = new RelayCommand(Refresh);

        Refresh();
    }

    public override string PageTitle => "Главная";

    public WorkMode SelectedMode
    {
        get => _selectedMode;
        private set
        {
            if (SetProperty(ref _selectedMode, value))
            {
                OnPropertyChanged(nameof(IsDesyncMode));
                OnPropertyChanged(nameof(IsTunnelMode));
                OnPropertyChanged(nameof(IsHybridMode));
            }
        }
    }

    public bool IsDesyncMode => SelectedMode == WorkMode.Desync;

    public bool IsTunnelMode => SelectedMode == WorkMode.Tunnel;

    public bool IsHybridMode => SelectedMode == WorkMode.Route;

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (SetProperty(ref _isRunning, value))
                NotifyCommands();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
                NotifyCommands();
        }
    }

    public string StateHeadline
    {
        get => _stateHeadline;
        private set => SetProperty(ref _stateHeadline, value);
    }

    public string StateDetail
    {
        get => _stateDetail;
        private set => SetProperty(ref _stateDetail, value);
    }

    public string ModeDescription
    {
        get => _modeDescription;
        private set => SetProperty(ref _modeDescription, value);
    }

    public string PresetName
    {
        get => _presetName;
        private set => SetProperty(ref _presetName, value);
    }

    public string PresetDetail
    {
        get => _presetDetail;
        private set => SetProperty(ref _presetDetail, value);
    }

    public string SubscriptionsSummary
    {
        get => _subscriptionsSummary;
        private set => SetProperty(ref _subscriptionsSummary, value);
    }

    public string DnsSummary
    {
        get => _dnsSummary;
        private set => SetProperty(ref _dnsSummary, value);
    }

    public string ServerSummary
    {
        get => _serverSummary;
        private set => SetProperty(ref _serverSummary, value);
    }

    public string DesyncStatusText
    {
        get => _desyncStatusText;
        private set => SetProperty(ref _desyncStatusText, value);
    }

    public string TunnelStatusText
    {
        get => _tunnelStatusText;
        private set => SetProperty(ref _tunnelStatusText, value);
    }

    public bool IsDesyncRunning
    {
        get => _isDesyncRunning;
        private set => SetProperty(ref _isDesyncRunning, value);
    }

    public bool IsTunnelRunning
    {
        get => _isTunnelRunning;
        private set => SetProperty(ref _isTunnelRunning, value);
    }

    public string LastActionMessage
    {
        get => _lastActionMessage;
        private set
        {
            if (SetProperty(ref _lastActionMessage, value))
                OnPropertyChanged(nameof(HasLastActionMessage));
        }
    }

    public bool HasLastActionMessage => !string.IsNullOrWhiteSpace(LastActionMessage);

    public IRelayCommand SelectDesyncModeCommand { get; }

    public IRelayCommand SelectTunnelModeCommand { get; }

    public IRelayCommand SelectHybridModeCommand { get; }

    public IAsyncRelayCommand StartCommand { get; }

    public IAsyncRelayCommand StopCommand { get; }

    public IAsyncRelayCommand RestartCommand { get; }

    public IRelayCommand RefreshCommand { get; }

    public void ChooseMode(WorkMode mode)
    {
        var settings = _service.LoadSettings();
        var updated = WorkModes.Choose(settings, mode);
        _service.SaveSettings(updated);

        ApplySettingsSnapshot(updated);
        LastActionMessage = $"Выбран режим «{WorkModes.Name(mode)}».";
        _onStateChanged?.Invoke();
    }

    public override void Refresh()
    {
        var settings = _service.LoadSettings();
        var status = _service.GetStatus();

        ApplySettingsSnapshot(settings);
        ApplyStatusSnapshot(status, settings);
    }

    private void ApplySettingsSnapshot(AppSettings settings)
    {
        SelectedMode = WorkModes.Of(settings.Engines) ?? WorkMode.Route;
        PresetName = settings.DescribePreset();
        DnsSummary = DnsModes.FormatCompact(settings);
        ServerSummary = settings.WarpEnabled ? "Cloudflare WARP" : settings.DescribeServer();

        var subscriptions = _service.LoadSubscriptions(settings);
        SubscriptionsSummary = subscriptions.Summary;

        var presets = _service.LoadPresets();
        var activePreset = presets.FirstOrDefault(p =>
            string.Equals(p.Name, settings.PresetName, StringComparison.OrdinalIgnoreCase));
        PresetDetail = activePreset?.Description
            ?? (settings.NeedsDesync
                ? "Активный пресет десинка для обхода DPI."
                : "Десинк в текущем режиме не поднимается.");

        ModeDescription = SelectedMode switch
        {
            WorkMode.Desync =>
                "Работает только десинк: трафик идёт с домашнего адреса, туннель VPN не поднимается.",
            WorkMode.Tunnel => settings.HasTunnelExit
                ? "Весь трафик идёт через VPN, кроме исключений «напрямую» из маршрутов."
                : "Выбран «Туннель», но не задана подписка, ключи или WARP — туннелю некуда вести.",
            _ => settings.HasTunnelExit
                ? "Что в маршрутах «через VPN» — уходит в туннель; остальное идёт напрямую под защитой десинка."
                : "Режим «Гибрид»: выход VPN не задан, поэтому сейчас работает только десинк.",
        };
    }

    private void ApplyStatusSnapshot(EngineStatusSnapshot status, AppSettings settings)
    {
        IsRunning = status.IsRunning;
        IsBusy = status.IsBusy;
        StateHeadline = status.PhaseText;

        if (status.IsRunning && status.StartedAt is { } started)
        {
            var uptime = DateTimeOffset.Now - started;
            var uptimeText = uptime.TotalHours >= 1
                ? $"{(int)uptime.TotalHours} ч {uptime.Minutes} мин"
                : uptime.TotalMinutes >= 1
                    ? $"{(int)uptime.TotalMinutes} мин"
                    : "менее минуты";
            StateDetail = $"Запущено {uptimeText} назад · режим «{settings.DescribeMode()}».";
        }
        else if (status.IsBusy)
        {
            StateDetail = "Подождите завершения операции с движками.";
        }
        else
        {
            StateDetail = $"Движки остановлены · готов режим «{settings.DescribeMode()}».";
        }

        var winws = status.Services.FirstOrDefault(s => string.Equals(s.Name, "winws2", StringComparison.OrdinalIgnoreCase));
        var singBox = status.Services.FirstOrDefault(s => string.Equals(s.Name, "sing-box", StringComparison.OrdinalIgnoreCase));

        IsDesyncRunning = status.IsRunning && winws is { Health: ServiceHealth.Healthy or ServiceHealth.Degraded };
        IsTunnelRunning = status.IsRunning && singBox is { Health: ServiceHealth.Healthy or ServiceHealth.Degraded };

        DesyncStatusText = winws is not null ? EngineHealth.Word(winws.Health) : "остановлен";
        TunnelStatusText = singBox is not null ? EngineHealth.Word(singBox.Health) : "остановлен";
    }

    private async Task StartAsync()
    {
        IsBusy = true;
        StateHeadline = "Запускается…";

        try
        {
            var outcome = await _service.StartAsync();
            LastActionMessage = outcome.Message;
        }
        finally
        {
            IsBusy = false;
            Refresh();
            _onStateChanged?.Invoke();
        }
    }

    private async Task StopAsync()
    {
        IsBusy = true;
        StateHeadline = "Останавливаю…";

        try
        {
            LastActionMessage = await _service.StopAsync();
        }
        finally
        {
            IsBusy = false;
            Refresh();
            _onStateChanged?.Invoke();
        }
    }

    private async Task RestartAsync()
    {
        IsBusy = true;
        StateHeadline = "Перезапускаю…";

        try
        {
            var outcome = await _service.RestartAsync();
            LastActionMessage = outcome.Message;
        }
        finally
        {
            IsBusy = false;
            Refresh();
            _onStateChanged?.Invoke();
        }
    }

    private void NotifyCommands()
    {
        StartCommand.NotifyCanExecuteChanged();
        StopCommand.NotifyCanExecuteChanged();
        RestartCommand.NotifyCanExecuteChanged();
    }
}
