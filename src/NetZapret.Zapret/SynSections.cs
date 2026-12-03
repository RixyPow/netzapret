using System.Globalization;
using System.Net;
using NetZapret.Core.Services;

namespace NetZapret.Zapret;

/// <summary>Секция пресета, которая берёт соединение к адресу ещё на SYN, и часть «Маршрутов» с её списком.</summary>
/// <param name="Section">Имя секции (<c>--name</c>).</param>
/// <param name="List">Файл списка адресов, в котором нашёлся адрес.</param>
/// <param name="Service">Сервис части с тем же списком; <c>null</c> — в «Маршрутах» такой части нет.</param>
/// <param name="Part">Часть «Маршрутов» с тем же списком.</param>
public sealed record SynSection(string Section, string List, string? Service, ServicePart? Part);

/// <summary>
/// Какая секция пресета забирает соединение к адресу до того, как в нём появится имя.
/// </summary>
/// <remarks>
/// <para>
/// Обсуждение №52: у двоих «Сайт не открывается?» на все имена Discord ответил
/// «порт 443 закрыт» и посоветовал VPN, а порт закрывала наша же секция
/// «discord.com (IP fallback)» — её подделка SYN (<c>send</c> + <c>syndata</c>)
/// по <c>ipset-discord</c> глушила TCP к 162.159.x. Пробный winws2 без пресета
/// тот же discord.com открывал.
/// </para>
/// <para>
/// На SYN имени нет, поэтому его берут только секции по адресам: секция со
/// списком имён без имени не совпадает, щит «напрямую» — тоже. winws2 отдаёт
/// пакет первому совпавшему профилю, значит ответ — первая по порядку секция,
/// у которой адрес в списке, порт в <c>--filter-tcp</c> и нет фильтра по
/// протоколу (<c>--filter-l7</c> на SYN не известен). Секция <c>pass</c> первой —
/// соединение берёт она и десинк не трогает: ответ «никакая».
/// </para>
/// </remarks>
public static class SynSections
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<string>, AddressOwners> OwnersCache = new();

    private static AddressOwners OwnersFor(IReadOnlyList<string> ranges) =>
        OwnersCache.GetValue(ranges, static r => AddressOwners.From(("list", r.ToArray())));

    /// <summary>Первая секция, которая возьмёт SYN к <paramref name="address"/> на <paramref name="port"/>; <c>null</c> — никакая.</summary>
    public static SynSection? Find(ZapretPreset preset, string? zapretRoot, IPAddress address, int port)
    {
        string text = address.ToString();

        foreach (var section in preset.Sections)
        {
            if (section.HostListPaths.Count > 0 || section.InlineDomains.Count > 0)
                continue;

            var inlineIps = section.RawArguments
                .Where(a => a.StartsWith("--ipset-ip=", StringComparison.OrdinalIgnoreCase))
                .SelectMany(a => a["--ipset-ip=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                .ToList();

            if (section.IpSetPaths.Count == 0 && inlineIps.Count == 0)
                continue;

            if (!section.CarriesTcp || section.RawArguments.Any(a => a.StartsWith("--filter-l7=", StringComparison.OrdinalIgnoreCase)))
                continue;

            if (section.TcpPorts is { } ports && !PortsInclude(ports, port))
                continue;

            // Исключения --ipset-exclude и --ipset-exclude-ip снимают секцию с адреса.
            if (IsExcluded(section, zapretRoot, text))
                continue;

            foreach (var list in section.IpSetPaths)
            {
                var ranges = AddressListReader.Expand([list], zapretRoot, out _);

                if (OwnersFor(ranges).Of(text) is null)
                    continue;

                if (section.IsPassThrough)
                    return null;

                var (service, part) = PartOf(list);

                return new SynSection(section.Name, Path.GetFileName(list.Replace('\\', '/')), service, part);
            }

            if (inlineIps.Count > 0)
            {
                var ranges = AddressListReader.Expand(inlineIps, zapretRoot, out _);
                if (OwnersFor(ranges).Of(text) is not null)
                {
                    if (section.IsPassThrough)
                        return null;

                    return new SynSection(section.Name, "--ipset-ip", null, null);
                }
            }
        }

        return null;
    }

    private static bool IsExcluded(ZapretSection section, string? zapretRoot, string addressText)
    {
        foreach (var arg in section.RawArguments)
        {
            if (arg.StartsWith("--ipset-exclude=", StringComparison.OrdinalIgnoreCase))
            {
                var path = arg["--ipset-exclude=".Length..].Trim();
                if (path.Length == 0)
                    continue;

                var ranges = AddressListReader.Expand([path], zapretRoot, out _);
                if (OwnersFor(ranges).Of(addressText) is not null)
                    return true;
            }
            else if (arg.StartsWith("--ipset-exclude-ip=", StringComparison.OrdinalIgnoreCase))
            {
                var items = arg["--ipset-exclude-ip=".Length..]
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (items.Length == 0)
                    continue;

                var ranges = AddressListReader.Expand(items, zapretRoot, out _);
                if (OwnersFor(ranges).Of(addressText) is not null)
                    return true;
            }
        }

        return false;
    }

    /// <summary>Часть «Маршрутов» по адресам с тем же файлом списка (наш <c>nz-</c> — тот же).</summary>
    public static (string? Service, ServicePart? Part) PartOf(string list)
    {
        var bare = Bare(list);

        foreach (var service in ServiceCatalog.All)
        {
            foreach (var part in service.Parts.Where(p => p.ByAddress))
            {
                if (Bare(part.List).Equals(bare, StringComparison.OrdinalIgnoreCase))
                    return (service.Name, part);
            }
        }

        return (null, null);
    }

    /// <summary>Входит ли порт в запись <c>--filter-tcp</c> вида <c>80,443-65535</c> (с учётом <c>*</c> и отрицаний <c>~порт</c>).</summary>
    public static bool PortsInclude(string spec, int port)
    {
        bool hasPositive = false;
        bool matchedPositive = false;
        bool hasNegative = false;

        foreach (var raw in spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            bool negated = raw.StartsWith('~');
            var token = negated ? raw[1..].Trim() : raw;

            if (token.Length == 0)
                continue;

            bool matches = PortMatchesToken(token, port);

            if (negated)
            {
                hasNegative = true;
                if (matches)
                    return false;
            }
            else
            {
                hasPositive = true;
                if (matches)
                    matchedPositive = true;
            }
        }

        return hasPositive ? matchedPositive : hasNegative;
    }

    private static bool PortMatchesToken(string token, int port)
    {
        if (token == "*")
            return true;

        int dash = token.IndexOf('-');

        if (dash < 0)
            return int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int single) && single == port;

        return int.TryParse(token[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out int from)
            && int.TryParse(token[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int to)
            && port >= from && port <= to;
    }

    private static string Bare(string path)
    {
        var name = Path.GetFileName(path.Replace('\\', '/'));
        return name.StartsWith("nz-", StringComparison.OrdinalIgnoreCase) ? name[3..] : name;
    }
}
