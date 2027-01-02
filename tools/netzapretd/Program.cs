using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Ipc;
using NetZapret.Core.Updates;
using NetZapret.Platform.Linux;
using NetZapret.Supervisor;
using NetZapret.Zapret;

// Фоновый демон NetZapret поверх Unix Domain Socket.
// Единая точка управления движками для CLI и графического интерфейса без привязки к WPF/Win32.

try
{
    Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (IOException)
{
    // В фоновом сервисе без присоединённой консоли смена кодировки вывода может быть недоступна.
}

// EngineControl запускает дочерний супервизор через EngineHostHooks.SupervisorExecutablePath
// с ключами --supervisor / --stop, поэтому netzapretd обслуживает обе роли сам.
if (args.Contains(SupervisorHost.Switch, StringComparer.Ordinal))
{
    ConfigurePaths(portable: args.Contains("--portable", StringComparer.Ordinal)
        || IsPortableEnvEnabled());
    SupervisorJournal.Attach();
    return await SupervisorHost.RunAsync(args, SupervisorStop.Listen());
}

if (args.Contains(SupervisorHost.StopSwitch, StringComparer.Ordinal))
{
    ConfigurePaths(portable: args.Contains("--portable", StringComparer.Ordinal)
        || IsPortableEnvEnabled());
    SupervisorJournal.Attach();
    var outcome = await SupervisorHost.StopAsync(CancellationToken.None);
    Console.WriteLine(outcome);
    return 0;
}

bool portable = IsPortableEnvEnabled();
bool checkLinux = false;
string? checkPreset = null;
string? socketPath = null;
int? socketModeOctal = null;

for (int i = 0; i < args.Length; i++)
{
    var arg = args[i];

    switch (arg)
    {
        case "--help":
        case "-h":
            PrintHelp();
            return 0;

        case "--version":
        case "-v":
            Console.WriteLine($"netzapretd {UpdateCheck.Current}");
            return 0;

        case "--portable":
            portable = true;
            break;

        case "--check-linux":
            checkLinux = true;
            break;

        case "--preset":
            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
            {
                Console.Error.WriteLine("Ключу --preset требуется имя пресета.");
                return 2;
            }

            checkPreset = args[++i];
            break;

        case "--socket":
            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
            {
                Console.Error.WriteLine("Ключу --socket требуется путь к файлу сокета.");
                return 2;
            }

            socketPath = args[++i];
            break;

        case "--socket-mode":
            if (i + 1 >= args.Length || !TryParseOctalMode(args[i + 1], out int parsedMode))
            {
                Console.Error.WriteLine("Ключу --socket-mode требуется восьмеричный режим доступа (например, 0660).");
                return 2;
            }

            socketModeOctal = parsedMode;
            i++;
            break;

        default:
            if (arg.StartsWith("--socket=", StringComparison.Ordinal))
            {
                var value = arg["--socket=".Length..];
                if (string.IsNullOrWhiteSpace(value))
                {
                    Console.Error.WriteLine("Ключу --socket требуется непустой путь к файлу сокета.");
                    return 2;
                }

                socketPath = value;
                break;
            }

            if (arg.StartsWith("--socket-mode=", StringComparison.Ordinal))
            {
                var value = arg["--socket-mode=".Length..];
                if (!TryParseOctalMode(value, out int eqMode))
                {
                    Console.Error.WriteLine("Ключу --socket-mode требуется восьмеричный режим доступа (например, 0660).");
                    return 2;
                }

                socketModeOctal = eqMode;
                break;
            }

            if (arg.StartsWith("--preset=", StringComparison.Ordinal))
            {
                checkPreset = arg["--preset=".Length..].Trim();
                break;
            }

            Console.Error.WriteLine($"Неизвестный аргумент: {arg}");
            Console.Error.WriteLine("Запустите «netzapretd --help» для списка доступных ключей.");
            return 2;
    }
}

ConfigurePaths(portable);

if (checkLinux)
    return await RunLinuxSelfCheckAsync(checkPreset);

var lifetime = new DaemonLifetime();
SupervisorJournal.Attach();
EngineHostHooks.IsHostExiting = () => lifetime.IsExiting;
EngineHostHooks.SupervisorExecutablePath = ResolveSupervisorExecutablePath;

// SupervisorStop.Listen() перехватывает SIGTERM/SIGINT на Linux и именованное событие на Windows;
// связываем его с локальным токеном, чтобы одинаково реагировать и на Ctrl+C, и на команду IPC shutdown.
var stopToken = SupervisorStop.Listen();
using var daemonCts = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
using var stopMark = stopToken.Register(() => lifetime.MarkExiting());

void RequestShutdown(string reason)
{
    if (lifetime.TryBeginShutdown())
        SupervisorJournal.Write("демон", $"получен запрос на завершение ({reason})");

    try { daemonCts.Cancel(); }
    catch (ObjectDisposedException) { }
}

ConsoleCancelEventHandler onCancelKey = (_, e) =>
{
    // Первое нажатие Ctrl+C инициирует мягкий выход с очисткой сокета и движков, второе — немедленный.
    if (lifetime.TryClaimFirstCancelKey())
    {
        e.Cancel = true;
        RequestShutdown("Ctrl+C");
    }
};
Console.CancelKeyPress += onCancelKey;

try
{
    var resolvedSocket = string.IsNullOrWhiteSpace(socketPath)
        ? DaemonProtocol.DefaultSocketPath
        : socketPath;

    var dispatcher = new DaemonRequestDispatcher(onShutdown: () => RequestShutdown("IPC shutdown"));

    await using var server = new DaemonIpcServer(
        resolvedSocket,
        dispatcher.HandleAsync,
        onLog: message => SupervisorJournal.Write("демон", message));

    await server.StartAsync(daemonCts.Token);
    ApplyLinuxSocketPermissions(server.SocketPath, socketModeOctal ?? 0x1B0 /* 0660 */);

    SupervisorJournal.Write("демон", $"запущен (PID {Environment.ProcessId}), сокет: {server.SocketPath}");
    Console.WriteLine($"netzapretd {UpdateCheck.Current} слушает {server.SocketPath}");

    try
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, daemonCts.Token);
    }
    catch (OperationCanceledException)
    {
    }

    // При штатной остановке демона гасим поднятый супервизор и снимаем таблицы nftables,
    // чтобы Ctrl+C или systemctl stop не оставляли осиротевших движков и правил фаервола.
    if (SupervisorHost.IsRunning() || OperatingSystem.IsLinux())
    {
        try
        {
            var stopped = await SupervisorHost.StopAsync(CancellationToken.None, unloadDriver: true);
            SupervisorJournal.Write("демон", "остановка движков при выходе: " + stopped);
        }
        catch (Exception ex)
        {
            SupervisorJournal.Write("демон", "ошибка остановки движков при выходе: " + LogSecrets.Scrub(ex.GetBaseException().Message));
        }
    }

    SupervisorJournal.Write("демон", "завершил работу");
    return 0;
}
catch (Exception ex)
{
    var message = LogSecrets.Scrub(ex.GetBaseException().Message);
    SupervisorJournal.Write("демон", "аварийное завершение: " + message);
    Console.Error.WriteLine("ошибка: " + message);
    return 1;
}
finally
{
    lifetime.MarkExiting();
    Console.CancelKeyPress -= onCancelKey;
}

