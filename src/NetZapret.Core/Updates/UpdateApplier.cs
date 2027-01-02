using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace NetZapret.Core.Updates;

/// <summary>Сколько файлов уже заменено.</summary>
public sealed record ApplyProgress(int Done, int Total, string File);

/// <summary>Файл не заменился: какой, почему и кто его держит.</summary>
public sealed record ApplyFailure(string File, string Reason, IReadOnlyList<FileLocker> Lockers);

/// <summary>
/// Подмена файлов установки новыми — с копией прежних и откатом.
/// </summary>
/// <remarks>
/// <para>
/// Заменяет сценарий apply.cmd (владелец 12.10: своё окно вместо чёрного cmd,
/// «и ещё добавим возможность откатить при неудаче»). Сценарий копировал
/// robocopy: при сбое половина файлов оставалась новой, половина старой,
/// а человек видел «Update failed» по-английски — без имени файла и того,
/// кто его держит. Вернуть прежнюю версию было нечем.
/// </para>
/// <para>
/// Каждый заменяемый файл перед заменой копируется в <c>backup</c>, новые —
/// запоминаются: откат возвращает первые и стирает вторые. Повтор после сбоя
/// продолжает с того же места — заменённое второй раз не трогается, и копия
/// прежнего не перезаписывается новым.
/// </para>
/// <para>
/// Личные файлы (<see cref="UpdateInstaller.Preserved"/>) не трогаются — по
/// имени файла, как исключал их robocopy (<c>/XF</c>).
/// </para>
/// </remarks>
public sealed class UpdateApplier
{
    private readonly string _source;
    private readonly string _target;
    private readonly string _backup;
    private readonly string _log;
    private readonly IReadOnlyList<string> _files;
    private readonly HashSet<string> _done = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _backedUp = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _created = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="source">Распакованный новый выпуск.</param>
    /// <param name="target">Корень установки.</param>
    /// <param name="backup">Куда класть прежние файлы.</param>
    public UpdateApplier(string source, string target, string backup)
    {
        _source = Path.GetFullPath(source);
        _target = Path.GetFullPath(target);
        _backup = Path.GetFullPath(backup);
        _log = Path.Combine(_target, UpdateInstaller.LogFile);

        var keep = new HashSet<string>(
            UpdateInstaller.Preserved.Select(NormalizeRelative),
            StringComparer.OrdinalIgnoreCase);

        // Сама программа — последней: при сбое посреди подмены она остаётся
        // прежней и запускается с прежними файлами вокруг, а не новой среди старых.
        _files = Directory.EnumerateFiles(_source, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(_source, f))
            .Where(f => !keep.Contains(NormalizeRelative(f)))
            .OrderBy(f => string.Equals(Path.GetFileName(f), UpdateInstaller.Canonical, StringComparison.OrdinalIgnoreCase))
            .ThenBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public int Total => _files.Count;

    public int Done => _done.Count;

    /// <summary>Есть ли что откатывать.</summary>
    public bool CanRollBack => _backedUp.Count > 0 || _created.Count > 0;

    /// <summary>Сколько попыток на файл и пауза между ними: файл отпускают секундами, а не мгновенно.</summary>
    internal static int Attempts { get; set; } = 10;

    internal static TimeSpan Pause { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Ждёт, пока прежняя программа отпустит свой exe.</summary>
    public static async Task<bool> WaitForExitAsync(int processId, TimeSpan limit, CancellationToken cancellationToken)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            await process.WaitForExitAsync(cancellationToken).WaitAsync(limit, cancellationToken);
            return true;
        }
        catch (ArgumentException)
        {
            // Уже вышла.
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    /// <summary>
    /// Гасит всё, что запущено из папки установки, и выгружает драйвер перехвата.
    /// </summary>
    /// <remarks>
    /// Окно — не единственный, кто держит файлы папки: надзор — та же программа,
    /// рядом winws2 и sing-box, и пережившая остановку их копия держит свой
    /// файл до конца. По пути, а не по имени: чужой winws2 из Zapret GUI здесь
    /// ни при чём. Драйвер WinDivert держит свой .sys, пока загружен.
    /// Подменщик сам запущен из runtime\update — его это не касается.
    /// </remarks>
    public void StopLeftovers()
    {
        var prefix = _target.TrimEnd('\\') + "\\";
        int self = Environment.ProcessId;

        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (process.Id == self)
                    continue;

                var path = process.MainModule?.FileName;

                if (path is null || !path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (path.StartsWith(Path.Combine(_target, UpdateInstaller.StagingDirectory) + "\\", StringComparison.OrdinalIgnoreCase))
                    continue;

                Log($"снимаю {Path.GetFileName(path)} (PID {process.Id})");
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
            catch (Exception)
            {
                // Чужой процесс без доступа к пути — не наш.
            }
            finally
            {
                process.Dispose();
            }
        }

        if (NeedsDriverUnload(_source, _target))
        {
            foreach (var service in UpdateInstaller.DriverServices)
            {
                if (!IsOurDriverService(service, _target))
                    continue;

                try
                {
                    using var sc = Process.Start(new ProcessStartInfo("sc.exe", $"stop {service}")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true,
                    });

                    sc?.WaitForExit(5000);
                }
                catch (Exception)
                {
                    // Службы нет — нечего и выгружать.
                }
            }
        }
        else
        {
            Log("драйверы (.sys) в обновлении не изменились — выгрузка не нужна");
        }
    }

    /// <summary>
    /// Нужна ли выгрузка драйвера ядра перед подменой: <c>true</c>, если в обновлении
    /// есть <c>.sys</c>-файл, которого ещё нет в установке или который отличается побайтно.
    /// </summary>
    /// <remarks>
    /// Драйвер WinDivert (<c>Monkey64.sys</c>) не меняется от релиза к релизу, но Windows
    /// держит его файл, пока образ в памяти ядра (и под Riot Vanguard выгрузка может
    /// запереть его до перезагрузки: отчёт 04.12 — три сбоя <c>ERROR 32</c> при одинаковом
    /// <c>Monkey64.sys</c>). Не трогать неизменный <c>.sys</c> безопаснее, чем дёргать
    /// <c>sc stop Monkey</c> на каждом обновлении.
    /// </remarks>
    public static bool NeedsDriverUnload(string source, string target)
    {
        if (!Directory.Exists(source))
            return false;

        try
        {
            foreach (var srcFile in Directory.EnumerateFiles(source, "*.sys", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(source, srcFile);
                var dstFile = Path.Combine(target, rel);

                if (!File.Exists(dstFile) || !SameContent(srcFile, dstFile))
                    return true;
            }

            return false;
        }
        catch (Exception)
        {
            // Не удалось сверить — безопаснее попробовать выгрузить, как раньше.
            return true;
        }
    }

    private static bool IsDriverFile(string relativePath) =>
        relativePath.EndsWith(".sys", StringComparison.OrdinalIgnoreCase);

    /// <summary>Побайтное совпадение двух файлов (длина + SHA-256), без блокировки на запись.</summary>
    internal static bool SameContent(string sourcePath, string targetPath)
    {
        try
        {
            var srcInfo = new FileInfo(sourcePath);
            var dstInfo = new FileInfo(targetPath);

            if (!srcInfo.Exists || !dstInfo.Exists || srcInfo.Length != dstInfo.Length)
                return false;

            using var src = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var dst = new FileStream(targetPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            var srcHash = SHA256.HashData(src);
            var dstHash = SHA256.HashData(dst);

            return CryptographicOperations.FixedTimeEquals(srcHash, dstHash);
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Заменяет файлы; при сбое — какой файл и кто его держит.
    /// </summary>
    /// <returns><c>null</c> — все файлы на месте.</returns>
    /// <remarks>Повторный вызов продолжает с незаменённых.</remarks>
    public async Task<ApplyFailure?> CopyAsync(IProgress<ApplyProgress>? progress, CancellationToken cancellationToken)
    {
        Log($"подмена: {_files.Count} файлов, заменено раньше — {_done.Count}");

        foreach (var file in _files)
        {
            if (_done.Contains(file))
                continue;

            cancellationToken.ThrowIfCancellationRequested();

            var from = Path.Combine(_source, file);
            var to = Path.Combine(_target, file);

            // Неизменный драйвер ядра (.sys) не перезаписываем и не трогаем в откате:
            // пока драйвер загружен, перезапись даёт ERROR 32 без всякой пользы (04.12).
            if (IsDriverFile(file) && SameContent(from, to))
            {
                Log($"драйвер {file} не изменился — оставлен как есть");
                _done.Add(file);
                progress?.Report(new ApplyProgress(_done.Count, _files.Count, file));
                continue;
            }

            Exception? last = null;
            bool existed = File.Exists(to);
            var saved = Path.Combine(_backup, file);

            for (int attempt = 1; attempt <= Attempts; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(to)!);

                    // Копия прежнего — один раз до записи нового, чтобы повтор не затёр её новым.
                    // В _backedUp / _created записываем только после успешной замены (или частичного
                    // изменения целевого файла), чтобы CanRollBack не врал при отказе на первом же файле.
                    if (existed && !_backedUp.Contains(file) && !File.Exists(saved))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(saved)!);
                        File.Copy(to, saved, overwrite: true);
                    }

                    ClearReadOnly(to);
                    File.Copy(from, to, overwrite: true);

                    if (existed)
                        _backedUp.Add(file);
                    else
                        _created.Add(file);

                    last = null;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    if (!existed && File.Exists(to))
                        _created.Add(file);
                    else if (existed && File.Exists(saved) && (!File.Exists(to) || !SameContent(to, saved)))
                        _backedUp.Add(file);

                    last = ex;

                    if (attempt < Attempts)
                        await Task.Delay(Pause, cancellationToken);
                }
            }

            if (last is not null)
            {
                var lockers = FileLockers.Find(to);
                var who = lockers.Count == 0 ? "" : " — держит " + string.Join(", ", lockers.Select(FileLockers.Describe));

                // «ERROR » в начале — по нему FailedFiles находит сбой в журнале.
                Log($"ERROR {last.HResult & 0xFFFF} Copying File {to}: {last.Message}{who}");

                return new ApplyFailure(file, last.Message, lockers);
            }

            _done.Add(file);
            progress?.Report(new ApplyProgress(_done.Count, _files.Count, file));
        }

        Log("подмена закончена");
        return null;
    }

    /// <summary>Возвращает прежние файлы и стирает добавленные; сколько файлов не вернулось.</summary>
    public int RollBack()
    {
        int failed = 0;
        Log($"откат: вернуть {_backedUp.Count}, убрать {_created.Count}");

        // Убираем из _backedUp/_created/_done только то, что реально откатилось:
        // при частичном сбое (failed > 0) оставшиеся файлы сохраняют CanRollBack == true
        // и повторный вызов RollBack() доделывает только их.
        foreach (var file in _backedUp.ToList())
        {
            var targetPath = Path.Combine(_target, file);
            var backupPath = Path.Combine(_backup, file);

            if (Retry(() =>
            {
                var dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);
                ClearReadOnly(targetPath);
                File.Copy(backupPath, targetPath, overwrite: true);
            }))
            {
                _backedUp.Remove(file);
                _done.Remove(file);
            }
            else
            {
                failed++;
                Log($"ERROR откат: не вернулся {file}");
            }
        }

        foreach (var file in _created.ToList())
        {
            var path = Path.Combine(_target, file);

            if (!File.Exists(path) || Retry(() =>
            {
                ClearReadOnly(path);
                File.Delete(path);
            }))
            {
                _created.Remove(file);
                _done.Remove(file);
            }
            else
            {
                failed++;
                Log($"ERROR откат: не убран {file}");
            }
        }

        if (failed == 0)
            _done.Clear();

        Log(failed == 0 ? "откат закончен" : $"откат закончен, не вышло с {failed} файлами");
        return failed;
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
        catch (Exception)
        {
        }
    }

