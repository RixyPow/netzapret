using System.Net;
using System.Net.Sockets;
using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>Что резолвер системы отвечает на имена, которые есть у всех.</summary>
public enum SystemDnsKind
{
    /// <summary>Не узнали: резолвера нет, не ответил или ответил ошибкой сервера.</summary>
    Unknown,

    /// <summary>Отдаёт адреса.</summary>
    Honest,

    /// <summary>Говорит «нет такого имени» или отдаёт заглушку на имена, которые есть.</summary>
    Forged,
}

/// <summary>Вердикт по резолверу системы: какой, что с ним, на каких именах и не мешает ли мёртвый IPv6 DNS впереди IPv4.</summary>
public sealed record SystemDnsVerdict(
    SystemDnsKind Kind,
    string? Resolver,
    IReadOnlyList<string> Names,
    string? DeadIpV6Resolver = null,
    bool SilentDrop = false,
    bool SharedStub = false);

/// <summary>
/// Подменяет ли DNS провайдера ответы — для «Десинка», где имена разрешает сама Windows.
/// </summary>
/// <remarks>
/// <para>
/// Без туннеля и без DNS через движок (<see cref="AppSettings.NeedsDnsEngine"/>)
/// десинку достаются имена от резолвера провайдера. Вики zapret.moe
/// (DPI/nsdi-domain-removal-2026, DPI/tspu-dns-nsdi-dnat-august-2026,
/// DPI/ttk-youtube-ggc-october-2026): с 10.02.2026 youtube.com убран из НСДИ,
/// 28.08 резолвер НСДИ на youtube.com, www.instagram.com — NXDOMAIN, 08.10
/// youtube.com и rutracker.org — NXDOMAIN у 12 зондов из 12; с августа
/// открытый 8.8.8.8 и 1.1.1.1 у части абонентов заворачивают туда же.
/// Человек видит «сайт не найден» и винит десинк, а «Диагностика» лишь
/// перечисляла резолверы. У владельца это записано с 03.10 как «не проверено».
/// </para>
/// <para>
/// Судим без эталона: у этих имён адреса есть всегда, поэтому «нет такого
/// имени», пустой ответ или адрес-заглушка — подмена сами по себе. Честный
/// DoH здесь не нужен — его с августа самого режут по имени сервера.
/// </para>
/// </remarks>
public static class SystemDnsCheck
{
    /// <summary>Имена, у которых адрес есть всегда, а НСДИ их не отдаёт (вики, 28.08 и 08.10).</summary>
    public static readonly IReadOnlyList<string> Probes = ["www.youtube.com", "rutracker.org", "www.instagram.com"];

    /// <summary>Нейтральные контрольные имена: отличают молчаливый дроп закрытых имён от мёртвого резолвера (отчёт NZ-511935, 14.12).</summary>
    internal static readonly IReadOnlyList<string> ControlProbes = ["ya.ru", "example.com"];

    /// <summary>Выдаёт ли ответ подмену — без эталона, по самому ответу.</summary>
    /// <remarks>
    /// RCODE 3 — «нет такого имени»; 0 без единого адреса — пусто; адрес из
    /// служебной или частной сети — заглушка (<see cref="DnsSpoof"/>). Отказ
    /// сервера (SERVFAIL, REFUSED) подменой не считается: так отвечает
    /// и сломанный резолвер, а не только цензурный.
    /// </remarks>
    public static bool LooksForged(DnsWire.Answer answer) =>
        answer.Code == 3
        || answer.Code == 0 && answer.Addresses.Count == 0
        || answer.Code == 0 && answer.Addresses.Any(a => DnsSpoof.IsSinkhole(a) || DnsSpoof.IsPrivate(a));

    /// <summary>
    /// Спрашивает первый резолвер системы по UDP через физический адаптер.
    /// </summary>
    /// <remarks>
    /// Один резолвер и три имени по одному: это три пакета, а не замер.
    /// Сокет привязан к адаптеру — при поднятом туннеле ответил бы наш fakeip;
    /// но звать это и нужно только тогда, когда туннеля нет.
    /// </remarks>
    public static async Task<SystemDnsVerdict> CheckAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> discovered;

        try
        {
            discovered = SystemResolvers.Discover();
        }
        catch (Exception)
        {
            discovered = [];
        }

        var resolver = discovered
            .Select(r => r.Split('/')[0])
            .FirstOrDefault(r => IPAddress.TryParse(r, out var ip)
                && ip.AddressFamily == AddressFamily.InterNetwork);

