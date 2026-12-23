using System.Net;
using System.Text.Json;

namespace NetZapret.Core.Updates;

/// <summary>
/// Сколько раз скачан архив программы с GitHub — по всем выпускам.
/// </summary>
/// <remarks>
/// <para>
/// Владелец, 24.09, спросил про счётчик установок и админ-панель
/// с пользователями. Своего счётчика у программы нет и не будет: запрос
/// на свой сервер виден провайдеру по имени и метит компьютер как «здесь
/// стоит NetZapret», а список пользователей с адресами опасен для всех,
/// кто в нём окажется. GitHub же скачивания считает сам, и спросить его —
/// тот же запрос, что проверка обновлений делает при каждом запуске:
/// ничего нового о человеке он не выдаёт.
/// </para>
/// <para>
/// Скачивание — не установка: один человек может скачать несколько
/// версий, а обновление из программы берёт тот же архив и тоже
/// засчитывается. Поэтому число и называется «скачиваний».
/// </para>
/// </remarks>
public static class DownloadStats
{
    private static readonly HttpClient SharedHttp = CreateHttpClient(proxy: null);

    private static HttpClient CreateHttpClient(IWebProxy? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false,
        };

        var http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(proxy is null ? 10 : 15),
            MaxResponseContentBufferSize = 4 * 1024 * 1024,
        };

        // GitHub отклоняет запросы без User-Agent.
        http.DefaultRequestHeaders.Add("User-Agent", "NetZapret");
        http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        return http;
    }

    /// <summary>
    /// Всего скачиваний архивов; <c>null</c> — GitHub не ответил ни напрямую, ни через туннель.
    /// </summary>
    public static Task<long?> TotalAsync(
        CancellationToken cancellationToken,
        Func<IWebProxy?>? tunnelProvider = null) =>
        TotalCoreAsync(
            proxy => proxy is null ? SharedHttp : CreateHttpClient(proxy),
            ownsClient: proxy => proxy is not null,
            tunnelProvider,
            cancellationToken);

    internal static async Task<long?> TotalCoreAsync(
        Func<IWebProxy?, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        Func<IWebProxy?>? tunnelProvider,
        CancellationToken cancellationToken)
    {
        var direct = await TryTotalViaClientAsync(clientFactory, ownsClient, proxy: null, cancellationToken)
            .ConfigureAwait(false);

        if (direct is not null)
            return direct;

        var tunnel = UpdateCheck.SafeResolveTunnel(tunnelProvider);
        if (tunnel is null)
            return null;

        return await TryTotalViaClientAsync(clientFactory, ownsClient, tunnel, cancellationToken)
            .ConfigureAwait(false);
    }

    private static async Task<long?> TryTotalViaClientAsync(
        Func<IWebProxy?, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        IWebProxy? proxy,
        CancellationToken cancellationToken)
    {
        var http = clientFactory(proxy);
        bool dispose = ownsClient(proxy);

        try
        {
            long total = 0;

            // Постранично: выпусков уже за сорок, а страница — до ста.
            for (int page = 1; page <= 20; page++)
            {
                var json = await UpdateCheck.GetStringSafeHttpsAsync(
                    http,
                    $"https://api.github.com/repos/{UpdateCheck.Repository}/releases?per_page=100&page={page}",
                    cancellationToken).ConfigureAwait(false);

                var (sum, count) = Sum(json);
                total += sum;

                if (count < 100)
                    break;
            }

            return total;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
        finally
        {
            if (dispose)
                http.Dispose();
        }
    }

    /// <summary>Сумма скачиваний всех вложений страницы выпусков и число выпусков на ней.</summary>
    public static (long Sum, int Releases) Sum(string json)
    {
        using var document = JsonDocument.Parse(json);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
            return (0, 0);

        long sum = 0;
        int releases = 0;

        foreach (var release in document.RootElement.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object)
                continue;

            releases++;

            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;

            foreach (var asset in assets.EnumerateArray())
            {
                if (asset.ValueKind == JsonValueKind.Object
                    && asset.TryGetProperty("download_count", out var count)
                    && count.TryGetInt64(out var n)
                    && n > 0)
                {
                    sum += n;
                }
            }
        }

        return (sum, releases);
    }
}