static string? ResolveSupervisorExecutablePath()
{
    var current = Environment.ProcessPath;
    if (!string.IsNullOrWhiteSpace(current))
    {
        var name = Path.GetFileNameWithoutExtension(current);
        if (!string.Equals(name, "dotnet", StringComparison.OrdinalIgnoreCase))
            return current;
    }

    // Если демон запустили через «dotnet netzapretd.dll», дочерний --supervisor
    // обязан стартовать нативный apphost netzapretd рядом с dll, а не «dotnet --supervisor».
    var apphostName = OperatingSystem.IsWindows() ? "netzapretd.exe" : "netzapretd";
    var candidate = Path.Combine(AppContext.BaseDirectory, apphostName);
    return File.Exists(candidate) ? candidate : current;
}

static bool IsPortableEnvEnabled()
{
    var raw = Environment.GetEnvironmentVariable(LinuxPaths.PortableEnvVar);
    return !string.IsNullOrWhiteSpace(raw)
        && raw.Trim().ToLowerInvariant() is "1" or "true" or "yes" or "on";
}

static bool TryParseOctalMode(string? text, out int mode)
{
    mode = 0;
    if (string.IsNullOrWhiteSpace(text))
        return false;

    var trimmed = text.Trim();
    if (trimmed.Length is 0 or > 4)
        return false;

    foreach (char c in trimmed)
    {
        if (c is < '0' or > '7')
            return false;
    }

    try
    {
        int parsed = Convert.ToInt32(trimmed, 8);
        if (parsed is < 0 or > 0x1FF)
            return false;

        mode = parsed;
        return true;
    }
    catch (Exception)
    {
        return false;
    }
}

