using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using NetZapret.Core.Platform;
using NetZapret.Proxy;

namespace NetZapret.Platform.Linux;

/// <summary>
/// Чтение системных DNS-резолверов на Linux (<c>/etc/resolv.conf</c>, <c>resolvectl status</c>
/// и <c>/run/systemd/resolve/resolv.conf</c>) с фильтрацией заглушки <c>systemd-resolved</c>.
/// </summary>
/// <remarks>
/// Только чтение: настройки DNS системы не изменяются. Формат вывода совпадает с
/// <see cref="SystemResolvers.Discover"/> — IPv4 с суффиксом <c>/32</c>, IPv6 с суффиксом <c>/128</c>.
/// </remarks>
public sealed class LinuxDns : IPlatformDns
{
    /// <summary>Стандартный адрес локальной заглушки <c>systemd-resolved</c>.</summary>
    public const string SystemdResolvedStub = "127.0.0.53";

    /// <summary>Адрес заглушки <c>systemd-resolved</c> в префиксном виде.</summary>
    public const string SystemdResolvedStubPrefix = "127.0.0.53/32";

    public const string ResolvConfPath = "/etc/resolv.conf";
    public const string SystemdUpstreamResolvConfPath = "/run/systemd/resolve/resolv.conf";

    private static readonly string[] OwnTunnelMarkers = ["netzapret", "sing-tun", "wintun"];

    private readonly Func<string?> _readResolvConf;
    private readonly Func<string?> _runResolvectl;
    private readonly Func<string?> _readUpstreamResolvConf;

    public LinuxDns(
        Func<string?>? readResolvConf = null,
        Func<string?>? runResolvectl = null,
        Func<string?>? readUpstreamResolvConf = null)
    {
        _readResolvConf = readResolvConf ?? (() => TryReadFile(ResolvConfPath));
        _runResolvectl = runResolvectl ?? TryRunResolvectlStatus;
        _readUpstreamResolvConf = readUpstreamResolvConf ?? (() => TryReadFile(SystemdUpstreamResolvConfPath));
    }

    /// <inheritdoc />
    public bool FlushCache() => TryFlushSystemCaches();

    /// <summary>
    /// Сбрасывает кэш системного резолвера на Linux (<c>resolvectl</c>, <c>systemd-resolve</c> или <c>nscd</c>).
    /// </summary>
    internal static bool TryFlushSystemCaches(Func<string, string[], bool>? runCommand = null)
    {
        var runner = runCommand ?? RunSilent;

        if (runner("resolvectl", ["flush-caches"]))
            return true;

        if (runner("systemd-resolve", ["--flush-caches"]))
            return true;

        if (runner("nscd", ["-i", "hosts"]))
            return true;

        return false;
    }

    private static bool RunSilent(string fileName, string[] args)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
                psi.ArgumentList.Add(arg);

            using var proc = Process.Start(psi);
            if (proc is null)
                return false;

            if (!proc.WaitForExit(5_000))
            {
                try { proc.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            return proc.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<string> DiscoverSystemResolvers()
    {
        var resolvConf = _readResolvConf();
        var (realFromConf, hasStubFromConf) = ExtractFromResolvConf(resolvConf);

        // Если /etc/resolv.conf уже содержит реальные upstream-адреса без stub-заглушки,
        // внешний вызов resolvectl не нужен.
        if (realFromConf.Count > 0 && !hasStubFromConf)
            return realFromConf;

        var resolvectl = _runResolvectl();
        var upstreamConf = _readUpstreamResolvConf();

        return Resolve(resolvConf, resolvectl, upstreamConf);
    }

    /// <summary>
    /// Объединяет источники DNS Linux: отфильтровывает заглушку <c>127.0.0.53</c>, если найден
    /// хотя бы один реальный upstream-резолвер, и сохраняет <c>127.0.0.53/32</c>, если других нет.
    /// </summary>
    public static IReadOnlyList<string> Resolve(
        string? resolvConf,
        string? resolvectlStatus = null,
        string? systemdUpstreamResolvConf = null)
    {
        var (realConf, stubConf) = ExtractFromResolvConf(resolvConf);
        var (realCtl, stubCtl) = ExtractFromResolvectlStatus(resolvectlStatus);
        var (realUp, stubUp) = ExtractFromResolvConf(systemdUpstreamResolvConf);

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in realConf.Concat(realCtl).Concat(realUp))
        {
            if (seen.Add(item))
                result.Add(item);
        }

        if (result.Count > 0)
            return result;

        return stubConf || stubCtl || stubUp ? [SystemdResolvedStubPrefix] : [];
    }

    /// <summary>
    /// Разбирает содержимое <c>/etc/resolv.conf</c> в список префиксов <c>/32</c> и <c>/128</c>.
    /// </summary>
    /// <remarks>
    /// Если рядом с <c>127.0.0.53</c> присутствуют реальные резолверы, заглушка отбрасывается;
    /// если в файле указана только <c>127.0.0.53</c>, она сохраняется как <c>127.0.0.53/32</c>.
    /// </remarks>
    public static IReadOnlyList<string> ParseResolvConf(string? text)
    {
        var (real, hasStub) = ExtractFromResolvConf(text);
        if (real.Count > 0)
            return real;

        return hasStub ? [SystemdResolvedStubPrefix] : [];
    }

    /// <summary>
    /// Разбирает вывод <c>resolvectl status</c> в список префиксов <c>/32</c> и <c>/128</c>.
    /// </summary>
    /// <remarks>
    /// Собственные туннельные интерфейсы (<c>tun*</c>, <c>netzapret*</c>, <c>sing-tun*</c>)
    /// и секция <c>Fallback DNS Servers</c> пропускаются, чтобы не устроить петлю и не
    /// подмешать скомпилированные адреса по умолчанию вместо реальных резолверов системы.
    /// </remarks>
    public static IReadOnlyList<string> ParseResolvectlStatus(string? text)
    {
        var (real, hasStub) = ExtractFromResolvectlStatus(text);
        if (real.Count > 0)
            return real;

        return hasStub ? [SystemdResolvedStubPrefix] : [];
    }

    private static (List<string> Real, bool HasStub) ExtractFromResolvConf(string? text)
    {
        var real = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasStub = false;

        if (string.IsNullOrWhiteSpace(text))
            return (real, false);

        foreach (var rawLine in text.Split('\n'))
        {
            var line = StripResolvConfComment(rawLine).Trim();
            if (line.Length == 0)
                continue;

            var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !parts[0].Equals("nameserver", StringComparison.OrdinalIgnoreCase))
                continue;

            ClassifyToken(parts[1], real, seen, ref hasStub);
        }

        return (real, hasStub);
    }

