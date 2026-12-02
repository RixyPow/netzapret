using System.ComponentModel;
using System.Windows.Input;
using NetZapret.Core.Rules;

namespace NetZapret.Desktop;

internal sealed class DashboardViewModel : INotifyPropertyChanged
{
    private readonly IEngineController _controller;
    private readonly CancellationToken _lifetime;
    private bool _busy;
    private string? _operation;

    public DashboardViewModel(IEngineController controller, CancellationToken lifetime = default)
    {
        _controller = controller;
        _lifetime = lifetime;
        StartCommand = new AsyncCommand(StartAsync, () => !_busy && State.Phase is EnginePhase.Stopped or EnginePhase.Failed);
        StopCommand = new AsyncCommand(StopAsync, () => !_busy && State.Phase is EnginePhase.Running or EnginePhase.Degraded or EnginePhase.Starting);
        RefreshCommand = new AsyncCommand(RefreshAsync, () => !_busy);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string PlatformName => _controller.PlatformName;

    public EngineStatus State { get; private set; } = new(EnginePhase.Unknown, "Запрашиваем состояние движков.", "—", "—");

    public string StateTitle => _operation ?? State.Phase switch
    {
        EnginePhase.Running => "Движки запущены",
        EnginePhase.Degraded => "Движки требуют внимания",
        EnginePhase.Stopped => "Движки остановлены",
        EnginePhase.Starting => "Запуск движков",
        EnginePhase.Stopping => "Остановка движков",
        EnginePhase.Unavailable => "Служба недоступна",
        EnginePhase.SetupRequired => "Служба не установлена",
        EnginePhase.Failed => "Ошибка службы",
        _ => "Состояние неизвестно",
    };

    public string StateDetail => _operation is null && State.Detail.TrimEnd('.') != StateTitle ? State.Detail : "";

    public bool HasStateDetail => StateDetail.Length > 0;

    public bool IsRunning => _operation is null && State.Phase == EnginePhase.Running;

    public void ReportActionError(string message)
    {
        ActionError = message;
        Notify();
    }

    public bool HasProfileUpdater => _controller is IServiceProfileUpdater { CanUpdateProfile: true };

    public bool ShowProfileUpdate => (State.Phase is EnginePhase.Stopped or EnginePhase.Failed) && HasProfileUpdater;

    public bool CanUpdateProfile => ShowProfileUpdate && !_busy;

    public Task UpdateProfileAsync(string profile) => CanUpdateProfile && _controller is IServiceProfileUpdater updater
        ? UpdateAsync(token => updater.ApplyProfileAsync(profile, token), "Применение профиля")
        : Task.CompletedTask;

    public bool CanEditWindowsMode => !_busy && State.Phase == EnginePhase.Stopped;

    public Task SaveWindowsModeAsync(OperatingMode mode) =>
        CanEditWindowsMode && _controller is WindowsEngineController windows
            ? UpdateAsync(token => windows.SaveModeAsync(mode, token), "Сохранение режима")
            : Task.CompletedTask;

    public string ActionError { get; private set; } = "";

    public bool HasActionError => ActionError.Length > 0;

    public ICommand StartCommand { get; }

    public ICommand StopCommand { get; }

    public ICommand RefreshCommand { get; }

    public Task RefreshAsync() => UpdateAsync();

    public Task StartAsync() => StartCommand.CanExecute(null)
        ? UpdateAsync(_controller.StartAsync, "Запуск движков")
        : Task.CompletedTask;

    public Task StopAsync() => StopCommand.CanExecute(null)
        ? UpdateAsync(_controller.StopAsync, "Остановка движков")
        : Task.CompletedTask;

    internal async Task<bool> StopForExitAsync()
    {
        if (_busy)
        {
            ReportActionError("Дождитесь завершения текущего действия и повторите выход.");
            return false;
        }

        await UpdateAsync(async token =>
        {
            var state = await _controller.ReadAsync(token);
            if (state.Phase is not (EnginePhase.Stopped or EnginePhase.SetupRequired))
                await _controller.StopAsync(token);
        }, "Остановка движков перед выходом");

        if (!HasActionError && (State.Phase is EnginePhase.Stopped or EnginePhase.SetupRequired))
            return true;

        if (!HasActionError)
            ReportActionError("Не удалось подтвердить остановку движков.");
        return false;
    }

    private async Task UpdateAsync(Func<CancellationToken, Task>? action = null, string? operation = null)
    {
        if (_busy || _lifetime.IsCancellationRequested)
            return;

        _busy = true;
        _operation = operation;
        if (action is not null)
            ActionError = "";
        Notify();

        try
        {
            if (action is not null)
            {
                try { await action(_lifetime); }
                catch (Exception error) when (!_lifetime.IsCancellationRequested)
                {
                    ActionError = error.Message;
                }
            }

            if (!_lifetime.IsCancellationRequested)
                State = await _controller.ReadAsync(_lifetime);
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            State = new EngineStatus(EnginePhase.Unknown, error.Message, "—", "—");
        }
        finally
        {
            _operation = null;
            _busy = false;
            Notify();
        }
    }

    private void Notify()
    {
        // One state snapshot updates the entire screen and all action availability.
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        ((AsyncCommand)StartCommand).Update();
        ((AsyncCommand)StopCommand).Update();
        ((AsyncCommand)RefreshCommand).Update();
    }

    private sealed class AsyncCommand(Func<Task> execute, Func<bool> canExecute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter) => canExecute();

        public async void Execute(object? parameter)
        {
            if (CanExecute(parameter))
                await execute();
        }

        public void Update() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }
}