static void ApplyLinuxSocketPermissions(string socketPath, int modeOctal)
{
    if (!OperatingSystem.IsLinux())
        return;

    try
    {
        File.SetUnixFileMode(socketPath, (UnixFileMode)modeOctal);
    }
    catch (Exception ex)
    {
        SupervisorJournal.Write("демон", $"не удалось выставить права 0{Convert.ToString(modeOctal, 8)} на сокет: {ex.GetBaseException().Message}");
    }
}

static void ConfigurePaths(bool portable)
{
    // На Windows и при явном --portable используем переносную раскладку относительно корня установки.
    if (portable || !OperatingSystem.IsLinux())
    {
        InstallRoot.MoveTo();
        if (OperatingSystem.IsLinux())
        {
            var root = Directory.GetCurrentDirectory();
            // Пробрасываем переносной режим и корень в дочерний процесс --supervisor.
            Environment.SetEnvironmentVariable(LinuxPaths.PortableEnvVar, "1");
            Environment.SetEnvironmentVariable(LinuxPaths.ProgramDirEnvVar, root);
            LinuxPaths.Apply(portableRoot: root);
            LinuxPlatform.Register();
        }

        return;
    }

    // На Linux при наличии локальной переносной папки рядом с бинарником работаем из неё,
    // а в пакетной установке без локального config/rules.yaml переходим на стандартную FHS-раскладку.
    if (InstallRoot.Find(Directory.GetCurrentDirectory(), AppPaths.ProgramDirectory) is { } localRoot)
    {
        Directory.SetCurrentDirectory(localRoot);
        Environment.SetEnvironmentVariable(LinuxPaths.PortableEnvVar, "1");
        Environment.SetEnvironmentVariable(LinuxPaths.ProgramDirEnvVar, localRoot);
        LinuxPaths.Apply(portableRoot: localRoot);
    }
    else
    {
        LinuxPaths.Apply();
    }

    LinuxPlatform.Register();
}

