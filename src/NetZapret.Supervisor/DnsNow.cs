using NetZapret.Core;
using NetZapret.Proxy;

namespace NetZapret.Supervisor;

/// <summary>
/// Куда сейчас идут имена — строкой для вкладки DNS.
/// </summary>
/// <remarks>
/// <para>
/// Обсуждение №55: при «авто» не было видно, спрашивает ли движок выбранный
/// резолвер напрямую или уже ушёл на запасной или в туннель. Надзор это знает
/// (<see cref="ServiceState.DnsNotice"/>) и пишет на «Главную», только когда
/// что-то не так, — на вкладке DNS строка есть всегда.
/// </para>
/// <para>
/// И второе оттуда же: в «Десинке» без движка ради DNS выбранный резолвер
/// не спрашивается вовсе — имена разрешает Windows своим DNS, — а вкладка
/// этого не говорила (таблица человека: «напрямую» в «Десинке» — провайдер).
/// </para>
/// </remarks>
public static class DnsNow
{
    /// <param name="state">Состояние надзора; <c>null</c> — файла нет.</param>
    /// <param name="engineResolver">
    /// Адрес резолвера, с которым собран работающий движок (<c>remote</c> его
    /// конфига); <c>null</c> — не прочли. Расходится с настройками — выбор ещё
    /// не применён.
    /// </param>
    public static string Describe(AppSettings settings, SupervisorState? state, string? engineResolver)
    {
        if (state is null || !state.IsSupervisorAlive())
            return "Сейчас: движки не запущены — имена разрешает сама Windows.";

        if (state.Services.FirstOrDefault(s => s.Name is "sing-box" or DnsEngine.ServiceName) is not { } engine)
            // Не длиннее двух строк на узком окне: место под строку — ровно две.
            return "Сейчас: DNS-движок выключен — имена разрешает сама Windows (возможен перехват НСДИ).";

        if (engine.DnsNotice is { Length: > 0 } notice)
            return "Сейчас: " + notice + ".";

        var compiledMode = EffectiveCompiledMode(settings);
        bool isSplit = engine.Name != DnsEngine.ServiceName
            && !settings.UseRouterDns
            && settings.DnsCryptActive is null
            && settings.ModDnsActive is not { IsLoopback: true }
            && compiledMode == DnsMode.Split;

        var resolver = settings.UseRouterDns ? $"роутер {settings.RouterDnsAddress}"
            : settings.DnsCryptActive is { } crypt ? DnsCrypt.Describe(crypt).Title + " через dnscrypt-proxy"
            : settings.ModDnsActive is { } modDns ? $"{modDns.Name} (мод)"
            : isSplit && !string.Equals(settings.EffectiveDirectDnsServer, settings.EffectiveTunnelDnsServer, StringComparison.OrdinalIgnoreCase)
                ? $"прямой: {DnsSpare.Describe(settings.EffectiveDirectDnsServer)}, туннель: {DnsSpare.Describe(settings.EffectiveTunnelDnsServer)}"
            : DnsSpare.Describe(compiledMode == DnsMode.Tunnel ? settings.EffectiveTunnelDnsServer : settings.EffectiveDirectDnsServer);

        var path = engine.Name == DnsEngine.ServiceName ? "движком, напрямую"
            : settings.ModDnsActive is { IsLoopback: true } || settings.DnsCryptActive is not null || settings.UseRouterDns ? "напрямую"
            : isSplit ? "раздельный (Split-DNS)"
            : compiledMode == DnsMode.Tunnel ? "через туннель"
            : "напрямую";

        var said = $"Сейчас: {resolver}, {path}.";

        // Выбран другой, а движок ещё со старым — сказать, у кого спрашивают на деле.
        // Учитываем и переключения на/с DNS роутера / DNSCrypt, и автообновлённые
        // адреса (AddressesByName: settings.DnsServer может хранить старый адрес).
        var expectedDnsTarget = compiledMode == DnsMode.Tunnel
            ? settings.EffectiveTunnelDnsServer
            : settings.EffectiveDirectDnsServer;
        var expectedServer = settings.UseRouterDns
            ? settings.RouterDnsAddress
            : settings.DnsCryptActive is not null
                ? DnsCrypt.Address
                : settings.ModDnsActive?.Host
                    ?? DnsSurvey.ByAddress(expectedDnsTarget)?.TlsAddress
                    ?? expectedDnsTarget;

        if (engineResolver is { Length: > 0 }
            && !string.Equals(engineResolver, expectedServer, StringComparison.OrdinalIgnoreCase))
        {
            var actual = string.Equals(engineResolver, DnsCrypt.Address, StringComparison.OrdinalIgnoreCase)
                ? "dnscrypt-proxy"
                : DnsSpare.Describe(engineResolver);

            said = $"Сейчас: {actual}, {path}; выбранный — после перезапуска движков.";
        }

        return said;
    }

