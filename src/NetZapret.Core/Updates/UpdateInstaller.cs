using System.Diagnostics;
using System.IO.Compression;
using System.Text.RegularExpressions;

namespace NetZapret.Core.Updates;

/// <summary>Чем закончилась подготовка обновления.</summary>
public sealed record UpdatePlan
{
    /// <summary>Куда распакован новый выпуск.</summary>
    public required string StagedAt { get; init; }

    /// <summary>Сколько файлов будет заменено.</summary>
    public required int Files { get; init; }

    /// <summary>Что останется нетронутым.</summary>
    public required IReadOnlyList<string> Kept { get; init; }

    /// <summary>Дописанное человеком в наши списки и перенесённое в новые: файл → строк.</summary>
    public IReadOnlyDictionary<string, int> CarriedLists { get; init; } = new Dictionary<string, int>();
}

/// <summary>Итог подготовки локального архива выпуска (<c>.zip</c>) без обращения к сети.</summary>
public sealed record LocalUpdatePlan
{
    public required UpdatePlan Plan { get; init; }

    /// <summary>Версия из <c>NetZapret.exe</c> внутри архива (или из имени файла, если не удалось прочитать).</summary>
    public required string TargetVersion { get; init; }

    public required long ArchiveSize { get; init; }

    /// <summary><c>true</c>, если версия в архиве строго старше текущей.</summary>
    public required bool IsRollback { get; init; }
}

/// <summary>
/// Скачивает выпуск и готовит подмену.
/// </summary>
/// <remarks>
/// <para>
/// Подменить себя на ходу нельзя: Windows держит запущенный exe и переписать
/// его не даст. Поэтому новое кладётся рядом, а замена происходит при
/// следующем запуске — и это не обход ограничения, а единственный честный
/// путь. Перезапуск всё равно нужен: движки держат драйвер, и без него
/// обновление не вступит в силу.
/// </para>
/// <para>
/// Настройки не трогаются. Не «стараемся не трогать», а перечислены поимённо:
/// обновление, стирающее подписку, хуже отсутствия обновления. Свои списки
/// в <c>config\lists\</c>, наоборот, обновляются — их ведём мы, и починки
/// вроде адреса для превью Roblox должны доезжать. Дописанное в них человеком
/// с 03.10 переносится в новые (<see cref="ListCarry"/>).
/// </para>
/// </remarks>
public static class UpdateInstaller
{
    /// <summary>
    /// Файлы, которые обновление не перезаписывает ни при каких условиях.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Подписка — пароль, правила — работа человека. Всё прочее в архиве
    /// принадлежит программе, и его замена и есть обновление.
    /// </para>
    /// <para>
    /// Каталог адресов сюда попал позже прочих и по той же причине: мы сами
    /// зовём в него дописывать сервисы, для которых нашёлся рабочий адрес.
    /// Стереть это обновлением значило бы забрать назад то, что человек
    /// добыл перебором адресов.
    /// </para>
    /// <para>
    /// У сохранения есть цена, и она известна: записи, добавленные в каталог
    /// нами, до тех, кто уже обновлялся, не дойдут — их файл останется своим.
    /// Из двух зол это меньшее: наши записи можно перенести руками, чужую
    /// работу не вернуть ничем.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> Preserved { get; } =
    [
        Path.Combine("config", "netzapret.json"),
        Path.Combine("config", "subscriptions.json"),
        Path.Combine("config", "warp.json"),
        Path.Combine("config", "dns.user.json"),
        Path.Combine("config", "preset-order.json"),
        Path.Combine("config", "mods.json"),
        Path.Combine("config", "rules.user.yaml"),
        Path.Combine("config", "addresses.yaml"),
        Path.Combine("config", "catalog.yaml"),
    ];

    /// <summary>Как программа зовётся в поставке.</summary>
    /// <remarks>
    /// Нужна ради переименования: до 0.5.3 окно звалось NetZapret.Gui.exe,
    /// и обновившийся получил бы в папке оба файла — новый рядом со старым,
    /// который никто не убирал.
    /// </remarks>
    internal const string Canonical = "NetZapret.exe";

    /// <summary>Куда складываем распакованное до перезапуска.</summary>
    public static string StagingDirectory => AppPaths.RuntimePath("update");