    private static bool Retry(Action action)
    {
        for (int attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                action();
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt < Attempts)
                    Thread.Sleep(Pause);
            }
        }

        return false;
    }

    private static string NormalizeRelative(string path) =>
        path.Replace('/', '\\').TrimStart('\\');

    /// <summary>
    /// Принадлежит ли служба драйвера нашей папке установки (по ImagePath в реестре),
    /// чтобы не дёргать чужой WinDivert (Zapret GUI и др.) при обновлении.
    /// </summary>
    private static bool IsOurDriverService(string serviceName, string targetRoot)
    {
        // Службы драйверов ядра (.sys) в реестре существуют только на Windows.
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey($@"SYSTEM\CurrentControlSet\Services\{serviceName}");
            if (key?.GetValue("ImagePath") is not string raw || string.IsNullOrWhiteSpace(raw))
                return false;

            var imagePath = raw.Trim().Trim('"');
            if (imagePath.StartsWith(@"\??\", StringComparison.Ordinal))
                imagePath = imagePath[4..];

            // Относительные пути служб Windows (например, System32\drivers\...) резолвятся
            // от %SystemRoot%, а не от текущего рабочего каталога процесса.
            if (!Path.IsPathRooted(imagePath) || (imagePath.Length >= 2 && imagePath[1] == ':' && (imagePath.Length < 3 || imagePath[2] is not ('\\' or '/'))))
                return false;

            var prefix = Path.GetFullPath(targetRoot).TrimEnd('\\') + "\\";
            return Path.GetFullPath(imagePath).StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private void Log(string line)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_log)!);
            File.AppendAllText(_log, $"{DateTime.Now:yyyy/MM/dd HH:mm:ss} {line}\r\n", new UTF8Encoding(false));
        }
        catch (Exception)
        {
            // Журнал — для разбора; без него подмена всё равно идёт.
        }
    }
}
