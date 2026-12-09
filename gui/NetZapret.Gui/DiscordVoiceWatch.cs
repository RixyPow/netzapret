using System.IO;
using System.Windows;
using System.Windows.Threading;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;

namespace NetZapret.Gui;

/// <summary>
/// Сторож голоса Discord: новые адреса из журнала Discord — в список голоса (владелец, 04.10).
/// </summary>
/// <remarks>
/// <para>
/// Раз в полминуты, пока движки работают и голос стоит «через VPN»
/// (<see cref="DiscordVoiceLearn.RoutedToVpn"/>): читает новые строки журналов
/// Discord и дописывает в список сети тех голосовых серверов, которых в нём
/// нет. Работает, пока жив интерфейс — окно или значок в трее.
/// </para>
/// <para>
/// Маршруты TUN движок берёт при запуске, поэтому дописанное заработает
/// после перезапуска. Сам сторож не перезапускает — звонок оборвался бы
/// посреди разговора: предлагает (<see cref="RestartOffer"/> — плашкой в окне
/// или уведомлением от значка в трее, если окна не видно) и пишет в журнал.
/// </para>
/// <para>
/// Правила читаются <see cref="RulesShare.Read"/>, а не <see cref="UserRulesFile.Load"/>:
/// тот испорченный файл отодвигает в сторону, а фоновому сторожу трогать
/// файл человека нельзя.
/// </para>
/// </remarks>
internal static class DiscordVoiceWatch
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    private static readonly LogTail Tail = new();

    private static bool _started;

    /// <summary>Последняя ошибка — чтобы не писать одну и ту же раз в полминуты.</summary>
    private static string? _lastFailure;

    private static DateTime _settingsStamp;
    private static bool _enabledCache;
    private static DateTime _rulesStamp;
    private static bool _routedCache;

    private static bool IsEnabled()
    {
        var stamp = File.GetLastWriteTimeUtc(Core.AppSettings.DefaultPath);
        if (stamp == _settingsStamp)
            return _enabledCache;

        var settings = Core.AppSettings.Load(Core.AppSettings.DefaultPath);

        // В «Десинке», «VPN только через прокси» и полном «Туннеле» (ProxyAll/ProxyStrict)
        // пополнение IP-списка голоса «через VPN» не нужно: либо туннель не несёт маршруты,
        // либо весь UDP и так уже идёт в TUN.
        _enabledCache = settings.LearnDiscordVoice
            && settings.Mode == OperatingMode.Selective
            && settings.TunnelCarriesRoutes;
        _settingsStamp = stamp;
        return _enabledCache;
    }

    private static bool IsRoutedToVpn()
    {
        if (!File.Exists(UserRulesFile.DefaultPath))
            return false;

        var stamp = File.GetLastWriteTimeUtc(UserRulesFile.DefaultPath);
        if (stamp == _rulesStamp)
            return _routedCache;

        _routedCache = DiscordVoiceLearn.RoutedToVpn(RulesShare.Read(UserRulesFile.DefaultPath));
        _rulesStamp = stamp;
        return _routedCache;
    }

    public static void Start(Dispatcher ui)
    {
        if (_started)
            return;

        _started = true;
        _ = Task.Run(() => RunAsync(ui));
    }

    private static async Task RunAsync(Dispatcher ui)
    {
        while (true)
        {
            await Task.Delay(Every).ConfigureAwait(false);

            try
            {
                var added = Check();

                if (added.Count == 0)
                    continue;

                var networks = string.Join(", ", added);

                Journal.Write("голос Discord", $"дописаны сети из журнала Discord: {networks} — заработают после перезапуска движков");

                RestartOffer.Show($"Голос Discord: новые адреса серверов — {networks}");

                _lastFailure = null;
            }
            catch (Exception ex)
            {
                var message = ex.GetBaseException().Message;

                if (message != _lastFailure)
                    Journal.Write("голос Discord", "не вышло прочитать или дописать: " + message);

                _lastFailure = message;
            }
        }
    }

    private static IReadOnlyList<string> Check()
    {
        // Выключатель в «Настройках маршрутов» (до 05.10 — «Ещё → Прочее») — перечитывается при смене файла.
        if (!IsEnabled())
            return [];

        if (!EngineControl.IsRunning || !IsRoutedToVpn())
            return [];

        var log = Tail.ReadNew(DiscordVoiceLearn.LogPaths());

        return log.Length == 0 ? [] : DiscordVoiceLearn.Learn(log);
    }
}
