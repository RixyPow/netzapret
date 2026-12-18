using NetZapret.Core;
using NetZapret.Core.Rules;

namespace NetZapret.Proxy;

/// <summary>
/// Собирает список активных прямых шифрованных DNS-апстримов из <see cref="AppSettings"/>
/// для передачи в авто-десинк SNI <c>winws2</c> (<c>NetZapret.Zapret.DohDesync</c>).
/// </summary>
/// <remarks>
/// <para>
/// Аудит 17.12.2026: в оригинальном NetZapret домены DoH-резолверов
/// (<c>cloudflare-dns.com</c>, <c>family.adguard-dns.com</c>, <c>dns.quad9.net</c>) не попадали
/// ни в одну секцию активного пресета <c>winws2</c>, поэтому при прямом DoH провайдер
/// резал их по SNI. Здесь собираются только реально используемые прямые шифрованные
/// резолверы (без туннельных, роутерных и локальных петлевых).
/// </para>
/// </remarks>
public static class DohDesyncTargets
{
    /// <summary>Возвращает прямые шифрованные DNS-апстримы для текущих настроек и активных правил маршрутов.</summary>
    public static IReadOnlyList<DohEndpoint> FromSettings(
        AppSettings settings,
        IReadOnlyList<UserRuleEntry>? userRules = null)
    {
        if (!settings.AutoDesyncDirectDoh)
            return [];

        // Если DNS-движок вовсе не поднимается (например, «Десинк» без DNS-движка),
        // sing-box не отправляет DoH-запросов — десинчить нечего.
        if (!settings.NeedsProxy && !settings.NeedsDnsEngine)
            return [];

        if (settings.UseRouterDns || settings.DnsCryptActive is not null)
            return [];

        var result = new List<DohEndpoint>();
        bool strictProxy = settings.Mode == OperatingMode.ProxyStrict;
        var mode = settings.EffectiveDnsMode;
        bool hasDirectPrimary = settings.NeedsDnsEngine
            || (!strictProxy && mode is DnsMode.Split or DnsMode.Direct)
            || (strictProxy && mode == DnsMode.Direct);

        if (hasDirectPrimary)
        {
            if (settings.ModDnsActive is { } modDns)
            {
                if (!modDns.IsLoopback)
                {
                    var sni = !string.IsNullOrWhiteSpace(modDns.ServerName)
                        ? modDns.ServerName
                        : modDns.IsIpAddress ? null : modDns.Host;
                    result.Add(new DohEndpoint(sni, modDns.Type, IsRussian: false, Port: modDns.Port));
                }
            }
            else
            {
                var directAddress = settings.EffectiveDirectDnsServer;
                AddByAddress(result, directAddress);

                bool spareDisabled = string.Equals(settings.SpareDnsServer?.Trim(), "none", StringComparison.OrdinalIgnoreCase);
                if (!spareDisabled)
                {
                    var spare = DnsSpare.For(directAddress, settings.SpareDnsServer);
                    if (!string.Equals(spare.TlsAddress, DnsSurvey.ByAddress(directAddress)?.TlsAddress ?? directAddress, StringComparison.Ordinal))
                        result.Add(new DohEndpoint(spare.TlsName, "https", spare.IsRussian));
                }
            }
        }

        // Пользовательские профили и точечные правила маршрутов (dns: direct / dns: direct:<server>).
        if (!settings.IgnoreRouteDns && !strictProxy)
        {
            foreach (var profile in settings.DnsProfiles)
            {
                if (profile.ViaTunnel)
                    continue;

                var known = DnsSurvey.ByAddress(profile.Server);
                var sni = !string.IsNullOrWhiteSpace(profile.ServerName)
                    ? profile.ServerName
                    : known?.TlsName ?? profile.Server;
                result.Add(new DohEndpoint(sni, profile.Type, known?.IsRussian ?? false, Port: profile.Port));
            }

            if (userRules is { Count: > 0 })
            {
                bool needsDirectServer = false;

                foreach (var rule in userRules)
                {
                    if (!rule.Enabled || rule.Off || rule.Match is not (MatchKind.Domain or MatchKind.HostList))
                        continue;

                    var key = DnsProfiles.NormalizeId(rule.Dns);
                    if (key is null)
                        continue;

                    if (key == DnsProfiles.Direct)
                    {
                        needsDirectServer = true;
                        continue;
                    }

                    if (DnsProfiles.TryParseCustom(key, out var customServer, out var viaTunnel) && !viaTunnel)
                        AddByAddress(result, customServer);
                }

                // В режиме «Через туннель» активное правило dns: direct поднимает прямой dns-direct по требованию —
                // подхватываем его SNI в авто-десинк, чтобы прямой DoH не резался провайдером.
                if (needsDirectServer && !hasDirectPrimary && settings.ModDnsActive is null)
                    AddByAddress(result, settings.EffectiveDirectDnsServer);
            }
        }

        return result;
    }

    private static void AddByAddress(List<DohEndpoint> target, string address)
    {
        if (DnsSurvey.ByAddress(address) is { } provider)
        {
            target.Add(new DohEndpoint(provider.TlsName, "https", provider.IsRussian));
            return;
        }

        // Если в настройках указано доменное имя вручную — используем его как SNI.
        if (!string.IsNullOrWhiteSpace(address) && !System.Net.IPAddress.TryParse(address.Trim(), out _))
            target.Add(new DohEndpoint(address.Trim(), "https", IsRussian: false));
    }
}
