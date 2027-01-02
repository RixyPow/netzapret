using System.Diagnostics;
using System.Text;
using NetZapret.Core;
using NetZapret.Core.Platform;
using NetZapret.Zapret;

namespace NetZapret.Supervisor;

/// <summary>
/// Служба десинка <c>nfqws2</c> под управлением супервизора на Linux:
/// атомарно применяет таблицу <c>nftables</c> (<see cref="NftablesDesyncFirewall"/>)
/// перед стартом <c>nfqws2</c> и гарантированно снимает её при остановке или сбое.
/// </summary>
/// <remarks>
/// Каждое правило постановки в очередь в <see cref="NftablesDesyncFirewall"/> содержит
/// флаг <c>bypass</c>, поэтому на коротком окне между применением <c>nftables</c> и
/// открытием очереди NFQUEUE процессом <c>nfqws2</c> (а также при аварийном падении
/// движка) сетевые пакеты не теряются, а идут напрямую.
/// </remarks>
public sealed class Nfqws2Service : SupervisedService
{
    private readonly string _executablePath;
    private readonly Nfqws2Launch _launch;
    private readonly string _workingDirectory;
    private readonly FirewallExclusions _exclusions;
    private readonly Nfqws2DesktopHost _host;
    private readonly IPlatformDesyncFirewall? _firewallOverride;

    private int _firewallApplied;
    private volatile bool _capturing;
    private volatile string? _firewallError;

    /// <summary>Сколько ждать после старта процесса, прежде чем считать живой <c>nfqws2</c> готовым.</summary>
    public static readonly TimeSpan CaptureGrace = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Порог перехода на файл ответов <c>@file</c> для Linux <c>nfqws2</c>.
    /// </summary>
    /// <remarks>
    /// Проверено вживую на Ubuntu 24.04 (02.01.2027, <c>nfqws2 v1.0.9</c>):
    /// парсер <c>@file</c> в <c>nfqws2</c> молча обрывает разбор на длинной строке
    /// (<c>--ipset-ip=…</c> 10 202 байт после <see cref="WinwsOptimizer"/> → загрузилось 16 профилей из 62).
    /// При этом на Linux лимит <c>execve</c> <c>ARG_MAX</c> составляет 2 МБ (в 64 раза больше
    /// 32 КБ Windows), поэтому передача напрямую через <c>ArgumentList</c> грузит все 62 профиля целиком.
    /// </remarks>
    public const int ResponseFileThreshold = 1_000_000;

    /// <summary>Явный путь файла ответов <c>@file</c> (для тестов); по умолчанию — в <c>runtime/</c>.</summary>
    internal string? ResponseFilePath { get; init; }

    /// <summary>Последний сформированный скрипт <c>nftables</c> — для диагностики и тестов.</summary>
    public string? LastAppliedFirewallScript { get; private set; }

    /// <summary>Последняя ошибка применения правил <c>nftables</c>; <c>null</c> — ошибок не было.</summary>
    public string? FirewallError => _firewallError;

    public Nfqws2Service(
        string executablePath,
        Nfqws2Launch launch,
        string workingDirectory,
        FirewallExclusions? exclusions = null,
        Nfqws2DesktopHost? host = null,
        IPlatformDesyncFirewall? desyncFirewall = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        ArgumentNullException.ThrowIfNull(launch);
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);

