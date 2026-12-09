using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;

namespace NetZapret.Core;

/// <summary>
/// Пользовательский DNS-резолвер, зарегистрированный активным модом
/// (<c>IModContext.RegisterDnsResolver</c>) для выбора на вкладке «DNS».
/// </summary>
public sealed record CustomDnsResolver
{
    /// <summary>Квалифицированный ключ резолвера (<c>&lt;modId&gt;:&lt;localId&gt;</c>).</summary>
    public required string Id { get; init; }

    /// <summary>Идентификатор мода-владельца.</summary>
    public required string ModId { get; init; }

    /// <summary>Локальный идентификатор резолвера в пределах мода.</summary>
    public required string LocalId { get; init; }

    /// <summary>Отображаемое название резолвера.</summary>
    public required string Name { get; init; }

    /// <summary>Краткое пояснение или теги через запятую.</summary>
    public string? Note { get; init; }

    /// <summary>Тип апстрима в <c>sing-box</c>: <c>udp</c>, <c>tcp</c>, <c>https</c>, <c>tls</c>, <c>quic</c>, <c>h3</c>.</summary>
    public required string Type { get; init; }

    /// <summary>Нормализованный IP-адрес или домен сервера.</summary>
    public required string Host { get; init; }

    /// <summary>Порт сервера (1..65535); <c>null</c> — стандартный порт протокола.</summary>
    public int? Port { get; init; }

    /// <summary>Имя в TLS-сертификате / SNI (для <c>https</c>, <c>tls</c>, <c>quic</c>, <c>h3</c>).</summary>
    public string? ServerName { get; init; }

    /// <summary>Путь DoH (для <c>https</c> и <c>h3</c>).</summary>
    public string? Path { get; init; }

    /// <summary>Указывает ли резолвер на локальную петлю (<c>127.0.0.1</c> / <c>::1</c>).</summary>
    public bool IsLoopback { get; init; }

    /// <summary>Является ли <see cref="Host"/> IP-адресом (а не доменным именем).</summary>
    public bool IsIpAddress { get; init; }

    /// <summary>Имена локальных процессов DNS-мода, которые обязаны идти мимо TUN до <c>hijack-dns</c>.</summary>
    public IReadOnlyList<string> BypassProcessNames { get; init; } = [];

    /// <summary>Внешние IP/подсети или домены апстримов DNS-мода для прямого прохода мимо TUN.</summary>
    public IReadOnlyList<string> BypassHosts { get; init; } = [];

    /// <summary>Короткая подпись протокола для интерфейса и диагностики.</summary>
    public string ProtocolLabel => Type switch
    {
        "https" => "DoH",
        "tls" => "DoT",
        "quic" => "DoQ",
        "h3" => "DoH3",
        "tcp" => "TCP",
        _ => "UDP",
    };

    /// <summary>Адрес и порт в читаемом виде (с учётом IPv6).</summary>
    public string EndpointDisplay
    {
        get
        {
            if (Port is not { } port)
                return Host;

            return IPAddress.TryParse(Host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
                ? $"[{Host}]:{port}"
                : $"{Host}:{port}";
        }
    }
}

/// <summary>
/// Потокобезопасный реестр пользовательских DNS-резолверов от активных модов.
/// </summary>
/// <remarks>
/// Живёт в <c>NetZapret.Core</c>, чтобы <see cref="AppSettings.ModDnsActive"/>,
/// <see cref="AppSettings.NeedsDnsEngine"/>, <see cref="DnsRoutes.Explain"/>,
/// компилятор <c>sing-box</c>, диагностика и вкладка «DNS» видели активный резолвер
/// без циклических зависимостей на хост модов.
/// </remarks>
public static class CustomDnsResolvers
{
    private static readonly object Sync = new();
    private static readonly List<CustomDnsResolver> Items = [];
    private static readonly HashSet<string> DnsEngineMods = new(StringComparer.OrdinalIgnoreCase);

    private static readonly Regex ValidLocalId = new(@"^[a-z0-9][a-z0-9\-_]{0,47}$", RegexOptions.Compiled);

