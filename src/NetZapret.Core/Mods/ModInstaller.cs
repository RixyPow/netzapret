using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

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

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    })
    {
        Timeout = TimeSpan.FromMinutes(3),
    };

    /// <summary>
    /// Скачивает одобренный мод из каталога, сверяет SHA-256 архива и ставит его.
    /// </summary>
    public static async Task<ModInstallResult> InstallFromCatalogAsync(
        CatalogMod mod,
        bool isCurrentlyLoaded,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        string? modsDirectory = null,
        string? statePath = null,
        string? stagingRoot = null,
        HttpClient? httpClient = null)
    {
        var safeUrl = ModManifest.SafeHttpsUrl(mod.DownloadUrl);

        if (safeUrl is null)
            return ModInstallResult.Fail("Ссылка скачивания мода должна использовать HTTPS.");

        var expectedSha = ModsCatalog.NormalizeSha256(mod.Sha256);

        if (expectedSha is null)
            return ModInstallResult.Fail("В записи каталога отсутствует корректная контрольная сумма SHA-256.");

        var stageBase = Path.GetFullPath(stagingRoot ?? StagingRoot);
        Directory.CreateDirectory(stageBase);
        var tempZip = Path.Combine(stageBase, $"download-{mod.Id}-{Guid.NewGuid():N}.zip");

        try
        {
            var client = httpClient ?? SharedHttp;

            using var request = new HttpRequestMessage(HttpMethod.Get, safeUrl);
            request.Headers.TryAddWithoutValidation("User-Agent", "NetZapret");

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            // Защита от редиректа HTTPS -> HTTP на незащищённый канал.
            if (httpClient is null
                && response.RequestMessage?.RequestUri is { } finalUri
                && !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                return ModInstallResult.Fail("Сервер перенаправил скачивание на незащищённый адрес (не HTTPS).");
            }

            var contentLength = response.Content.Headers.ContentLength ?? (mod.Size > 0 ? mod.Size : -1);

            if (contentLength > MaxArchiveBytes)
                return ModInstallResult.Fail("Архив мода превышает допустимый размер (64 МБ).");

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
                    int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);

                    if (read == 0)
                        break;

                    total += read;

                    if (total > MaxArchiveBytes)
                        return ModInstallResult.Fail("Архив мода превышает допустимый размер (64 МБ).");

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
                return ModInstallResult.Fail(
                    "Контрольная сумма SHA-256 скачанного архива не совпала с каталогом. Установка отменена.");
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
        catch (OperationCanceledException)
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

            if (manifest.ApiVersion != ModManifest.CurrentApiVersion)
            {
                return ModInstallResult.Fail(
                    $"Мод «{manifest.Name}» требует API версии {manifest.ApiVersion}, "
                    + $"а эта версия NetZapret поддерживает {ModManifest.CurrentApiVersion}.");
            }

            var targetDir = Path.Combine(modsRoot, manifest.Id);
            var state = ModsState.Load(stateFile);

            // Если мод сейчас загружен в процесс, Windows не даст переписать его .dll —
            // откладываем замену до ближайшего перезапуска окна.
            if (isCurrentlyLoaded)
            {
                var pendingDir = Path.Combine(stageBase, manifest.Id);
                TryDeleteDirectory(pendingDir);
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

                return new ModInstallResult
                {
                    Ok = true,
                    Manifest = manifest,
                    EntrySha256 = integritySha,
                    RestartRequired = true,
                    Message = trust == ModTrust.Unverified && requiresTrust
                        ? $"Обновление «{manifest.Name}» ({manifest.Version}) подготовлено и применится после перезапуска окна. После перезапуска подтвердите включение новой версии."
                        : $"Обновление «{manifest.Name}» ({manifest.Version}) подготовлено и применится после перезапуска окна.",
                };
            }

            Directory.CreateDirectory(modsRoot);
            ReplacePreservingData(tempExtract, targetDir);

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
        catch (Exception ex)
        {
            return ModInstallResult.Fail("Не удалось установить мод: " + ex.GetBaseException().Message);
        }
        finally
        {
            TryDeleteDirectory(tempExtract);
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
        var state = ModsState.Load(stateFile);

        if (isCurrentlyLoaded)
        {
            var deletes = state.PendingDeletes.ToList();

            if (!deletes.Contains(modId, StringComparer.OrdinalIgnoreCase))
                deletes.Add(modId);

            var pending = new Dictionary<string, PendingModInstall>(state.PendingInstalls, StringComparer.OrdinalIgnoreCase);

            if (pending.Remove(modId, out var staged) && IsSafeStagedPath(staged.StagedDirectory, stageBase))
                TryDeleteDirectory(staged.StagedDirectory);

            (state.WithEnabled(modId, enabled: false) with
            {
                PendingDeletes = deletes,
                PendingInstalls = pending,
            }).Save(stateFile);

            return new ModInstallResult
            {
                Ok = true,
                RestartRequired = true,
                Message = "Мод отключён и будет полностью удалён при перезапуске окна.",
            };
        }

        try
        {
            TryDeleteDirectorySafe(targetDir);

            if (Directory.Exists(targetDir))
                return ModInstallResult.Fail("Не удалось удалить папку мода — возможно, файл занят другой программой.");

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

    /// <summary>
    /// Выполняет отложенные удаления и обновления модов на старте программы
    /// строго до загрузки любых сборок <c>.dll</c>.
    /// </summary>
    public static IReadOnlyList<string> ApplyPending(
        string? modsDirectory = null,
        string? statePath = null,
        string? stagingRoot = null)
    {
        var stateFile = statePath ?? ModsState.DefaultPath;
        var state = ModsState.Load(stateFile);

        if (state.PendingDeletes.Count == 0 && state.PendingInstalls.Count == 0)
            return [];

        var modsRoot = Path.GetFullPath(modsDirectory ?? ModDiscovery.DefaultDirectory);
        var stageBase = Path.GetFullPath(stagingRoot ?? StagingRoot);
        var log = new List<string>();
        var next = state;

        foreach (var id in state.PendingDeletes)
        {
            if (!ModManifest.IsValidId(id))
                continue;

            var dir = Path.Combine(modsRoot, id);

            try
            {
                if (Directory.Exists(dir))
                {
                    if (ModDiscovery.IsReparsePoint(dir))
                        Directory.Delete(dir, recursive: false);
                    else
                        Directory.Delete(dir, recursive: true);
                }

                if (!Directory.Exists(dir))
                {
                    next = next.WithoutMod(id);
                    log.Add($"удалён мод {id}");
                }
            }
            catch (Exception ex)
            {
                log.Add($"не удалось удалить мод {id}: {ex.Message}");
            }
        }

        foreach (var (id, pending) in state.PendingInstalls)
        {
            if (!ModManifest.IsValidId(id))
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
                log.Add($"применено обновление мода {id} ({inspected.Manifest?.Version})");
            }
            catch (Exception ex)
            {
                // При временной блокировке файлов оставляем запись в PendingInstalls,
                // чтобы следующий запуск повторил подмену, а не потерял обновление.
                log.Add($"ошибка отложенного обновления {id}: {ex.Message}");
            }
        }

        next.Save(stateFile);
        return log;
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
    /// Заменяет содержимое папки мода новым, не трогая личную папку <c>data\</c> мода.
    /// </summary>
    private static void ReplacePreservingData(string sourceDir, string targetDir)
    {
        // Если целевая папка сама оказалась символической ссылкой, удаляем только ссылку, не заходя внутрь.
        if (Directory.Exists(targetDir) && ModDiscovery.IsReparsePoint(targetDir))
            Directory.Delete(targetDir, recursive: false);

        var tempData = targetDir + ".data-backup-" + Guid.NewGuid().ToString("N");
        var dataDir = Path.Combine(targetDir, "data");
        bool movedData = false;

        try
        {
            if (Directory.Exists(dataDir) && !ModDiscovery.IsReparsePoint(dataDir))
            {
                Directory.Move(dataDir, tempData);
                movedData = true;
            }

            if (Directory.Exists(targetDir))
                Directory.Delete(targetDir, recursive: true);

            CopyDirectory(sourceDir, targetDir);

            if (movedData)
            {
                var restored = Path.Combine(targetDir, "data");
                TryDeleteDirectorySafe(restored);
                Directory.Move(tempData, restored);
                movedData = false;
            }
        }
        finally
        {
            if (movedData && Directory.Exists(tempData))
            {
                try
                {
                    Directory.CreateDirectory(targetDir);
                    var restored = Path.Combine(targetDir, "data");

                    if (!Directory.Exists(restored))
                        Directory.Move(tempData, restored);
                }
                catch (Exception)
                {
                    // Если восстановить не вышло, резервная копия остаётся в tempData.
                }
            }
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

        // CON, NUL, COM1.txt и т. п. — зарезервированные имена устройств Windows.
        var stem = segment.Split('.')[0];
        return ReservedWindowsNames.Contains(stem);
    }

    private static bool IsSafeStagedPath(string? candidate, string stagingRoot)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return false;

        try
        {
            var root = Path.GetFullPath(stagingRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(candidate);

            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
                return false;

            return !ModDiscovery.IsReparsePoint(full);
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