static async Task<int> RunLinuxSelfCheckAsync(string? presetName)
{
    int issues = 0;

    Console.WriteLine($"NetZapret Linux self-check (v{UpdateCheck.Current}, {DaemonRequestDispatcher.CurrentPlatform()})");
    Console.WriteLine($"  ProgramDirectory : {AppPaths.ProgramDirectory}");
    Console.WriteLine($"  ConfigDirectory  : {AppPaths.ConfigPath()}");
    Console.WriteLine($"  RuntimeDirectory : {AppPaths.RuntimePath()}");
    Console.WriteLine($"  LogsDirectory    : {AppPaths.LogPath()}");
    Console.WriteLine($"  Socket           : {DaemonProtocol.DefaultSocketPath}");
    Console.WriteLine();

    // 1. Проверка движков
    var singBox = SingBoxExecutable.Find();
    var zapret = ZapretPaths.Discover();
    var nfqws2 = zapret?.Nfqws2ExecutablePath;
    var dnsCrypt = DnsCrypt.Executable();
    var tgProxy = TgWsProxy.Executable();

    PrintBinaryCheck("sing-box", singBox, required: true, ref issues);
    PrintBinaryCheck("nfqws2", nfqws2, required: true, ref issues);
    PrintBinaryCheck("dnscrypt-proxy", dnsCrypt, required: false, ref issues);
    PrintBinaryCheck("tg-ws-proxy", tgProxy, required: false, ref issues);

    var nftExe = ResolveNftBinary();
    Console.WriteLine($"  {(nftExe is not null ? "[OK]  " : "[FAIL]")} nft            : {nftExe ?? "не найден (установите пакет nftables)"}");
    if (nftExe is null && OperatingSystem.IsLinux())
        issues++;

    Console.WriteLine();

    // 2. Перевод пресета в аргументы nfqws2 + генерация 3 таблиц nftables
    var settings = AppSettings.Load(AppSettings.DefaultPath);
    var wantedPreset = string.IsNullOrWhiteSpace(presetName)
        ? (settings.PresetName ?? AppSettings.DefaultPresetName)
        : presetName;
    var presetPath = ZapretPaths.FindPreset(wantedPreset);

    if (presetPath is null)
    {
        Console.WriteLine($"  [FAIL] Пресет «{wantedPreset}» не найден в {ZapretPaths.PresetDirectory}");
        issues++;
    }
    else
    {
        var preset = new PresetReader().Load(presetPath);
        var host = Nfqws2DesktopHost.ForCurrentHost(zapret?.Root, nfqws2);

        var launch = Nfqws2CommandLine.Build(preset, host, gameFilter: settings.GameFilter, zapretRoot: zapret?.Root);
        Console.WriteLine($"  [OK]   Пресет «{preset.Name}» переведён для nfqws2: {launch.Arguments.Count} аргументов, "
            + $"TCP-out={launch.Capture.TcpOut.Count}, UDP-out={launch.Capture.UdpOut.Count}, "
            + $"бюджет={launch.Capture.Budget.TcpOut}/{launch.Capture.Budget.UdpOut}");

        foreach (var note in launch.Capture.Dropped)
            Console.WriteLine($"         [info] {note}");

        // 3. Проверка синтаксиса всех трёх таблиц nftables через `nft -c -f -` (без изменения ядра!)
        var desyncScript = NftablesDesyncFirewall.BuildApplyScript(
            launch.Capture,
            new FirewallExclusions { FakeRange = "198.18.0.0/15" },
            host.QueueNumber,
            host.DesyncMark);
        var killSwitchScript = NftablesFirewall.BuildKillSwitchScript(
            ["sing-box", "netzapretd"],
            IPAddress.Parse("172.19.0.1"),
            IPAddress.Parse("fdfe:dcba:9876::1"));
        var dnsGuardScript = NftablesFirewall.BuildDnsGuardScript(
            ["sing-box", "netzapretd"],
            IPAddress.Parse("172.19.0.1"),
            null);

        if (OperatingSystem.IsLinux() && nftExe is not null)
        {
            CheckNftScript(nftExe, "inet netzapret_desync", desyncScript, ref issues);
            CheckNftScript(nftExe, "inet netzapret_killswitch", killSwitchScript, ref issues);
            CheckNftScript(nftExe, "inet netzapret_dnsguard", dnsGuardScript, ref issues);
        }
        else
        {
            Console.WriteLine($"  [SKIP] Проверка nft -c пропущена (ОС: {DaemonRequestDispatcher.CurrentPlatform()})");
        }

        // 4. Прогон nfqws2 --dry-run, если движок и корень Zapret на месте
        if (OperatingSystem.IsLinux() && zapret is not null && !string.IsNullOrWhiteSpace(nfqws2) && File.Exists(nfqws2))
        {
            var dryArgs = Nfqws2CommandLine.DryRun(launch.Arguments, keepUid: Environment.IsPrivilegedProcess);
            var (ok, detail) = await RunDryCheckAsync(nfqws2, dryArgs, zapret.Root);
            Console.WriteLine($"  {(ok ? "[OK]  " : "[FAIL]")} nfqws2 --dry-run ({preset.Name}): {detail}");
            if (!ok)
                issues++;
        }
    }

    // 5. Проверка версии sing-box, если движок на месте
    if (OperatingSystem.IsLinux() && !string.IsNullOrWhiteSpace(singBox) && File.Exists(singBox))
    {
        var (ok, detail) = await RunDryCheckAsync(singBox, ["version"], AppPaths.ProgramDirectory);
        Console.WriteLine($"  {(ok ? "[OK]  " : "[FAIL]")} sing-box version: {detail}");
        if (!ok)
            issues++;
    }

    Console.WriteLine();
    Console.WriteLine(issues == 0
        ? "Итог: все Linux-проверки пройдены."
        : $"Итог: найдено проблем — {issues}.");

    return issues == 0 ? 0 : 1;
}

static void PrintBinaryCheck(string label, string? path, bool required, ref int issues)
{
    bool exists = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
    var tag = exists ? "[OK]  " : (required ? "[FAIL]" : "[WARN]");
    Console.WriteLine($"  {tag} {label,-14} : {(exists ? path : "не найден" + (path is not null ? $" ({path})" : string.Empty))}");
    if (!exists && required && OperatingSystem.IsLinux())
        issues++;
}

static string? ResolveNftBinary()
{
    foreach (var candidate in new[] { "/usr/sbin/nft", "/sbin/nft", "/usr/bin/nft", "/bin/nft" })
    {
        if (File.Exists(candidate))
            return candidate;
    }

    return null;
}