    /// <summary>
    /// Честная строка «Сейчас» по живому <c>singbox.json</c>: если в настройках уже выбрано
    /// другое, но движки ещё не перезапускались, показывает реально работающее сейчас
    /// и дописывает «→ после перезапуска: …».
    /// </summary>
    public static string DescribeLive(AppSettings settings, SupervisorState? state, DnsLiveConfig? live)
    {
        if (state is null || !state.IsSupervisorAlive())
            return "Сейчас: движки не запущены — имена разрешает сама Windows.";

        var engine = state.Services.FirstOrDefault(s => s.Name is "sing-box" or DnsEngine.ServiceName);
        if (engine is null)
        {
            if (settings.NeedsProxy || settings.NeedsDnsEngine)
                return $"Сейчас: DNS-движок выключен (DNS Windows) → после перезапуска: {FormatPlanned(settings)}.";

            return "Сейчас: DNS-движок выключен — имена разрешает сама Windows.";
        }

        if (engine.DnsNotice is { Length: > 0 } notice)
            return "Сейчас: " + notice + ".";

        if (live is null)
            return Describe(settings, state, (string?)null);

        bool runningDnsOnly = engine.Name == DnsEngine.ServiceName;
        var actual = FormatLive(live, runningDnsOnly);

        if (!MatchesSettings(live, runningDnsOnly, settings))
            return $"Сейчас: {actual} → после перезапуска: {FormatPlanned(settings)}.";

        return $"Сейчас: {actual}.";
    }

    private static string FormatLive(DnsLiveConfig live, bool runningDnsOnly)
    {
        if (live.IsRouter)
            return $"роутер {live.RemoteServer}, напрямую";

        if (live.IsLocalProxy)
        {
            var label = live.RemotePort == DnsCrypt.Port ? "dnscrypt-proxy" : "локальный DNS-прокси";
            return $"{label}, напрямую";
        }

        if (live.IsSplit)
        {
            var d = live.DirectServer ?? "?";
            var t = live.TunnelServer ?? "?";
            var servers = string.Equals(d, t, StringComparison.OrdinalIgnoreCase)
                ? DnsSpare.Describe(d)
                : $"прямой {DnsSpare.Describe(d)}, туннель {DnsSpare.Describe(t)}";
            return $"{servers}, раздельный";
        }

        if (runningDnsOnly)
            return $"{DnsSpare.Describe(live.DirectServer ?? live.RemoteServer ?? "?")}, напрямую (DNS-движок)";

        if (live.IsTunnel)
            return $"{DnsSpare.Describe(live.TunnelServer ?? live.RemoteServer ?? "?")}, через туннель";

        return $"{DnsSpare.Describe(live.DirectServer ?? live.RemoteServer ?? "?")}, напрямую";
    }

