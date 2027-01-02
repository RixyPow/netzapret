using System.Diagnostics;
using System.Text;
using NetZapret.Core;

namespace NetZapret.Supervisor;

/// <summary>
/// Замок супервизора: файл, открытый на запись всё время его жизни.
/// </summary>
/// <remarks>
/// <para>
/// Прежде о живом супервизоре знал только файл состояния, а он пишется,
/// когда движки уже подняты, — до двадцати секунд после старта. В это
/// окно второй супервизор прежнего не видел. Отчёт reaass, 01.10: два
/// «Запустить» подряд подняли два супервизора с разницей в секунду, второй
/// снял движки первого как «без хозяина», и они гасили друг друга до «сдаюсь».
/// </para>
/// <para>
/// Файл, а не именованный мьютекс: мьютекс принадлежит потоку, а супервизор
/// живёт в асинхронном коде, где продолжение уходит на другой поток. Файл
/// держит процесс, и умерший процесс отпускает его сам — не остаётся ни
/// «брошенного» замка, ни ручной уборки. Внутри — номер процесса: держатель
/// разрешает читать, и сменщик узнаёт, кого снимать.
/// </para>
/// </remarks>
public sealed class SupervisorLock : IDisposable
{
    private readonly FileStream _file;

    private SupervisorLock(FileStream file) => _file = file;

    public static string DefaultPath => AppPaths.RuntimePath("supervisor.lock");

    /// <summary>Берёт замок; занят — <c>null</c>.</summary>
    public static SupervisorLock? TryAcquire(string? path = null)
    {
        var target = path ?? DefaultPath;

        try
        {
            var directory = Path.GetDirectoryName(target);

            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            // На Windows FileShare.Read запрещает второе открытие на запись, разрешая чтение PID;
            // на Linux .NET ставит эксклюзивный flock(LOCK_EX | LOCK_NB) только при FileShare.None,
            // тогда как FileShare.ReadWrite открывает файл без flock и позволяет прочитать PID.
            var share = OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None;
            var file = new FileStream(target, FileMode.OpenOrCreate, FileAccess.ReadWrite, share);

            try
            {
                var pidText = Environment.ProcessId.ToString();
                var number = Encoding.ASCII.GetBytes(pidText);
                file.SetLength(0);
                file.Write(number);
                file.Flush(flushToDisk: true);

                // На Unix .NET ставит flock(LOCK_SH) даже при FileShare.ReadWrite, поэтому
                // читать заблокированный FileShare.None файл напрямую нельзя: дублируем PID
                // в незаблокированный sidecar-файл <lock>.pid, который читается только пока
                // сам <lock> удерживается ядром.
                if (!OperatingSystem.IsWindows())
                    AtomicFile.WriteAllText(PidSidecarPath(target), pidText);
            }
            catch
            {
                file.Dispose();
                throw;
            }

            return new SupervisorLock(file);
        }
        catch (Exception ex) when (SupervisorState.IsBusy(ex))
        {
            return null;
        }
    }

    private static string PidSidecarPath(string lockPath) => lockPath + ".pid";

    /// <summary>Номер процесса, держащего замок; никто не держит — <c>null</c>.</summary>
    public static int? Holder(string? path = null)
    {
        var target = path ?? DefaultPath;

        if (!File.Exists(target))
            return null;

        try
        {
            // Открылся без отказа — значит, не держит никто: номер внутри от умершего.
            // На Linux пробуем FileShare.None (flock LOCK_EX | LOCK_NB), на Windows — FileShare.ReadWrite.
            var probeShare = OperatingSystem.IsWindows() ? FileShare.ReadWrite : FileShare.None;
            using var probe = new FileStream(target, FileMode.Open, FileAccess.ReadWrite, probeShare);
            return null;
        }
        catch (Exception ex) when (SupervisorState.IsBusy(ex))
        {
            // Держат — читаем, кто.
        }

        // Между SetLength(0) и Write/Flush в TryAcquire файл на мгновение пуст (0 байт):
        // делаем до 4 коротких повторов, чтобы не вернуть null при живом держателе.
        var pidSource = OperatingSystem.IsWindows() ? target : PidSidecarPath(target);
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                if (!File.Exists(pidSource))
                {
                    if (attempt < 3)
                        Thread.Sleep(25);
                    continue;
                }

                using var read = new FileStream(pidSource, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(read, Encoding.ASCII);

                var text = reader.ReadToEnd().Trim();
                if (int.TryParse(text, out int id) && id > 0)
                    return id;
            }
            catch (Exception ex) when (SupervisorState.IsBusy(ex))
            {
            }

            if (attempt < 3)
                Thread.Sleep(25);
        }

        return null;
    }

    private static readonly string[] KnownHostProcessNames =
    [
        "NetZapret",
        "NetZapret.App",
        "netzapretd",
    ];

    /// <summary>
    /// Жив ли процесс и тот ли это exe, что у нас.
    /// </summary>
    /// <remarks>
    /// Номер процесса ОС отдаёт заново: по старому номеру из файла можно снять
    /// чужую программу. Принимаем либо собственное имя процесса, либо один из
    /// штатных хостов супервизора NetZapret (окно WPF, окно Avalonia, демон netzapretd).
    /// </remarks>
    public static bool IsOurs(int processId)
    {
        if (processId <= 0 || processId == Environment.ProcessId)
            return false;

        try
        {
            using var process = Process.GetProcessById(processId);
            if (process.HasExited)
                return false;

            using var self = Process.GetCurrentProcess();
            var name = process.ProcessName;

            if (string.Equals(name, self.ProcessName, StringComparison.OrdinalIgnoreCase))
                return true;

            foreach (var known in KnownHostProcessNames)
            {
                if (string.Equals(name, known, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void Dispose() => _file.Dispose();
}