static void CheckNftScript(string nftExe, string label, string script, ref int issues)
{
    var psi = new ProcessStartInfo
    {
        FileName = nftExe,
        RedirectStandardInput = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
        StandardInputEncoding = new UTF8Encoding(false),
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };
    psi.ArgumentList.Add("-c");
    psi.ArgumentList.Add("-f");
    psi.ArgumentList.Add("-");

    try
    {
        using var proc = Process.Start(psi);
        if (proc is null)
        {
            Console.WriteLine($"  [FAIL] nft -c ({label}): не удалось запустить {nftExe}");
            issues++;
            return;
        }

        var outTask = proc.StandardOutput.ReadToEndAsync();
        var errTask = proc.StandardError.ReadToEndAsync();
        proc.StandardInput.Write(script);
        proc.StandardInput.Flush();
        proc.StandardInput.Close();

        if (!proc.WaitForExit(10_000))
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            Console.WriteLine($"  [FAIL] nft -c ({label}): таймаут 10 с");
            issues++;
            return;
        }

        Task.WaitAll([outTask, errTask], 2_000);
        var err = errTask.IsCompletedSuccessfully ? errTask.Result.Trim() : string.Empty;

        if (proc.ExitCode == 0)
        {
            Console.WriteLine($"  [OK]   nft -c ({label}): синтаксис принят ядром");
        }
        else if (err.Contains("Operation not permitted", StringComparison.OrdinalIgnoreCase)
            || err.Contains("Permission denied", StringComparison.OrdinalIgnoreCase))
        {
            Console.WriteLine($"  [WARN] nft -c ({label}): требуются права CAP_NET_ADMIN (запустите с sudo для полной проверки ядром)");
        }
        else
        {
            Console.WriteLine($"  [FAIL] nft -c ({label}): {err}");
            issues++;
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"  [FAIL] nft -c ({label}): {ex.GetBaseException().Message}");
        issues++;
    }
}

static async Task<(bool Ok, string Detail)> RunDryCheckAsync(string executable, IReadOnlyList<string> arguments, string workingDirectory)
{
    var psi = new ProcessStartInfo
    {
        FileName = executable,
        WorkingDirectory = Directory.Exists(workingDirectory) ? workingDirectory : Directory.GetCurrentDirectory(),
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        UseShellExecute = false,
        CreateNoWindow = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
    };

    foreach (var arg in arguments)
        psi.ArgumentList.Add(arg);

    try
    {
        using var proc = Process.Start(psi);
        if (proc is null)
            return (false, "процесс не запустился");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var outTask = proc.StandardOutput.ReadToEndAsync(cts.Token);
        var errTask = proc.StandardError.ReadToEndAsync(cts.Token);
        await proc.WaitForExitAsync(cts.Token);
        var stdout = (await outTask).Trim();
        var stderr = (await errTask).Trim();

        string detail;
        if (proc.ExitCode == 0)
        {
            detail = (stdout.Length > 0 ? stdout : stderr)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault() ?? "ok";
        }
        else
        {
            // При ошибке nfqws2 печатает баннер версии в stdout, а причину — в stderr.
            var errLines = stderr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            var outLines = stdout.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
            detail = errLines.Length > 0
                ? string.Join(" | ", errLines.TakeLast(2))
                : (outLines.LastOrDefault() ?? $"код {proc.ExitCode}");
        }

        return (proc.ExitCode == 0, detail);
    }
    catch (Exception ex)
    {
        return (false, ex.GetBaseException().Message);
    }
}

static void PrintHelp()
{
    Console.WriteLine($"netzapretd {UpdateCheck.Current} — фоновый демон управления движками NetZapret");
    Console.WriteLine();
    Console.WriteLine("Использование:");
    Console.WriteLine("  netzapretd [--socket <путь>] [--socket-mode <0660>] [--portable]");
    Console.WriteLine("  netzapretd --check-linux [--preset <имя>] [--portable]");
    Console.WriteLine("  netzapretd --version");
    Console.WriteLine("  netzapretd --help");
    Console.WriteLine();
    Console.WriteLine("Ключи:");
    Console.WriteLine("  --socket <путь>       Путь к Unix Domain Socket (по умолчанию runtime/netzapretd.sock).");
    Console.WriteLine("  --socket-mode <mode>  Восьмеричные права сокета на Linux (по умолчанию 0660).");
    Console.WriteLine("  --portable            Переносная раскладка каталогов (config/, runtime/, logs/).");
    Console.WriteLine("  --check-linux         Проверить движки, пресет (nfqws2 --dry-run) и таблицы nft -c без правок системы.");
    Console.WriteLine("  --version, -v         Вывести версию демона и завершить работу.");
    Console.WriteLine("  --help, -h            Показать эту справку.");
}

/// <summary>Потокобезопасное состояние жизненного цикла хоста без захвата ref-переменных в замыканиях.</summary>
file sealed class DaemonLifetime
{
    private int _exiting;
    private int _shutdownLogged;
    private int _cancelKeys;

    public bool IsExiting => Volatile.Read(ref _exiting) != 0;

    public void MarkExiting() => Volatile.Write(ref _exiting, 1);

    public bool TryBeginShutdown()
    {
        MarkExiting();
        return Interlocked.Exchange(ref _shutdownLogged, 1) == 0;
    }

    public bool TryClaimFirstCancelKey() => Interlocked.Increment(ref _cancelKeys) == 1;
}