    /// <summary>
    /// Убирает остатки прошлого обновления.
    /// </summary>
    /// <remarks>
    /// Сценарий подмены не может стереть каталог, из которого сам исполняется:
    /// cmd.exe держит файл открытым, пока читает его построчно. Поэтому остаток
    /// убирается здесь — при следующем запуске, когда держать его уже некому.
    /// </remarks>
    private static readonly object StagingSync = new();

    public static void CleanUp()
    {
        lock (StagingSync)
        {
            try
            {
                var staging = Path.GetFullPath(StagingDirectory);

                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
            catch (Exception)
            {
                // Не убралось — не беда: следующая попытка начнётся с очистки,
                // а место под один архив мы переживём.
            }
        }
    }

    /// <summary>
    /// Скачивает архив и распаковывает его в отстойник.
    /// </summary>
    /// <param name="progress">Доля скачанного, от нуля до единицы.</param>
    /// <param name="tunnel">
    /// Вход в туннель (health-in движка) — если напрямую медленно; <c>null</c> — только напрямую.
    /// </param>
    /// <param name="note">Что сказать человеку, когда закачка ушла в туннель.</param>
    /// <remarks>
    /// <para>
    /// Размер сверяется с обещанным. Оборванная закачка даёт архив, который
    /// распакуется частично и заменит половину файлов — состояние хуже,
    /// чем обе версии по отдельности.
    /// </para>
    /// <para>
    /// Сперва напрямую: так не тратится трафик подписки, а у большинства
    /// GitHub отдаёт быстро. Медленнее <see cref="SlowBytesPerSecond"/> за первые
    /// <see cref="SlowJudgeAfter"/> — заново через туннель. 04.10 у Максима
    /// (Telegram) обновление 0.12.0 → 0.12.2 за 5–10 минут дошло до 2 %:
    /// его оператор режет файлы GitHub, а GitHub у нас по умолчанию идёт мимо
    /// туннеля.
    /// </para>
    /// </remarks>
    /// <param name="carryListEdits">
    /// Переносить ли ручные дописки в наших списках в распакованный выпуск.
    /// Для обычного обновления — <c>true</c>; при откате на прошлую версию — <c>false</c>,
    /// чтобы новые домены свежих выпусков не подмешивались в старые списки.
    /// </param>
    public static async Task<UpdatePlan> StageAsync(
        ReleaseInfo release,
        IProgress<double>? progress,
        CancellationToken cancellationToken,
        System.Net.IWebProxy? tunnel = null,
        IProgress<string>? note = null,
        bool carryListEdits = true,
        IProgress<UpdateDownloadProgress>? detailedProgress = null,
        Func<System.Net.IWebProxy?>? tunnelProvider = null)
    {
        var staging = PrepareStaging(StagingDirectory);

        // Имя своё на каждую попытку: архив прошлой мог остаться в отстойнике
        // занятым (см. PrepareStaging), и писать поверх него было бы нельзя.
        var archive = Path.Combine(staging, $"release-{Guid.NewGuid():N}.zip");

        Func<System.Net.IWebProxy?>? resolveTunnel = tunnelProvider is not null
            ? () => tunnel ?? tunnelProvider()
            : tunnel is not null
                ? () => tunnel
                : null;

        var actualSha = await UpdateDownloader.DownloadReleaseAsync(
            release,
            archive,
            progress,
            detailedProgress,
            note,
            resolveTunnel,
            cancellationToken).ConfigureAwait(false);

        var actual = new FileInfo(archive).Length;

        if (release.ArchiveSize > 0 && actual != release.ArchiveSize)
        {
            TryDeleteArchive(archive);
            throw new InvalidOperationException(
                $"Скачано {actual} Б вместо обещанных {release.ArchiveSize} Б — закачка оборвалась.");
        }

        // Размер подделке не помеха; хэш, который GitHub посчитал сам, — помеха.
        // Распаковываем в папку под исключением Defender, так что подменённый
        // архив дальше никто бы не остановил. Хэш посчитан на лету при скачивании —
        // без повторного чтения ~110 МБ с диска и без гонки с проверкой антивируса.
        if (release.ArchiveSha256 is { } expected && !string.Equals(actualSha, expected, StringComparison.OrdinalIgnoreCase))
        {
            TryDeleteArchive(archive);
            throw new InvalidOperationException(
                "Скачанный архив не совпал с отпечатком выпуска на GitHub (SHA-256): он испорчен в дороге или подменён. Обновление отменено.");
        }

        string root;
        try
        {
            root = await UnpackAsync(archive, staging, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteArchive(archive);
            throw;
        }

        // Дописанное человеком в наши списки — в списки новой версии, пока
        // подмена их не перезаписала (ListCarry). При откате перенос пропускается:
        // иначе домены из новой версии поехали бы поверх старых списков.
        IReadOnlyDictionary<string, int> carried = new Dictionary<string, int>();

        if (carryListEdits)
        {
            try
            {
                carried = CarryListEdits(Path.GetFullPath("."), root);
            }
            catch (Exception)
            {
                carried = new Dictionary<string, int>();
            }
        }

        return new UpdatePlan
        {
            StagedAt = root,
            Files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length,
            Kept = Preserved.Where(File.Exists).ToList(),
            CarriedLists = carried,
        };
    }

    private static readonly Regex VersionInArchiveName = new(
        @"NetZapret[-_ ]v?(\d+\.\d+(?:\.\d+)?(?:-[0-9A-Za-z.-]+)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Проверяет и распаковывает локально скачанный архив выпуска (<c>.zip</c>) в отстойник,
    /// не удаляя исходный файл пользователя.
    /// </summary>
    /// <remarks>
    /// Аварийный путь обновления на случай полной недоступности GitHub: архив можно
    /// скачать из Telegram-канала или другого источника и применить тем же механизмом
    /// подмены, сохранив подписки, настройки, маршруты и дописки в списках.
    /// </remarks>
    public static async Task<LocalUpdatePlan> StageLocalArchiveAsync(
        string archivePath,
        CancellationToken cancellationToken,
        string? expectedSha256 = null,
        string? installedAt = null,
        string? stagingDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(archivePath) || !File.Exists(archivePath))
            throw new InvalidOperationException("Выбранный архив не найден.");

        var info = new FileInfo(archivePath);
        if (info.Length <= 0)
            throw new InvalidOperationException("Выбранный архив пустой.");

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var normalized = expectedSha256.Trim();
            if (normalized.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                normalized = normalized["sha256:".Length..].Trim();

            if (normalized.Length != 64 || !normalized.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f' or >= 'A' and <= 'F'))
                throw new InvalidOperationException("Контрольная сумма SHA-256 должна содержать 64 шестнадцатеричных знака.");

            if (!Matches(archivePath, normalized))
                throw new InvalidOperationException("Выбранный архив не совпал с контрольной суммой SHA-256. Установка отменена.");
        }

        var staging = PrepareStaging(stagingDirectory ?? StagingDirectory);
        var root = await UnpackAsync(archivePath, staging, cancellationToken, deleteArchive: false).ConfigureAwait(false);

        var exePath = Path.Combine(root, Canonical);
        if (!File.Exists(exePath))
        {
            try
            {
                Directory.Delete(root, recursive: true);
            }
            catch (Exception)
            {
            }

            throw new InvalidOperationException(
                $"Выбранный архив не похож на выпуск NetZapret: внутри нет {Canonical}.");
        }

        var targetVersion = ReadArchiveVersion(exePath, archivePath);
        bool isRollback = UpdateRollback.IsDowngrade(UpdateCheck.Current, targetVersion);
        var baseDir = Path.GetFullPath(installedAt ?? ".");

        IReadOnlyDictionary<string, int> carried = new Dictionary<string, int>();
        if (!isRollback)
        {
            try
            {
                carried = CarryListEdits(baseDir, root);
            }
            catch (Exception)
            {
                carried = new Dictionary<string, int>();
            }
        }

        var plan = new UpdatePlan
        {
            StagedAt = root,
            Files = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length,
            Kept = Preserved.Where(p => File.Exists(Path.Combine(baseDir, p))).ToList(),
            CarriedLists = carried,
        };

        return new LocalUpdatePlan
        {
            Plan = plan,
            TargetVersion = targetVersion,
            ArchiveSize = info.Length,
            IsRollback = isRollback,
        };
    }

    internal static string ReadArchiveVersion(string exePath, string archivePath)
    {
        try
        {
            var ver = FileVersionInfo.GetVersionInfo(exePath);
            var product = ver.ProductVersion?.Split('+')[0].Trim().TrimStart('v', 'V');
            if (!string.IsNullOrWhiteSpace(product) && char.IsAsciiDigit(product[0]))
                return product;

            var file = ver.FileVersion?.Trim();
            if (!string.IsNullOrWhiteSpace(file) && char.IsAsciiDigit(file[0]))
                return file;
        }
        catch (Exception)
        {
            // Файл-заглушка в тесте или недоступные ресурсы версии — пробуем по имени архива.
        }

        var name = Path.GetFileNameWithoutExtension(archivePath);
        var match = VersionInArchiveName.Match(name);
        if (match.Success)
            return match.Groups[1].Value;

        return "из файла";
    }

    /// <summary>Совпадает ли SHA-256 файла с ожидаемым (строчные шестнадцатеричные).</summary>
    internal static bool Matches(string path, string sha256)
    {
        using var stream = File.OpenRead(path);

        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream))
            .Equals(sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Сколько ждать, пока чужой процесс отпустит скачанный архив.</summary>
    internal static TimeSpan ArchivePatience { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Готовит отстойник: убирает остатки прошлой попытки, сколько выйдет.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Не падает на занятом файле (жалоба 03.10: «Обновиться не вышло: The process
    /// cannot access the file 'release.zip' because it is being used by another
    /// process» — с коротким именем файла, такое .NET пишет при рекурсивном удалении
    /// каталога). Свежий архив на сотню мегабайт держат антивирус и индексатор,
    /// пока проверяют, а повторное нажатие «Обновить» начиналось с удаления
    /// отстойника целиком — и обновление вставало, хотя скачать и распаковать
    /// было можно.
    /// </para>
    /// <para>
    /// Занятое остаётся лежать: новая попытка пишет архив под своим именем
    /// и распаковывает в свой каталог, а остаток уберёт CleanUp при следующем
    /// запуске.
    /// </para>
    /// </remarks>
    internal static string PrepareStaging(string directory)
    {
        var staging = Path.GetFullPath(directory);

        lock (StagingSync)
        {
            try
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (Directory.Exists(staging))
                {
                    foreach (var entry in Directory.EnumerateFileSystemEntries(staging))
                    {
                        try
                        {
                            if (Directory.Exists(entry))
                                Directory.Delete(entry, recursive: true);
                            else
                                File.Delete(entry);
                        }
                        catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
                        {
                            // Держит кто-то другой — пусть лежит.
                        }
                    }
                }
            }

            Directory.CreateDirectory(staging);
        }

        return staging;
    }

    /// <summary>
    /// Распаковывает архив в свой каталог отстойника; возвращает корень новой версии.
    /// </summary>
    /// <remarks>
    /// Открыть архив пробует несколько раз: антивирус, проверяющий свежий файл,
    /// держит его считанные секунды, и отказ с первого раза ронял обновление
    /// без нужды. Сам архив после распаковки удаляется по возможности — занятый
    /// остаётся до CleanUp.
    /// </remarks>
    internal static async Task<string> UnpackAsync(
        string archive,
        string staging,
        CancellationToken cancellationToken,
        bool deleteArchive = true)
    {
        var unpacked = Path.Combine(staging, $"files-{Guid.NewGuid():N}");
        var deadline = DateTime.UtcNow + ArchivePatience;

        while (true)
        {
            try
            {
                ExtractZipSafely(archive, unpacked, cancellationToken);
                break;
            }
            // Сам отказ «занят» — уже повод ждать: держатель мог отпустить файл
            // между ним и IsHeld, и тогда обновление падало на ровном месте
            // (тест «держат полторы секунды» дважды упал так в CI 27.10).
            catch (IOException busy) when (DateTime.UtcNow < deadline && (IsSharingViolation(busy) || IsHeld(archive)))
            {
                // Частично распакованное — убрать: следующая попытка пишет туда же.
                try
                {
                    if (Directory.Exists(unpacked))
                        Directory.Delete(unpacked, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    unpacked = Path.Combine(staging, $"files-{Guid.NewGuid():N}");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                try
                {
                    if (Directory.Exists(unpacked))
                        Directory.Delete(unpacked, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }

                throw;
            }
        }

        if (deleteArchive)
        {
            try
            {
                File.Delete(archive);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Занят — уберёт CleanUp при следующем запуске.
            }
        }

        // Архив разворачивается в папку NetZapret\; нам нужно её содержимое,
        // а не она сама, иначе при замене получится NetZapret\NetZapret\.
        return Directory.GetDirectories(unpacked).Length == 1
            && Directory.GetFiles(unpacked).Length == 0
                ? Directory.GetDirectories(unpacked)[0]
                : unpacked;
    }

    /// <summary>Предел числа записей и распакованного объёма архива обновления (защита от zip-бомбы).</summary>
    private const int MaxArchiveEntries = 8192;
    private const long MaxExtractedBytes = 1024L * 1024 * 1024;

    private static void ExtractZipSafely(string archivePath, string destinationDirectory, CancellationToken cancellationToken)
    {
        var fullRoot = Path.GetFullPath(destinationDirectory);
        var rootPrefix = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        Directory.CreateDirectory(fullRoot);

        using var zip = ZipFile.OpenRead(archivePath);
        if (zip.Entries.Count > MaxArchiveEntries)
            throw new InvalidOperationException($"В архиве слишком много файлов ({zip.Entries.Count}).");

        long totalBytes = 0;
        var buffer = new byte[81920];

        foreach (var entry in zip.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (string.IsNullOrEmpty(entry.FullName))
                continue;

            if (!IsSafeArchiveEntryPath(entry.FullName))
                throw new InvalidOperationException($"Небезопасный путь внутри архива: {entry.FullName}.");

            var normalized = entry.FullName.Replace('/', Path.DirectorySeparatorChar);
            var destPath = Path.GetFullPath(Path.Combine(fullRoot, normalized));

            if (!destPath.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(destPath, fullRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"Небезопасный путь внутри архива: {entry.FullName}.");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            var parent = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parent))
                Directory.CreateDirectory(parent);

            using var src = entry.Open();
            using var dst = File.Create(destPath);

            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                totalBytes += read;
                if (totalBytes > MaxExtractedBytes)
                    throw new InvalidOperationException("Распакованный архив превышает допустимый размер.");

                dst.Write(buffer, 0, read);
            }
        }
    }

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// Проверяет путь записи архива на обходы Win32: <c>..</c>, двоеточия (NTFS ADS и буквы дисков),
    /// хвостовые пробелы/точки у сегментов, запрещённые символы и имена устройств Windows.
    /// </summary>
    internal static bool IsSafeArchiveEntryPath(string fullName)
    {
        if (string.IsNullOrEmpty(fullName))
            return false;

        if (fullName.StartsWith('/') || fullName.StartsWith('\\'))
            return false;

        var trimmed = fullName.TrimEnd('/', '\\');
        if (trimmed.Length == 0)
            return true;

        foreach (var segment in trimmed.Split('/', '\\'))
        {
            if (segment.Length == 0 || segment is "." or "..")
                return false;

            if (segment[^1] is ' ' or '.')
                return false;

            if (segment.IndexOfAny([':', '<', '>', '"', '|', '?', '*']) >= 0)
                return false;

            foreach (var ch in segment)
            {
                if (ch < 0x20)
                    return false;
            }

            var dot = segment.IndexOf('.');
            var stem = (dot >= 0 ? segment[..dot] : segment).TrimEnd(' ');
            if (ReservedDeviceNames.Contains(stem))
                return false;
        }

        return true;
    }

    private static void TryDeleteArchive(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>ERROR_SHARING_VIOLATION и ERROR_LOCK_VIOLATION: файл занят другим процессом.</summary>
    private static bool IsSharingViolation(IOException ex) =>
        (ex.HResult & 0xFFFF) is 32 or 33;

    /// <summary>Держит ли архив кто-то: открыть на чтение не выходит.</summary>
    private static bool IsHeld(string path)
    {
        try
        {
            using var probe = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            return false;
        }
        catch (IOException)
        {
            return true;
        }
    }

    /// <summary>
    /// Переносит дописанное в наши списки из установки в распакованную новую версию.
    /// </summary>
    /// <param name="installedAt">Корень установки: там <c>config\lists</c> и <c>engines\zapret\lists</c>.</param>
    /// <param name="stagedAt">Корень распакованной новой версии.</param>
    public static IReadOnlyDictionary<string, int> CarryListEdits(string installedAt, string stagedAt) =>
        ListCarry.Apply(
            ListCarry.Additions(
                Path.Combine(installedAt, "config", "lists"),
                Path.Combine(installedAt, "engines", "zapret", "lists")),
            Path.Combine(stagedAt, "config", "lists"));

    /// <summary>Окно оценки скорости прямой закачки (скользящее, на всём протяжении загрузки).</summary>
    public static readonly TimeSpan SlowJudgeAfter = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Медленнее этого напрямую — уходим в туннель.
    /// </summary>
    /// <remarks>
    /// Архив около 120 МБ: на 200 КБ/с это десять минут, медленнее — дольше,
    /// чем человек согласен ждать с кнопкой «Обновить».
    /// </remarks>
    public const long SlowBytesPerSecond = 200 * 1024;

    /// <summary>
    /// Пишет сценарий, который заменит файлы после выхода программы.
    /// </summary>
    /// <returns>Путь к сценарию.</returns>
    /// <remarks>
    /// <para>
    /// Сценарий, а не наш же код: заменить нужно и сам exe, а он к тому
    /// времени должен быть закрыт. Кто-то обязан пережить наше завершение,
    /// и внешний процесс здесь — не костыль, а единственный вариант.
    /// </para>
    /// <para>
    /// Ждёт выхода по идентификатору процесса, а не по времени. Пауза «на пять
    /// секунд» иногда истекает раньше, чем отпущен файл, и подмена срывается
    /// ровно тогда, когда её труднее всего заметить.
    /// </para>
    /// <para>
    /// Пути — аргументами (<see cref="ApplyArguments"/>), а не текстом сценария.
    /// Сценарий пишется в ASCII — cmd.exe читает батник в кодовой странице
    /// OEM, — и до 12.10 кириллица в пути (папка пользователя по-русски)
    /// становилась вопросами: robocopy отвечал «Недопустимый параметр #1:
    /// C:\Users\???????\Desktop\NetZapret\runtime\update\…», а перезапуск —
    /// «Не удаётся найти C:\Users\???????\…\NetZapret.exe». Висело несколько
    /// выпусков. Командная строка процесса — Юникод, и cmd держит такие
    /// переменные без потерь.
    /// </para>
    /// </remarks>
    /// <param name="relaunch">
    /// Что запустить после подмены. <c>null</c> — та же программа, которая
    /// обновлялась.
    /// </param>
    public static string WriteApplyScript(UpdatePlan plan, string installedAt, string? relaunch = null)
    {
        var script = Path.Combine(Path.GetFullPath(StagingDirectory), "apply.cmd");

        // Имя берётся у себя, а не зашито в код. Здесь стояло netzapret.exe,
        // и после перехода на окно обновление возвращало бы человека к файлу,
        // которого в поставке больше нет: подмена прошла бы, а программа
        // не открылась — худший исход из возможных, потому что выглядит
        // как «обновление сломало всё».
        var executable = Launch(relaunch);

        // Сценарий apply.cmd всегда исполняется под Windows cmd.exe, поэтому разделители пути — '\'.
        var windowsLogFile = LogFile.Replace('/', '\\');
        var logPath = Path.IsPathRooted(LogFile) ? windowsLogFile : $"%TARGET%\\{windowsLogFile}";

        var lines = new List<string>
        {
            "@echo off",
            "rem Written by NetZapret to replace its own files after it exits.",
            "rem ASCII only: cmd.exe reads batch files in the OEM code page.",
            "setlocal",
            "",
            "rem Paths come as arguments: %1 process id, %2 source, %3 target,",
            "rem %4 program to start. Never as text here: this file is ASCII.",
            "set \"SOURCE=%~2\"",
            "set \"TARGET=%~3\"",
            "set \"LAUNCH=%~4\"",
            $"set \"LOG={logPath}\"",
            "",
            "rem Wait for the program to release its own executable. By process id",
            "rem rather than a fixed pause: a pause can expire while the file is",
            "rem still held, and the copy then fails at the least visible moment.",
            $"echo Waiting for NetZapret to exit...",
            $":wait",
            $"tasklist /fi \"pid eq %1\" 2>nul | find \"%1\" >nul",
            "if not errorlevel 1 (",
            "    timeout /t 1 /nobreak >nul",
            "    goto wait",
            ")",
            "",

            // Окно — не единственный, кто держит файлы папки: надзор — та же
            // программа, рядом winws2 и sing-box, и пережившая остановку их
            // копия держит свой файл до конца. Гасится всё, что запущено
            // именно отсюда, по пути, а не по имени: чужой winws2 из Zapret
            // GUI здесь ни при чём. Драйвер WinDivert держит свой .sys, пока
            // загружен, — та же выгрузка, что у остановки движков.
            "echo Stopping what is left running from this folder...",
            "powershell -NoProfile -ExecutionPolicy Bypass -Command \"Get-Process | Where-Object { $_.Path -and $_.Path.StartsWith($env:TARGET + '\\', [StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction SilentlyContinue\" >nul 2>&1",
        };

        foreach (var service in DriverServices)
            lines.Add($"sc stop {service} >nul 2>&1");

        lines.Add("timeout /t 2 /nobreak >nul");
        lines.Add("");
        lines.Add("echo Updating...");

        // Настройки исключаются из копирования поимённо. /XF по имени файла
        // надёжнее, чем надежда на то, что их не окажется в архиве: архив
        // собирается другим сценарием, и связывать их молчаливым уговором
        // означает однажды его нарушить.
        var exclude = string.Join(' ', Preserved.Select(p => $"\"{Path.GetFileName(p)}\""));

        // Журнал robocopy — в файл и на экран (/TEE). До 06.10 вывод уходил
        // в nul, и у пользователя с «Update failed» не осталось ни слова о том,
        // какой файл не заменился и почему: занят, отказано, исчез из отстойника.
        // Попыток десять, а не три: файл отпускают секундами, а не мгновенно.
        lines.Add($"robocopy \"%SOURCE%\" \"%TARGET%\" /E /R:10 /W:2 /NJH /NP /NDL /NFL /XF {exclude} /UNILOG:\"%LOG%\" /TEE");
        lines.Add("if errorlevel 8 goto failed");
        lines.Add("");
        lines.Add("echo Done.");

        // Окно звалось NetZapret.Gui.exe до 0.5.3. robocopy добавляет файлы,
        // но не убирает, поэтому прежний остаётся лежать рядом — и перезапуск
        // поднял бы именно его, то есть прежнюю версию сразу после удачного
        // обновления. Со стороны: обновились, а версия та же.
        //
        // Двумя отдельными строками, а не одним блоком: без отложенного
        // раскрытия переменная внутри скобок читается до присваивания.
        if (!string.Equals(executable, Canonical, StringComparison.OrdinalIgnoreCase))
        {
            lines.Add($"if exist \"%TARGET%\\{Canonical}\" del /q \"%TARGET%\\%LAUNCH%\" >nul 2>&1");
            lines.Add($"if exist \"%TARGET%\\{Canonical}\" set \"LAUNCH={Canonical}\"");
        }

        lines.Add("start \"\" \"%TARGET%\\%LAUNCH%\"");
        lines.Add("");

        // Удаляется только распакованное. Сам сценарий лежит уровнем выше
        // и стереть свой каталог не может: cmd.exe держит файл открытым,
        // пока читает его построчно, — попытка привела бы к молчаливому
        // отказу и мусору вместо обещанной чистоты. Остаток убирает
        // программа при следующем запуске, когда никто его уже не держит.
        lines.Add("rd /s /q \"%SOURCE%\" 2>nul");
        lines.Add("exit /b 0");
        lines.Add("");

        // Прежде здесь стояло «The previous version is untouched» — неправда:
        // robocopy заменяет файл за файлом, и всё, что успело до сбоя, уже
        // новое. И программа не открывалась вовсе: человек оставался без
        // обхода, пока не запустит её сам. Теперь — честно и с запуском.
        lines.Add(":failed");
        lines.Add("echo.");
        lines.Add("echo Update failed: some files could not be replaced.");
        lines.Add("echo Files copied before the error are new already, the rest are old.");
        lines.Add("echo Details: \"%LOG%\"");
        lines.Add("echo NetZapret starts again. Restart Windows and update once more.");
        lines.Add("start \"\" \"%TARGET%\\%LAUNCH%\"");
        lines.Add("pause");
        lines.Add("exit /b 1");

        File.WriteAllLines(script, lines, System.Text.Encoding.ASCII);
        return script;
    }

    /// <summary>Ключ, с которым программа становится окном подмены (UpdateApplier).</summary>
    public const string ApplierSwitch = "--apply-update";

    /// <summary>
    /// Копирует программу в runtime\update\updater — оттуда окно подмены
    /// заменит её саму; <c>null</c> — копией не обойтись, нужен сценарий.
    /// </summary>
    /// <remarks>
    /// Только выпуск: там программа — один самодостаточный exe. Рабочая сборка
    /// (build\) — exe и сотня библиотек рядом, и одинокая копия exe не поднимется:
    /// ей остаётся apply.cmd. Копия лежит в отстойнике и уходит вместе с ним
    /// при запуске новой версии (CleanUp).
    /// </remarks>
    public static string? PrepareApplier(string? processPath, string installedAt)
    {
        if (processPath is null || !File.Exists(processPath))
            return null;

        var folder = Path.GetDirectoryName(processPath)!;

        if (File.Exists(Path.Combine(folder, "NetZapret.Core.dll")))
            return null;

        var updater = Path.Combine(installedAt, StagingDirectory, "updater");
        Directory.CreateDirectory(updater);

        var copy = Path.Combine(updater, Path.GetFileName(processPath));
        File.Copy(processPath, copy, overwrite: true);

        return copy;
    }

    /// <summary>
    /// Аргументы окна подмены: номер процесса, откуда, куда, версии, подпись
    /// к «Скачано» и чейнджлог — списком, для ProcessStartInfo.ArgumentList.
    /// </summary>
    /// <remarks>
    /// Списком, а не строкой: пути с пробелами и кириллицей доходят как есть.
    /// <paramref name="toTray"/> — после подмены поднять программу в трей
    /// с движками, как автозапуск: так возвращается обновлённая сама при
    /// запуске при входе в Windows (12.11), иначе обход остался бы лежать.
    /// </remarks>
    public static IReadOnlyList<string> ApplierArguments(
        int processId, UpdatePlan plan, string installedAt, string from, string to, string downloaded, string? notesFile,
        bool toTray = false) =>
        [ApplierSwitch, processId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            plan.StagedAt, installedAt.TrimEnd('\\'), from, to, downloaded, notesFile ?? string.Empty,
            toTray ? TraySwitch : string.Empty];

    /// <summary>Ключ запуска в трей — тот же, что у автозапуска (TrayIcon.Switch в окне).</summary>
    public const string TraySwitch = "--tray";

    /// <summary>Аргументы сценария подмены: номер процесса, откуда, куда и что запустить.</summary>
    public static string ApplyArguments(int processId, UpdatePlan plan, string installedAt, string? relaunch = null) =>
        $"{processId} \"{plan.StagedAt.TrimEnd('\\')}\" \"{installedAt.TrimEnd('\\')}\" \"{Launch(relaunch)}\"";

    /// <summary>Что запустить после подмены — имя у себя, а не зашитое в код (см. <see cref="WriteApplyScript"/>).</summary>
    private static string Launch(string? relaunch) =>
        relaunch
            ?? Path.GetFileName(Environment.ProcessPath)
            ?? Canonical;

    /// <summary>Журнал подмены в корне установки — для разбора, едет в отчёт.</summary>
    public static string LogFile => AppPaths.RuntimePath("update.log");

    /// <summary>Журнал неудачной подмены, отложенный окном после записи в свой журнал.</summary>
    public static string FailedLogFile => AppPaths.RuntimePath("update-failed.log");

    /// <summary>Службы драйвера WinDivert, выгружаемые перед подменой (как в WinDivertDriver).</summary>
    internal static IReadOnlyList<string> DriverServices { get; } = ["Monkey", "WinDivert"];

    /// <summary>
    /// Что не заменилось при прошлой подмене — строки ошибок из её журнала; пусто, если всё встало.
    /// </summary>
    /// <remarks>
    /// Окно зовёт это при запуске и пишет найденное в журнал: человек видит
    /// «Update failed» в чёрном окне и закрывает его, а нам при разборе
    /// отчёта нужна строка с именем файла и кодом ошибки.
    /// </remarks>
    public static IReadOnlyList<string> FailedFiles(string? root = null)
    {
        var path = Path.Combine(root ?? ".", LogFile);

        try
        {
            if (!File.Exists(path))
                return [];

            var lines = File.ReadAllLines(path);

            // Окно подмены (UpdateApplier) пишет «подмена:» в начале каждой
            // попытки: сбой первой, снятый «Повторить», — не сбой обновления.
            int last = Array.FindLastIndex(lines, l => l.Contains(" подмена: ", StringComparison.Ordinal));

            return lines.Skip(Math.Max(0, last))
                .Where(l => l.Contains("ERROR ", StringComparison.Ordinal))
                .Select(l => l[l.IndexOf("ERROR ", StringComparison.Ordinal)..].Trim())
                .Distinct()
                .ToList();
        }
        catch (Exception)
        {
            return [];
        }
    }
}
