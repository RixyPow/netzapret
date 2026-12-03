using System.ComponentModel;
using System.Diagnostics;
using NetZapret.Core;

namespace NetZapret.Desktop;

internal sealed class LinuxEngineController : IEngineController, IServiceProfileUpdater
{
    private const string Unit = "netzapret.service";
    private const string ProfileUpdater = "/usr/libexec/netzapret/apply-profile.sh";

    public string PlatformName => "Linux · systemd";

    public bool CanUpdateProfile => File.Exists(ProfileUpdater);

    public async Task<EngineStatus> ReadAsync(CancellationToken token)
    {
        try
        {
            var command = await RunAsync(["show", "--all", "--property=LoadState,ActiveState,StatusText,Result,ExecMainStatus", Unit],
                TimeSpan.FromSeconds(5), token);
            var state = ParseStatus(command.Output);
            return command.Code == 0 || state.Phase is EnginePhase.Unavailable or EnginePhase.SetupRequired
                ? state
                : new EngineStatus(EnginePhase.Unavailable, CommandError(command), "—", "—");
        }
        catch (Win32Exception)
        {
            return new EngineStatus(EnginePhase.Unavailable, "Команда systemctl недоступна.", "—", "—");
        }
    }

    public async Task StartAsync(CancellationToken token)
    {
        var result = await RunAsync(["start", Unit], TimeSpan.FromSeconds(75), token);
        var status = await ReadAsync(token);
        if (result.Code != 0 && !(status.Phase == EnginePhase.Failed && status.Detail == LinuxDnsConflictException.Detail))
            throw new InvalidOperationException(CommandError(result));

        RequireStarted(status);
    }

    internal static void RequireStarted(EngineStatus status)
    {
        if (status.Phase is EnginePhase.Running or EnginePhase.Starting)
            return;

        throw new InvalidOperationException(status.Phase == EnginePhase.Stopped
            ? "Служба не запустилась. Примените профиль через мастер настройки и повторите запуск."
            : status.Detail);
    }

    public Task StopAsync(CancellationToken token) => ChangeAsync("stop", token);

    public async Task ApplyProfileAsync(string profile, CancellationToken token)
    {
        if (!CanUpdateProfile)
            throw new FileNotFoundException("В системной установке отсутствует помощник обновления профиля.");

        await using var source = File.OpenRead(profile);
        if (source.Length > 32 * 1024 * 1024)
            throw new IOException("Размер профиля превышает 32 МБ.");

        try
        {
            var result = await RunCommandAsync("/usr/bin/pkexec", [ProfileUpdater, "--stdin"],
                TimeSpan.FromMinutes(3), token, terminateOnCancellation: false, input: source);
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
            return new(EnginePhase.SetupRequired, "Установите службу по инструкции из доверенного системного комплекта.", "—", "—");

        if (loaded != "loaded")
            return new(EnginePhase.Unavailable, $"Служба недоступна в systemd ({loaded}).", "—", "—");

        return values.GetValueOrDefault("ActiveState") switch
        {
            "active" => ReadRunning(values.GetValueOrDefault("StatusText")),
            "inactive" => new(EnginePhase.Stopped, "Движки остановлены.", "Выключен", "Выключен"),
            "activating" or "reloading" => new(EnginePhase.Starting, "systemd запускает движки.", "—", "—"),
            "deactivating" => new(EnginePhase.Stopping, "systemd останавливает движки.", "—", "—"),
            "failed" => new(EnginePhase.Failed, Failure(values.GetValueOrDefault("Result"), values.GetValueOrDefault("ExecMainStatus")), "—", "—"),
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

    private static string Failure(string? result, string? exitStatus) =>
        result == "exit-code" && exitStatus == LinuxDnsConflictException.ExitStatus.ToString(System.Globalization.CultureInfo.InvariantCulture)
            ? LinuxDnsConflictException.Detail
            : string.IsNullOrEmpty(result) || result == "success"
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
        CancellationToken token, bool terminateOnCancellation = true, Stream? input = null)
    {
        token.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = input is not null,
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
            if (input is not null)
            {
                try { await input.CopyToAsync(process.StandardInput.BaseStream, deadline.Token); }
                catch (IOException) { /* The helper may reject the request and close stdin early. */ }
                finally { process.StandardInput.Close(); }
            }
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
