using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core.Platform;
using NetZapret.Proxy;
using NetZapret.Zapret;

namespace NetZapret.Platform.Linux;

/// <summary>Результат применения сценария <c>nftables</c> через <see cref="INftExecutor"/>.</summary>
public sealed record NftExecutionResult(bool Success, int ExitCode, string StandardOutput, string StandardError);

/// <summary>
/// Исполнитель атомарных сценариев <c>nftables</c> (<c>nft -f -</c>).
/// </summary>
/// <remarks>
/// Вынесен в интерфейс, чтобы <see cref="NftablesFirewall"/> можно было полностью проверять
/// модульными тестами на Windows и Linux без запуска настоящего <c>nft</c> и прав root.
/// </remarks>
public interface INftExecutor
{
    /// <summary>Доступен ли <c>nft</c> на текущей машине.</summary>
    bool IsAvailable { get; }

    /// <summary>Выполняет переданный сценарий <c>nftables</c> атомарно.</summary>
    NftExecutionResult Execute(string script);
}

/// <summary>
/// Штатный исполнитель <c>nft -f -</c> поверх системного процесса <c>nft</c> на Linux.
/// </summary>
public sealed class ProcessNftExecutor : INftExecutor
{
    private static readonly string[] DefaultCandidates =
    [
        "/usr/sbin/nft",
        "/sbin/nft",
        "/usr/bin/nft",
        "/bin/nft",
    ];

    private readonly string? _explicitPath;
    private readonly TimeSpan _timeout;

    public ProcessNftExecutor(string? nftPath = null, TimeSpan? timeout = null)
    {
        _explicitPath = string.IsNullOrWhiteSpace(nftPath) ? null : nftPath.Trim();
        _timeout = timeout is { } t && t > TimeSpan.Zero ? t : TimeSpan.FromSeconds(10);
    }

    public bool IsAvailable => OperatingSystem.IsLinux() && ResolveNftPath() is not null;

    public NftExecutionResult Execute(string script)
    {
        ArgumentNullException.ThrowIfNull(script);

        if (!OperatingSystem.IsLinux())
            return new NftExecutionResult(false, -1, string.Empty, "nftables поддерживается только на Linux.");

        var nftPath = ResolveNftPath();
        if (nftPath is null)
            return new NftExecutionResult(false, -1, string.Empty, "Утилита nft не найдена в системе.");

        var startInfo = new ProcessStartInfo
        {
            FileName = nftPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("-f");
        startInfo.ArgumentList.Add("-");

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
                return new NftExecutionResult(false, -1, string.Empty, $"Не удалось запустить {nftPath}.");

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            process.StandardInput.Write(script);
            process.StandardInput.Flush();
            process.StandardInput.Close();

            int timeoutMs = (int)Math.Min(int.MaxValue, _timeout.TotalMilliseconds);
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                }

                return new NftExecutionResult(false, -1, string.Empty, $"nft не ответил за {_timeout.TotalSeconds:0.#} с.");
            }

            Task.WaitAll([stdoutTask, stderrTask], 2_000);
            var stdout = stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result.Trim() : string.Empty;
            var stderr = stderrTask.IsCompletedSuccessfully ? stderrTask.Result.Trim() : string.Empty;

            return new NftExecutionResult(process.ExitCode == 0, process.ExitCode, stdout, stderr);
        }
        catch (Exception ex)
        {
            return new NftExecutionResult(false, -1, string.Empty, ex.GetBaseException().Message);
        }
    }

    private string? ResolveNftPath()
    {
        if (_explicitPath is not null)
            return File.Exists(_explicitPath) ? _explicitPath : null;

        foreach (var candidate in DefaultCandidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }

        return null;
    }
}

