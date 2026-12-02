using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Desktop;

internal sealed class WindowsEngineController(string installation) : IEngineController
{
    private const string LegacyProcess = "NetZapret";
    private const string Inactive = "Не запущен";
    private const int SharingViolation = 32;
    private const int ElevationCancelled = 1223;

    private readonly string _executable = Path.Combine(installation, LegacyProcess + ".exe");
    private readonly string _statePath = Path.Combine(installation, "runtime", "supervisor.state.json");
    private readonly string _lockPath = Path.Combine(installation, "runtime", "supervisor.lock");

    public string PlatformName => "Windows";

    internal string Installation => installation;

    public Task OpenOriginalAsync(CancellationToken token)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException();

        return Task.Run(() =>
        {
            if (!File.Exists(_executable))
                throw new FileNotFoundException("В папке установки нет NetZapret.exe.");

            using var process = Process.Start(new ProcessStartInfo(_executable)
            {
                WorkingDirectory = installation,
                UseShellExecute = true,
            });
        }, token);
    }

    private string SettingsPath => Path.Combine(installation, AppSettings.DefaultPath);

    public Task<OperatingMode?> ReadModeAsync(CancellationToken token) => Task.Run<OperatingMode?>(() =>
    {
        var settings = AppSettings.TryLoad(SettingsPath, out var result);
        return result == AppSettings.ReadResult.Unreadable ? null : settings.Engines.Mode;
    }, token);

    public Task SaveModeAsync(OperatingMode mode, CancellationToken token) => Task.Run(async () =>
    {
        if (!File.Exists(_executable))
            throw new FileNotFoundException("В папке установки нет NetZapret.exe.");

        if ((await ReadAsync(token)).Phase != EnginePhase.Stopped)
            throw new InvalidOperationException("Остановите Windows-движки перед изменением режима.");

        var settings = AppSettings.TryLoad(SettingsPath, out var result);
        if (result == AppSettings.ReadResult.Unreadable)
            throw new IOException("Не удалось прочитать текущие настройки NetZapret.");

        token.ThrowIfCancellationRequested();
        ApplyMode(settings, mode).Save(SettingsPath);
    }, token);

    internal static AppSettings ApplyMode(AppSettings settings, OperatingMode mode) =>
        settings.With(EngineChoice.FromMode(mode));

    public async Task<EngineStatus> ReadAsync(CancellationToken token)
    {
        if (!File.Exists(_executable))
            return new(EnginePhase.Unavailable, "Укажите папку установки с NetZapret.exe.", "—", "—");

        try
        {
            var status = await ReadSnapshotAsync(token);
            if (status.Phase == EnginePhase.Stopped && await SupervisorIsStartingAsync(token))
                return new(EnginePhase.Starting, "Супервизор запускает движки.", "—", "—");

            return status;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or Win32Exception)
        {
            return new(EnginePhase.Unknown, "Не удалось прочитать состояние супервизора.", "—", "—");
        }
    }

    public Task StartAsync(CancellationToken token) => RunAsync("--start", token);

    public Task StopAsync(CancellationToken token) => RunAsync("--stop", token);

    public async Task ApplyRoutesAsync(string yaml, CancellationToken token)
    {
        var payload = DesktopWindowsRoutes.Encode(yaml);
        if ((await ReadAsync(token)).Phase != EnginePhase.Stopped)
            throw new InvalidOperationException("Остановите Windows-движки перед применением маршрутов.");

        await RunAsync(DesktopWindowsRoutes.Switch, token, payload);
    }

    internal static EngineStatus ParseState(string json, Func<int, SupervisorProcess?> inspect) =>
        Describe(JsonSerializer.Deserialize<SupervisorSnapshot>(json), inspect);

    internal readonly record struct SupervisorProcess(string Name, DateTimeOffset StartedAt);

    private async Task<EngineStatus> ReadSnapshotAsync(CancellationToken token)
    {
        try
        {
            // The legacy supervisor replaces its snapshot while the desktop reads it.
            await using var stream = new FileStream(_statePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            var snapshot = await JsonSerializer.DeserializeAsync<SupervisorSnapshot>(stream, cancellationToken: token);
            return Describe(snapshot, InspectProcess);
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(EnginePhase.Stopped, "Движки остановлены.", Inactive, Inactive);
        }
    }

    private async Task<bool> SupervisorIsStartingAsync(CancellationToken token)
    {
        try
        {
            // A read probe that denies write sharing detects the held Windows lock
            // without requesting write access to the installation directory.
            using var probe = new FileStream(_lockPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (IOException error) when ((error.HResult & 0xffff) == SharingViolation)
        {
            await using var file = new FileStream(_lockPath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.Asynchronous);
            using var reader = new StreamReader(file);
            var value = await reader.ReadToEndAsync(token);
            // The upstream holder first truncates the file and then writes its PID.
            return !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out int pid)
                || InspectProcess(pid) is { } holder
                    && string.Equals(holder.Name, LegacyProcess, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static EngineStatus Describe(SupervisorSnapshot? snapshot, Func<int, SupervisorProcess?> inspect)
    {
        if (snapshot is null || snapshot.SupervisorProcessId <= 0 || snapshot.StartedAt == default || snapshot.Services is null)
            return new(EnginePhase.Unknown, "Снимок состояния супервизора неполон.", "—", "—");

        // StartedAt is the moment the upstream supervisor was created, after the
        // owning process was started. A newer process cannot own this snapshot.
        if (inspect(snapshot.SupervisorProcessId) is not { } process
            || !string.Equals(process.Name, LegacyProcess, StringComparison.OrdinalIgnoreCase)
            || process.StartedAt > snapshot.StartedAt)
            return new(EnginePhase.Stopped, "Снимок относится к завершившемуся супервизору.", Inactive, Inactive);

        var tunnel = snapshot.Services.FirstOrDefault(state => state.Name == "sing-box");
        var dns = snapshot.Services.FirstOrDefault(state => state.Name == "DNS");
        var desync = snapshot.Services.FirstOrDefault(state => state.Name == "winws2");
        var tunnelText = tunnel is not null ? HealthText(tunnel.Health) : dns?.Health switch
        {
            null => Inactive,
            ServiceHealth.Healthy => "Только DNS",
            var health => $"Только DNS · {HealthText(health.Value)}",
        };

        var engines = new[] { tunnel, dns, desync };
        bool running = engines.Any(engine => engine?.Health is ServiceHealth.Healthy or ServiceHealth.Degraded);
        bool healthy = engines.Any(engine => engine?.Health == ServiceHealth.Healthy)
            && engines.All(engine => engine is null || engine.Health == ServiceHealth.Healthy);
        var description = healthy ? "Супервизор и выбранные движки работают."
            : running ? "Проверьте состояние движков."
            : "Супервизор не поднял движки.";

        return new(healthy ? EnginePhase.Running : EnginePhase.Degraded, description, tunnelText,
            desync is null ? Inactive : HealthText(desync.Health));
    }

    private static string HealthText(ServiceHealth health) => health switch
    {
        ServiceHealth.Stopped => Inactive,
        ServiceHealth.Healthy => "Работает",
        ServiceHealth.Degraded => "Проверка не пройдена",
        ServiceHealth.Dead => "Процесс завершился",
        ServiceHealth.Faulted => "Запуск не удался",
        _ => "Нет данных",
    };

    private static SupervisorProcess? InspectProcess(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : new(process.ProcessName, process.StartTime);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return null;
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 6 or 87)
        {
            // The process exited between opening its handle and reading its details.
            return null;
        }
    }

    private async Task RunAsync(string option, CancellationToken token, string? value = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Управление этим супервизором доступно на Windows.");

        if (!File.Exists(_executable))
            throw new FileNotFoundException("В папке установки нет NetZapret.exe.", _executable);

        try
        {
            // ShellExecute can block while the user responds to the elevation prompt.
            var startInfo = new ProcessStartInfo
            {
                FileName = _executable,
                WorkingDirectory = installation,
                UseShellExecute = true,
                Verb = "runas",
            };
            startInfo.ArgumentList.Add(option);
            if (value is not null)
                startInfo.ArgumentList.Add(value);

            using var process = await Task.Run(() => Process.Start(startInfo), token)
                ?? throw new IOException("Не удалось запустить NetZapret.exe.");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromMinutes(3));
            try
            {
                await process.WaitForExitAsync(deadline.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException("Windows-версия не ответила за три минуты. Состояние будет проверено повторно.");
            }

            if (process.ExitCode != 0)
            {
                var message = option == DesktopWindowsRoutes.Switch ? process.ExitCode switch
                {
                    DesktopWindowsRoutes.InvalidRequest => "Windows не приняла запрос маршрутов. Проверьте версию Windows-приложения и журнал.",
                    DesktopWindowsRoutes.EnginesRunning => "Остановите Windows-движки перед применением маршрутов.",
                    DesktopWindowsRoutes.UnsupportedMode => "Проверьте режим Windows: правила VPN требуют туннеля, правила Zapret — рабочего пресета.",
                    _ => null,
                } : null;
                throw new IOException(message
                    ?? $"NetZapret.exe завершился с кодом {process.ExitCode}. Подробности в журнале Windows-версии.");
            }
        }
        catch (Win32Exception error) when (error.NativeErrorCode == ElevationCancelled)
        {
            throw new IOException("Запрос прав администратора отменён.", error);
        }
    }

    private sealed record SupervisorSnapshot(int SupervisorProcessId, DateTimeOffset StartedAt, ServiceSnapshot[]? Services);

    private sealed record ServiceSnapshot(string Name, ServiceHealth Health);

    // Numeric JSON values of NetZapret.Supervisor.ServiceHealth.
    private enum ServiceHealth
    {
        Stopped = 0,
        Healthy = 1,
        Degraded = 2,
        Dead = 3,
        Faulted = 4,
    }
}
