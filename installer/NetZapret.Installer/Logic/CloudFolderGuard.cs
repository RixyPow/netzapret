using System;
using System.IO;

namespace NetZapret.Installer.Logic
{
    /// <summary>
    /// Выбор безопасной папки установки по умолчанию и предупреждение об облачных дисках
    /// (OneDrive, Dropbox, Google Диск, Яндекс Диск), которые ломают автообновление и журналы.
    /// </summary>
    public static class CloudFolderGuard
    {
        private static readonly string[] CloudMarkers =
        {
            "OneDrive",
            "Dropbox",
            "Google Drive",
            "Google Диск",
            "YandexDisk",
            "Яндекс Диск",
            "iCloudDrive",
        };

        /// <summary>
        /// Папка по умолчанию: <c>%LOCALAPPDATA%\NetZapret</c>.
        /// Не требует прав администратора при распаковке и никогда не синхронизируется с OneDrive.
        /// </summary>
        public static string DefaultInstallDirectory()
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localAppData))
                return @"C:\NetZapret";

            return Path.Combine(localAppData, "NetZapret");
        }

        /// <summary>Есть ли в папке уже установленный <c>NetZapret.exe</c>.</summary>
        public static bool HasExistingInstallation(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                return File.Exists(Path.Combine(path.Trim(), "NetZapret.exe"));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Возвращает название облачного диска, если путь попадает в синхронизируемую папку,
        /// иначе <c>null</c>.
        /// </summary>
        public static string? DetectCloudFolder(string? path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;

            string full;
            try
            {
                full = Path.GetFullPath(path!.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch
            {
                return null;
            }

            foreach (var envVar in new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" })
            {
                var root = Environment.GetEnvironmentVariable(envVar);
                if (!string.IsNullOrWhiteSpace(root))
                {
                    var normRoot = Path.GetFullPath(root!.Trim()).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                    if (full.Equals(normRoot, StringComparison.OrdinalIgnoreCase)
                        || full.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    {
                        return "OneDrive";
                    }
                }
            }

            var segments = full.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            foreach (var seg in segments)
            {
                foreach (var marker in CloudMarkers)
                {
                    if (seg.Equals(marker, StringComparison.OrdinalIgnoreCase)
                        || seg.StartsWith(marker + " ", StringComparison.OrdinalIgnoreCase)
                        || seg.StartsWith(marker + "-", StringComparison.OrdinalIgnoreCase))
                    {
                        return marker;
                    }
                }
            }

            return null;
        }
    }
}
