using System.Net;
using System.Text.RegularExpressions;

namespace NetZapret.Core;

/// <summary>Как движок туннеля спрашивает имена (<see cref="AppSettings.DnsVia"/>).</summary>
public enum DnsRoute
{
    /// <summary>Сам решает: напрямую, а когда резолвер напрямую не отвечает, — через туннель (с 19.10).</summary>
    Auto,

    /// <summary>Напрямую, своим соединением по DoH.</summary>
    Direct,

    /// <summary>Внутри туннеля, всегда.</summary>
    Tunnel,
}

/// <summary>
/// Режим маршрутизации DNS движка (<see cref="AppSettings.DnsMode"/>).
/// </summary>
/// <remarks>
/// <para>
/// Заменят прежний перегруженный выбор <see cref="DnsRoute"/>: в оригинальной схеме
/// один выпадающий список в «Десинке» включал сам DNS-движок, а в «Гибриде» не умел
/// разделять резолв прямых (российских) и проксируемых доменов (аудит 17.12.2026).
/// </para>
/// </remarks>
public enum DnsMode
{
    /// <summary>
    /// Раздельный (Split-DNS): проксируемые домены — через <c>fakeip</c> и туннельный DNS,
    /// прямые (банки, РФ, локальные CDN) — через прямой DNS, десинк — по настройке
    /// <see cref="AppSettings.DesyncDnsVia"/>.
    /// </summary>
    Split,

    /// <summary>Всё через туннель (VPN): максимальная приватность от провайдера.</summary>
    Tunnel,

    /// <summary>Всё напрямую (DoH): без зависимости от VPN; единственный режим в «Десинке».</summary>
    Direct,
}

/// <summary>Куда направлять DNS-запросы доменов категории <c>desync</c> в режиме <see cref="DnsMode.Split"/>.</summary>
public enum DesyncDnsRoute
{
    /// <summary>Через прямой шифрованный DNS (с авто-десинком SNI в winws2) — не зависит от VPN.</summary>
    Direct,

    /// <summary>Через туннельный DNS (VPN) — защита от блокировок DoH и НСДИ при живом туннеле.</summary>
    Tunnel,
}

/// <summary>
/// Именованный профиль DNS для выборочного назначения отдельным маршрутам в <c>rules.user.yaml</c>
/// (поле <c>dns:</c>).
/// </summary>
public sealed record DnsProfile
{
    /// <summary>Короткий идентификатор профиля (<c>a-z</c>, <c>0-9</c>, <c>-</c>, <c>_</c>), например <c>yandex-doh</c>.</summary>
    public required string Id { get; init; }

    /// <summary>Читаемое название профиля для интерфейса.</summary>
    public required string Name { get; init; }

    /// <summary>IP-адрес или доменное имя DNS-сервера (например <c>77.88.8.8</c> или <c>9.9.9.9</c>).</summary>
    public required string Server { get; init; }

    /// <summary>Тип протокола в <c>sing-box</c>: <c>https</c>, <c>tls</c>, <c>udp</c>, <c>tcp</c>.</summary>
    public string Type { get; init; } = "https";

    /// <summary>TLS SNI / имя сертификата (если пусто — подтягивается из каталога <c>DnsSurvey</c>).</summary>
    public string? ServerName { get; init; }

    /// <summary>Путь DoH (по умолчанию <c>/dns-query</c>).</summary>
    public string? Path { get; init; }

    /// <summary>Нестандартный порт (1..65535); <c>null</c> — стандартный порт протокола.</summary>
    public int? Port { get; init; }

    /// <summary>Отправлять запросы этого профиля через VPN-туннель (<c>detour: auto</c>).</summary>
    public bool ViaTunnel { get; init; }
}

/// <summary>
/// Параметры прямого шифрованного DNS-апстрима для авто-десинка SNI в <c>winws2</c> (<c>DohDesync</c>).
/// </summary>
public sealed record DohEndpoint(string? ServerName, string Type, bool IsRussian = false, int? Port = null);

/// <summary>Валидация, встроенные ключи и локальные зоны для Split-DNS и per-rule DNS.</summary>
public static class DnsProfiles
{
    /// <summary>Встроенный ключ: прямой DNS (<c>dns-direct</c>).</summary>
    public const string Direct = "direct";