    private static (List<string> Real, bool HasStub) ExtractFromResolvectlStatus(string? text)
    {
        var real = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool hasStub = false;

        if (string.IsNullOrWhiteSpace(text))
            return (real, false);

        bool skipSection = false;
        bool inDnsServersBlock = false;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var trimmed = line.Trim();

            if (trimmed.Length == 0)
            {
                inDnsServersBlock = false;
                continue;
            }

            // Заголовки секций resolvectl status — "Global" и "Link <N> (<iface>)".
            // Нельзя определять секцию по отсутствию отступа: поле "Current DNS Server:"
            // в systemd-resolved часто выровнено к колонке 0 без ведущих пробелов.
            if (trimmed.Equals("Global", StringComparison.OrdinalIgnoreCase))
            {
                inDnsServersBlock = false;
                skipSection = false;
                continue;
            }

            if (trimmed.StartsWith("Link ", StringComparison.OrdinalIgnoreCase) && !trimmed.Contains(':'))
            {
                inDnsServersBlock = false;
                skipSection = IsOwnTunnelLinkHeader(trimmed);
                continue;
            }

            if (skipSection)
                continue;

            if (TrySplitResolvectlField(trimmed, out var fieldName, out var fieldValue))
            {
                if (fieldName.Equals("Current DNS Server", StringComparison.OrdinalIgnoreCase))
                {
                    inDnsServersBlock = false;
                    ParseResolverTokens(fieldValue, real, seen, ref hasStub);
                }
                else if (fieldName.Equals("DNS Servers", StringComparison.OrdinalIgnoreCase))
                {
                    inDnsServersBlock = true;
                    ParseResolverTokens(fieldValue, real, seen, ref hasStub);
                }
                else
                {
                    // Fallback DNS Servers, DNS Domain, Protocols и т. д. — не реальные upstream-резолверы.
                    inDnsServersBlock = false;
                }

                continue;
            }

            // Многострочное продолжение поля "DNS Servers:" (включая строки с голым IPv6).
            if (inDnsServersBlock)
                ParseResolverTokens(trimmed, real, seen, ref hasStub);
        }

