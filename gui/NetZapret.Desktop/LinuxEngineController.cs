using System.ComponentModel;
using System.Diagnostics;

namespace NetZapret.Desktop;

internal sealed class LinuxEngineController : IEngineController, IServiceInstaller, IServiceProfileUpdater
{
    private const string Unit = "netzapret.service";
    private static readonly string Installer = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "systemd", "install.sh"));

    public string PlatformName => "Linux · systemd";

    private static readonly string ProfileUpdater = Path.Combine(Path.GetDirectoryName(Installer)!, "apply-profile.sh");

    public bool CanInstall => File.Exists(Installer);

    public bool CanUpdateProfile => File.Exists(ProfileUpdater);

    public async Task<EngineStatus> ReadAsync(CancellationToken token)
    {
        try
        {
            var command = await RunAsync(["show", "--all", "--property=LoadState,ActiveState,StatusText,Result", Unit],
                TimeSpan.FromSeconds(5), token);
            var state = ParseStatus(command.Output);
            if (state.Phase == EnginePhase.SetupRequired && !CanInstall)
                return state with { Detail = "Служба netzapret.service не установлена. Откройте полный Linux-комплект для установки." };

            return command.Code == 0 || state.Phase is EnginePhase.Unavailable or EnginePhase.SetupRequired
                ? state
                : new EngineStatus(EnginePhase.Unavailable, CommandError(command), "—", "—");
        }
        catch (Win32Exception)
        {
            return new EngineStatus(EnginePhase.Unavailable, "Команда systemctl недоступна.", "—", "—");
        }
    }

    public Task StartAsync(CancellationToken token) => ChangeAsync("start", token);

    public Task StopAsync(CancellationToken token) => ChangeAsync("stop", token);

    public Task InstallAsync(string profile, CancellationToken token) =>
        UpdateSystemProfileAsync(Installer, profile, token);

    public Task ApplyProfileAsync(string profile, CancellationToken token) =>
        UpdateSystemProfileAsync(ProfileUpdater, profile, token);

    private static async Task UpdateSystemProfileAsync(string script, string profile, CancellationToken token)
    {
        if (!File.Exists(script))
            throw new FileNotFoundException("В Linux-комплекте нет нужного установочного сценария.");

        try
        {
            var result = await RunCommandAsync("pkexec", ["/usr/bin/bash", script, Path.GetFullPath(profile)],
                TimeSpan.FromMinutes(3), token, terminateOnCancellation: false);
            if (result.Code == 126)
                throw new InvalidOperationException("Действие отменено.");
            if (result.Code != 0)
                throw new InvalidOperationException(CommandError(result, "Настройка службы"));
        }
        catch (Win32Exception)
        {
            throw new InvalidOperationException("Для настройки службы требуется pkexec или запуск сценария через sudo.");
        }
    }

    internal static EngineStatus ParseStatus(string output)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf('=');
            if (separator > 0)
                values[line[..separator]] = line[(separator + 1)..].TrimEnd('\r');
        }

        if (!values.TryGetValue("LoadState", out var loaded))
            return new(EnginePhase.Unknown, "systemd не вернул состояние службы.", "—", "—");

        if (loaded == "not-found")
            return new(EnginePhase.SetupRequired, "Сохраните Linux-профиль в разделе VPN или «Десинк», затем выберите его при установке службы.", "—", "—");

        if (loaded != "loaded")
            return new(EnginePhase.Unavailable, $"Служба недоступна в systemd ({loaded}).", "—", "—");

        return values.GetValueOrDefault("ActiveState") switch
        {
            "active" => ReadRunning(values.GetValueOrDefault("StatusText")),
            "inactive" => new(EnginePhase.Stopped, "Движки остановлены.", "Выключен", "Выключен"),
            "activating" or "reloading" => new(EnginePhase.Starting, "systemd запускает движки.", "—", "—"),
            "deactivating" => new(EnginePhase.Stopping, "systemd останавливает движки.", "—", "—"),
            "failed" => new(EnginePhase.Failed, Failure(values.GetValueOrDefault("Result")), "—", "—"),
            _ => new(EnginePhase.Unknown, "Не удалось определить состояние службы.", "—", "—"),
        };
    }

    private static EngineStatus ReadRunning(string? status)
    {
        if (status?.Split(' ', StringSplitOptions.RemoveEmptyEntries) is ["netzapret:", var tunnel, var desync]
            && tunnel is "tunnel=0" or "tunnel=1" && desync is "desync=0" or "desync=1")
            return new(EnginePhase.Running, "Служба подтвердила готовность движков.",
                tunnel == "tunnel=1" ? "Работает" : "Выключен",
                desync == "desync=1" ? "Работает" : "Выключен");

        return new(EnginePhase.Running, "Служба активна. Состояние отдельных движков недоступно.", "—", "—");
    }

    private static string Failure(string? result) =>
        string.IsNullOrEmpty(result) || result == "success"
            ? "Служба завершилась с ошибкой. Подробности в журнале systemd."
            : $"Служба завершилась с ошибкой ({result}). Подробности в журнале systemd.";

    private static async Task ChangeAsync(string action, CancellationToken token)
    {
        var result = await RunAsync([action, Unit], TimeSpan.FromSeconds(75), token);
        if (result.Code != 0)
            throw new InvalidOperationException(CommandError(result));
    }

    private static string CommandError(SystemctlResult result, string command = "systemctl") =>
        string.IsNullOrWhiteSpace(result.Error) ? $"{command} завершился с кодом {result.Code}." : result.Error.Trim();

    private static Task<SystemctlResult> RunAsync(string[] arguments, TimeSpan timeout, CancellationToken token) =>
        RunCommandAsync("systemctl", ["--no-pager", .. arguments], timeout, token);

    private static async Task<SystemctlResult> RunCommandAsync(string executable, string[] arguments, TimeSpan timeout,
        CancellationToken token, bool terminateOnCancellation = true)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        using var process = Process.Start(start) ?? throw new IOException($"Не удалось запустить {executable}.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout);
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            return new SystemctlResult(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException)
        {
            if (terminateOnCancellation)
            {
                try { if (!process.HasExited) process.Kill(); }
                catch (InvalidOperationException) when (process.HasExited) { }
                await process.WaitForExitAsync(CancellationToken.None);
            }
            token.ThrowIfCancellationRequested();
            throw new TimeoutException($"{executable} не ответил вовремя. Состояние службы будет проверено повторно.");
        }
    }

    private sealed record SystemctlResult(int Code, string Output, string Error);
}
