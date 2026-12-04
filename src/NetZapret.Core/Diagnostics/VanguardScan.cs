using System.Diagnostics;
using Microsoft.Win32;

namespace NetZapret.Core.Diagnostics;

/// <summary>Состояние античита ядра Riot Vanguard на компьютере.</summary>
/// <param name="GameRunning">Сейчас запущена защищённая игра (Valorant или League of Legends).</param>
/// <param name="GameProcess">Имя найденного игрового процесса (без <c>.exe</c>); <c>null</c>, если игры нет.</param>
/// <param name="ServiceRunning">Активен процесс службы <c>vgc.exe</c>.</param>
/// <param name="DriverInstalled">В реестре служб Windows установлен драйвер ядра <c>vgk</c>.</param>
public sealed record VanguardState(
    bool GameRunning,
    string? GameProcess,
    bool ServiceRunning,
    bool DriverInstalled)
{
    /// <summary>Запущена игра или активна пользовательская служба <c>vgc.exe</c>.</summary>
    public bool Active => GameRunning || ServiceRunning;

    /// <summary>Vanguard присутствует в системе (активен или установлен драйвер <c>vgk</c>).</summary>
    public bool Present => Active || DriverInstalled;

    /// <summary>Краткое описание для отчёта <c>network.txt</c>.</summary>
    public string Describe()
    {
        if (!Present)
            return "не найден";

        var parts = new List<string>(3);

        if (GameRunning)
            parts.Add($"работает игра ({GameProcess})");

        if (ServiceRunning)
            parts.Add("служба vgc активна");

        if (DriverInstalled)
            parts.Add("драйвер vgk установлен");

        return "Riot Vanguard: " + string.Join(", ", parts);
    }
}

/// <summary>
/// Определяет наличие и активность Riot Vanguard (<c>vgk.sys</c>, <c>vgc.exe</c> и защищённых игр).
/// </summary>
/// <remarks>
/// <para>
/// Заведено по разбору отчёта 04.12: после запуска Valorant перезапуск движков NetZapret
/// приводил к одновременному отказу <c>wintun</c> («previous version of the driver is still in memory»)
/// и <c>WinDivert</c> (код 2 при наличии <c>Monkey64.sys</c> на диске), причём вне сессий Valorant
/// 22 перезапуска подряд проходили без ошибок.
/// </para>
/// <para>
/// Только чтение: список процессов и ветка реестра <c>Services\vgk</c>. Службы и драйверы
/// программа не трогает.
/// </para>
/// </remarks>
public static class VanguardScan
{
    /// <summary>Имена процессов игр под защитой Vanguard (без расширения).</summary>
    private static readonly string[] GameProcesses =
    [
        "VALORANT-Win64-Shipping",
        "League of Legends",
    ];

    private const string ServiceProcess = "vgc";

    /// <summary>Проверяет текущее состояние Riot Vanguard на машине.</summary>
    public static VanguardState Detect()
    {
        var names = new List<string>();

        try
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    try
                    {
                        names.Add(process.ProcessName);
                    }
                    catch (Exception)
                    {
                        // Процесс мог завершиться или не отдать имя.
                    }
                }
            }
        }
        catch (Exception)
        {
        }

        return Classify(names, IsDriverRegistered());
    }

    /// <summary>Чистая классификация по именам запущенных процессов и наличию службы <c>vgk</c>.</summary>
    public static VanguardState Classify(IEnumerable<string> runningProcessNames, bool driverInstalled)
    {
        string? game = null;
        bool service = false;

        foreach (var raw in runningProcessNames)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var name = raw.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? raw[..^4] : raw;

            if (!service && string.Equals(name, ServiceProcess, StringComparison.OrdinalIgnoreCase))
            {
                service = true;
                continue;
            }

            if (game is null)
            {
                foreach (var known in GameProcesses)
                {
                    if (string.Equals(name, known, StringComparison.OrdinalIgnoreCase))
                    {
                        game = known;
                        break;
                    }
                }
            }
        }

        return new VanguardState(game is not null, game, service, driverInstalled);
    }

    private static bool IsDriverRegistered()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\vgk");
            return key is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }
}
