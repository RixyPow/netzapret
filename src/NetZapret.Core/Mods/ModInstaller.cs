using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using NetZapret.Core.Updates;

namespace NetZapret.Core.Mods;

/// <summary>Итог установки мода из архива или каталога.</summary>
public sealed record ModInstallResult
{
    public bool Ok { get; init; }

    public string Message { get; init; } = string.Empty;

    public ModManifest? Manifest { get; init; }

    /// <summary>SHA-256 входной сборки <c>.dll</c>.</summary>
    public string? EntrySha256 { get; init; }

    /// <summary>
    /// <c>true</c>, если мод был загружен в текущий процесс и замена файлов
    /// отложена до перезапуска окна NetZapret.
    /// </summary>
    public bool RestartRequired { get; init; }

    public static ModInstallResult Fail(string message) => new() { Ok = false, Message = message };
}

/// <summary>
/// Скачивание, проверка SHA-256, безопасная распаковка и отложенное обновление модов.
/// </summary>
public static class ModInstaller
{
    /// <summary>Предел размера скачиваемого или локального архива мода (64 МБ).</summary>
    public const long MaxArchiveBytes = 64L * 1024 * 1024;

    /// <summary>Предел распакованного содержимого архива мода (128 МБ).</summary>
    public const long MaxExtractedBytes = 128L * 1024 * 1024;

    /// <summary>Предел размера файла манифеста <c>mod.json</c> (64 КБ).</summary>
    public const int MaxManifestBytes = 64 * 1024;

    /// <summary>Предел числа записей в архиве мода (защита от файловой бомбы).</summary>
    public const int MaxArchiveEntries = 2048;

    public static string StagingRoot => Path.Combine("runtime", "mods-staging");

    /// <summary>Читает текстовый файл из ZIP с жёстким ограничением размера в байтах.</summary>
    public static string? ReadEntryTextBounded(ZipArchiveEntry entry, int maxBytes, out bool tooLarge)
    {
        tooLarge = false;

        if (entry.Length > maxBytes)
        {
            tooLarge = true;
            return null;
        }

        using var input = entry.Open();
        using var ms = new MemoryStream(Math.Min(maxBytes, 8192));
        var buffer = new byte[4096];
        int total = 0;
        int read;

        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += read;

            if (total > maxBytes)
            {
                tooLarge = true;
                return null;
            }

            ms.Write(buffer, 0, read);
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Считает SHA-256 файла потоком (64 строчных шестнадцатеричных знака).</summary>
    public static string Sha256File(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        var hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>Таймаут тишины на ответ и каждое чтение тела при загрузке мода.</summary>
    internal static TimeSpan ReadStallTimeout { get; set; } = TimeSpan.FromSeconds(30);

    private const int MaxRedirects = 8;

    private static readonly HttpClient SharedHttp = CreateHttpClient(proxy: null);

    private static HttpClient CreateHttpClient(IWebProxy? proxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = proxy is not null,
            Proxy = proxy,
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(15),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = proxy is null ? SafeDirectConnectAsync : null,
        };

        return new HttpClient(handler)
        {
            Timeout = TimeSpan.FromMinutes(3),
        };
    }

    internal static async ValueTask<Stream> SafeDirectConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken cancellationToken)
    {
        var host = context.DnsEndPoint.Host;
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal]
            : await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

        if (addresses.Length == 0)
            throw new HttpRequestException($"Не удалось разрешить адрес {host}.");

        foreach (var addr in addresses)
        {
            if (UpdateDownloader.IsLocalOrPrivateAddress(addr) && !IsSingBoxFakeIp(addr))
                throw new HttpRequestException($"Подключение к локальному или частному адресу {addr} запрещено.");
        }

        var ordered = addresses
            .OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .ToArray();

        Exception? last = null;
        foreach (var addr in ordered)
        {
            var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                NoDelay = true,
            };

