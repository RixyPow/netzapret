using System.Runtime.InteropServices;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Ipc;
using NetZapret.Core.Updates;

namespace NetZapret.Supervisor;

/// <summary>
/// Обработчик IPC-команд демона <c>netzapretd</c>: связывает протокол <see cref="DaemonIpcServer"/>
/// с <see cref="SupervisorState"/>, <see cref="AppSettings"/> и <see cref="EngineControl"/>.
/// Вынесен в библиотеку, чтобы покрываться тестами без запуска реального процесса демона.
/// </summary>
public sealed class DaemonRequestDispatcher
{
    private readonly Action? _onShutdown;
    private readonly Func<SupervisorState?> _readState;
    private readonly Func<AppSettings> _readSettings;
    private readonly Func<string, CancellationToken, Task<EngineOutcome>> _start;
    private readonly Func<string, bool, CancellationToken, Task<string>> _stop;
    private readonly Func<string, CancellationToken, Task<EngineOutcome>> _restart;
    private readonly string _version;
    private readonly string _platform;

    public DaemonRequestDispatcher(
        Action? onShutdown = null,
        Func<SupervisorState?>? readState = null,
        Func<AppSettings>? readSettings = null,
        Func<string, CancellationToken, Task<EngineOutcome>>? start = null,
        Func<string, bool, CancellationToken, Task<string>>? stop = null,
        Func<string, CancellationToken, Task<EngineOutcome>>? restart = null,
        string? version = null,
        string? platform = null)
    {
        _onShutdown = onShutdown;
        _readState = readState ?? (() => SupervisorState.Load(SupervisorState.DefaultPath));
        _readSettings = readSettings ?? (() => AppSettings.Load(AppSettings.DefaultPath));
        _start = start ?? EngineControl.StartAsync;
        _stop = stop ?? ((who, unloadDriver, ct) => EngineControl.StopAsync(who, ct, unloadDriver));
        _restart = restart ?? ((who, ct) => EngineControl.RestartAsync(who, ct));
        _version = string.IsNullOrWhiteSpace(version) ? UpdateCheck.Current : version;
        _platform = string.IsNullOrWhiteSpace(platform) ? CurrentPlatform() : platform;
    }

