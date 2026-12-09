using System.IO;
using System.Windows.Threading;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;

namespace NetZapret.Gui;

/// <summary>
/// Наблюдение ради автопополнения — пока программа запущена (владелец 19.10).
/// </summary>
/// <remarks>
/// <para>
/// Прежде окно начинало наблюдение при каждом запуске, если у какой-то программы
/// в «Маршрутах» включено автопополнение, и оно шло весь день: у владельца
/// ради REPO.exe — 11,7 тыс. соединений за утро без единого запуска игры, и он
/// спросил, кто его включает. Теперь раз в три секунды смотрим, запущена ли
/// программа (<see cref="ProgramPresence"/>): запустилась — наблюдение
/// начинается, закрылась — останавливается, если его начали мы.
/// </para>
/// <para>
/// Три секунды — первые соединения игры при запуске важнее всего, их и
/// пополняют; перебор процессов стоит миллисекунды и идёт в фоне.
/// </para>
/// </remarks>
internal static class AutoFillWatch
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(3);

    private static readonly ProgramPresence Presence = new();

    private static bool _started;

    public static void Start(Dispatcher ui)
    {
        if (_started)
            return;

        _started = true;
        _ = Task.Run(() => RunAsync(ui));
    }

    private static async Task RunAsync(Dispatcher ui)
    {
        DateTime settingsStamp = DateTime.MinValue;
        DateTime rulesStamp = DateTime.MinValue;
        List<string> wanted = [];

        while (true)
        {
            try
            {
                var nextSettings = Stamp(AppSettings.DefaultPath);
                var nextRules = Stamp(UserRulesFile.DefaultPath);

                if (nextSettings != settingsStamp || nextRules != rulesStamp)
                {
                    var settings = AppSettings.Load(AppSettings.DefaultPath);

                    // И игры каталога, чьи серверы дописываются сейчас (21.10, ARC Raiders).
                    // Программы, выведенные из VPN целиком («Настройки туннеля» → «Программы мимо VPN»),
                    // при работающем туннеле не требуют автопополнения ETW: их трафик идёт мимо VPN
                    // без списков адресов, и держать ради них сессию ETW ядра незачем.
                    bool bypassActive = settings.Engines.Tunnel && !settings.Engines.IgnoreExclusions;

                    wanted = settings.ProgramRoutes
                        .Where(p => p.AutoFill && !(bypassActive && TunnelBypassPrograms.Contains(settings.TunnelBypassPrograms, p.Program)))
                        .Select(p => p.Program)
                        .Concat(LearnedGames(settings).Select(g => g.Program))
                        .ToList();

                    settingsStamp = nextSettings;
                    rulesStamp = nextRules;
                }

                // Некого ждать и никого не ведём — снимок всех процессов Windows не нужен.
                if (wanted.Count > 0 || Presence.Seen is not null)
                {
                    var running = wanted.Count > 0 ? Running() : [];
                    var change = Presence.Update(running, wanted, DateTimeOffset.Now);

                    if (change == PresenceChange.Appeared && Presence.Seen is { } program)
                        await ui.InvokeAsync(() => Views.WatchView.StartForProgramAsync(program)).Task.Unwrap().ConfigureAwait(false);
                    else if (change == PresenceChange.Gone)
                        await ui.InvokeAsync(Views.WatchView.StopForProgram).Task.ConfigureAwait(false);
                }
            }
            catch (Exception)
            {
                // Не прочитались настройки или процессы — посмотрим через три секунды.
            }

            await Task.Delay(Every).ConfigureAwait(false);
        }
    }

    private static DateTime Stamp(string path) =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    /// <summary>
    /// Игры каталога, чьи серверы дописываются сейчас (<see cref="GameServerLearn.Active"/>).
    /// </summary>
    /// <remarks>
    /// <see cref="RulesShare.Read"/>: испорченный файл правил фоновому трогать нельзя.
    /// Правила читаются, только если выключатель хоть одной игры включён.
    /// </remarks>
    internal static IReadOnlyList<LearnedGame> LearnedGames(AppSettings settings) =>
        settings.Mode == OperatingMode.Selective
        && settings.TunnelCarriesRoutes
        && GameServerLearn.All.Any(g => g.On(settings))
        && File.Exists(UserRulesFile.DefaultPath)
            ? GameServerLearn.Active(settings, RulesShare.Read(UserRulesFile.DefaultPath))
            : [];

    /// <summary>Снимок имён запущенных процессов через <see cref="ProcessSnapshot"/>.</summary>
    internal static List<string> Running() =>
        ProcessSnapshot.List().Select(p => p.Name).ToList();
}