            try
            {
                await socket.ConnectAsync(new IPEndPoint(addr, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                socket.Dispose();
                last = ex;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        throw last ?? new HttpRequestException($"Не удалось подключиться к {host}.");
    }

    internal static bool IsSingBoxFakeIp(IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();

        var b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 198 && (b[1] & 0xFE) == 18; // 198.18.0.0/15

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            return b[0] == 0xFC && (b[1] & 0xC0) == 0; // fc00::/18

        return false;
    }

    /// <summary>Проверяет, что адрес является внешним HTTPS-адресом (без HTTP, localhost и частных IP).</summary>
    internal static bool IsSafeRemoteHttpsUri(Uri uri) =>
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
        && UpdateDownloader.IsPublicRedirectHost(uri);

    /// <summary>
    /// Выполняет GET-запрос с ручной обработкой редиректов (до <see cref="MaxRedirects"/>):
    /// схема HTTPS и запрет локальных/частных адресов проверяются ДО отправки каждого шага,
    /// чтобы при редиректе HTTPS → HTTP или на 127.0.0.1 запрос вообще не уходил в сеть.
    /// </summary>
    internal static async Task<HttpResponseMessage> SendWithSafeRedirectsAsync(
        HttpClient client,
        string url,
        HttpCompletionOption completionOption,
        bool enforceHttpsAndPublic,
        TimeSpan? stallTimeout,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var current))
            throw new InvalidOperationException("Некорректный адрес загрузки мода.");

        if (enforceHttpsAndPublic && !IsSafeRemoteHttpsUri(current))
            throw new InvalidOperationException("Допускаются только внешние адреса HTTPS (без HTTP, localhost и частных IP).");

        for (int hop = 0; hop <= MaxRedirects; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            request.Headers.TryAddWithoutValidation("User-Agent", "NetZapret");

            HttpResponseMessage response;
            if (stallTimeout is { } limit)
            {
                using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                stallCts.CancelAfter(limit);
                try
                {
                    response = await client.SendAsync(request, completionOption, stallCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException("Сервер не ответил вовремя.");
                }
            }
            else
            {
                response = await client.SendAsync(request, completionOption, cancellationToken).ConfigureAwait(false);
            }

            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found
                    or HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect
                && response.Headers.Location is { } location)
            {
                if (hop == MaxRedirects)
                {
                    response.Dispose();
                    throw new HttpRequestException("Слишком много перенаправлений при загрузке мода.");
                }

                var next = location.IsAbsoluteUri
                    ? location
                    : Uri.TryCreate(current, location, out var resolved) ? resolved : null;

                response.Dispose();

                if (next is null)
                    throw new InvalidOperationException("Некорректное перенаправление при загрузке мода.");

                if (enforceHttpsAndPublic && !IsSafeRemoteHttpsUri(next))
                    throw new InvalidOperationException("Сервер перенаправил скачивание на незащищённый или локальный адрес (не внешний HTTPS).");

                if (!string.Equals(next.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(next.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException("Недопустимая схема адреса при перенаправлении.");
                }

                current = next;
                continue;
            }

            // Подстраховка на случай, если caller передал внешний HttpClient с включённым AllowAutoRedirect.
            if (enforceHttpsAndPublic
                && response.RequestMessage?.RequestUri is { } finalUri
                && !IsSafeRemoteHttpsUri(finalUri))
            {
                response.Dispose();
                throw new InvalidOperationException("Сервер перенаправил скачивание на незащищённый или локальный адрес (не внешний HTTPS).");
            }

            return response;
        }

        throw new HttpRequestException("Слишком много перенаправлений при загрузке мода.");
    }

    private static async Task<int> ReadWithStallTimeoutAsync(Stream stream, byte[] buffer, CancellationToken outerToken)
    {
        using var stallCts = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
        stallCts.CancelAfter(ReadStallTimeout);
        try
        {
            return await stream.ReadAsync(buffer, stallCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!outerToken.IsCancellationRequested)
        {
            throw new TimeoutException("Соединение перестало отдавать данные.");
        }
    }

    /// <summary>
    /// Скачивает одобренный мод из каталога (с автоматическим переходом на зеркала,
    /// jsDelivr и работающий туннель <paramref name="tunnelProvider"/>), сверяет SHA-256
    /// архива и ставит его.
    /// </summary>
    public static Task<ModInstallResult> InstallFromCatalogAsync(
        CatalogMod mod,
        bool isCurrentlyLoaded,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        string? modsDirectory = null,
        string? statePath = null,
        string? stagingRoot = null,
        HttpClient? httpClient = null,
        Func<IWebProxy?>? tunnelProvider = null) =>
        InstallFromCatalogCoreAsync(
            mod,
            isCurrentlyLoaded,
            progress,
            cancellationToken,
            modsDirectory,
            statePath,
            stagingRoot,
            clientFactory: proxy => proxy is null ? (httpClient ?? SharedHttp) : CreateHttpClient(proxy),
            ownsClient: proxy => proxy is not null,
            enforceHttpsRedirect: httpClient is null,
            tunnelProvider: httpClient is null ? tunnelProvider : null);

    internal static async Task<ModInstallResult> InstallFromCatalogCoreAsync(
        CatalogMod mod,
        bool isCurrentlyLoaded,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        string? modsDirectory,
        string? statePath,
        string? stagingRoot,
        Func<IWebProxy?, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        bool enforceHttpsRedirect,
        Func<IWebProxy?>? tunnelProvider)
    {
        var safeUrl = ModManifest.SafeHttpsUrl(mod.DownloadUrl);

        if (safeUrl is null || (enforceHttpsRedirect && !IsSafeRemoteHttpsUri(new Uri(safeUrl))))
            return ModInstallResult.Fail("Ссылка скачивания мода должна быть внешним адресом HTTPS.");

        if (!ModManifest.IsValidId(mod.Id))
            return ModInstallResult.Fail("Некорректный идентификатор мода в каталоге.");

        if (mod.CompatibilityProblem() is { } catalogCompatError)
            return ModInstallResult.Fail($"Мод «{mod.Name}»: {catalogCompatError}");

        var expectedSha = ModsCatalog.NormalizeSha256(mod.Sha256);

        if (expectedSha is null)
            return ModInstallResult.Fail("В записи каталога отсутствует корректная контрольная сумма SHA-256.");

        var candidates = BuildDownloadCandidates(safeUrl, mod.MirrorUrls);

        var stageBase = Path.GetFullPath(stagingRoot ?? StagingRoot);
        Directory.CreateDirectory(stageBase);
        var tempZip = Path.Combine(stageBase, $"download-{mod.Id}-{Guid.NewGuid():N}.zip");

        try
        {
            string? lastError = null;
            bool shaMismatchSeen = false;

            // Фаза 1 — напрямую (оригинал -> mirrorUrls -> jsDelivr).
            var (directOk, directErr, directShaErr) = await TryDownloadCandidatesAsync(
                candidates,
                mod,
                expectedSha,
                tempZip,
                proxy: null,
                clientFactory,
                ownsClient,
                enforceHttpsRedirect,
                progress,
                cancellationToken).ConfigureAwait(false);

            if (!directOk)
            {
                lastError = directErr;
                shaMismatchSeen |= directShaErr;

                // Фаза 2 — через работающий туннель health-in.
                var tunnel = UpdateCheck.SafeResolveTunnel(tunnelProvider);
                if (tunnel is not null)
                {
                    var (tunnelOk, tunnelErr, tunnelShaErr) = await TryDownloadCandidatesAsync(
                        candidates,
                        mod,
                        expectedSha,
                        tempZip,
                        tunnel,
                        clientFactory,
                        ownsClient,
                        enforceHttpsRedirect,
                        progress,
                        cancellationToken).ConfigureAwait(false);

                    if (tunnelOk)
                    {
                        directOk = true;
                    }
                    else
                    {
                        lastError = tunnelErr ?? lastError;
                        shaMismatchSeen |= tunnelShaErr;
                    }
                }
            }

            if (!directOk)
            {
                return shaMismatchSeen
                    ? ModInstallResult.Fail("Контрольная сумма SHA-256 скачанного архива не совпала с каталогом. Установка отменена.")
                    : ModInstallResult.Fail(lastError ?? "Не удалось скачать мод.");
            }

            return InstallFromArchive(
                tempZip,
                trust: mod.Trust,
                expectedId: mod.Id,
                isCurrentlyLoaded: isCurrentlyLoaded,
                enableAfterInstall: true,
                modsDirectory: modsDirectory,
                statePath: statePath,
                stagingRoot: stageBase);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return ModInstallResult.Fail("Не удалось скачать мод: " + ex.GetBaseException().Message);
        }
        finally
        {
            TryDeleteFile(tempZip);
        }
    }

    internal static IReadOnlyList<string> BuildDownloadCandidates(string primaryHttpsUrl, IReadOnlyList<string>? mirrorUrls)
    {
        var list = new List<string> { primaryHttpsUrl };

        if (mirrorUrls is not null)
        {
            foreach (var raw in mirrorUrls)
            {
                if (ModManifest.SafeHttpsUrl(raw) is { } safe
                    && !list.Contains(safe, StringComparer.OrdinalIgnoreCase))
                {
                    list.Add(safe);
                }
            }
        }

        if (ModsCatalog.TryBuildJsDelivrMirror(primaryHttpsUrl) is { } jsDelivr
            && !list.Contains(jsDelivr, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(jsDelivr);
        }

        if (ModsCatalog.TryBuildCodebergMirror(primaryHttpsUrl) is { } codeberg
            && !list.Contains(codeberg, StringComparer.OrdinalIgnoreCase))
        {
            list.Add(codeberg);
        }

        return list;
    }

    private static async Task<(bool Ok, string? Error, bool ShaMismatch)> TryDownloadCandidatesAsync(
        IReadOnlyList<string> candidates,
        CatalogMod mod,
        string expectedSha,
        string tempZip,
        IWebProxy? proxy,
        Func<IWebProxy?, HttpClient> clientFactory,
        Func<IWebProxy?, bool> ownsClient,
        bool enforceHttpsRedirect,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var client = clientFactory(proxy);
        bool dispose = ownsClient(proxy);
        string? lastError = null;
        bool shaMismatch = false;

        try
        {
            foreach (var candidateUrl in candidates)
            {
                try
                {
                    using var response = await SendWithSafeRedirectsAsync(
                        client,
                        candidateUrl,
                        HttpCompletionOption.ResponseHeadersRead,
                        enforceHttpsAndPublic: enforceHttpsRedirect,
                        stallTimeout: ReadStallTimeout,
                        cancellationToken).ConfigureAwait(false);
                    response.EnsureSuccessStatusCode();

                    var contentLength = response.Content.Headers.ContentLength ?? (mod.Size > 0 ? mod.Size : -1);

                    if (contentLength > MaxArchiveBytes)
                    {
                        lastError = "Архив мода превышает допустимый размер (64 МБ).";
                        continue;
                    }

                    using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

                    await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                    await using (var destination = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        var buffer = new byte[65536];
                        long total = 0;
                        double lastReported = -1;
                        long lastReportedAt = 0;

                        while (true)
                        {
                            int read = await ReadWithStallTimeoutAsync(source, buffer, cancellationToken).ConfigureAwait(false);

                            if (read == 0)
                                break;

                            total += read;

                            if (total > MaxArchiveBytes)
                                throw new InvalidOperationException("Архив мода превышает допустимый размер (64 МБ).");

                            hasher.AppendData(buffer, 0, read);
                            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);

                            if (contentLength > 0 && progress is not null)
                            {
                                double share = Math.Clamp((double)total / contentLength, 0, 1);
                                long tick = Environment.TickCount64;

                                // Прогресс идёт в поток окна: слать по каждому 64 КБ куску
                                // незачем — достаточно шага в полпроцента или раз в 100 мс.
                                if (share >= 1 || share - lastReported >= 0.005 || tick - lastReportedAt >= 100)
                                {
                                    lastReported = share;
                                    lastReportedAt = tick;
                                    progress.Report(share);
                                }
                            }
                        }

                        if (contentLength > 0 && progress is not null && lastReported < 1)
                            progress.Report(1);
                    }

                    var actualSha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();

                    if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                    {
                        shaMismatch = true;
                        lastError = "Контрольная сумма SHA-256 скачанного архива не совпала с каталогом. Установка отменена.";
                        TryDeleteFile(tempZip);
                        continue;
                    }

                    return (true, null, false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = "Не удалось скачать мод: " + ex.GetBaseException().Message;
                    TryDeleteFile(tempZip);
                }
            }

            return (false, lastError, shaMismatch);
        }
        finally
        {
            if (dispose)
                client.Dispose();
        }
    }

    /// <summary>
    /// Устанавливает мод из локального архива <c>.nzmod</c> или <c>.zip</c>.
    /// Неодобренные моды ставятся выключенными до явного подтверждения пользователем.
    /// </summary>
    public static ModInstallResult InstallFromArchive(
        string archivePath,
        ModTrust trust,
        bool isCurrentlyLoaded,
        bool enableAfterInstall,
        string? expectedId = null,
        string? modsDirectory = null,
        string? statePath = null,
        string? stagingRoot = null)
    {
        if (!File.Exists(archivePath))
            return ModInstallResult.Fail("Файл архива не найден.");

        var info = new FileInfo(archivePath);

        if (info.Length == 0)
            return ModInstallResult.Fail("Архив пустой.");

        if (info.Length > MaxArchiveBytes)
            return ModInstallResult.Fail("Архив больше допустимых 64 МБ.");

        var modsRoot = Path.GetFullPath(modsDirectory ?? ModDiscovery.DefaultDirectory);
        var stateFile = statePath ?? ModsState.DefaultPath;
        var stageBase = Path.GetFullPath(stagingRoot ?? StagingRoot);
        Directory.CreateDirectory(stageBase);

        var tempExtract = Path.Combine(stageBase, $"extract-{Guid.NewGuid():N}");

        try
        {
            var extractError = ExtractSafely(archivePath, tempExtract, out var inspected);

            if (extractError is not null || inspected?.Manifest is not { } manifest)
                return ModInstallResult.Fail(extractError ?? "Не удалось разобрать архив мода.");

            var integritySha = inspected.IntegritySha256;

            if (expectedId is not null && !string.Equals(manifest.Id, expectedId, StringComparison.OrdinalIgnoreCase))
            {
                return ModInstallResult.Fail(
                    $"В архиве лежит мод «{manifest.Id}», а каталог ожидал «{expectedId}».");
            }

            if (ModManifest.CompatibilityProblem(manifest.ApiVersion, manifest.MinAppVersion) is { } compatError)
            {
                return ModInstallResult.Fail($"Мод «{manifest.Name}»: {compatError}");
            }

            var targetDir = Path.Combine(modsRoot, manifest.Id);

            lock (StateGate)
            {
                var state = ModsState.Load(stateFile);

                ModInstallResult StageAsPending(bool lockedByEngines)
                {
                    // Уникальная папка отложенной установки исключает конфликт, если старый
                    // staged-каталог кратковременно держит антивирус.
                    if (state.PendingInstalls.TryGetValue(manifest.Id, out var previousPending)
                        && IsSafeStagedPath(previousPending.StagedDirectory, stageBase))
                    {
                        TryDeleteDirectorySafe(previousPending.StagedDirectory);
                    }

                    var pendingDir = Path.Combine(stageBase, $"{manifest.Id}-{Guid.NewGuid():N}");
                    Directory.Move(tempExtract, pendingDir);

                    // Неодобренный код (.dll, Lua, пресеты, маршруты) нельзя автоматически
                    // включать и помечать доверенным после отложенного обновления.
                    bool requiresTrust = inspected.RequiresTrustConfirmation;
                    bool enablePending = trust != ModTrust.Unverified
                        ? enableAfterInstall || state.IsEnabled(manifest.Id)
                        : !requiresTrust && enableAfterInstall;

                    var pending = new Dictionary<string, PendingModInstall>(state.PendingInstalls, StringComparer.OrdinalIgnoreCase)
                    {
                        [manifest.Id] = new PendingModInstall
                        {
                            StagedDirectory = pendingDir,
                            Trust = trust,
                            EnableAfterInstall = enablePending,
                        },
                    };

                    var deletes = state.PendingDeletes
                        .Where(x => !string.Equals(x, manifest.Id, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                    (state with { PendingInstalls = pending, PendingDeletes = deletes }).Save(stateFile);

                    var msg = lockedByEngines
                        ? $"Обновление «{manifest.Name}» ({manifest.Version}) подготовлено, но файлы мода сейчас заняты работающим обходом. Остановите движки на «Главной» и нажмите «Обновить» (или перезапустите окно)."
                        : trust == ModTrust.Unverified && requiresTrust
                            ? $"Обновление «{manifest.Name}» ({manifest.Version}) подготовлено и применится после перезапуска окна. После перезапуска подтвердите включение новой версии."
                            : $"Обновление «{manifest.Name}» ({manifest.Version}) подготовлено и применится после перезапуска окна.";

                    return new ModInstallResult
                    {
                        Ok = true,
                        Manifest = manifest,
                        EntrySha256 = integritySha,
                        RestartRequired = true,
                        Message = msg,
                    };
                }

                // Если мод сейчас загружен в процесс окна, откладываем замену до перезапуска.
                if (isCurrentlyLoaded)
                    return StageAsPending(lockedByEngines: false);

                Directory.CreateDirectory(modsRoot);

                try
                {
                    ReplacePreservingData(tempExtract, targetDir);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Файлы мода заняты фоновым процессом (например, супервизором или клиентом мода):
                    // не ломаем текущую папку и не пугаем сырым Access Denied — ставим в отложенное обновление.
                    return StageAsPending(lockedByEngines: true);
                }

                // Неодобренные моды при ручной установке не включаются молча — пользователь
                // сначала включает их сам через окно предупреждения.
                bool enable = trust != ModTrust.Unverified && enableAfterInstall;
                state.WithInstalled(manifest.Id, integritySha, trust, enable).Save(stateFile);

                return new ModInstallResult
                {
                    Ok = true,
                    Manifest = manifest,
                    EntrySha256 = integritySha,
                    RestartRequired = false,
                    Message = trust == ModTrust.Unverified
                        ? $"Мод «{manifest.Name}» ({manifest.Version}) установлен. Включите его в списке, если доверяете автору."
                        : $"Мод «{manifest.Name}» ({manifest.Version}) установлен.",
                };
            }
        }
        catch (Exception ex)
        {
            return ModInstallResult.Fail("Не удалось установить мод: " + ex.GetBaseException().Message);
        }
        finally
        {
            TryDeleteDirectorySafe(tempExtract);
        }
    }

    /// <summary>
    /// Удаляет мод сразу или ставит в очередь удаления при следующем запуске,
    /// если сборка мода сейчас загружена в память.
    /// </summary>
    public static ModInstallResult Uninstall(
        string modId,
        bool isCurrentlyLoaded,
        string? modsDirectory = null,
        string? statePath = null,
        string? stagingRoot = null)
    {
        if (!ModManifest.IsValidId(modId))
            return ModInstallResult.Fail("Некорректный идентификатор мода.");

        var modsRoot = Path.GetFullPath(modsDirectory ?? ModDiscovery.DefaultDirectory);
        var stateFile = statePath ?? ModsState.DefaultPath;
        var stageBase = Path.GetFullPath(stagingRoot ?? StagingRoot);
        var targetDir = Path.Combine(modsRoot, modId);

        lock (StateGate)
        {
            var state = ModsState.Load(stateFile);

            ModInstallResult QueuePendingDelete(string message)
            {
                var deletes = state.PendingDeletes.ToList();

                if (!deletes.Contains(modId, StringComparer.OrdinalIgnoreCase))
                    deletes.Add(modId);

                var pending = new Dictionary<string, PendingModInstall>(state.PendingInstalls, StringComparer.OrdinalIgnoreCase);

                if (pending.Remove(modId, out var staged) && IsSafeStagedPath(staged.StagedDirectory, stageBase))
                    TryDeleteDirectorySafe(staged.StagedDirectory);

                (state.WithEnabled(modId, enabled: false) with
                {
                    PendingDeletes = deletes,
                    PendingInstalls = pending,
                }).Save(stateFile);

                return new ModInstallResult
                {
                    Ok = true,
                    RestartRequired = true,
                    Message = message,
                };
            }

            if (isCurrentlyLoaded)
                return QueuePendingDelete("Мод отключён и будет полностью удалён при перезапуске окна.");

            try
            {
                if (!TryDeleteDirectoryAtomic(targetDir, out _))
                {
                    // Файлы держит фоновый процесс (например, работающий супервизор или внешний exe мода):
                    // папка осталась целой (не полуудалённой), ставим в очередь и подсказываем остановить движки.
                    return QueuePendingDelete(
                        "Мод отключён, но его файлы сейчас заняты работающим обходом. "
                        + "Остановите движки на «Главной» и нажмите «Обновить» (или «Удалить» ещё раз), чтобы завершить удаление.");
                }

                state.WithoutMod(modId).Save(stateFile);

                return new ModInstallResult
                {
                    Ok = true,
                    RestartRequired = false,
                    Message = "Мод удалён.",
                };
            }
            catch (Exception ex)
            {
                return ModInstallResult.Fail("Не удалось удалить мод: " + ex.GetBaseException().Message);
            }
        }
    }

    /// <summary>Сериализует чтение-изменение-запись <c>mods.json</c> и подмену папок модов.</summary>
    private static readonly object StateGate = new();

    /// <summary>
    /// Выполняет отложенные удаления и обновления модов на старте программы
    /// (или в фоне для модов, не загруженных в память окна через <paramref name="skipId"/>).
    /// </summary>
    public static IReadOnlyList<string> ApplyPending(
        string? modsDirectory = null,
        string? statePath = null,
        string? stagingRoot = null,
        Func<string, bool>? skipId = null,
        IDictionary<string, string>? failedById = null)
    {
        var modsRoot = Path.GetFullPath(modsDirectory ?? ModDiscovery.DefaultDirectory);
        CleanupStaleTrash(modsRoot);

        var stateFile = statePath ?? ModsState.DefaultPath;

        lock (StateGate)
        {
            var state = ModsState.Load(stateFile);

            if (state.PendingDeletes.Count == 0 && state.PendingInstalls.Count == 0)
                return [];

            var stageBase = Path.GetFullPath(stagingRoot ?? StagingRoot);
            var log = new List<string>();
            var next = state;

            foreach (var id in state.PendingDeletes)
            {
                if (!ModManifest.IsValidId(id) || skipId?.Invoke(id) == true)
                    continue;

                var dir = Path.Combine(modsRoot, id);

                if (TryDeleteDirectoryAtomic(dir, out var deleteErr))
                {
                    next = next.WithoutMod(id);
                    failedById?.Remove(id);
                    log.Add($"удалён мод {id}");
                }
                else
                {
                    if (failedById is not null)
                        failedById[id] = deleteErr ?? "файлы заняты";
                    log.Add($"не удалось удалить мод {id} (файлы заняты): {deleteErr}");
                }
            }

            foreach (var (id, pending) in state.PendingInstalls)
            {
                if (!ModManifest.IsValidId(id) || skipId?.Invoke(id) == true)
                    continue;

                void ClearPendingInstall()
                {
                    var nextPending = new Dictionary<string, PendingModInstall>(next.PendingInstalls, StringComparer.OrdinalIgnoreCase);
                    nextPending.Remove(id);
                    next = next with { PendingInstalls = nextPending };
                }

                if (string.IsNullOrWhiteSpace(pending.StagedDirectory))
                {
                    ClearPendingInstall();
                    continue;
                }

                // Защита от подмены mods.json: путь отложенного обновления обязан лежать строго
                // внутри stagingRoot и не быть символической ссылкой, иначе чужая папка не трогается.
                if (!IsSafeStagedPath(pending.StagedDirectory, stageBase))
                {
                    ClearPendingInstall();
                    log.Add($"отложенное обновление {id} отклонено: путь за пределами временной папки модов");
                    continue;
                }

                if (!Directory.Exists(pending.StagedDirectory))
                {
                    ClearPendingInstall();
                    continue;
                }

                try
                {
                    var inspected = ModDiscovery.InspectFolder(pending.StagedDirectory, id);

                    if (inspected.Problem is not null)
                    {
                        TryDeleteDirectorySafe(pending.StagedDirectory);
                        ClearPendingInstall();
                        log.Add($"отложенное обновление {id} пропущено: {inspected.Problem}");
                        continue;
                    }

                    Directory.CreateDirectory(modsRoot);
                    var target = Path.Combine(modsRoot, id);
                    ReplacePreservingData(pending.StagedDirectory, target);
                    TryDeleteDirectorySafe(pending.StagedDirectory);
                    ClearPendingInstall();

                    // Защита в глубину: неодобренный код/Lua/пресеты/маршруты никогда не включаются молча.
                    bool enableNow = pending.EnableAfterInstall
                        && (pending.Trust != ModTrust.Unverified || !inspected.RequiresTrustConfirmation);
                    next = next.WithInstalled(id, inspected.IntegritySha256, pending.Trust, enableNow);
                    failedById?.Remove(id);
                    log.Add($"применено обновление мода {id} ({inspected.Manifest?.Version})");
                }
                catch (Exception ex)
                {
                    // При временной блокировке файлов оставляем запись в PendingInstalls,
                    // чтобы следующий запуск повторил подмену, а не потерял обновление.
                    if (failedById is not null)
                        failedById[id] = ex.Message;
                    log.Add($"ошибка отложенного обновления {id}: {ex.Message}");
                }
            }

            next.Save(stateFile);
            return log;
        }
    }

    private static string? ExtractSafely(
        string archivePath,
        string destination,
        out InstalledMod? inspectedMod)
    {
        inspectedMod = null;

        using var zip = ZipFile.OpenRead(archivePath);

        if (zip.Entries.Count > MaxArchiveEntries)
            return $"В архиве слишком много записей (предел {MaxArchiveEntries}).";

        // Ищем mod.json в корне архива или внутри единственной верхней папки.
        var manifestEntry = zip.Entries.FirstOrDefault(e =>
            string.Equals(NormalizeZipPath(e.FullName), ModManifest.FileName, StringComparison.OrdinalIgnoreCase));

        string prefix = string.Empty;

        if (manifestEntry is null)
        {
            var nested = zip.Entries
                .Select(e => (Entry: e, Path: NormalizeZipPath(e.FullName)))
                .Where(x => x.Path.Count(c => c == '/') == 1
                    && x.Path.EndsWith("/" + ModManifest.FileName, StringComparison.OrdinalIgnoreCase))
                .ToList();

            if (nested.Count != 1)
                return "В архиве не найден mod.json (должен лежать в корне или внутри одной верхней папки).";

            manifestEntry = nested[0].Entry;
            prefix = nested[0].Path[..(nested[0].Path.IndexOf('/') + 1)];
        }

        var manifestJson = ReadEntryTextBounded(manifestEntry, MaxManifestBytes, out bool manifestTooLarge);

        if (manifestTooLarge || manifestJson is null)
            return "Файл mod.json в архиве превышает допустимый размер (64 КБ).";

        var parsed = ModManifest.Parse(manifestJson, out var parseError);

        if (parseError is not null)
            return parseError;

        Directory.CreateDirectory(destination);
        var destRoot = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        long totalExtracted = 0;
        var buffer = new byte[65536];

        foreach (var entry in zip.Entries)
        {
            if (entry.FullName.StartsWith('/') || entry.FullName.StartsWith('\\'))
                return "Архив содержит небезопасный путь.";

            var normalized = NormalizeZipPath(entry.FullName);

            if (string.IsNullOrEmpty(normalized) || normalized.EndsWith('/'))
                continue;

            if (!string.IsNullOrEmpty(prefix))
            {
                if (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                normalized = normalized[prefix.Length..];
            }

            if (string.IsNullOrEmpty(normalized))
                continue;

            // Запрещаем выход за границы целевой папки (Zip Slip), потоки NTFS,
            // зарезервированные имена устройств Windows и подмену папки data\.
            var parts = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length == 0 || parts.Any(IsUnsafeZipSegment))
                return "Архив содержит небезопасный путь.";

            if (string.Equals(parts[0], "data", StringComparison.OrdinalIgnoreCase))
                continue;

            var targetPath = Path.GetFullPath(Path.Combine(destination, Path.Combine(parts)));

            if (!targetPath.StartsWith(destRoot, StringComparison.OrdinalIgnoreCase))
                return "Архив пытается распаковать файл за пределы папки мода.";

            var parentDir = Path.GetDirectoryName(targetPath);

            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            using var input = entry.Open();
            using var output = new FileStream(targetPath, FileMode.Create, FileAccess.Write, FileShare.None);

            int read;

            while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalExtracted += read;

                if (totalExtracted > MaxExtractedBytes)
                    return "Распакованный мод превышает допустимый размер (128 МБ).";

                output.Write(buffer, 0, read);
            }
        }

        var inspected = ModDiscovery.InspectFolder(destination, parsed.Id);

        if (inspected.Problem is not null)
            return inspected.Problem;

        if (!string.IsNullOrWhiteSpace(parsed.Entry))
        {
            if (inspected.EntryPath is null || !File.Exists(inspected.EntryPath) || inspected.EntrySha256 is null)
                return $"В архиве нет заявленной сборки {parsed.Entry}.";
        }
        else if (!inspected.Content.HasAny)
        {
            return "В архиве нет ни сборки entry (.dll), ни контента (themes, presets, lists, blobs, lua, rules.yaml).";
        }

        inspectedMod = inspected;
        return null;
    }

    /// <summary>
    /// Атомарно заменяет содержимое папки мода новым, не перемещая саму папку
    /// <paramref name="targetDir"/> и не трогая личную подпапку <c>data\</c>.
    /// Если любой файл кода в <paramref name="targetDir"/> занят другим процессом,
    /// все перенесённые файлы откатываются назад и папка остаётся нетронутой.
    /// </summary>
    /// <remarks>
    /// До 05.12 метод переименовывал всю папку <paramref name="targetDir"/> целиком через
    /// <c>Directory.Move</c> и затем возвращал <c>data\</c> обратно. В Windows любой открытый
    /// хэндл на подпапку <c>data\</c> (например, <c>sing-box</c> с локальным <c>rule_set</c> и
    /// <c>ReadDirectoryChangesW</c> на <c>mods\&lt;id&gt;\data\</c>) запрещает переименование
    /// родительской папки <c>mods\&lt;id&gt;\</c> с ошибкой <c>Access Denied</c>, даже когда сама
    /// сборка <c>.dll</c> и <c>mod.json</c> полностью свободны. Замена на месте вне <c>data\</c>
    /// позволяет обновлять моды при работающем обходе без единого разрыва VPN.
    /// </remarks>
    private static void ReplacePreservingData(string sourceDir, string targetDir)
    {
        // Если целевая папка сама оказалась символической ссылкой, удаляем только ссылку, не заходя внутрь.
        if (Directory.Exists(targetDir) && ModDiscovery.IsReparsePoint(targetDir))
            Directory.Delete(targetDir, recursive: false);

        if (!Directory.Exists(targetDir))
        {
            try
            {
                CopyDirectory(sourceDir, targetDir);
                return;
            }
            catch
            {
                // Не оставляем полускопированную папку мода при обрыве первой установки.
                TryDeleteDirectorySafe(targetDir);
                throw;
            }
        }

        var parent = Path.GetDirectoryName(Path.GetFullPath(targetDir)) ?? Path.GetTempPath();
        var folderName = Path.GetFileName(targetDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        var backupDir = Path.Combine(parent, $".replacing-{folderName}-{Guid.NewGuid():N}");

        var movedItems = new List<(string OriginalPath, string BackupPath, bool IsDirectory)>();
        var copiedItems = new List<(string Path, bool IsDirectory)>();

        try
        {
            // 1. Убираем во временный отстойник все старые файлы и подпапки мода, КРОМЕ data\.
            //    Саму targetDir и подпапку data\ не перемещаем и не трогаем.
            foreach (var entry in Directory.EnumerateFileSystemEntries(targetDir))
            {
                var name = Path.GetFileName(entry);
                if (string.Equals(name, "data", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isDir = Directory.Exists(entry);
                Directory.CreateDirectory(backupDir);
                var backupPath = Path.Combine(backupDir, name);

                if (isDir)
                {
                    if (ModDiscovery.IsReparsePoint(entry))
                    {
                        Directory.Delete(entry, recursive: false);
                    }
                    else
                    {
                        Directory.Move(entry, backupPath);
                        movedItems.Add((entry, backupPath, true));
                    }
                }
                else
                {
                    File.Move(entry, backupPath);
                    movedItems.Add((entry, backupPath, false));
                }
            }

            // 2. Копируем новые файлы и подпапки мода из распакованного архива (кроме data\).
            //    Регистрируем destPath в copiedItems ДО копирования, чтобы при сбое на середине
            //    папки или файла откат обязательно убрал недописанное и смог вернуть старые файлы.
            foreach (var entry in Directory.EnumerateFileSystemEntries(sourceDir))
            {
                var name = Path.GetFileName(entry);
                if (string.Equals(name, "data", StringComparison.OrdinalIgnoreCase))
                    continue;

                bool isDir = Directory.Exists(entry);
                var destPath = Path.Combine(targetDir, name);

                if (isDir)
                {
                    copiedItems.Add((destPath, true));
                    CopyDirectory(entry, destPath);
                }
                else
                {
                    if (ModDiscovery.IsReparsePoint(entry))
                        throw new InvalidOperationException("В файлах мода обнаружена символическая ссылка.");

                    copiedItems.Add((destPath, false));
                    File.Copy(entry, destPath, overwrite: true);
                }
            }

            // 3. Обновление прошло — убираем резервную копию старых файлов.
            TryDeleteDirectorySafe(backupDir);
            movedItems.Clear();
        }
        catch
        {
            // Откатываем частично скопированные новые элементы и возвращаем прежние на место.
            foreach (var (path, isDir) in copiedItems)
            {
                if (isDir)
                    TryDeleteDirectorySafe(path);
                else
                    TryDeleteFile(path);
            }

            bool allRestored = true;
            for (int i = movedItems.Count - 1; i >= 0; i--)
            {
                var (originalPath, backupPath, isDir) = movedItems[i];
                try
                {
                    if (isDir)
                    {
                        if (Directory.Exists(backupPath))
                        {
                            if (!Directory.Exists(originalPath))
                                Directory.Move(backupPath, originalPath);
                            else
                                allRestored = false;
                        }
                    }
                    else
                    {
                        if (File.Exists(backupPath))
                        {
                            if (!File.Exists(originalPath))
                                File.Move(backupPath, originalPath);
                            else
                                allRestored = false;
                        }
                    }
                }
                catch (Exception)
                {
                    allRestored = false;
                }
            }

            if (allRestored)
                TryDeleteDirectorySafe(backupDir);
            throw;
        }
    }

    /// <summary>
    /// Атомарно удаляет папку мода через переименование в скрытую <c>.deleting-*</c>.
    /// Если любой файл внутри занят другим процессом, переименование отказывает сразу,
    /// не оставляя полуудалённый обрубок без <c>mod.json</c>.
    /// </summary>
    private static bool TryDeleteDirectoryAtomic(string path, out string? error)
    {
        error = null;

        if (!Directory.Exists(path))
            return true;

        try
        {
            if (ModDiscovery.IsReparsePoint(path))
            {
                Directory.Delete(path, recursive: false);
                return !Directory.Exists(path);
            }

            var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(full);
            var name = Path.GetFileName(full);
            var trashDir = Path.Combine(parent ?? Path.GetTempPath(), $".deleting-{name}-{Guid.NewGuid():N}");

            Directory.Move(full, trashDir);
            TryDeleteDirectorySafe(trashDir);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetBaseException().Message;
            return false;
        }
    }

    private static void CleanupStaleTrash(string modsRoot)
    {
        if (!Directory.Exists(modsRoot))
            return;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories(modsRoot))
            {
                var name = Path.GetFileName(dir);
                if (name.StartsWith(".deleting-", StringComparison.OrdinalIgnoreCase)
                    || name.StartsWith(".replacing-", StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteDirectorySafe(dir);
                }
            }
        }
        catch (Exception)
        {
        }
    }

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    private static bool IsUnsafeZipSegment(string segment)
    {
        if (segment is "." or "..")
            return true;

        if (segment.Contains(':')
            || segment.EndsWith('.')
            || segment.EndsWith(' ')
            || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return true;
        }

        // CON, NUL, COM1.txt, «CON .txt» и т. п. — зарезервированные имена устройств Windows.
        var stem = segment.Split('.')[0].TrimEnd(' ');
        return ReservedWindowsNames.Contains(stem);
    }

    private static bool IsSafeStagedPath(string? candidate, string stagingRoot)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        try
        {
            var rootClean = Path.GetFullPath(stagingRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var root = rootClean + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(candidate)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return false;

            // Проверяем отсутствие символических ссылок/junction на каждом промежуточном каталоге.
            var current = full;
            while (!string.IsNullOrEmpty(current))
            {
                if (ModDiscovery.IsReparsePoint(current))
                    return false;

                if (string.Equals(current, rootClean, StringComparison.OrdinalIgnoreCase))
                    break;

                var parent = Path.GetDirectoryName(current);
                if (parent is null || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;

                current = parent;
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void CopyDirectory(string source, string destination)
    {
        if (ModDiscovery.IsReparsePoint(source))
            throw new InvalidOperationException("В файлах мода обнаружена символическая ссылка.");

        Directory.CreateDirectory(destination);

        foreach (var file in Directory.EnumerateFiles(source))
        {
            if (ModDiscovery.IsReparsePoint(file))
                throw new InvalidOperationException("В файлах мода обнаружена символическая ссылка.");

            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)), overwrite: true);
        }

        foreach (var sub in Directory.EnumerateDirectories(source))
            CopyDirectory(sub, Path.Combine(destination, Path.GetFileName(sub)));
    }

    private static void TryDeleteDirectorySafe(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return;

            // Если папка — символическая ссылка/junction, снимаем только саму ссылку.
            if (ModDiscovery.IsReparsePoint(path))
                Directory.Delete(path, recursive: false);
            else
                Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // Может остаться, если файл ещё держат.
        }
    }

    private static string NormalizeZipPath(string path) =>
        path.Replace('\\', '/').TrimStart('/');

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception)
        {
            // Временный файл не критичен.
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
            // Может остаться, если файл ещё держат.
        }
    }
}