        return (real, hasStub);
    }

    /// <summary>
    /// Отличает строку поля <c>resolvectl</c> (например <c>DNS Servers: ...</c>) от строки-продолжения
    /// со значением IPv6 (<c>2606:4700:4700::1111</c>): имя поля всегда начинается с буквы,
    /// состоит из букв/пробелов/точек/дефисов, а после двоеточия идёт пробел или конец строки.
    /// </summary>
    private static bool TrySplitResolvectlField(string trimmed, out string fieldName, out string fieldValue)
    {
        fieldName = string.Empty;
        fieldValue = string.Empty;

        int colon = trimmed.IndexOf(':');
        if (colon <= 0)
            return false;

        if (colon + 1 < trimmed.Length && !char.IsWhiteSpace(trimmed[colon + 1]))
            return false;

        if (!char.IsAsciiLetter(trimmed[0]))
            return false;

        for (int i = 0; i < colon; i++)
        {
            char c = trimmed[i];
            if (!(char.IsAsciiLetter(c) || c is ' ' or '.' or '-' or '_'))
                return false;
        }

        fieldName = trimmed[..colon].Trim();
        fieldValue = colon + 1 < trimmed.Length ? trimmed[(colon + 1)..].Trim() : string.Empty;
        return fieldName.Length > 0;
    }

    private static bool IsOwnTunnelLinkHeader(string header)
    {
        if (!header.StartsWith("Link ", StringComparison.OrdinalIgnoreCase))
            return false;

        int open = header.IndexOf('(');
        int close = open >= 0 ? header.IndexOf(')', open + 1) : -1;
        if (open < 0 || close <= open + 1)
            return false;

        var iface = header[(open + 1)..close].Trim();
        if (iface.StartsWith("tun", StringComparison.OrdinalIgnoreCase))
            return true;

        foreach (var marker in OwnTunnelMarkers)
        {
            if (iface.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    private static void ParseResolverTokens(
        string value,
        List<string> real,
        HashSet<string> seen,
        ref bool hasStub)
    {
        foreach (var token in value.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries))
            ClassifyToken(token, real, seen, ref hasStub);
    }

    private static void ClassifyToken(
        string token,
        List<string> real,
        HashSet<string> seen,
        ref bool hasStub)
    {
        if (!TryParseResolverAddress(token, out var ip) || ip is null)
            return;

        if (IsSystemdStub(ip))
        {
            hasStub = true;
            return;
        }

        if (IPAddress.IsLoopback(ip)
            || ip.Equals(IPAddress.Any)
            || ip.Equals(IPAddress.IPv6Any)
            || ip.Equals(IPAddress.Broadcast))
        {
            return;
        }

        var prefix = SystemResolvers.ToPrefix(ip);
        if (seen.Add(prefix))
            real.Add(prefix);
    }

    /// <summary>
    /// Разбирает токен адреса DNS с возможным SNI (<c>#host</c>), портом (<c>:53</c> или <c>[v6]:853</c>)
    /// и зоной IPv6 (<c>%eth0</c>).
    /// </summary>
    private static bool TryParseResolverAddress(string rawToken, out IPAddress? address)
    {
        address = null;
        if (string.IsNullOrWhiteSpace(rawToken))
            return false;

        var text = rawToken.Trim();

        // Отсекаем SNI-суффикс systemd-resolved (например 1.1.1.1#cloudflare-dns.com).
        int hash = text.IndexOf('#');
        if (hash >= 0)
            text = text[..hash];

        if (text.Length == 0)
            return false;

        if (text[0] == '[')
        {
            int close = text.IndexOf(']');
            if (close <= 1)
                return false;

            text = text[1..close];
        }
        else
        {
            int firstColon = text.IndexOf(':');
            if (firstColon > 0 && firstColon == text.LastIndexOf(':'))
            {
                // Единственное двоеточие — это IPv4:port (у IPv6 двоеточий всегда >= 2).
                text = text[..firstColon];
            }
        }

        // Убираем зону интерфейса (%eth0 / %2), так как sing-box не принимает зоны в префиксах.
        int percent = text.IndexOf('%');
        if (percent >= 0)
            text = text[..percent];

        if (!IPAddress.TryParse(text, out var parsed))
            return false;

        // Отсекаем сокращённые IPv4 вроде "127" или "1.2".
        if (parsed.AddressFamily == AddressFamily.InterNetwork && text.Count(c => c == '.') != 3)
            return false;

        if (parsed.IsIPv4MappedToIPv6)
            parsed = parsed.MapToIPv4();
        else if (parsed.AddressFamily == AddressFamily.InterNetworkV6 && parsed.ScopeId != 0)
            parsed = new IPAddress(parsed.GetAddressBytes());

        address = parsed;
        return true;
    }

    private static bool IsSystemdStub(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        Span<byte> bytes = stackalloc byte[4];
        return address.TryWriteBytes(bytes, out int written)
            && written == 4
            && bytes[0] == 127 && bytes[1] == 0 && bytes[2] == 0 && (bytes[3] == 53 || bytes[3] == 54);
    }

    private static string StripResolvConfComment(string line)
    {
        int cut = line.IndexOfAny(['#', ';']);
        return cut >= 0 ? line[..cut] : line;
    }

    private static string? TryReadFile(string path)
    {
        if (!OperatingSystem.IsLinux())
            return null;

        try
        {
            return File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? TryRunResolvectlStatus()
    {
        if (!OperatingSystem.IsLinux())
            return null;

        var startInfo = new ProcessStartInfo
        {
            FileName = "resolvectl",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        startInfo.ArgumentList.Add("status");

        try
        {
            using var process = Process.Start(startInfo);
            if (process is null)
                return null;

            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            var stderrTask = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(3_000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception)
                {
                }

                return null;
            }

            Task.WaitAll([stdoutTask, stderrTask], 1_000);
            return process.ExitCode == 0 && stdoutTask.IsCompletedSuccessfully
                ? stdoutTask.Result
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