    /// <summary>Встроенный ключ: туннельный DNS (<c>dns-tunnel</c>).</summary>
    public const string Tunnel = "tunnel";

    /// <summary>Встроенный ключ: DNS роутера в LAN (<c>dns-router</c>).</summary>
    public const string Router = "router";

    /// <summary>
    /// Стандартные локальные суффиксы домашней сети (RFC 6762 / RFC 8375):
    /// при включённом <c>dnsLeakGuard</c> уходят в <c>dns-router</c> (если задан) или получают <c>NXDOMAIN</c>,
    /// чтобы не утекать в публичный DNS.
    /// </summary>
    public static readonly IReadOnlyList<string> LocalZoneSuffixes =
    [
        "lan",
        "local",
        "home.arpa",
        "localdomain",
        "internal",
        "home",
    ];

    /// <summary>Поддерживаемые типы апстримов в пользовательских DNS-профилях.</summary>
    public static readonly IReadOnlySet<string> SupportedTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "https",
        "tls",
        "udp",
        "tcp",
    };

    private static readonly Regex ValidIdPattern = new(@"^[a-z0-9][a-z0-9\-_]{0,31}$", RegexOptions.Compiled);

    /// <summary>Является ли ключ встроенным (<c>direct</c>, <c>tunnel</c>, <c>router</c>).</summary>
    public static bool IsBuiltIn(string? id) =>
        NormalizeId(id) is Direct or Tunnel or Router;

    /// <summary>Нормализует идентификатор профиля DNS; возвращает <c>null</c> для пустой строки.</summary>
    public static string? NormalizeId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        return id.Trim().ToLowerInvariant();
    }

    /// <summary>Проверяет корректность пользовательского профиля DNS и возвращает нормализованную копию.</summary>
    public static bool TryNormalize(DnsProfile input, out DnsProfile? normalized, out string? error)
    {
        normalized = null;
        error = null;

        var id = NormalizeId(input.Id);
        if (id is null || !ValidIdPattern.IsMatch(id))
        {
            error = "Идентификатор профиля: латиница в нижнем регистре, цифры, дефис или подчёркивание (до 32 символов).";
            return false;
        }

        if (id is Direct or Tunnel or Router or "auto" or "default" or "none" or "reset"
            or "fake" or "bootstrap" or "pinned" or "custom"
            || id.StartsWith("custom-", StringComparison.Ordinal))
        {
            error = $"Идентификатор «{id}» зарезервирован системой.";
            return false;
        }

        var name = input.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            error = "Укажите название профиля DNS.";
            return false;
        }

        var server = (input.Server ?? string.Empty).Trim().Trim('[', ']');
        if (server.Length == 0 || server.Length > 253
            || (!IPAddress.TryParse(server, out _) && (!server.Contains('.') || server.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or ':'))))
        {
            error = $"Некорректный адрес DNS-сервера «{input.Server}».";
            return false;
        }

        var type = string.IsNullOrWhiteSpace(input.Type) ? "https" : input.Type.Trim().ToLowerInvariant();
        if (!SupportedTypes.Contains(type))
        {
            error = $"Неподдерживаемый протокол «{type}» (допустимы: https, tls, udp, tcp).";
            return false;
        }

        if (input.Port is { } port && port is < 1 or > 65535)
        {
            error = $"Порт вне диапазона 1..65535 ({port}).";
            return false;
        }

        var serverName = string.IsNullOrWhiteSpace(input.ServerName) ? null : input.ServerName.Trim();
        if (serverName is not null && (serverName.Length > 253
            || serverName.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '/' or '\\' or ':')))
        {
            error = $"Некорректное имя сервера TLS «{input.ServerName}».";
            return false;
        }

        var path = string.IsNullOrWhiteSpace(input.Path) ? null : input.Path.Trim();
        if (path is not null && path.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))
        {
            error = $"Некорректный путь DoH «{input.Path}».";
            return false;
        }
        if (path is not null && !path.StartsWith('/'))
            path = "/" + path;

        normalized = new DnsProfile
        {
            Id = id,
            Name = name,
            Server = server,
            Type = type,
            ServerName = serverName,
            Path = path,
            Port = input.Port,
            ViaTunnel = input.ViaTunnel,
        };
        return true;
    }

    /// <summary>Ищет профиль по ключу в списке настроек (регистронезависимо).</summary>
    public static DnsProfile? Find(IReadOnlyList<DnsProfile>? profiles, string? id)
    {
        var key = NormalizeId(id);
        if (key is null || profiles is null || profiles.Count == 0)
            return null;

        return profiles.FirstOrDefault(p => string.Equals(p.Id, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Префикс inline-ключа: выбранный резолвер напрямую (<c>direct:1.1.1.1</c>).</summary>
    public const string CustomDirectPrefix = "direct:";

    /// <summary>Префикс inline-ключа: выбранный резолвер через VPN (<c>tunnel:1.1.1.1</c>).</summary>
    public const string CustomTunnelPrefix = "tunnel:";

    /// <summary>Формирует inline-ключ кастомного резолвера для поля <c>dns:</c> в <c>rules.user.yaml</c>.</summary>
    public static string? MakeCustom(string? server, bool viaTunnel)
    {
        var clean = CleanServer(server);
        if (clean is null)
            return null;

        return (viaTunnel ? CustomTunnelPrefix : CustomDirectPrefix) + clean;
    }

    /// <summary>
    /// Разбирает inline-ключ кастомного резолвера вида <c>direct:1.1.1.1</c> или <c>tunnel:9.9.9.9</c>.
    /// </summary>
    public static bool TryParseCustom(string? key, out string server, out bool viaTunnel)
    {
        server = string.Empty;
        viaTunnel = false;

        var normalized = NormalizeId(key);
        if (normalized is null)
            return false;

        string raw;
        if (normalized.StartsWith(CustomDirectPrefix, StringComparison.Ordinal))
        {
            viaTunnel = false;
            raw = normalized[CustomDirectPrefix.Length..];
        }
        else if (normalized.StartsWith(CustomTunnelPrefix, StringComparison.Ordinal))
        {
            viaTunnel = true;
            raw = normalized[CustomTunnelPrefix.Length..];
        }
        else
        {
            return false;
        }

        var clean = CleanServer(raw);
        if (clean is null)
            return false;

        server = clean;
        return true;
    }

    private static string? CleanServer(string? value)
    {
        var server = (value ?? string.Empty).Trim().Trim('[', ']').ToLowerInvariant();
        if (server.Length == 0 || server.Length > 253)
            return null;

        if (IPAddress.TryParse(server, out _))
            return server;

        if (!server.Contains('.') || server.Any(c => char.IsWhiteSpace(c) || c is '/' or '\\' or ':'))
            return null;

        return server;
    }

    /// <summary>Человекочитаемое имя значения поля <c>dns:</c> в правиле.</summary>
    public static string Describe(string? dnsKey, IReadOnlyList<DnsProfile>? profiles = null) =>
        DescribeRuleDns(dnsKey, profiles, resolveName: null, compact: false);

    /// <summary>
    /// Единое человекочитаемое описание поля <c>dns:</c> в правиле (для GUI, MCP, <c>nz</c> и диагностики).
    /// </summary>
    public static string DescribeRuleDns(
        string? dnsKey,
        IReadOnlyList<DnsProfile>? profiles = null,
        Func<string, string?>? resolveName = null,
        bool compact = false)
    {
        var key = NormalizeId(dnsKey);
        if (key is null)
            return "по режиму";

        if (TryParseCustom(key, out var server, out var viaTunnel))
        {
            var name = resolveName?.Invoke(server);
            var via = compact
                ? (viaTunnel ? "VPN" : "прям.")
                : (viaTunnel ? "через VPN" : "напрямую");

            if (!string.IsNullOrWhiteSpace(name))
            {
                return compact
                    ? $"{name} ({via})"
                    : $"{name} · {server} ({via})";
            }

            return $"{server} ({via})";
        }

        return key switch
        {
            Direct => compact ? "прямой" : "прямой DNS",
            Tunnel => compact ? "туннель" : "туннельный DNS",
            Router => compact ? "роутер" : "DNS роутера",
            _ => Find(profiles, key) is { } p ? p.Name : key,
        };
    }

    /// <summary>
    /// Означает ли значение <c>dns:</c> сброс к режиму по умолчанию.
    /// Единый список для валидатора, <c>UserRulesFile</c> и согласованности с <c>SpareDnsServer = "none"</c>.
    /// </summary>
    public static bool IsResetToken(string? raw)
    {
        var key = NormalizeId(raw);
        return key is null or "default" or "none" or "auto" or "reset" or "по умолчанию" or "по режиму" or "сброс";
    }

    /// <summary>
    /// Проверяет и нормализует значение поля <c>dns:</c> для правила маршрутизации.
    /// Пустая строка, <c>default</c> или <c>none</c> сбрасывают привязку к режиму по умолчанию (<c>normalized = null</c>).
    /// </summary>
    public static bool TryValidateRuleDns(
        string? raw,
        IReadOnlyList<DnsProfile>? profiles,
        out string? normalized,
        out string? error)
    {
        normalized = null;
        error = null;

        if (IsResetToken(raw))
            return true;

        var key = NormalizeId(raw)!;

        if (IsBuiltIn(key))
        {
            normalized = key;
            return true;
        }

        if (TryParseCustom(key, out var server, out var viaTunnel))
        {
            normalized = MakeCustom(server, viaTunnel);
            return true;
        }

        if (Find(profiles, key) is not null)
        {
            normalized = key;
            return true;
        }

        error = $"Некорректное значение dns «{raw}». Допустимо: direct, tunnel, router, direct:<ip>, tunnel:<ip> или пустая строка для сброса.";
        return false;
    }
}

/// <summary>Слова и разбор для <see cref="DnsMode"/> и <see cref="DesyncDnsRoute"/>.</summary>
public static class DnsModes
{
    public static string Word(DnsMode mode) => mode switch
    {
        DnsMode.Tunnel => "через туннель",
        DnsMode.Direct => "напрямую",
        _ => "раздельный (Split-DNS)",
    };

    public static string ShortWord(DnsMode mode) => mode switch
    {
        DnsMode.Tunnel => "через туннель",
        DnsMode.Direct => "напрямую",
        _ => "раздельный",
    };

    /// <summary>
    /// Компактная однострочная сводка активного DNS для «Главной», «Обстановки замера» и статусов.
    /// </summary>
    public static string FormatCompact(AppSettings settings)
    {
        if (settings.UseRouterDns)
            return $"Роутер · {settings.RouterDnsAddress}:53 · UDP";

        if (settings.DnsCryptActive is { } crypt)
            return $"{DnsCrypt.Describe(crypt).Title} · dnscrypt-proxy";

        if (settings.ModDnsActive is { } modDns)
            return $"{modDns.Name} · мод";

        if (!settings.NeedsProxy && settings.NeedsDesync)
        {
            return settings.NeedsDnsEngine
                ? $"Движок DoH · {settings.EffectiveDirectDnsServer}"
                : "Системный (движок выкл.)";
        }

        var direct = settings.EffectiveDirectDnsServer;
        var tunnel = settings.EffectiveTunnelDnsServer;

        return settings.EffectiveDnsMode switch
        {
            DnsMode.Split => string.Equals(direct, tunnel, StringComparison.OrdinalIgnoreCase)
                ? $"Split · {direct}"
                : $"Split · {direct} / {tunnel}",
            DnsMode.Tunnel => $"Через VPN · {tunnel}",
            _ => $"Напрямую · {direct}",
        };
    }

    /// <summary>
    /// Подробная многострочная расшифровка настроек DNS для подсказок (<c>ToolTip</c>) и MCP.
    /// </summary>
    public static string FormatDetails(AppSettings settings, Func<string, string?>? resolveName = null)
    {
        static string Label(string ip, Func<string, string?>? lookup)
        {
            var name = lookup?.Invoke(ip);
            return string.IsNullOrWhiteSpace(name) ? ip : $"{name} ({ip})";
        }

        if (settings.UseRouterDns)
            return $"DNS роутера: {settings.RouterDnsAddress}:53 (UDP через LAN)\n"
                + $"Защита от утечки DNS: {(settings.DnsLeakGuardActive ? "активна" : "выключена")}";

        if (settings.DnsCryptActive is { } crypt)
            return $"Режим: {DnsCrypt.Describe(crypt).Title} (dnscrypt-proxy)\n"
                + $"Защита от утечки DNS: {(settings.DnsLeakGuardActive ? "активна" : "выключена")}";

        if (settings.ModDnsActive is { } modDns)
            return $"Режим: {modDns.Name} (мод, {modDns.ProtocolLabel} {modDns.EndpointDisplay})\n"
                + $"Защита от утечки DNS: {(settings.DnsLeakGuardActive ? "активна" : "выключена")}";

        if (!settings.NeedsProxy && settings.NeedsDesync)
        {
            if (!settings.NeedsDnsEngine)
                return "Режим «Десинк»: DNS-движок NetZapret выключен — имена разрешает Windows.\n"
                    + "Защита от утечки DNS (WFP порт 53): неактивна.";

            return $"Режим «Десинк»: DNS-движок NetZapret (TUN + DoH)\n"
                + $"Прямой DoH: {Label(settings.EffectiveDirectDnsServer, resolveName)}\n"
                + $"Авто-десинк DoH: {(settings.AutoDesyncDirectDoh ? "вкл." : "выкл.")}\n"
                + $"Защита от утечки DNS: {(settings.DnsLeakGuardActive ? "активна" : "выключена")}";
        }

        var lines = new List<string>
        {
            $"Режим: {Word(settings.EffectiveDnsMode)}",
        };

        if (settings.EffectiveDnsMode == DnsMode.Split)
        {
            lines.Add($"Прямой DNS (direct): {Label(settings.EffectiveDirectDnsServer, resolveName)}");
            lines.Add($"Туннельный DNS (proxy): {Label(settings.EffectiveTunnelDnsServer, resolveName)}");
            lines.Add($"DNS для десинка: {DesyncWord(settings.DesyncDnsVia)}");
        }
        else if (settings.EffectiveDnsMode == DnsMode.Tunnel)
        {
            lines.Add($"Резолвер (через VPN): {Label(settings.EffectiveTunnelDnsServer, resolveName)}");
        }
        else
        {
            lines.Add($"Резолвер (напрямую): {Label(settings.EffectiveDirectDnsServer, resolveName)}");
        }

        if (settings.SpareDnsServer is { } spare && settings.EffectiveDnsMode != DnsMode.Tunnel)
        {
            var spareText = string.Equals(spare, "none", StringComparison.OrdinalIgnoreCase)
                ? "отключён"
                : Label(spare, resolveName);
            lines.Add($"Запасной: {spareText}");
        }

        if (settings.EffectiveDnsMode != DnsMode.Tunnel)
            lines.Add($"Авто-десинк DoH: {(settings.AutoDesyncDirectDoh ? "вкл." : "выкл.")}");

        lines.Add($"Локальные зоны (.lan/.local): {(settings.UseRouterForLocalZones ? "через роутер" : "NXDOMAIN")}");
        lines.Add($"Защита от утечки DNS: {(settings.DnsLeakGuardActive ? "активна" : "выключена")}");

        if (settings.IgnoreRouteDns)
            lines.Add("DNS в маршрутах: игнорируются (действует только глобальный режим)");

        if (settings.AllowPlaintextTcpFallback)
            lines.Add("Внимание: разрешён откат на открытый TCP:53");

        return string.Join("\n", lines);
    }

    public static DnsMode? Parse(string? word) => word?.Trim().ToLowerInvariant() switch
    {
        "раздельный" or "split" or "split-dns" or "авто" or "auto" => DnsMode.Split,
        "туннель" or "через туннель" or "tunnel" => DnsMode.Tunnel,
        "напрямую" or "direct" => DnsMode.Direct,
        _ => null,
    };

    public static string DesyncWord(DesyncDnsRoute route) => route switch
    {
        DesyncDnsRoute.Tunnel => "через туннель",
        _ => "напрямую",
    };

    public static DesyncDnsRoute? ParseDesync(string? word) => word?.Trim().ToLowerInvariant() switch
    {
        "напрямую" or "direct" => DesyncDnsRoute.Direct,
        "туннель" or "через туннель" or "tunnel" => DesyncDnsRoute.Tunnel,
        _ => null,
    };

    /// <summary>Обратная совместимость со старым полем <see cref="DnsRoute"/>.</summary>
    public static DnsRoute ToLegacyRoute(DnsMode mode) => mode switch
    {
        DnsMode.Tunnel => DnsRoute.Tunnel,
        DnsMode.Direct => DnsRoute.Direct,
        _ => DnsRoute.Auto,
    };

    /// <summary>Вывод режима из старого поля <see cref="DnsRoute"/> при чтении конфигов v1.12 и раньше.</summary>
    public static DnsMode FromLegacyRoute(DnsRoute route) => route switch
    {
        DnsRoute.Tunnel => DnsMode.Tunnel,
        DnsRoute.Direct => DnsMode.Direct,
        _ => DnsMode.Split,
    };
}

/// <summary>Слова для выбора пути DNS — одни в окне, отчёте и nz.</summary>
public static class DnsRoutes
{
    public static string Word(DnsRoute route) => route switch
    {
        DnsRoute.Direct => "напрямую",
        DnsRoute.Tunnel => "через туннель",
        _ => "авто",
    };

    /// <summary>
    /// Чем платит выбранный путь — при этих режиме и пути. Одни слова на вкладке
    /// DNS и в мастере первого запуска (владелец 06.10: выбор DNS — и в мастер).
    /// </summary>
    /// <remarks>
    /// <para>
    /// У каждого пути своя цена, и названа она честно. Без туннеля
    /// движок ради одного DNS (<see cref="AppSettings.NeedsDnsEngine"/>)
    /// включается отдельным тумблером <see cref="AppSettings.DnsEngineInDesync"/>
    /// (а в старых конфигах без него выводится из <c>DnsVia == Tunnel</c>).
    /// </para>
    /// <para>
    /// В режиме <see cref="DnsMode.Split"/> прямые и российские домены резолвятся
    /// напрямую (ближайшие CDN, без засвета на VPN-ноде), а проксируемые — через
    /// <c>fakeip</c> и туннельный DoH. Тихий откат на открытый <c>TCP:53</c>
    /// отключён по умолчанию (аудит 17.12.2026).
    /// </para>
    /// </remarks>
    public static string Explain(AppSettings settings)
    {
        if (settings.UseRouterDns)
            return $"DNS роутера: {settings.RouterDnsAddress}:53 по UDP напрямую в локальную сеть. "
                + "DoH-автовыбор и путь через VPN не используются. Прямым доменам выдаются реальные IP; "
                + "для явно проксируемых доменов сохраняется FakeIP. Браузерный DoH и DNS-кэш могут обходить этот путь.";
        if (settings.DnsCryptActive is { } crypt)
            return $"{DnsCrypt.Describe(crypt).Title}: резолвер движка спрашивает dnscrypt-proxy на {DnsCrypt.Address}:{DnsCrypt.Port}, "
                + "а тот — серверы DNSCrypt шифрованным запросом напрямую, мимо VPN. Подменить или закрыть ответ по имени "
                + "по дороге нельзя. Путь через туннель и автовыбор при этом не действуют.";
        if (settings.ModDnsActive is { } modDns)
        {
            if (modDns.IsLoopback)
                return $"{modDns.Name} (мод): резолвер движка отправляет запросы локальному прокси мода "
                    + $"({modDns.ProtocolLabel} {modDns.EndpointDisplay}), а тот обрабатывает их сам, мимо VPN. "
                    + "Путь через туннель и автовыбор при этом не действуют.";

            if (!settings.NeedsProxy && settings.NeedsDesync)
                return $"{modDns.Name} (мод, {modDns.ProtocolLabel} {modDns.EndpointDisplay}): туннель не поднимается, "
                    + "поэтому запросы Windows забирает движок без выхода и отправляет их на резолвер мода напрямую.";

            return settings.EffectiveDnsMode switch
            {
                DnsMode.Tunnel =>
                    $"{modDns.Name} (мод, {modDns.ProtocolLabel} {modDns.EndpointDisplay}): запросы идут внутри туннеля. "
                    + "Пока туннель не поднялся или лёг, имена не разрешаются.",
                DnsMode.Direct =>
                    $"{modDns.Name} (мод, {modDns.ProtocolLabel} {modDns.EndpointDisplay}): запросы идут напрямую "
                    + "к выбранному резолверу мода.",
                _ =>
                    $"{modDns.Name} (мод, {modDns.ProtocolLabel} {modDns.EndpointDisplay}): раздельный DNS — прямые запросы идут напрямую, "
                    + "проксируемые и аварийный резерв — через туннель.",
            };
        }
        if (!settings.NeedsProxy && settings.NeedsDesync)
        {
            if (!settings.EffectiveDnsEngineInDesync && CustomDnsResolvers.AnyModRequiresDnsEngine)
                return "Туннель не поднимается, но запросы Windows забирает движок без выхода (для активного DNS-мода, например AdBlock) и спрашивает выбранный резолвер по DoH напрямую. VPN при этом не работает.";

            return settings.EffectiveDnsEngineInDesync
                ? "Туннель не поднимается, поэтому запросы Windows забирает движок без выхода "
                  + "и спрашивает выбранный резолвер по DoH напрямую"
                  + (settings.AutoDesyncDirectDoh ? " (зарубежный DoH защищается авто-десинком SNI)" : string.Empty)
                  + ". Так открытый DNS, который часть операторов подменяет, до программ не доходит. VPN при этом не работает."
                : "Туннель не поднимается, и имена разрешает сама Windows обычным DNS. У части "
                  + "операторов его подменяют — тогда YouTube и другие сайты не находятся вовсе, "
                  + "и десинку нечего чинить. Включите «DNS-движок NetZapret», чтобы завести запросы в DoH без VPN.";
        }

        const string far =
            " Сайты, которые идут мимо VPN, получают при этом адреса рядом с сервером VPN, "
            + "а не рядом с вами, и соединяются заметно дольше.";

        return settings.EffectiveDnsMode switch
        {
            DnsMode.Tunnel =>
                "Запросы идут внутри туннеля: оператору они неотличимы от прочего трафика "
                + "и заблокировать их отдельно нельзя. Цена — пока туннель не поднялся или если "
                + "он умер, имена не разрешаются вовсе, включая то, что работало на десинке." + far,
            DnsMode.Direct =>
                "Запросы идут напрямую к выбранному резолверу, и сайты получают адреса рядом с вами"
                + (settings.AutoDesyncDirectDoh ? " (зарубежный DoH защищается авто-десинком SNI)" : string.Empty)
                + ". Если оператор перекроет DoH, сторож переключится на запасной шифрованный DoH"
                + (settings.AllowPlaintextTcpFallback ? " (или на открытый TCP:53 — включено вручную)" : " без отката на открытый TCP:53")
                + ".",
            _ =>
                "Раздельный DNS (Split-DNS): прямые и российские домены спрашиваются напрямую и получают адреса рядом с вами, "
                + "проксируемые через VPN — через FakeIP и туннельный DoH, домены десинка — "
                + (settings.DesyncDnsVia == DesyncDnsRoute.Tunnel ? "через туннель" : "напрямую с авто-десинком SNI")
                + ". При отказе прямого DoH сторож переходит на запасной шифрованный DoH, а затем в туннель "
                + (settings.AllowPlaintextTcpFallback ? "(откат на TCP:53 включён вручную). " : "(без тихого отката на открытый TCP:53). ")
                + "Пока аварийный резерв в туннеле, сайты мимо VPN получают адреса рядом с сервером VPN.",
        };
    }

    /// <summary>Разбор слова из nz: «авто», «напрямую», «туннель», «раздельный» и английские.</summary>
    public static DnsRoute? Parse(string? word) => word?.Trim().ToLowerInvariant() switch
    {
        "авто" or "auto" or "раздельный" or "split" or "split-dns" => DnsRoute.Auto,
        "напрямую" or "direct" => DnsRoute.Direct,
        "туннель" or "через туннель" or "tunnel" => DnsRoute.Tunnel,
        _ => null,
    };
}
