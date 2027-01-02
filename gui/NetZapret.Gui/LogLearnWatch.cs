using System.IO;
using NetZapret.Core;
using NetZapret.Core.Rules;
using NetZapret.Core.Services;
using NetZapret.Supervisor;

namespace NetZapret.Gui;

/// <summary>
/// Сторож автопополнения IP-списков из журналов внешних клиентов (голос Discord и игровые серверы Roblox).
/// </summary>
/// <remarks>
/// <para>
/// Раз в полминуты, пока движки работают в выборочном «Гибриде» с активными маршрутами
/// туннеля и нужная часть стоит «через VPN», читает новые строки журналов и дописывает
/// незнакомые подсети /20 в соответствующий список.
/// </para>
/// <para>
/// Каждый экземпляр держит свой <see cref="LogTail"/>: <see cref="LogTail.ReadNew"/>
/// вычищает позиции отсутствующих в списке файлов, поэтому делить один хвост между
/// двумя разными клиентами нельзя.
/// </para>
/// </remarks>
internal sealed class LogLearnWatch
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(30);

    private static readonly LogLearnWatch DiscordVoice = new(
        isSettingEnabled: s => s.LearnDiscordVoice,
        isRoutedToVpn: DiscordVoiceLearn.RoutedToVpn,
        getLogPaths: () => DiscordVoiceLearn.LogPaths(),
        learn: log => DiscordVoiceLearn.Learn(log),
        journalTag: "голос Discord",
        journalAddedFormat: "дописаны сети из журнала Discord: {0} — заработают после перезапуска движков",
        offerFormat: "Голос Discord: новые адреса серверов — {0}");

    private static readonly LogLearnWatch RobloxServers = new(
        isSettingEnabled: s => s.LearnRobloxServers,
        isRoutedToVpn: RobloxServerLearn.RoutedToVpn,
        getLogPaths: () => RobloxServerLearn.LogPaths(),
        learn: log => RobloxServerLearn.Learn(log),
        journalTag: "Roblox",
        journalAddedFormat: "дописаны сети серверов из журнала Roblox: {0} — заработают после перезапуска движков",
        offerFormat: "Roblox: новые адреса игровых серверов — {0}");

    private readonly Func<AppSettings, bool> _isSettingEnabled;
    private readonly Func<IReadOnlyList<UserRuleEntry>, bool> _isRoutedToVpn;
    private readonly Func<IReadOnlyList<string>> _getLogPaths;
    private readonly Func<string, IReadOnlyList<string>> _learn;
    private readonly string _journalTag;
    private readonly string _journalAddedFormat;
    private readonly string _offerFormat;

    private readonly LogTail _tail = new();
    private bool _started;
    private string? _lastFailure;
    private DateTime _settingsStamp;
    private bool _enabledCache;
    private DateTime _rulesStamp;
    private bool _routedCache;

    private LogLearnWatch(
        Func<AppSettings, bool> isSettingEnabled,
        Func<IReadOnlyList<UserRuleEntry>, bool> isRoutedToVpn,
        Func<IReadOnlyList<string>> getLogPaths,
        Func<string, IReadOnlyList<string>> learn,
        string journalTag,
        string journalAddedFormat,
        string offerFormat)
    {
        _isSettingEnabled = isSettingEnabled;
        _isRoutedToVpn = isRoutedToVpn;
        _getLogPaths = getLogPaths;
        _learn = learn;
        _journalTag = journalTag;
        _journalAddedFormat = journalAddedFormat;
        _offerFormat = offerFormat;
    }

    public static void StartAll()
    {
        DiscordVoice.Start();
        RobloxServers.Start();
    }

    private void Start()
    {
        if (_started)
            return;

        _started = true;
        _ = Task.Run(RunAsync);
    }

    private bool IsEnabled()
    {
        var stamp = File.GetLastWriteTimeUtc(AppSettings.DefaultPath);
        if (stamp == _settingsStamp)
            return _enabledCache;

        var settings = AppSettings.Load(AppSettings.DefaultPath);

        // Вне выборочного «Гибрида» с активными маршрутами туннеля дописка IP-подсетей
        // в список «через VPN» либо не работает, либо избыточна (в полном TUN всё уже в VPN).
        _enabledCache = _isSettingEnabled(settings)
            && settings.Mode == OperatingMode.Selective
            && settings.TunnelCarriesRoutes;
        _settingsStamp = stamp;
        return _enabledCache;
    }

    private bool IsRoutedToVpn()
    {
        if (!File.Exists(UserRulesFile.DefaultPath))
            return false;

        var stamp = File.GetLastWriteTimeUtc(UserRulesFile.DefaultPath);
        if (stamp == _rulesStamp)
            return _routedCache;

        _routedCache = _isRoutedToVpn(RulesShare.Read(UserRulesFile.DefaultPath));
        _rulesStamp = stamp;
        return _routedCache;
    }

    private async Task RunAsync()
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

                Journal.Write(_journalTag, string.Format(_journalAddedFormat, networks));
                var offerText = string.Format(_offerFormat, networks);
                RestartOffer.ShowExternal(
                    key: $"ext:learn:{RestartOffer.NormalizeKeyPart(_journalTag)}",
                    category: Core.PendingChanges.PendingChangesDiff.CategoryRoutes,
                    label: offerText,
                    oldValue: string.Empty,
                    newValue: "применится после перезапуска",
                    balloonTitle: offerText);

                _lastFailure = null;
            }
            catch (Exception ex)
            {
                var message = ex.GetBaseException().Message;

                if (message != _lastFailure)
                    Journal.Write(_journalTag, "не вышло прочитать или дописать: " + message);

                _lastFailure = message;
            }
        }
    }

    private IReadOnlyList<string> Check()
    {
        if (!IsEnabled())
            return [];

        if (!EngineControl.IsRunning || !IsRoutedToVpn())
            return [];

        var log = _tail.ReadNew(_getLogPaths());

        return log.Length == 0 ? [] : _learn(log);
    }
}