/// <summary>
/// Настройки исключений для таблиц <c>nftables</c> kill-switch и DNS guard на Linux.
/// </summary>
/// <remarks>
/// В отличие от Windows WFP, где процесс сопоставляется по пути <c>ALE_APP_ID</c>,
/// netfilter на Linux фильтрует собственные процессы службы по UID (<c>meta skuid</c>),
/// cgroup v2 (<c>socket cgroupv2</c>) и/или метке маршрутизации (<c>meta mark</c>).
/// </remarks>
public sealed record NftablesFirewallOptions
{
    /// <summary>UID процессов, которым разрешён выход мимо TUN (например, служебный пользователь <c>netzapret</c>).</summary>
    public IReadOnlyList<uint> AllowedUids { get; init; } = [];

    /// <summary>Относительный путь cgroup v2 службы, трафик которой разрешён (например <c>system.slice/netzapret.service</c>).</summary>
    public string? AllowedCgroupV2 { get; init; }

    /// <summary>Уровень вложенности для <c>socket cgroupv2 level N</c>; при <c>null</c> вычисляется по числу сегментов пути.</summary>
    public int? AllowedCgroupV2Level { get; init; }

    /// <summary>Метки <c>fwmark</c>, пакеты с которыми проходят мимо блокировки (по умолчанию — десинк и <c>sing-box</c>).</summary>
    public IReadOnlyList<uint> AllowedMarks { get; init; } = [Nfqws2CommandLine.DefaultMark, SingBoxOptions.LinuxDefaultMark];

    /// <summary>Шаблоны интерфейсов туннеля, через которые трафик всегда разрешён.</summary>
    public IReadOnlyList<string> TunnelInterfaces { get; init; } = ["tun*", "netzapret*"];

    /// <summary>Дополнительные адреса/подсети DNS, которым разрешён порт 53 мимо TUN.</summary>
    public IReadOnlyList<string> AllowedDnsServers { get; init; } = [];
}

/// <summary>
/// Платформенный фаервол Linux поверх <c>nftables</c>: реализует <see cref="IPlatformFirewall"/>
/// (атомарные таблицы <c>inet netzapret_killswitch</c> и <c>inet netzapret_dnsguard</c>)
/// и <see cref="IPlatformDesyncFirewall"/> (таблица <c>inet netzapret_desync</c>).
/// </summary>
public sealed class NftablesFirewall : IPlatformFirewall, IPlatformDesyncFirewall
{
    public const string KillSwitchTable = "netzapret_killswitch";
    public const string DnsGuardTable = "netzapret_dnsguard";

    private static readonly string[] LocalNetworksV4 =
    [
        "10.0.0.0/8",
        "172.16.0.0/12",
        "192.168.0.0/16",
        "169.254.0.0/16",
        "224.0.0.0/4",
        "255.255.255.255",
    ];

    private static readonly string[] LocalNetworksV6 =
    [
        "fe80::/10",
        "ff00::/8",
    ];

    private readonly INftExecutor _executor;
    private readonly NftablesFirewallOptions _options;

    public NftablesFirewall(INftExecutor? executor = null, NftablesFirewallOptions? options = null)
    {
        _executor = executor ?? new ProcessNftExecutor();
        _options = options ?? new NftablesFirewallOptions();
    }

    /// <inheritdoc />
    public bool IsSupported => _executor.IsAvailable;

    /// <inheritdoc />
    public IDisposable? EngageKillSwitch(IReadOnlyList<string> allowedApps, IPAddress tunV4, IPAddress? tunV6)
    {
        ArgumentNullException.ThrowIfNull(allowedApps);
        ArgumentNullException.ThrowIfNull(tunV4);

        var script = BuildKillSwitchScript(allowedApps, tunV4, tunV6, _options);
        var result = _executor.Execute(script);

        if (!result.Success)
        {
            var reason = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError
                : $"код выхода {result.ExitCode}";
            throw new InvalidOperationException($"nftables kill switch: {reason}");
        }

        return new TableLease(_executor, KillSwitchTable);
    }

