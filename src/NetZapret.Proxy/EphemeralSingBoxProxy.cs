using NetZapret.Core;
using NetZapret.Subscriptions;

namespace NetZapret.Proxy;

/// <summary>
/// Общий жизненный цикл временного локального <c>sing-box</c> без TUN для
/// <see cref="ProxyProbe"/> и <see cref="TunnelReach"/>: предварительное разрешение
/// адреса сервера по DoH, сборка и запись конфига со случайными ключами, запуск,
/// выдача <see cref="HttpClient"/> через SOCKS5 и гарантированная остановка с
/// удалением секретного JSON-конфига при любом исходе.
/// </summary>
/// <remarks>
/// Файл журнала (<see cref="LogPath"/>) в <see cref="DisposeAsync"/> намеренно
/// не удаляется: <see cref="ProxyProbe"/> читает его строго после остановки процесса
/// (на Windows живой <c>sing-box</c> держит файл открытым) и удаляет только при успехе,
/// а <see cref="TunnelReach"/> оставляет <c>reach-*.log</c> для <c>SupportReport</c>.
/// </remarks>
internal sealed class EphemeralSingBoxProxy : IAsyncDisposable
{
    private static readonly HttpClient SharedDohHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private readonly SingBoxRunner _runner;
    private readonly EngineKeys _keys;
    private readonly int _listenPort;
    private readonly string _configPath;
    private readonly bool _keepConfig;

    private EphemeralSingBoxProxy(
        SingBoxRunner runner,
        EngineKeys keys,
        int listenPort,
        string configPath,
        string logPath,
        bool keepConfig)
    {
        _runner = runner;
        _keys = keys;
        _listenPort = listenPort;
        _configPath = configPath;
        LogPath = logPath;
        _keepConfig = keepConfig;
    }

    public string LogPath { get; }

    public int? ExitCode => _runner.ExitCode;

    /// <summary>
    /// Заранее разрешает имя сервера через честный DoH; при таймауте возвращает <c>null</c>,
    /// не отменяя саму пробу (тогда <c>sing-box</c> попробует разрешить имя сам).
    /// </summary>
    public static async Task<string?> ResolveServerAddressAsync(
        string host,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        try
        {
            using var dohCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dohCts.CancelAfter(timeout);
            return await DohResolver.ResolveAsync(host, SharedDohHttp, dohCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    public static EphemeralSingBoxProxy Create(
        SingBoxConfigCompiler compiler,
        string singBoxPath,
        ProxyServer server,
        int listenPort,
        string configPath,
        string logPath,
        string logLevel,
        string? resolvedAddress,
        TlsFragment fragment,
        bool realityMlkem,
        bool keepConfig = false)
    {
        if (File.Exists(logPath))
            DeleteQuietly(logPath);

        var keys = EngineKeys.Generate();
        var json = compiler.CompileProbeConfig(
            server, listenPort, logPath, logLevel, resolvedAddress, keys, fragment, realityMlkem);
        SingBoxConfigCompiler.WriteToFile(configPath, json);

        return new EphemeralSingBoxProxy(
            new SingBoxRunner(singBoxPath, configPath),
            keys,
            listenPort,
            configPath,
            logPath,
            keepConfig);
    }

    public Task<bool> StartAsync(TimeSpan startupTimeout, CancellationToken cancellationToken) =>
        _runner.StartAsync(_listenPort, startupTimeout, cancellationToken);

    public HttpClient CreateHttpClient(TimeSpan requestTimeout, bool allowAutoRedirect = true)
    {
        var handler = new HttpClientHandler
        {
            // Через SOCKS5: с паролем HTTP-путь у .NET 8 рвётся (см. EngineKeys.Proxy).
            Proxy = _keys.Proxy(_listenPort),
            UseProxy = true,
            AllowAutoRedirect = allowAutoRedirect,
        };

        return new HttpClient(handler, disposeHandler: true) { Timeout = requestTimeout };
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _runner.StopAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false);
        }
        finally
        {
            await _runner.DisposeAsync().ConfigureAwait(false);

            // Конфиг содержит открытые UUID и пароли сервера — обязан удаляться
            // при любом исходе, включая ранний отказ StartAsync и отмену.
            if (!_keepConfig)
            {
                DeleteQuietly(_configPath);
                DeleteQuietly(_configPath + ".built-by");
            }
        }
    }

    public static void DeleteQuietly(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Файл мог быть занят движком, который ещё завершается.
        }
    }
}
