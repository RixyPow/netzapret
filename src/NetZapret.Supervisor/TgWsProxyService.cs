using System.Diagnostics;
using System.Text;
using NetZapret.Core;

namespace NetZapret.Supervisor;

/// <summary>
/// Прокси для Telegram Desktop (<see cref="TgWsProxy"/>) под надзором — третьим движком.
/// </summary>
/// <remarks>
/// Устроен как winws2: процесс с ключами, вывод — в журнал, готов, когда
/// напечатал «Listening on». Здоровье — жив ли процесс: проверять сам путь
/// до Telegram отсюда нечем, а пробное соединение MTProto без клиента
/// не собрать.
/// </remarks>
public sealed class TgWsProxyService : SupervisedService
{
    private readonly string _executablePath;
    private readonly int _port;
    private readonly string _secret;
    private readonly string _workingDirectory;
    private TgWsProxyRoutes _routes;

    /// <param name="routes">Пути к Telegram — настройки вкладки; <c>null</c> — по умолчанию.</param>
    public TgWsProxyService(string executablePath, int port, string secret, string workingDirectory,
        TgWsProxyRoutes? routes = null)
    {
        _executablePath = executablePath;
        _port = port;
        _secret = secret;
        _workingDirectory = workingDirectory;
        _routes = routes ?? new TgWsProxyRoutes();
    }

    /// <summary>
    /// Пути, узнаваемые перед каждым запуском (автонастройка, <c>TgProxyTune.RoutesAsync</c>);
    /// <c>null</c> — пути из конструктора.
    /// </summary>
    public Func<CancellationToken, Task<TgWsProxyRoutes>>? Routes { get; init; }

    protected override async Task PrepareAsync(CancellationToken cancellationToken)
    {
        if (Routes is null)
            return;

        _routes = await Routes(cancellationToken);

        var cfTlsNote = _routes.CfTls != TgCfTlsMode.Tls
            ? $"; Cloudflare: {TgWsProxy.DescribeCfTls(_routes.CfTls)}"
            : string.Empty;

        Note($"пути: прямой к DC2 и DC4 — {(_routes.DirectMain ? "да" : "нет")}"
            + (_routes.CfDomains is { Count: > 0 } first
                ? $", домены Cloudflare первыми: {string.Join(", ", first)}"
                : ", домены Cloudflare — общий список")
            + cfTlsNote);
    }

    /// <summary>Имя службы — по нему её узнаёт EngineHealth как необязательную.</summary>
    public const string ServiceName = "tg-ws-proxy";

    public override string Name => ServiceName;

    public override IReadOnlyList<string> EngineProcessNames => ["tg-ws-proxy"];

    public override string? ValidatePrerequisites() =>
        !File.Exists(_executablePath) ? $"прокси Telegram не найден: {_executablePath}"
        : !TgWsProxy.IsSecret(_secret) ? "у прокси Telegram нет секрета — включите его заново на вкладке «TG Proxy»"
        : null;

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

        foreach (var argument in TgWsProxy.Arguments(_port, _routes))
            startInfo.ArgumentList.Add(argument);

        // Секрет — переменной, а не ключом: командную строку видят журналы
        // и диспетчер задач, а переменную — только сам процесс.
        startInfo.Environment[TgWsProxy.SecretVariable] = _secret;

        // Цвета терминала в журнал не нужны: в файле они — мусор из escape-кодов.
        startInfo.Environment["NO_COLOR"] = "1";

        return startInfo;
    }

    private volatile bool _listening;

    protected override bool IsFailureLine(string line) =>
        base.IsFailureLine(line)
        || line.Contains("ERROR", StringComparison.Ordinal)
        || line.Contains("Error:", StringComparison.OrdinalIgnoreCase)
        || line.Contains("panicked at", StringComparison.OrdinalIgnoreCase)
        || line.Contains("os error", StringComparison.OrdinalIgnoreCase);

    protected override void Observe(string line)
    {
        if (line.Contains(TgWsProxy.ListeningMarker, StringComparison.OrdinalIgnoreCase))
        {
            _listening = true;
            SignalReady();
        }
    }

    protected override void ForgetRunState() => _listening = false;

    protected override EngineErrorMatch? DiagnoseExit(int exitCode, string? fatal)
    {
        var match = EngineErrors.DiagnoseAuxService(Name, exitCode, fatal);
        if (match?.Code != "NZ-PORT-INUSE")
            return match;

        int busyPort = EngineErrors.TryExtractBindPort(fatal) ?? _port;
        var occupier = NetworkSnapshot.DescribePortOccupier(busyPort);
        return occupier is null ? match : EngineErrors.DiagnoseAuxService(Name, exitCode, fatal, occupier);
    }

    public override Task<ServiceCheck> CheckFunctionalAsync(CancellationToken cancellationToken) =>
        Task.FromResult(WinwsService.Ready(IsProcessAlive, _listening, StartedAt, DateTimeOffset.Now)
            ? ServiceCheck.Healthy
            : ServiceCheck.Broken);
}