    /// <inheritdoc />
    public IDisposable? EngageDnsGuard(IReadOnlyList<string> allowedApps, IPAddress tunV4, IPAddress? tunV6)
    {
        ArgumentNullException.ThrowIfNull(allowedApps);
        ArgumentNullException.ThrowIfNull(tunV4);

        var script = BuildDnsGuardScript(allowedApps, tunV4, tunV6, _options);
        var result = _executor.Execute(script);

        if (!result.Success)
        {
            var reason = !string.IsNullOrWhiteSpace(result.StandardError)
                ? result.StandardError
                : $"код выхода {result.ExitCode}";
            throw new InvalidOperationException($"nftables DNS guard: {reason}");
        }

        return new TableLease(_executor, DnsGuardTable);
    }

    /// <inheritdoc />
    public bool ApplyScript(string script, out string? error)
    {
        ArgumentNullException.ThrowIfNull(script);

        var result = _executor.Execute(script);
        if (result.Success)
        {
            error = null;
            return true;
        }

        error = !string.IsNullOrWhiteSpace(result.StandardError)
            ? result.StandardError
            : $"код выхода {result.ExitCode}";
        return false;
    }

    /// <inheritdoc />
    public void ClearDesync()
    {
        try
        {
            _executor.Execute(NftablesDesyncFirewall.BuildTeardownScript());
        }
        catch (Exception)
        {
            // Очистка при остановке не должна ронять супервизор.
        }
    }

    /// <inheritdoc />
    public void ClearAll()
    {
        try
        {
            _executor.Execute(BuildEmergencyCleanupScript());
        }
        catch (Exception)
        {
            // Аварийная очистка при остановке не должна ронять супервизор.
        }
    }

    /// <summary>
    /// Генерирует атомарный сценарий <c>nft -f</c> для таблицы <c>inet netzapret_killswitch</c>.
    /// </summary>
    /// <remarks>
    /// Порт 53 блокируется выше разрешения локальных сетей (как в Windows WFP <c>KillSwitch</c>):
    /// иначе при падении TUN запросы DNS уходили бы локальному роутеру и утекали провайдеру.
    /// </remarks>
    public static string BuildKillSwitchScript(
        IReadOnlyList<string> allowedApps,
        IPAddress tunV4,
        IPAddress? tunV6,
        NftablesFirewallOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(allowedApps);
        ArgumentNullException.ThrowIfNull(tunV4);

        var opt = options ?? new NftablesFirewallOptions();
        var v4 = NormalizeTunV4(tunV4);
        var v6 = NormalizeTunV6(tunV6);
        var tunnels = SanitizeInterfaces(opt.TunnelInterfaces);
        var dnsV4 = CollectCidrs(opt.AllowedDnsServers, isV6: false);
        var dnsV6 = CollectCidrs(opt.AllowedDnsServers, isV6: true);

        var sb = new StringBuilder(1024);
        AppendHeader(sb, KillSwitchTable, "kill-switch (блокировка трафика мимо туннеля)", allowedApps);

        sb.Append($"table inet {KillSwitchTable} {{\n");
        sb.Append("    chain output {\n");
        sb.Append("        type filter hook output priority filter - 5; policy drop;\n");

        AppendCommonAllows(sb, v4, v6, tunnels, opt);
        AppendDnsExceptions(sb, dnsV4, dnsV6, includePortFilter: true);

        // Блокируем утечку DNS (порт 53) до разрешения локальных сетей — роутер в LAN не должен получать запросы.
        sb.Append("        meta l4proto { tcp, udp } th dport 53 drop\n");

        // Разрешаем локальные сети (роутер, DHCP, локальный трафик, multicast/ND).
        sb.Append($"        ip daddr {{ {string.Join(", ", LocalNetworksV4)} }} accept\n");
        sb.Append($"        ip6 daddr {{ {string.Join(", ", LocalNetworksV6)} }} accept\n");
        sb.Append("    }\n");
        sb.Append("}\n");

        return sb.ToString();
    }