    /// <summary>Разбирает метод запроса и возвращает сформированный ответ IPC.</summary>
    public async Task<DaemonResponse> HandleAsync(DaemonRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var id = request.Id ?? string.Empty;
        var method = request.Method?.Trim().ToLowerInvariant();

        if (string.IsNullOrEmpty(method))
            return DaemonProtocol.Failure(id, "Не указан метод запроса.");

        try
        {
            return method switch
            {
                DaemonMethods.Ping => HandlePing(id),
                DaemonMethods.Status => HandleStatus(id),
                DaemonMethods.Start => await HandleStartAsync(id, request.Params, cancellationToken).ConfigureAwait(false),
                DaemonMethods.Stop => await HandleStopAsync(id, request.Params, cancellationToken).ConfigureAwait(false),
                DaemonMethods.Restart => await HandleRestartAsync(id, request.Params, cancellationToken).ConfigureAwait(false),
                DaemonMethods.Shutdown => HandleShutdown(id),
                _ => DaemonProtocol.Failure(id, $"Неизвестный метод: {request.Method}"),
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return DaemonProtocol.Failure(id, "Операция отменена: демон завершает работу.");
        }
        catch (Exception ex)
        {
            // Прогоняем текст исключения через фильтр секретов, чтобы по IPC не утекли ключи и ссылки подписок.
            return DaemonProtocol.Failure(id, LogSecrets.Scrub(ex.GetBaseException().Message));
        }
    }

    private DaemonResponse HandlePing(string id) =>
        DaemonProtocol.Success(
            id,
            new DaemonPingResult(
                Version: _version,
                ProcessId: Environment.ProcessId,
                Platform: _platform,
                ProtocolVersion: DaemonProtocol.ProtocolVersion));

    private DaemonResponse HandleStatus(string id)
    {
        var settings = _readSettings();
        var state = _readState();

        bool alive = state is not null && state.IsSupervisorAlive();
        bool running = alive && EngineHealth.Running(state);

        // Отдаём службы живого супервизора даже если часть из них не здорова,
        // чтобы клиент сразу видел, какая служба упала и с какой ошибкой.
        var services = alive && state is not null
            ? state.Services
                .Select(s => new DaemonServiceStatus(
                    Name: s.Name,
                    Health: s.Health.ToString(),
                    ProcessId: s.ProcessId,
                    Remark: s.Remark is null ? null : LogSecrets.Scrub(s.Remark),
                    LastError: s.LastError is null ? null : LogSecrets.Scrub(s.LastError)))
                .ToArray()
            : Array.Empty<DaemonServiceStatus>();

        var status = new DaemonStatusResult(
            Running: running,
            SupervisorPid: alive && state is not null ? state.SupervisorProcessId : null,
            Mode: settings.DescribeMode(),
            PresetName: settings.PresetName,
            Services: services);

        return DaemonProtocol.Success(id, status);
    }

    private async Task<DaemonResponse> HandleStartAsync(string id, JsonElement? parameters, CancellationToken ct)
    {
        var (who, _) = ReadEngineParams(parameters);
        var outcome = await _start(who, ct).ConfigureAwait(false);
        return ActionResponse(id, outcome.Ok, LogSecrets.Scrub(outcome.Message));
    }

    private async Task<DaemonResponse> HandleStopAsync(string id, JsonElement? parameters, CancellationToken ct)
    {
        var (who, unloadDriver) = ReadEngineParams(parameters);
        var message = await _stop(who, unloadDriver, ct).ConfigureAwait(false);
        return ActionResponse(id, ok: true, LogSecrets.Scrub(message));
    }

    private async Task<DaemonResponse> HandleRestartAsync(string id, JsonElement? parameters, CancellationToken ct)
    {
        var (who, _) = ReadEngineParams(parameters);
        var outcome = await _restart(who, ct).ConfigureAwait(false);
        return ActionResponse(id, outcome.Ok, LogSecrets.Scrub(outcome.Message));
    }

    private DaemonResponse HandleShutdown(string id)
    {
        if (_onShutdown is null)
            return DaemonProtocol.Failure(id, "Завершение демона не поддерживается в этом контексте.");

        // Сигнал остановки подаётся асинхронно, чтобы текущий ответ успел уйти в сокет
        // до того, как хост начнёт закрывать слушатель.
        _ = Task.Run(() =>
        {
            try { _onShutdown(); }
            catch (Exception) { }
        });

        return ActionResponse(id, ok: true, "Демон завершает работу.");
    }

    private static DaemonResponse ActionResponse(string id, bool ok, string message)
    {
        var action = new DaemonActionResult(ok, message);
        return new DaemonResponse(
            id,
            ok,
            JsonSerializer.SerializeToElement(action, DaemonProtocol.JsonOptions),
            ok ? null : message);
    }

    private static (string Who, bool UnloadDriver) ReadEngineParams(JsonElement? parameters)
    {
        string who = "ipc";
        bool unloadDriver = true;

        if (parameters is { ValueKind: JsonValueKind.Object } obj)
        {
            if (obj.TryGetProperty("who", out var whoProp)
                && whoProp.ValueKind == JsonValueKind.String
                && whoProp.GetString() is { } rawWho
                && !string.IsNullOrWhiteSpace(rawWho))
            {
                who = rawWho.Trim();
            }

            if (obj.TryGetProperty("unloadDriver", out var unloadProp)
                && unloadProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                unloadDriver = unloadProp.GetBoolean();
            }
        }

        return (who, unloadDriver);
    }

    /// <summary>Короткий идентификатор ОС и архитектуры для ответа <c>ping</c> (например, <c>linux-x64</c>).</summary>
    internal static string CurrentPlatform()
    {
        var os = OperatingSystem.IsWindows()
            ? "windows"
            : OperatingSystem.IsLinux()
                ? "linux"
                : OperatingSystem.IsMacOS()
                    ? "macos"
                    : OperatingSystem.IsAndroid()
                        ? "android"
                        : "other";

        return $"{os}-{RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant()}";
    }
}
