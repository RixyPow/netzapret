using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using CommunityToolkit.Mvvm.Input;
using NetZapret.App.Services;
using NetZapret.Core;
using NetZapret.Core.Updates;
using NetZapret.Supervisor;

namespace NetZapret.App.ViewModels;

/// <summary>Строка состояния отдельной службы из <see cref="SupervisorState"/>.</summary>
public sealed class ServiceRowViewModel
{
    public ServiceRowViewModel(ServiceState state)
    {
        Name = state.Name;
        Health = state.Health;
        HealthWord = EngineHealth.Word(state.Health);
        StatusDetail = EngineHealth.Status(state);
        PidText = state.ProcessId is { } pid ? $"PID {pid}" : "—";
        RestartsText = state.RestartCount > 0 ? $"Перезапусков: {state.RestartCount}" : "Без перезапусков";
    }

    public string Name { get; }

    public ServiceHealth Health { get; }

    public string HealthWord { get; }

    public string StatusDetail { get; }

    public string PidText { get; }

    public string RestartsText { get; }

    public bool IsHealthy => Health == ServiceHealth.Healthy;

    public bool IsDegraded => Health == ServiceHealth.Degraded;

    public bool IsFaulted => Health is ServiceHealth.Dead or ServiceHealth.Faulted;
}

/// <summary>
/// ViewModel раздела «Диагностика»: сведения об ОС, среде .NET 10, рабочих каталогах
/// <see cref="AppPaths"/> и живом состоянии служб супервизора.
/// </summary>
public sealed class DiagnosticsViewModel : PageViewModelBase
{
    private readonly IEngineAppService _service;

    private bool _isSupervisorRunning;
    private string _supervisorSummary = "Супервизор не запущен";
    private string _programDirectory = string.Empty;
    private string _configDirectory = string.Empty;
    private string _runtimeDirectory = string.Empty;
    private string _logsDirectory = string.Empty;

    public DiagnosticsViewModel(IEngineAppService service)
    {
        _service = service;
        RefreshCommand = new RelayCommand(Refresh);

        Refresh();
    }

    public override string PageTitle => "Диагностика";

    public string AppVersion => UpdateCheck.Current;

    public string DotNetVersion => RuntimeInformation.FrameworkDescription;

    public string OsDescription => RuntimeInformation.OSDescription;

    public string Architecture => RuntimeInformation.ProcessArchitecture.ToString();

    public string ProgramDirectory
    {
        get => _programDirectory;
        private set => SetProperty(ref _programDirectory, value);
    }

    public string ConfigDirectory
    {
        get => _configDirectory;
        private set => SetProperty(ref _configDirectory, value);
    }

    public string RuntimeDirectory
    {
        get => _runtimeDirectory;
        private set => SetProperty(ref _runtimeDirectory, value);
    }

    public string LogsDirectory
    {
        get => _logsDirectory;
        private set => SetProperty(ref _logsDirectory, value);
    }

    public bool IsSupervisorRunning
    {
        get => _isSupervisorRunning;
        private set => SetProperty(ref _isSupervisorRunning, value);
    }

    public string SupervisorSummary
    {
        get => _supervisorSummary;
        private set => SetProperty(ref _supervisorSummary, value);
    }

    public ObservableCollection<ServiceRowViewModel> Services { get; } = [];

    public bool HasServices => Services.Count > 0;

    public IRelayCommand RefreshCommand { get; }

    public override void Refresh()
    {
        ProgramDirectory = Path.GetFullPath(AppPaths.ProgramDirectory);
        ConfigDirectory = Path.GetFullPath(AppPaths.ConfigPath());
        RuntimeDirectory = Path.GetFullPath(AppPaths.RuntimePath());
        LogsDirectory = Path.GetFullPath(AppPaths.LogPath());

        var status = _service.GetStatus();
        IsSupervisorRunning = status.IsRunning;

        Services.Clear();
        foreach (var svc in status.Services)
            Services.Add(new ServiceRowViewModel(svc));

        OnPropertyChanged(nameof(HasServices));

        SupervisorSummary = status.IsRunning
            ? $"Активен · служб под присмотром: {status.Services.Count}"
            : status.Services.Count > 0
                ? $"Не активен · последняя сводка: {status.Services.Count} служб"
                : "Супервизор не запущен — службы остановлены.";
    }
}