    /// <summary>Поддерживаемые типы DNS-апстримов <c>sing-box</c>.</summary>
    public static readonly IReadOnlySet<string> SupportedTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "udp",
        "tcp",
        "https",
        "tls",
        "quic",
        "h3",
    };

    /// <summary>
    /// Проверяет и нормализует параметры резолвера, затем регистрирует его в реестре.
    /// Повторная регистрация того же <c>modId:localId</c> обновляет существующую запись.
    /// </summary>
    public static bool TryRegister(
        string modId,
        string localId,
        string name,
        string? note,
        string? type,
        string? host,
        int? port,
        string? serverName,
        string? path,
        IReadOnlyList<string>? bypassProcessNames,
        IReadOnlyList<string>? bypassHosts,
        out CustomDnsResolver? registered,
        out string? error)
    {
        registered = null;
        error = null;

        var cleanModId = modId?.Trim().ToLowerInvariant() ?? string.Empty;
        var cleanLocalId = localId?.Trim().ToLowerInvariant() ?? string.Empty;
        var cleanName = name?.Trim() ?? string.Empty;

        if (cleanModId.Length == 0 || !ValidLocalId.IsMatch(cleanLocalId))
        {
            error = "некорректный идентификатор DNS-резолвера (допустимы латиница, цифры, дефис и подчёркивание)";
            return false;
        }

        if (cleanName.Length == 0)
        {
            error = "не указано название DNS-резолвера";
            return false;
        }

        var cleanType = string.IsNullOrWhiteSpace(type) ? "udp" : type.Trim().ToLowerInvariant();
        if (!SupportedTypes.Contains(cleanType))
        {
            error = $"неподдерживаемый тип DNS «{cleanType}» (допустимы: udp, tcp, https, tls, quic, h3)";
            return false;
        }

        var cleanHost = (host ?? string.Empty).Trim().Trim('[', ']');
        if (string.Equals(cleanHost, "localhost", StringComparison.OrdinalIgnoreCase))
            cleanHost = "127.0.0.1";

        if (!IsValidHost(cleanHost, out bool isIp, out bool isLoopback))
        {
            error = $"некорректный адрес DNS-сервера «{host}»";
            return false;
        }

        if (port is { } p && p is < 1 or > 65535)
        {
            error = $"порт DNS вне диапазона 1..65535 ({p})";
            return false;
        }

        var cleanServerName = string.IsNullOrWhiteSpace(serverName) ? null : serverName.Trim();
        var cleanPath = string.IsNullOrWhiteSpace(path) ? null : path.Trim();
        if (cleanPath is not null && !cleanPath.StartsWith('/'))
            cleanPath = "/" + cleanPath;

        var procs = (bypassProcessNames ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var hosts = (bypassHosts ?? [])
            .Where(x => !string.IsNullOrWhiteSpace(x))
            .Select(x => x.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var fullId = $"{cleanModId}:{cleanLocalId}";
        var entry = new CustomDnsResolver
        {
            Id = fullId,
            ModId = cleanModId,
            LocalId = cleanLocalId,
            Name = cleanName,
            Note = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            Type = cleanType,
            Host = cleanHost,
            Port = port,
            ServerName = cleanServerName,
            Path = cleanPath,
            IsLoopback = isLoopback,
            IsIpAddress = isIp,
            BypassProcessNames = procs,
            BypassHosts = hosts,
        };

        lock (Sync)
        {
            int idx = Items.FindIndex(x => string.Equals(x.Id, fullId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
                Items[idx] = entry;
            else
                Items.Add(entry);
        }

        registered = entry;
        return true;
    }

    /// <summary>Удаляет один резолвер по полному идентификатору.</summary>
    public static void Unregister(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return;

        var trimmed = id.Trim();
        lock (Sync)
            Items.RemoveAll(x => string.Equals(x.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Удаляет все DNS-резолверы, зарегистрированные указанным модом.</summary>
    public static void UnregisterByMod(string modId)
    {
        if (string.IsNullOrWhiteSpace(modId))
            return;

        var trimmed = modId.Trim();
        lock (Sync)
        {
            Items.RemoveAll(x => string.Equals(x.ModId, trimmed, StringComparison.OrdinalIgnoreCase));
            DnsEngineMods.Remove(trimmed);
        }
    }

    /// <summary>Ищет зарегистрированный резолвер по полному идентификатору <c>&lt;modId&gt;:&lt;localId&gt;</c>.</summary>
    public static CustomDnsResolver? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var trimmed = id.Trim();
        lock (Sync)
            return Items.FirstOrDefault(x => string.Equals(x.Id, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Текущий снимок всех зарегистрированных DNS-резолверов от активных модов.</summary>
    public static IReadOnlyList<CustomDnsResolver> All
    {
        get
        {
            lock (Sync)
                return [.. Items];
        }
    }

    /// <summary>
    /// Отмечает, требуется ли активному моду <paramref name="modId"/> запущенный DNS-движок
    /// <c>sing-box</c> даже в режиме «Десинк» без VPN (например, для AdBlock-фильтрации).
    /// </summary>
    public static void SetDnsEngineRequired(string modId, bool required)
    {
        if (string.IsNullOrWhiteSpace(modId))
            return;

        var trimmed = modId.Trim();
        lock (Sync)
        {
            if (required)
                DnsEngineMods.Add(trimmed);
            else
                DnsEngineMods.Remove(trimmed);
        }
    }

    /// <summary>Есть ли хотя бы один активный мод, которому нужен DNS-движок <c>sing-box</c>.</summary>
    public static bool AnyModRequiresDnsEngine
    {
        get
        {
            lock (Sync)
                return DnsEngineMods.Count > 0;
        }
    }

    /// <summary>
    /// Разделяет список адресов/доменов/URL обхода (<c>BypassHosts</c>) на IP/CIDR и домены.
    /// </summary>
    public static (IReadOnlyList<string> Ips, IReadOnlyList<string> Domains) SplitBypassHosts(IEnumerable<string>? hosts)
    {
        if (hosts is null)
            return ([], []);

        var ips = new List<string>();
        var domains = new List<string>();

        foreach (var raw in hosts)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var candidate = raw.Trim();

            if (candidate.Contains("://", StringComparison.Ordinal)
                && Uri.TryCreate(candidate, UriKind.Absolute, out var uri)
                && !string.IsNullOrWhiteSpace(uri.Host))
            {
                candidate = uri.Host.Trim('[', ']');
            }

            if (IsIpOrCidr(candidate))
                ips.Add(candidate);
            else if (IsValidHost(candidate, out bool isIp, out _) && !isIp)
                domains.Add(candidate);
        }

        return (
            ips.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            domains.Distinct(StringComparer.OrdinalIgnoreCase).ToList());
    }

    private static bool IsIpOrCidr(string candidate)
    {
        int slash = candidate.IndexOf('/');
        if (slash >= 0)
        {
            var host = candidate[..slash].Trim();
            var prefixText = candidate[(slash + 1)..].Trim();
            if (!IPAddress.TryParse(host, out var ip) || !int.TryParse(prefixText, out int prefix))
                return false;

            int max = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
            return prefix >= 0 && prefix <= max;
        }

        return IPAddress.TryParse(candidate, out _);
    }

    private static bool IsValidHost(string host, out bool isIp, out bool isLoopback)
    {
        isIp = false;
        isLoopback = false;

        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
            return false;

        if (IPAddress.TryParse(host, out var ip))
        {
            isIp = true;
            isLoopback = IPAddress.IsLoopback(ip);
            return true;
        }

        var clean = host.TrimEnd('.');
        if (clean.Length < 3 || !clean.Contains('.'))
            return false;

        foreach (char c in clean)
        {
            if (char.IsWhiteSpace(c) || c is '/' or '\\' or ':' or '?' or '#' or '@' or '[' or ']')
                return false;
        }

        return true;
    }
}