    /// <summary>
    /// Генерирует атомарный сценарий <c>nft -f</c> для таблицы <c>inet netzapret_dnsguard</c>.
    /// </summary>
    /// <remarks>
    /// Затрагивает только TCP/UDP порт 53 через отдельную подцепочку <c>dns_filter</c>:
    /// весь остальной трафик пропускается без задержек политикой <c>accept</c>.
    /// </remarks>
    public static string BuildDnsGuardScript(
        IReadOnlyList<string> allowedApps,
        IPAddress tunV4,
        IPAddress? tunV6,
        NftablesFirewallOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(allowedApps);
        ArgumentNullException.ThrowIfNull(tunV4);

        var opt = options ?? new NftablesFirewallOptions();
        var v4 = NormalizeTunV4(tunV4);
        var v6 = NormalizeTunV6(tunV6);
        var tunnels = SanitizeInterfaces(opt.TunnelInterfaces);
        var dnsV4 = CollectCidrs(opt.AllowedDnsServers, isV6: false);
        var dnsV6 = CollectCidrs(opt.AllowedDnsServers, isV6: true);

        var sb = new StringBuilder(1024);
        AppendHeader(sb, DnsGuardTable, "защита от утечек DNS (порт 53 мимо туннеля)", allowedApps);

        sb.Append($"table inet {DnsGuardTable} {{\n");
        sb.Append("    chain output {\n");
        sb.Append("        type filter hook output priority filter - 5; policy accept;\n");
        sb.Append("        meta l4proto { tcp, udp } th dport 53 jump dns_filter\n");
        sb.Append("    }\n\n");

        sb.Append("    chain dns_filter {\n");
        AppendCommonAllows(sb, v4, v6, tunnels, opt);
        AppendDnsExceptions(sb, dnsV4, dnsV6, includePortFilter: false);
        sb.Append("        drop\n");
        sb.Append("    }\n");
        sb.Append("}\n");

        return sb.ToString();
    }

    /// <summary>Идемпотентно удаляет указанную таблицу <c>inet</c> (безопасно, даже если её нет).</summary>
    public static string BuildDeleteTableScript(string tableName)
    {
        if (string.IsNullOrWhiteSpace(tableName) || !IsSafeIdentifier(tableName))
            throw new ArgumentException("Недопустимое имя таблицы nftables.", nameof(tableName));

        return $"table inet {tableName}\ndelete table inet {tableName}\n";
    }

    /// <summary>
    /// Генерирует сценарий аварийной очистки всех таблиц NetZapret (для <c>systemd ExecStopPost</c>
    /// и восстановления сети после сбоя службы).
    /// </summary>
    public static string BuildEmergencyCleanupScript() =>
        "# NetZapret: аварийное снятие всех таблиц nftables\n"
        + BuildDeleteTableScript(NftablesDesyncFirewall.TableName)
        + BuildDeleteTableScript(KillSwitchTable)
        + BuildDeleteTableScript(DnsGuardTable);

    private static void AppendHeader(StringBuilder sb, string tableName, string title, IReadOnlyList<string> allowedApps)
    {
        sb.Append($"# NetZapret: {title}\n");

        if (allowedApps.Count > 0)
        {
            var names = allowedApps
                .Where(a => !string.IsNullOrWhiteSpace(a))
                .Select(a => Path.GetFileName(a.Trim().Replace('\\', '/')))
                .Where(n => !string.IsNullOrWhiteSpace(n) && !n.Contains('\r') && !n.Contains('\n'))
                .Distinct(StringComparer.Ordinal)
                .ToList();

            if (names.Count > 0)
                sb.Append($"# Разрешённые процессы (для диагностики): {string.Join(", ", names)}\n");
        }

        sb.Append($"table inet {tableName}\n");
        sb.Append($"flush table inet {tableName}\n");
        sb.Append($"delete table inet {tableName}\n\n");
    }