        // Если перед IPv4 на адаптере прописан глобальный IPv6 DNS (например 2400:3200::1
        // без рабочего маршрута IPv6 — отчёт Mathias Duke, 13.12), Windows спрашивает его
        // первым и зависает на таймаутах, даже когда IPv4-резолвер (1.1.1.1) отвечает честно.
        var leadingV6 = FindLeadingIpV6Resolver(discovered);

        if (resolver is null && leadingV6 is null)
            return new(SystemDnsKind.Unknown, null, []);

        var nic = DnsSurvey.PhysicalInterface();
        int? v6Nic = PhysicalNetwork.TunnelActive() ? nic : null;

        Task<SystemDnsVerdict>? v4Task = resolver is not null
            ? CheckAsync(resolver, nic, cancellationToken)
            : null;
        Task<bool>? v6Task = leadingV6 is not null
            ? IsResolverAliveAsync(leadingV6, v6Nic, cancellationToken)
            : null;

        var v4Verdict = v4Task is not null
            ? await v4Task.ConfigureAwait(false)
            : new SystemDnsVerdict(SystemDnsKind.Unknown, null, []);

        bool v6Dead = v6Task is not null && !await v6Task.ConfigureAwait(false);
        return v6Dead ? v4Verdict with { DeadIpV6Resolver = leadingV6 } : v4Verdict;
    }

    /// <summary>
    /// Возвращает первый глобальный IPv6-резолвер из списка <see cref="SystemResolvers.Discover"/>,
    /// если он стоит раньше первого IPv4-резолвера; иначе <c>null</c>.
    /// </summary>
    /// <remarks>
    /// Заглушки Windows (<c>fec0:0:0:ffff::1..3</c>), loopback и link-local (<c>fe80::</c>,
    /// которому для UDP-сокета нужен номер зоны адаптера) пропускаются.
    /// </remarks>
    internal static string? FindLeadingIpV6Resolver(IReadOnlyList<string> prefixes)
    {
        foreach (var raw in prefixes)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var host = raw.Split('/')[0].Trim();
            if (!IPAddress.TryParse(host, out var ip))
                continue;

            if (SystemResolvers.IsLoopbackAddress(ip) || SystemResolvers.IsWindowsSiteLocalDns(ip))
                continue;

            if (ip.AddressFamily == AddressFamily.InterNetwork)
                return null;

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                if (ip.IsIPv6LinkLocal)
                    continue;

                return ip.ToString();
            }
        }

        return null;
    }

    /// <summary>Отвечает ли указанный DNS-резолвер на нейтральный запрос <c>example.com</c> по UDP за 2 с.</summary>
    internal static async Task<bool> IsResolverAliveAsync(
        string resolver,
        int? nic,
        CancellationToken cancellationToken,
        int port = 53)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        var (answer, _, _) = await DnsSurvey.UdpAsync(resolver, "example.com", DnsWire.TypeA, nic, limit.Token, port)
            .ConfigureAwait(false);
        return answer is not null;
    }

    /// <summary>Отвечает ли резолвер на нейтральные контрольные имена <c>ya.ru</c> / <c>example.com</c> рабочим адресом за 2 с.</summary>
    internal static async Task<bool> IsControlAliveAsync(
        string resolver,
        int? nic,
        CancellationToken cancellationToken,
        int port = 53)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(TimeSpan.FromSeconds(2));

        var tasks = ControlProbes
            .Select(name => DnsSurvey.UdpAsync(resolver, name, DnsWire.TypeA, nic, limit.Token, port))
            .ToArray();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        return results.Any(r => r.Answer is { Code: 0, Addresses.Count: > 0 });
    }

    /// <summary>
    /// Выносит вердикт по собранным ответам на <see cref="Probes"/> и признаку того,
    /// отвечает ли сам резолвер на обычные контрольные имена.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Ловит три вида подмены/блокировки по UDP/53 без внешнего эталона:
    /// 1) <see cref="LooksForged"/> — NXDOMAIN, пустой ответ, sinkhole или частная сеть;
    /// 2) один и тот же публичный IP на двух и более несвязанных доменах из <see cref="Probes"/>
    ///    (страница-заглушка оператора на публичном адресе, отчёт NZ-0D843B 14.12 — как в <see cref="DnsSurvey.IsSpoofed"/>);
    /// 3) молчаливый дроп всех проверочных имён при живом ответе на нейтральное имя
    ///    (Таттелеком, отчёт NZ-511935 14.12).
    /// </para>
    /// </remarks>
    internal static SystemDnsVerdict Evaluate(
        string resolver,
        IReadOnlyList<(string Name, DnsWire.Answer? Answer)> results,
        bool controlAlive)
    {
        var forged = new List<string>();
        var timedOut = new List<string>();
        var normal = new List<(string Name, IReadOnlyList<IPAddress> Addresses)>();

        foreach (var (name, answer) in results)
        {
            if (answer is null)
            {
                timedOut.Add(name);
                continue;
            }

            if (LooksForged(answer))
                forged.Add(name);
            else if (answer.Code == 0)
                normal.Add((name, answer.Addresses));
        }

        // Один и тот же публичный IP у разных несвязанных доменов (YouTube, RuTracker, Instagram) —
        // публичная страница-заглушка провайдера (как в DnsSurvey.IsSpoofed).
        var shared = normal
            .SelectMany(x => x.Addresses.Distinct())
            .GroupBy(ip => ip)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToHashSet();

        int honest = 0;
        bool sharedStub = false;

        foreach (var (name, addresses) in normal)
        {
            if (addresses.Any(shared.Contains))
            {
                forged.Add(name);
                sharedStub = true;
            }
            else
            {
                honest++;
            }
        }

        if (forged.Count > 0)
            return new(SystemDnsKind.Forged, resolver, forged, SharedStub: sharedStub);

        if (honest > 0)
            return new(SystemDnsKind.Honest, resolver, []);

        if (timedOut.Count > 0 && controlAlive)
            return new(SystemDnsKind.Forged, resolver, timedOut, SilentDrop: true);

        return new(SystemDnsKind.Unknown, resolver, []);
    }

    /// <summary>То же для заданного резолвера.</summary>
    public static async Task<SystemDnsVerdict> CheckAsync(string resolver, int? nic, CancellationToken cancellationToken)
    {
        var tasks = Probes
            .Select(async name =>
            {
                var (answer, _, _) = await DnsSurvey.UdpAsync(resolver, name, DnsWire.TypeA, nic, cancellationToken)
                    .ConfigureAwait(false);
                return (Name: name, Answer: answer);
            })
            .ToArray();

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var verdict = Evaluate(resolver, results, controlAlive: false);

        if (verdict.Kind == SystemDnsKind.Unknown && results.Any(r => r.Answer is null))
        {
            bool controlAlive = await IsControlAliveAsync(resolver, nic, cancellationToken).ConfigureAwait(false);
            if (controlAlive)
                verdict = Evaluate(resolver, results, controlAlive: true);
        }

        return verdict;
    }

    /// <summary>Нужна ли проверка при этих настройках: имена разрешает Windows, а не движок.</summary>
    public static bool Applies(AppSettings settings) =>
        settings.NeedsDesync && !settings.NeedsProxy && !settings.NeedsDnsEngine;

    /// <summary>Что сказать человеку о подмене — одни слова для «Главной» и «Диагностики».</summary>
    public static string Advice(SystemDnsVerdict verdict)
    {
        var names = string.Join(", ", verdict.Names);

        if (verdict.SilentDrop)
        {
            return $"Резолвер {verdict.Resolver} не отвечает на {names}, хотя обычные имена разрешает — "
                + "так DNS провайдера молча блокирует закрытые домены (таймаутом). В «Десинке» имена спрашивает сама Windows, "
                + "и эти сайты не откроются, как бы ни работал десинк. На вкладке DNS выберите путь «через туннель»: "
                + "без VPN это значит, что имена спрашивает движок по шифрованному DNS. Перезапустите движки.";
        }

        if (verdict.SharedStub)
        {
            return $"Резолвер {verdict.Resolver} отдаёт один и тот же адрес-заглушку на {names} — "
                + "так отвечает DNS провайдера с перехватом открытого порта 53. В «Десинке» имена спрашивает сама Windows, "
                + "и эти сайты не откроются, как бы ни работал десинк. На вкладке DNS выберите путь «через туннель»: "
                + "без VPN это значит, что имена спрашивает движок по шифрованному DNS. Перезапустите движки.";
        }

        return $"Резолвер {verdict.Resolver} на {names} отвечает «нет такого имени» или заглушкой — "
            + "так отвечает DNS провайдера (НСДИ). В «Десинке» имена спрашивает сама Windows, и эти сайты не откроются, "
            + "как бы ни работал десинк. На вкладке DNS выберите путь «через туннель»: без VPN это значит, "
            + "что имена спрашивает движок по шифрованному DNS. Перезапустите движки.";
    }
}