        _executablePath = executablePath;
        _launch = launch;
        _workingDirectory = workingDirectory;
        _exclusions = exclusions ?? new FirewallExclusions();
        _host = host ?? new Nfqws2DesktopHost { ZapretRoot = workingDirectory, Executable = executablePath };
        _firewallOverride = desyncFirewall;
    }

    public override string Name => "nfqws2";

    public override bool KeepsProbesOut =>
        _launch.Capture.ExcludedProbePorts.Count > 0 || _exclusions.ExcludedProbePorts.Count > 0;

    public override IReadOnlyList<string> EngineProcessNames => ["nfqws2", "nfqws"];

    private IPlatformDesyncFirewall? Firewall => _firewallOverride ?? PlatformServices.DesyncFirewall;

    public override string? ValidatePrerequisites()
    {
        if (!File.Exists(_executablePath))
            return $"движок nfqws2 не найден: {_executablePath}";

        if (Firewall is not { IsSupported: true })
            return "фаервол nftables (nft) недоступен — установите nftables и запустите netzapretd с правами CAP_NET_ADMIN";

        return null;
    }

    internal ProcessStartInfo BuildStartInfoForTest() => BuildStartInfo();

    protected override ProcessStartInfo BuildStartInfo()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = _executablePath,
            WorkingDirectory = _workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
        };

        var args = _launch.Arguments;
        bool alreadyResponseFile = args.Count == 1
            && (args[0].StartsWith('@') || args[0].StartsWith('$'));

        if (!alreadyResponseFile && WinwsOptimizer.EstimateCommandLineLength(args) > ResponseFileThreshold)
        {
            var responsePath = ResolveResponseFilePath();
            AtomicFile.WriteAllText(responsePath, WinwsService.FormatResponseFile(args));
            startInfo.ArgumentList.Add("@" + responsePath);
            return startInfo;
        }

        foreach (var argument in args)
            startInfo.ArgumentList.Add(argument);

        return startInfo;
    }

    protected override Task PrepareAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var fw = Firewall;
        if (fw is not { IsSupported: true })
        {
            _firewallError = "фаервол nftables (nft) недоступен";
            LastError = _firewallError;
            return Task.CompletedTask;
        }

        var script = NftablesDesyncFirewall.BuildApplyScript(
            _launch.Capture,
            _exclusions,
            _host.QueueNumber,
            _host.DesyncMark);

        LastAppliedFirewallScript = script;

        if (!fw.ApplyScript(script, out var error))
        {
            _firewallError = string.IsNullOrWhiteSpace(error)
                ? "не удалось применить правила nftables"
                : $"ошибка nftables: {error}";
            LastError = _firewallError;
            Note(_firewallError);
            return Task.CompletedTask;
        }

        _firewallError = null;
        Volatile.Write(ref _firewallApplied, 1);
        Note($"таблица nftables inet {NftablesDesyncFirewall.TableName} применена (очередь {_host.QueueNumber}, метка {Nfqws2CommandLine.Mark(_host.DesyncMark)})");
        return Task.CompletedTask;
    }

    protected override void Observe(string line)
    {
        if (line.Contains("we have", StringComparison.OrdinalIgnoreCase)
            && line.Contains("desync profile", StringComparison.OrdinalIgnoreCase))
        {
            _capturing = true;
            SignalReady();
        }
        else if (line.Contains("opening library handle", StringComparison.OrdinalIgnoreCase)
            || line.Contains("capture is started", StringComparison.OrdinalIgnoreCase))
        {
            _capturing = true;
            SignalReady();
        }
    }

    protected override bool IsFailureLine(string line) =>
        base.IsFailureLine(line)
        || EngineErrors.IsWinwsConfigFailure(line)
        || line.Contains("nfq_open", StringComparison.OrdinalIgnoreCase)
        || line.Contains("nfq_create_queue", StringComparison.OrdinalIgnoreCase)
        || line.Contains("nfq_bind_pf", StringComparison.OrdinalIgnoreCase)
        || line.Contains("operation not permitted", StringComparison.OrdinalIgnoreCase)
        || line.Contains("permission denied", StringComparison.OrdinalIgnoreCase);

    protected override bool UsesGentleStop => true;

    protected override bool LogGentleStopSuccess => true;

    protected override Task<bool> StopGentlyAsync(Process process, CancellationToken cancellationToken) =>
        ConsoleInterrupt.StopAsync(process, TimeSpan.FromSeconds(2), cancellationToken);

    protected override Task<ConsoleInterrupt.StopResult> StopGentlyDetailedAsync(Process process, CancellationToken cancellationToken) =>
        ConsoleInterrupt.StopDetailedAsync(process, TimeSpan.FromSeconds(2), cancellationToken);

    protected override void ForgetRunState()
    {
        _capturing = false;
        _firewallError = null;
        ClearFirewallIfApplied();
    }

    protected override void OnStopping() => ClearFirewallIfApplied();

    protected override void OnStopped() => ClearFirewallIfApplied();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            ClearFirewallIfApplied();

        base.Dispose(disposing);
    }

    public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken)
    {
        if (_firewallError is not null)
        {
            LastError = _firewallError;
            return Task.FromResult(ServiceCheck.Broken);
        }

        return Task.FromResult(Ready(IsProcessAlive, _capturing, ElapsedSinceStart)
            ? ServiceCheck.Healthy
            : ServiceCheck.Broken);
    }

    /// <summary>Готов ли <c>nfqws2</c>: процесс жив и просигналил старт либо пережил короткое окно прогрева.</summary>
    public static bool Ready(bool alive, bool capturing, TimeSpan? elapsed) =>
        alive && (capturing || elapsed is null || elapsed >= CaptureGrace);

    private void ClearFirewallIfApplied()
    {
        if (Interlocked.Exchange(ref _firewallApplied, 0) == 0)
            return;

        try
        {
            Firewall?.ClearDesync();
        }
        catch (Exception)
        {
            // Ошибка очистки не должна ломать остановку других служб.
        }
    }

    private string ResolveResponseFilePath()
    {
        if (!string.IsNullOrWhiteSpace(ResponseFilePath))
            return Path.GetFullPath(ResponseFilePath);

        if (!string.IsNullOrWhiteSpace(OutputLogPath))
        {
            var dir = Path.GetDirectoryName(Path.GetFullPath(OutputLogPath));
            if (!string.IsNullOrEmpty(dir))
                return Path.Combine(dir, "nfqws2-launch.args");
        }

        return Path.GetFullPath(AppPaths.RuntimePath("nfqws2-launch.args"));
    }
}