    private static string FormatPlanned(AppSettings settings)
    {
        if (!settings.NeedsProxy && !settings.NeedsDnsEngine)
            return "DNS-движок выключен (DNS Windows)";

        if (settings.UseRouterDns)
            return $"роутер {settings.RouterDnsAddress}, напрямую";

        if (settings.DnsCryptActive is { } crypt)
            return $"{DnsCrypt.Describe(crypt).Title} через dnscrypt-proxy, напрямую";

        if (settings.ModDnsActive is { } modDns)
            return $"{modDns.Name} (мод)";

        if (!settings.NeedsProxy && settings.NeedsDnsEngine)
            return $"{DnsSpare.Describe(settings.EffectiveDirectDnsServer)}, напрямую (DNS-движок)";

        var mode = EffectiveCompiledMode(settings);
        if (mode == DnsMode.Split)
        {
            var d = settings.EffectiveDirectDnsServer;
            var t = settings.EffectiveTunnelDnsServer;
            var servers = string.Equals(d, t, StringComparison.OrdinalIgnoreCase)
                ? DnsSpare.Describe(d)
                : $"прямой {DnsSpare.Describe(d)}, туннель {DnsSpare.Describe(t)}";
            return $"{servers}, раздельный";
        }

        if (mode == DnsMode.Tunnel)
            return $"{DnsSpare.Describe(settings.EffectiveTunnelDnsServer)}, через туннель";

        return $"{DnsSpare.Describe(settings.EffectiveDirectDnsServer)}, напрямую";
    }

    private static DnsMode EffectiveCompiledMode(AppSettings settings) =>
        settings.EffectiveDnsMode == DnsMode.Split && settings.Mode == Core.Rules.OperatingMode.ProxyStrict
            ? DnsMode.Tunnel
            : settings.EffectiveDnsMode;

    private static bool MatchesSettings(DnsLiveConfig live, bool runningDnsOnly, AppSettings settings)
    {
        if (!settings.NeedsProxy && !settings.NeedsDnsEngine)
            return false;

        bool wantsDnsOnly = !settings.NeedsProxy && settings.NeedsDnsEngine;
        if (runningDnsOnly != wantsDnsOnly)
            return false;

        if (settings.UseRouterDns)
            return live.IsRouter && string.Equals(live.RemoteServer, settings.RouterDnsAddress, StringComparison.OrdinalIgnoreCase);

        if (settings.DnsCryptActive is not null)
            return live.IsLocalProxy && live.RemotePort == DnsCrypt.Port;

        if (settings.ModDnsActive is { } modDns)
        {
            if (!string.Equals(live.RemoteServer ?? live.DirectServer, modDns.Host, StringComparison.OrdinalIgnoreCase))
                return false;

            if (modDns.IsLoopback)
                return true;

            if (wantsDnsOnly)
                return !live.IsSplit && !live.IsTunnel;

            var modMode = EffectiveCompiledMode(settings);
            return modMode switch
            {
                DnsMode.Split => live.IsSplit,
                DnsMode.Tunnel => live.IsTunnel,
                _ => !live.IsSplit && !live.IsTunnel,
            };
        }

        if (wantsDnsOnly)
            return !live.IsSplit && !live.IsTunnel && !live.IsRouter && !live.IsLocalProxy
                && SameAddress(live.DirectServer ?? live.RemoteServer, settings.EffectiveDirectDnsServer);

        var mode = EffectiveCompiledMode(settings);
        if (mode == DnsMode.Split)
            return live.IsSplit
                && SameAddress(live.DirectServer, settings.EffectiveDirectDnsServer)
                && SameAddress(live.TunnelServer, settings.EffectiveTunnelDnsServer);

        if (mode == DnsMode.Tunnel)
            return live.IsTunnel
                && SameAddress(live.TunnelServer ?? live.RemoteServer, settings.EffectiveTunnelDnsServer);

        return !live.IsSplit && !live.IsTunnel && !live.IsRouter && !live.IsLocalProxy
            && SameAddress(live.DirectServer ?? live.RemoteServer, settings.EffectiveDirectDnsServer);
    }

    private static bool SameAddress(string? liveAddress, string configuredAddress)
    {
        if (string.IsNullOrWhiteSpace(liveAddress))
            return false;

        var expected = DnsSurvey.ByAddress(configuredAddress)?.TlsAddress ?? configuredAddress;
        return string.Equals(liveAddress, expected, StringComparison.OrdinalIgnoreCase)
            || string.Equals(liveAddress, configuredAddress, StringComparison.OrdinalIgnoreCase);
    }
}
