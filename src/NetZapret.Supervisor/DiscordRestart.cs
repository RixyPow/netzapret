using System.Diagnostics;

namespace NetZapret.Supervisor;

/// <summary>
/// Перезапуск клиента Discord после смены его маршрута (<see cref="Core.AppSettings.OfferDiscordRestart"/>).
/// </summary>
/// <remarks>
/// Discord запоминает голосовые серверы и соединения на весь сеанс: после смены
/// маршрута он продолжает ходить по-старому до перезапуска клиента. Сам по себе
/// перезапуск никогда не делается — только с явного согласия пользователя.
/// </remarks>
public static class DiscordRestart
{
    public sealed record Outcome(bool Ok, string Message);

    private static readonly string[] ProcessNames = ["Discord", "DiscordPTB", "DiscordCanary"];

    /// <summary>Относится ли изменённый маршрут (имя списка, домен или процесс) к Discord.</summary>
    public static bool IsDiscordRoute(string? value) =>
        !string.IsNullOrWhiteSpace(value)
        && value.Contains("discord", StringComparison.OrdinalIgnoreCase);

    /// <summary>Запущен ли сейчас процесс Discord (обычный, PTB или Canary).</summary>
    public static bool IsRunning()
    {
        foreach (var name in ProcessNames)
        {
            var running = Process.GetProcessesByName(name);
            bool any = running.Length > 0;
            foreach (var process in running)
                process.Dispose();
            if (any)
                return true;
        }

        return false;
    }

    /// <summary>Закрывает все процессы Discord и запускает найденные exe заново.</summary>
    public static Task<Outcome> RestartAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => Restart(), cancellationToken);

    private static Outcome Restart()
    {
        var running = new List<Process>();
        try
        {
            var exePaths = new List<string>();
            var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var name in ProcessNames)
            {
                var found = Process.GetProcessesByName(name);
                running.AddRange(found);

                foreach (var process in found)
                {
                    try
                    {
                        if (process.MainModule?.FileName is { Length: > 0 } path && seenPaths.Add(path))
                            exePaths.Add(path);
                    }
                    catch (Exception)
                    {
                    }
                }
            }

            if (running.Count == 0)
                return new Outcome(false, "Discord сейчас не запущен.");

            foreach (var process in running)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                    process.WaitForExit(10_000);
                }
                catch (Exception)
                {
                }
            }

            var existing = exePaths.Where(File.Exists).ToList();
            if (existing.Count == 0)
                return new Outcome(true, "Discord закрыт; запустите его вручную — путь к файлу определить не удалось.");

            foreach (var exePath in existing)
                StartUnelevated(exePath);

            return new Outcome(true, "Discord перезапущен.");
        }
        catch (Exception ex)
        {
            return new Outcome(false, "Не удалось перезапустить Discord: " + ex.GetBaseException().Message);
        }
        finally
        {
            foreach (var process in running)
                process.Dispose();
        }
    }

    /// <summary>
    /// Запускает Discord через проводник Windows, чтобы из окна администратора
    /// клиент не стартовал с повышенными правами (иначе ломаются перетаскивание
    /// файлов и глобальные горячие клавиши).
    /// </summary>
    private static void StartUnelevated(string exePath)
    {
        try
        {
            var explorer = new ProcessStartInfo("explorer.exe");
            explorer.ArgumentList.Add(exePath);
            using var started = Process.Start(explorer);
            if (started is not null)
                return;
        }
        catch (Exception)
        {
        }

        using var fallback = Process.Start(new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = true,
        });
    }
}
