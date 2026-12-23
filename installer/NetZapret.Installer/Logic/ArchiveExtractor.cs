using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace NetZapret.Installer.Logic
{
    public sealed class ExtractProgress
    {
        public int Done { get; set; }
        public int Total { get; set; }
        public string CurrentFile { get; set; } = string.Empty;
    }

    public sealed class ExtractResult
    {
        public string ExecutablePath { get; set; } = string.Empty;
        public int ExtractedFiles { get; set; }
        public int PreservedFiles { get; set; }
    }

    /// <summary>
    /// Распаковывает архив NetZapret в целевую папку с проверкой структуры, защитой от Zip-Slip
    /// и сохранением личных настроек, подписок и данных модов при повторной установке поверх.
    /// </summary>
    public static class ArchiveExtractor
    {
        public const string ExecutableName = "NetZapret.exe";
        private const int MaxEntries = 8192;
        internal static long MaxTotalExtractedBytes = 1024L * 1024 * 1024;

        /// <summary>То же множество неприкосновенных личных файлов, что и в UpdateInstaller.Preserved.</summary>
        private static readonly HashSet<string> PreservedFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "config/netzapret.json",
            "config/subscriptions.json",
            "config/warp.json",
            "config/dns.user.json",
            "config/preset-order.json",
            "config/mods.json",
            "config/rules.user.yaml",
            "config/addresses.yaml",
            "config/catalog.yaml",
        };

        /// <summary>Префиксы личных папок, чьи существующие файлы установщик не перезаписывает.</summary>
        private static readonly string[] PreservedPrefixes =
        {
            "config/subscriptions/",
            "config/lists/own/",
            "runtime/",
            "reports/",
            "logs/",
        };

        public static Task<ExtractResult> ExtractAsync(
            string zipPath,
            string targetDirectory,
            IProgress<ExtractProgress>? progress,
            CancellationToken cancellationToken)
        {
            return Task.Run(() => Extract(zipPath, targetDirectory, progress, cancellationToken), cancellationToken);
        }

        public static ExtractResult Extract(
            string zipPath,
            string targetDirectory,
            IProgress<ExtractProgress>? progress,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(zipPath) || !File.Exists(zipPath))
                throw new FileNotFoundException("Архив для установки не найден.", zipPath);

            var fullTarget = Path.GetFullPath(targetDirectory.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (fullTarget.Length == 2 && fullTarget[1] == ':')
                fullTarget += Path.DirectorySeparatorChar;
            var targetPrefix = fullTarget.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? fullTarget
                : fullTarget + Path.DirectorySeparatorChar;

            using var archive = ZipFile.OpenRead(zipPath);

            // Защита от архива с сотнями тысяч пустых записей-каталогов.
            if (archive.Entries.Count > MaxEntries * 2)
                throw new InvalidDataException($"Слишком много записей в архиве ({archive.Entries.Count}).");

            // Определяем корень внутри архива: NetZapret.exe либо в корне, либо внутри одной общей папки.
            string? stripPrefix = FindRootPrefix(archive);
            if (stripPrefix == null)
            {
                throw new InvalidDataException(
                    $"В архиве не найден файл {ExecutableName}. Убедитесь, что выбран архив выпуска NetZapret.");
            }

            var fileEntries = new List<Tuple<ZipArchiveEntry, string>>();
            foreach (var entry in archive.Entries)
            {
                // Папки пропускаем отдельно — создадим по мере записи файлов.
                if (string.IsNullOrEmpty(entry.Name))
                    continue;

                var normalized = NormalizeEntryPath(entry.FullName);
                if (stripPrefix.Length > 0)
                {
                    if (!normalized.StartsWith(stripPrefix, StringComparison.OrdinalIgnoreCase))
                        continue;
                    normalized = normalized.Substring(stripPrefix.Length);
                }

                if (string.IsNullOrWhiteSpace(normalized))
                    continue;

                fileEntries.Add(Tuple.Create(entry, normalized));
            }

            // NetZapret.exe записываем последним, чтобы при обрыве посреди распаковки не оставить битый комплект.
            fileEntries.Sort((a, b) =>
            {
                bool aExe = string.Equals(a.Item2, ExecutableName, StringComparison.OrdinalIgnoreCase);
                bool bExe = string.Equals(b.Item2, ExecutableName, StringComparison.OrdinalIgnoreCase);
                if (aExe != bExe) return aExe ? 1 : -1;
                return StringComparer.OrdinalIgnoreCase.Compare(a.Item2, b.Item2);
            });

            if (fileEntries.Count > MaxEntries)
                throw new InvalidDataException($"Слишком много файлов в архиве ({fileEntries.Count}).");

            Directory.CreateDirectory(fullTarget);
            if (IsReparsePoint(fullTarget))
                throw new InvalidDataException("Целевая папка установки является символической ссылкой.");

            int done = 0;
            int total = fileEntries.Count;
            int extracted = 0;
            int preserved = 0;
            long totalExtractedBytes = 0;
            var copyBuffer = new byte[64 * 1024];

            foreach (var item in fileEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();

                var entry = item.Item1;
                var relPath = item.Item2;
                if (!IsSafeArchiveEntryPath(entry.FullName) || !IsSafeArchiveEntryPath(relPath))
                    throw new InvalidDataException($"Архив содержит небезопасный путь: {entry.FullName}");

                var osRelPath = relPath.Replace('/', Path.DirectorySeparatorChar);
                var destPath = Path.GetFullPath(Path.Combine(fullTarget, osRelPath));

                // Защита от Zip-Slip (выход за пределы папки установки через ../).
                if (!destPath.StartsWith(targetPrefix, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Архив содержит небезопасный путь: {entry.FullName}");

                // Канонический относительный путь после Path.GetFullPath — исключает обход вроде config/../config/netzapret.json.
                var canonicalRel = destPath.Substring(targetPrefix.Length).Replace(Path.DirectorySeparatorChar, '/');

                if (ShouldPreserveExisting(canonicalRel) && File.Exists(destPath))
                {
                    preserved++;
                    done++;
                    Report(progress, done, total, canonicalRel);
                    continue;
                }

                var parentDir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(parentDir))
                    Directory.CreateDirectory(parentDir!);

                if (HasReparsePointBetween(fullTarget, destPath))
                    throw new InvalidDataException($"Обнаружена символическая ссылка на пути распаковки: {osRelPath}");

                ClearReadOnly(destPath);

                bool wroteIncomplete = false;
                try
                {
                    using var src = entry.Open();
                    using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
                    wroteIncomplete = true;
                    int read;
                    while ((read = src.Read(copyBuffer, 0, copyBuffer.Length)) > 0)
                    {
                        // Проверяем отмену на каждом блоке (важно для 109 МБ sing-box.exe),
                        // чтобы кнопка «Отмена» срабатывала сразу и не оставляла битый файл.
                        cancellationToken.ThrowIfCancellationRequested();
                        totalExtractedBytes += read;
                        if (totalExtractedBytes > MaxTotalExtractedBytes)
                            throw new InvalidDataException("Размер распакованного архива превышает допустимый предел (1 ГБ).");
                        dst.Write(copyBuffer, 0, read);
                    }

                    wroteIncomplete = false;
                }
                catch (OperationCanceledException)
                {
                    TryDeletePartial(destPath, wroteIncomplete);
                    throw;
                }
                catch (InvalidDataException)
                {
                    TryDeletePartial(destPath, wroteIncomplete);
                    throw;
                }
                catch (IOException ex)
                {
                    TryDeletePartial(destPath, wroteIncomplete);
                    throw new IOException(
                        $"Не удалось записать файл «{osRelPath}» — он занят другой программой. Закройте NetZapret (в том числе в трее) и повторите попытку.",
                        ex);
                }
                catch (UnauthorizedAccessException ex)
                {
                    TryDeletePartial(destPath, wroteIncomplete);
                    throw new UnauthorizedAccessException(
                        $"Нет прав на запись «{osRelPath}». Выберите другую папку (например, %LOCALAPPDATA%\\NetZapret) или закройте запущенный NetZapret.",
                        ex);
                }

                extracted++;
                done++;
                if (done == total || done % 15 == 0)
                    Report(progress, done, total, relPath);
            }

            var exePath = Path.Combine(fullTarget, ExecutableName);
            if (!File.Exists(exePath))
                throw new InvalidDataException($"После распаковки не найден файл {ExecutableName}.");

            return new ExtractResult
            {
                ExecutablePath = exePath,
                ExtractedFiles = extracted,
                PreservedFiles = preserved,
            };
        }

        public static bool ShouldPreserveExisting(string normalizedRelativePath)
        {
            if (PreservedFiles.Contains(normalizedRelativePath))
                return true;

            foreach (var prefix in PreservedPrefixes)
            {
                if (normalizedRelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            // Данные установленных модов: mods/<id>/data/...
            if (normalizedRelativePath.StartsWith("mods/", StringComparison.OrdinalIgnoreCase))
            {
                var parts = normalizedRelativePath.Split('/');
                if (parts.Length >= 4 && string.Equals(parts[2], "data", StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        private static string? FindRootPrefix(ZipArchive archive)
        {
            foreach (var entry in archive.Entries)
            {
                var norm = NormalizeEntryPath(entry.FullName);
                if (string.Equals(norm, ExecutableName, StringComparison.OrdinalIgnoreCase))
                    return string.Empty;
            }

            // Допускаем одну общую вложенную папку (например, NetZapret-1.9.1/NetZapret.exe).
            foreach (var entry in archive.Entries)
            {
                var norm = NormalizeEntryPath(entry.FullName);
                int slash = norm.IndexOf('/');
                if (slash > 0)
                {
                    var folder = norm.Substring(0, slash);
                    if (folder == "." || folder == ".." || !IsSafeArchiveEntryPath(folder))
                        continue;

                    var rest = norm.Substring(slash + 1);
                    if (string.Equals(rest, ExecutableName, StringComparison.OrdinalIgnoreCase))
                        return norm.Substring(0, slash + 1);
                }
            }

            return null;
        }

        private static readonly HashSet<string> ReservedDeviceNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "CON", "PRN", "AUX", "NUL",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        };

        internal static bool IsSafeArchiveEntryPath(string fullName)
        {
            if (string.IsNullOrEmpty(fullName))
                return false;

            if (fullName[0] == '/' || fullName[0] == '\\')
                return false;

            var trimmed = fullName.TrimEnd('/', '\\');
            if (trimmed.Length == 0)
                return false;

            foreach (var segment in trimmed.Split('/', '\\'))
            {
                if (segment.Length == 0)
                    return false;

                // Выход за пределы корня через «..» проверяется ниже по каноническому Path.GetFullPath,
                // а внутрикорневой config/../config/netzapret.json сворачивается для ShouldPreserveExisting.
                if (segment == "." || segment == "..")
                    continue;

                var last = segment[segment.Length - 1];
                if (last == ' ' || last == '.')
                    return false;

                if (segment.IndexOfAny(new[] { ':', '<', '>', '"', '|', '?', '*' }) >= 0)
                    return false;

                for (int i = 0; i < segment.Length; i++)
                {
                    if (segment[i] < 0x20)
                        return false;
                }

                var dot = segment.IndexOf('.');
                var stem = (dot >= 0 ? segment.Substring(0, dot) : segment).TrimEnd(' ');
                if (ReservedDeviceNames.Contains(stem))
                    return false;
            }

            return true;
        }

        private static bool IsReparsePoint(string path)
        {
            try
            {
                if (!File.Exists(path) && !Directory.Exists(path))
                    return false;

                return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
            }
            catch
            {
                return true;
            }
        }

        private static bool HasReparsePointBetween(string rootFolder, string targetPath)
        {
            var rootClean = Path.GetFullPath(rootFolder)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var current = Path.GetFullPath(targetPath);

            while (!string.IsNullOrEmpty(current))
            {
                if (IsReparsePoint(current))
                    return true;

                if (string.Equals(current, rootClean, StringComparison.OrdinalIgnoreCase))
                    break;

                var parent = Path.GetDirectoryName(current);
                if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.OrdinalIgnoreCase))
                    break;

                current = parent!;
            }

            return false;
        }

        private static void ClearReadOnly(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return;

                var attrs = File.GetAttributes(path);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
            catch
            {
            }
        }

        private static void TryDeletePartial(string path, bool wroteIncomplete)
        {
            if (!wroteIncomplete)
                return;

            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch
            {
            }
        }

        private static string NormalizeEntryPath(string fullName)
        {
            return fullName.Replace('\\', '/').TrimStart('/');
        }

        private static void Report(IProgress<ExtractProgress>? progress, int done, int total, string file)
        {
            progress?.Report(new ExtractProgress
            {
                Done = done,
                Total = total,
                CurrentFile = file,
            });
        }
    }
}
