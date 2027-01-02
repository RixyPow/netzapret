using System.Text;
using NetZapret.Core;
using NetZapret.Core.Ipc;
using NetZapret.Core.Updates;
using NetZapret.Platform.Linux;
using NetZapret.Supervisor;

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
    ConfigurePaths(portable: args.Contains("--portable", StringComparer.Ordinal));
    SupervisorJournal.Attach();
    return await SupervisorHost.RunAsync(args, SupervisorStop.Listen());
}

if (args.Contains(SupervisorHost.StopSwitch, StringComparer.Ordinal))
{
    ConfigurePaths(portable: args.Contains("--portable", StringComparer.Ordinal));
    SupervisorJournal.Attach();
    var outcome = await SupervisorHost.StopAsync(CancellationToken.None);
    Console.WriteLine(outcome);
    return 0;
}

bool portable = false;
string? socketPath = null;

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

        case "--socket":
            if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
            {
                Console.Error.WriteLine("Ключу --socket требуется путь к файлу сокета.");
                return 2;
            }

            socketPath = args[++i];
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

            Console.Error.WriteLine($"Неизвестный аргумент: {arg}");
            Console.Error.WriteLine("Запустите «netzapretd --help» для списка доступных ключей.");
            return 2;
    }
}

ConfigurePaths(portable);

var lifetime = new DaemonLifetime();
SupervisorJournal.Attach();
EngineHostHooks.IsHostExiting = () => lifetime.IsExiting;
EngineHostHooks.SupervisorExecutablePath = static () => Environment.ProcessPath;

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
    // Первое нажатие Ctrl+C инициирует мягкий выход с очисткой сокета, второе — немедленный.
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

    SupervisorJournal.Write("демон", $"запущен (PID {Environment.ProcessId}), сокет: {server.SocketPath}");
    Console.WriteLine($"netzapretd {UpdateCheck.Current} слушает {server.SocketPath}");

    try
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, daemonCts.Token);
    }
    catch (OperationCanceledException)
    {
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

static void ConfigurePaths(bool portable)
{
    // На Windows и при явном --portable используем переносную раскладку относительно корня установки.
    if (portable || !OperatingSystem.IsLinux())
    {
        InstallRoot.MoveTo();
        if (OperatingSystem.IsLinux())
            LinuxPlatform.Register();
        return;
    }

    // На Linux при наличии локальной переносной папки рядом с бинарником работаем из неё,
    // а в пакетной установке без локального config/rules.yaml переходим на стандартную FHS-раскладку.
    if (InstallRoot.Find(Directory.GetCurrentDirectory(), AppPaths.ProgramDirectory) is { } localRoot)
    {
        Directory.SetCurrentDirectory(localRoot);
        LinuxPaths.Apply(portableRoot: localRoot);
    }
    else
    {
        LinuxPaths.Apply();
    }

    LinuxPlatform.Register();
}

static void PrintHelp()
{
    Console.WriteLine($"netzapretd {UpdateCheck.Current} — фоновый демон управления движками NetZapret");
    Console.WriteLine();
    Console.WriteLine("Использование:");
    Console.WriteLine("  netzapretd [--socket <путь>] [--portable]");
    Console.WriteLine("  netzapretd --version");
    Console.WriteLine("  netzapretd --help");
    Console.WriteLine();
    Console.WriteLine("Ключи:");
    Console.WriteLine("  --socket <путь>  Путь к Unix Domain Socket (по умолчанию runtime/netzapretd.sock).");
    Console.WriteLine("  --portable       Использовать переносную раскладку каталогов (config/, runtime/, logs/).");
    Console.WriteLine("  --version, -v    Вывести версию демона и завершить работу.");
    Console.WriteLine("  --help, -h       Показать эту справку.");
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