    private static void AppendCommonAllows(
        StringBuilder sb,
        IPAddress v4,
        IPAddress? v6,
        IReadOnlyList<string> tunnels,
        NftablesFirewallOptions opt)
    {
        sb.Append("        oifname \"lo\" accept\n");

        if (tunnels.Count == 1)
            sb.Append($"        oifname \"{tunnels[0]}\" accept\n");
        else if (tunnels.Count > 1)
            sb.Append($"        oifname {{ {string.Join(", ", tunnels.Select(t => $"\"{t}\""))} }} accept\n");

        sb.Append($"        ip saddr {v4} accept\n");

        if (v6 is not null)
            sb.Append($"        ip6 saddr {v6} accept\n");

        var uids = opt.AllowedUids.Distinct().OrderBy(u => u).ToList();
        if (uids.Count == 1)
            sb.Append($"        meta skuid {uids[0].ToString(CultureInfo.InvariantCulture)} accept\n");
        else if (uids.Count > 1)
            sb.Append($"        meta skuid {{ {string.Join(", ", uids.Select(u => u.ToString(CultureInfo.InvariantCulture)))} }} accept\n");

        if (!string.IsNullOrWhiteSpace(opt.AllowedCgroupV2))
        {
            var (cgroupPath, level) = NormalizeCgroupV2(opt.AllowedCgroupV2, opt.AllowedCgroupV2Level);
            sb.Append($"        socket cgroupv2 level {level.ToString(CultureInfo.InvariantCulture)} \"{cgroupPath}\" accept\n");
        }

        foreach (var mark in opt.AllowedMarks.Where(m => m != 0).Distinct())
        {
            var hex = Nfqws2CommandLine.Mark(mark);
            sb.Append($"        meta mark and {hex} != 0 accept\n");
        }
    }

    private static void AppendDnsExceptions(
        StringBuilder sb,
        IReadOnlyList<string> dnsV4,
        IReadOnlyList<string> dnsV6,
        bool includePortFilter)
    {
        var prefix = includePortFilter ? "meta l4proto { tcp, udp } th dport 53 " : string.Empty;

        if (dnsV4.Count == 1)
            sb.Append($"        {prefix}ip daddr {dnsV4[0]} accept\n");
        else if (dnsV4.Count > 1)
            sb.Append($"        {prefix}ip daddr {{ {string.Join(", ", dnsV4)} }} accept\n");

        if (dnsV6.Count == 1)
            sb.Append($"        {prefix}ip6 daddr {dnsV6[0]} accept\n");
        else if (dnsV6.Count > 1)
            sb.Append($"        {prefix}ip6 daddr {{ {string.Join(", ", dnsV6)} }} accept\n");
    }

    private static IPAddress NormalizeTunV4(IPAddress tunV4)
    {
        var normalized = tunV4.IsIPv4MappedToIPv6 ? tunV4.MapToIPv4() : tunV4;
        if (normalized.AddressFamily != AddressFamily.InterNetwork)
            throw new ArgumentException("Адрес TUN IPv4 должен принадлежать семейству IPv4.", nameof(tunV4));

        return normalized;
    }

    private static IPAddress? NormalizeTunV6(IPAddress? tunV6)
    {
        if (tunV6 is null)
            return null;

        if (tunV6.IsIPv4MappedToIPv6 || tunV6.AddressFamily != AddressFamily.InterNetworkV6)
            throw new ArgumentException("Адрес TUN IPv6 должен принадлежать семейству IPv6.", nameof(tunV6));

        return tunV6.ScopeId != 0 ? new IPAddress(tunV6.GetAddressBytes()) : tunV6;
    }

    private static (string Path, int Level) NormalizeCgroupV2(string rawPath, int? explicitLevel)
    {
        var normalized = rawPath.Trim().Trim('/');
        if (normalized.Length == 0)
            throw new ArgumentException("Путь cgroup v2 не может быть пустым.", nameof(rawPath));

        foreach (char c in normalized)
        {
            if (char.IsControl(c) || c is '"' or '\'' or '\\' or ';' or '{' or '}')
                throw new ArgumentException($"Путь cgroup v2 содержит недопустимый символ: '{c}'.", nameof(rawPath));
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(s => s is "." or ".."))
            throw new ArgumentException("Некорректный путь cgroup v2.", nameof(rawPath));

        int level = explicitLevel ?? segments.Length;
        if (level < 1)
            throw new ArgumentOutOfRangeException(nameof(explicitLevel), explicitLevel, "Уровень cgroup v2 должен быть >= 1.");

        return (string.Join('/', segments), level);
    }

    private static List<string> SanitizeInterfaces(IReadOnlyList<string> interfaces)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var raw in interfaces)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var name = raw.Trim();
            if (name.Equals("lo", StringComparison.Ordinal))
                continue;

            if (IsSafeInterfacePattern(name) && seen.Add(name))
                result.Add(name);
        }

        return result;
    }

    private static bool IsSafeInterfacePattern(string name)
    {
        if (name.Length is 0 or > 15)
            return false;

        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or '*'))
                return false;
        }

        return true;
    }

    private static bool IsSafeIdentifier(string name)
    {
        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c == '_'))
                return false;
        }

        return true;
    }

    private static List<string> CollectCidrs(IEnumerable<string> entries, bool isV6)
    {
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in entries)
        {
            if (TryNormalizeCidr(raw, out var cidr, out bool entryV6) && entryV6 == isV6 && seen.Add(cidr))
                result.Add(cidr);
        }

        return result;
    }

    private static bool TryNormalizeCidr(string? raw, out string cidr, out bool isV6)
    {
        cidr = string.Empty;
        isV6 = false;

        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = raw.Trim();
        if (text.Contains('%'))
            return false;

        int slash = text.IndexOf('/');
        var addrPart = slash < 0 ? text : text[..slash];

        if (!IPAddress.TryParse(addrPart, out var address))
            return false;

        if (address.AddressFamily == AddressFamily.InterNetwork && addrPart.Count(c => c == '.') != 3)
            return false;

        int width = address.AddressFamily switch
        {
            AddressFamily.InterNetwork => 32,
            AddressFamily.InterNetworkV6 => 128,
            _ => 0,
        };

        if (width == 0)
            return false;

        int prefix = width;

        if (slash >= 0)
        {
            if (!int.TryParse(text[(slash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out prefix)
                || prefix < 0 || prefix > width)
            {
                return false;
            }
        }

        if (address.IsIPv4MappedToIPv6 && prefix >= 96)
        {
            address = address.MapToIPv4();
            width = 32;
            prefix -= 96;
        }

        isV6 = address.AddressFamily == AddressFamily.InterNetworkV6;

        if (prefix == width)
        {
            cidr = new IPAddress(address.GetAddressBytes()).ToString();
            return true;
        }

        var bytes = address.GetAddressBytes();
        int fullBytes = prefix / 8;
        int remBits = prefix % 8;

        if (fullBytes < bytes.Length)
        {
            if (remBits > 0)
            {
                bytes[fullBytes] = (byte)(bytes[fullBytes] & (0xFF << (8 - remBits)));
                fullBytes++;
            }

            for (int i = fullBytes; i < bytes.Length; i++)
                bytes[i] = 0;
        }

        cidr = $"{new IPAddress(bytes)}/{prefix.ToString(CultureInfo.InvariantCulture)}";
        return true;
    }

    /// <summary>Дескриптор активной таблицы: при освобождении атомарно снимает её из ядра.</summary>
    private sealed class TableLease(INftExecutor executor, string tableName) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            try
            {
                executor.Execute(BuildDeleteTableScript(tableName));
            }
            catch (Exception)
            {
                // Не бросаем исключение из Dispose при штатном закрытии службы.
            }
        }
    }
}
