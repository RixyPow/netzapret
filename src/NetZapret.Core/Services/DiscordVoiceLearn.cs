using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using NetZapret.Core.Rules;

namespace NetZapret.Core.Services;

/// <summary>
/// Адреса голоса Discord — из журнала самого Discord в список части «Звук голоса (адреса)».
/// </summary>
/// <remarks>
/// <para>
/// Звук идёт UDP на голые адреса, которые Discord сообщает клиенту без DNS,
/// и в туннель он попадает только адресом из списка
/// (<see cref="ListPath"/>, ServicePart.ByAddress). 02.10 адрес нашёлся
/// в журнале Discord — строка «Creating connection to адрес:порт» в
/// <c>renderer_js.log</c>: до 30.09 звук шёл на Google Cloud 35.217.x,
/// с 01.10 — на Cloudflare 104.29.136–159.x. Discord меняет серверы, и
/// список отставал: у друга владельца 04.10 голос снова не шёл.
/// </para>
/// <para>
/// Дописывается сеть /20 (<see cref="LearnPrefix"/>), а не адрес и не /24.
/// Замер по журналу владельца 04.10: 91 адрес голоса, из них Google Cloud —
/// в 31 разной /24 от 35.217.6 до 35.217.63. По /24 почти каждый новый
/// звонок на Google был бы промахом — сорванный звонок и перезапуск; /20
/// закрывает тот же разброс четырьмя строками. Лишнее в такой сети — чужие
/// сайты — пойдёт через VPN и откроется: промах дороже.
/// Дописанное переносится при обновлении, как любая дописка в наши списки
/// (<see cref="Updates.ListCarry"/>). Только IPv4: адресов IPv6 в журнале
/// не встречалось.
/// </para>
/// </remarks>
public static class DiscordVoiceLearn
{
    /// <summary>Список части «Звук голоса (адреса)» — тот же, что в каталоге.</summary>
    public const string ListPath = "config/lists/discord-voice-net.txt";

    /// <summary>Журналы клиента: обычный Discord, PTB и Canary.</summary>
    public static IReadOnlyList<string> LogPaths(string? appData = null)
    {
        var root = appData ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        return new[] { "discord", "discordptb", "discordcanary" }
            .Select(client => Path.Combine(root, client, "logs", "renderer_js.log"))
            .ToList();
    }

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly Regex Connection = new(
        @"Creating connection to (\d{1,3}(?:\.\d{1,3}){3}):\d+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Адреса голосовых серверов из текста журнала, по порядку и без повторов.</summary>
    public static IReadOnlyList<IPAddress> Addresses(string log) =>
        Connection.Matches(log)
            .Select(m => IPAddress.TryParse(m.Groups[1].Value, out var address) ? address : null)
            .OfType<IPAddress>()
            .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
            .Distinct()
            .ToList();

    /// <summary>Длина префикса дописываемой сети.</summary>
    public const int LearnPrefix = 20;

    /// <summary>Сети списка: строка как написана и разобранная.</summary>
    private static List<(string Text, IpCidrRange Range)> Ranges(IEnumerable<string> listLines)
    {
        var ranges = new List<(string, IpCidrRange)>();

        foreach (var line in listLines)
        {
            var text = line.Split('#')[0].Trim();

            if (text.Length == 0)
                continue;

            try
            {
                ranges.Add((text, IpCidrRange.Parse(text)));
            }
            catch (RuleConfigurationException)
            {
                // Чужая строка в списке — не наша забота; её и движок пропустит.
            }
        }

        return ranges;
    }

    /// <summary>Адрес звука из журнала: сколько раз, когда последний, чем покрыт.</summary>
    /// <param name="CoveredBy">Строка списка, которая его покрывает; <c>null</c> — вне списка.</param>
    public sealed record VoiceAddress(IPAddress Address, int Seen, string? LastSeen, string? CoveredBy);

    // «[2026-10-05 00:37:31.461] [info]  [Connection(default)] Creating connection to
    // 104.29.146.252:19298 with audio ssrc: 3523» — журнал владельца 05.10.
    private static readonly Regex TimedConnection = new(
        @"^\[(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})[^\]]*\][^\n]*?Creating connection to (?<ip>\d{1,3}(?:\.\d{1,3}){3}):\d+",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline,
        RegexTimeout);

    /// <summary>Последняя попытка голосового соединения из журнала Discord.</summary>
    public sealed record VoiceAttempt(string? Time, IPAddress Address, int Port, string? CoveredBy, string Outcome);

    /// <summary>Конечная точка голосового сервера Discord для живой UDP-пробы.</summary>
    public sealed record VoiceEndpoint(IPAddress Address, int Port, string? Time);

    /// <summary>Управляющий RTC-сервер голоса Discord (<c>wss://*.discord.media:порт</c>) из журнала клиента.</summary>
    public sealed record RtcEndpoint(string Host, int Port, string? Time);

    private static readonly Regex TimedEndpoint = new(
        @"^(?:\[(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})[^\]]*\])?[^\n]*?Creating connection to (?<ip>\d{1,3}(?:\.\d{1,3}){3}):(?<port>\d{1,5})",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex RtcServer = new(
        @"^(?:\[(?<time>\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})[^\]]*\])?[^\n]*?(?:Connecting to RTC server |\[CONNECT\] )wss://(?<host>[a-zA-Z0-9.-]+\.discord\.media)(?::(?<port>\d{1,5}))?(?:/|\s|,|$)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly Regex StateArrow = new(
        @"(?:RTC connection state|RTC media connection state change|Connection state change):\s*[^\s=]+\s*=>\s*(?<state>[A-Z0-9_]+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex UncleanDisconnect = new(
        @"(?:Disconnected from RTC server,\s*clean:\s*false,\s*code:\s*|\[RTCControlSocket[^\]]*\]\s*\[WS CLOSED\]\s*\(\s*clean:\s*false,\s*code:\s*|\[RTCControlSocket[^\]]*\]\s*\[DISCONNECT\]\s*\(\s*false,\s*)(?<code>\d{3,4})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        RegexTimeout);

    private static readonly Regex CloseCode = new(
        @"\bclose(?:\s+code)?[:=\s]+(?<code>\d{3,4})\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase,
        RegexTimeout);

    /// <summary>Нужна ли строка журнала Discord для разбора последних попыток голоса и RTC-сервера.</summary>
    public static bool IsRelevantVoiceLine(string line) =>
        line.Contains("Creating connection to ", StringComparison.Ordinal)
        || line.Contains("Connecting to RTC server ", StringComparison.Ordinal)
        || line.Contains("[CONNECT] wss://", StringComparison.Ordinal)
        || line.Contains("Disconnected from RTC server", StringComparison.Ordinal)
        || (line.Contains("[RTCControlSocket", StringComparison.Ordinal)
            && (line.Contains("[WS CLOSED]", StringComparison.Ordinal)
                || line.Contains("[DISCONNECT]", StringComparison.Ordinal)))
        || line.Contains("Connection state change:", StringComparison.Ordinal)
        || line.Contains("RTC connection state:", StringComparison.Ordinal)
        || line.Contains("RTC media connection state change:", StringComparison.Ordinal)
        || line.Contains("NO_ROUTE", StringComparison.Ordinal)
        || line.Contains("close code", StringComparison.OrdinalIgnoreCase);

    /// <summary>Пробует извлечь управляющий RTC-сервер (<c>*.discord.media</c>) из одной строки журнала.</summary>
    public static RtcEndpoint? TryParseRtcServer(string line)
    {
        if (!line.Contains(".discord.media", StringComparison.OrdinalIgnoreCase))
            return null;

        var m = RtcServer.Match(line);
        if (!m.Success)
            return null;

        var host = m.Groups["host"].Value.Trim().ToLowerInvariant();
        int port = 443;
        if (m.Groups["port"].Success && (!int.TryParse(m.Groups["port"].Value, out port) || port is <= 0 or > 65535))
            return null;

        var time = m.Groups["time"].Success ? m.Groups["time"].Value : null;
        return new RtcEndpoint(host, port, time);
    }

    /// <summary>
    /// Разбирает последние попытки подключения к голосу из строк журнала Discord:
    /// к какому ip:port подключались и чем закончилось (RTC_CONNECTED, NO_ROUTE, DISCONNECTED, код закрытия).
    /// </summary>
    public static IReadOnlyList<VoiceAttempt> RecentAttempts(IEnumerable<string> lines, IEnumerable<string> listLines, int max = 6)
    {
        var ranges = Ranges(listLines);
        var attempts = new List<VoiceAttempt>();

        string? curTime = null;
        IPAddress? curIp = null;
        int curPort = 0;
        string? curCovered = null;
        string? curOutcome = null;
        bool curConnected = false;

        void Flush()
        {
            if (curIp is null)
                return;

            attempts.Add(new VoiceAttempt(curTime, curIp, curPort, curCovered, curOutcome ?? "исход не записан"));
            curTime = null;
            curIp = null;
            curPort = 0;
            curCovered = null;
            curOutcome = null;
            curConnected = false;
        }

        foreach (var line in lines)
        {
            if (line.Contains("Creating connection to ", StringComparison.Ordinal))
            {
                var m = TimedEndpoint.Match(line);
                if (m.Success
                    && IPAddress.TryParse(m.Groups["ip"].Value, out var ip)
                    && ip.AddressFamily == AddressFamily.InterNetwork
                    && int.TryParse(m.Groups["port"].Value, out int port)
                    && port is > 0 and <= 65535)
                {
                    Flush();
                    curTime = m.Groups["time"].Success ? m.Groups["time"].Value : null;
                    curIp = ip;
                    curPort = port;
                    curCovered = ranges.FirstOrDefault(r => r.Range.Contains(ip)).Text;
                }
                continue;
            }

            // Начало нового звонка (до новой строки «Creating connection to»): закрываем предыдущую
            // попытку сразу, чтобы AWAITING_ENDPOINT/CONNECTING/RTC_CONNECTING нового звонка
            // не затирали исход прошлого (поймано вживую 12.12).
            if (line.Contains("Connecting to RTC server ", StringComparison.Ordinal)
                || line.Contains("[CONNECT] wss://", StringComparison.Ordinal)
                || line.Contains("AWAITING_ENDPOINT =>", StringComparison.Ordinal))
            {
                Flush();
                continue;
            }

            if (curIp is null)
                continue;

            var sm = StateArrow.Match(line);
            if (sm.Success)
            {
                var state = sm.Groups["state"].Value;
                if (state == "RTC_CONNECTED")
                {
                    curConnected = true;
                    curOutcome = "RTC_CONNECTED";
                }
                else if (state == "CONNECTED")
                {
                    curConnected = true;
                    if (curOutcome != "RTC_CONNECTED")
                        curOutcome = "CONNECTED";
                }
                else if (state == "NO_ROUTE")
                {
                    curOutcome = "NO_ROUTE";
                }
                else if (!curConnected
                    && curOutcome != "NO_ROUTE"
                    && !(curOutcome?.StartsWith("закрыто (", StringComparison.Ordinal) == true))
                {
                    // Штатный выход (CONNECTED => DISCONNECTED / RTC_DISCONNECTED) не перетирает
                    // достигнутый успех, а последующий DISCONNECTED не перетирает NO_ROUTE.
                    curOutcome = state;
                }
                continue;
            }

            if (line.Contains("NO_ROUTE", StringComparison.Ordinal))
            {
                curOutcome = "NO_ROUTE";
                continue;
            }

            var um = UncleanDisconnect.Match(line);
            if (um.Success && um.Groups["code"].Value != "1000" && curOutcome != "NO_ROUTE")
            {
                curOutcome = $"закрыто ({um.Groups["code"].Value})";
                continue;
            }

            var cm = CloseCode.Match(line);
            if (cm.Success && cm.Groups["code"].Value != "1000" && !curConnected && curOutcome != "NO_ROUTE")
                curOutcome = $"закрыто ({cm.Groups["code"].Value})";
        }

        Flush();

        return attempts.Count <= max
            ? attempts
            : attempts.Skip(attempts.Count - max).ToList();
    }

    /// <summary>Пробует извлечь голосовой сервер (<c>ip:port</c>) из одной строки журнала Discord.</summary>
    public static VoiceEndpoint? TryParseVoiceEndpoint(string line)
    {
        if (!line.Contains("Creating connection to ", StringComparison.Ordinal))
            return null;

        var m = TimedEndpoint.Match(line);
        if (!m.Success
            || !IPAddress.TryParse(m.Groups["ip"].Value, out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork
            || !int.TryParse(m.Groups["port"].Value, out int port)
            || port is <= 0 or > 65535)
        {
            return null;
        }

        var time = m.Groups["time"].Success ? m.Groups["time"].Value : null;
        return new VoiceEndpoint(ip, port, time);
    }

    /// <summary>Возвращает самый свежий ip:port голосового сервера из журналов Discord (для живой UDP-пробы).</summary>
    public static VoiceEndpoint? LatestEndpoint(string? appData = null)
    {
        VoiceEndpoint? best = null;

        foreach (var path in LogPaths(appData).Where(File.Exists))
        {
            try
            {
                // Читаем журнал построчно целиком (как Report): на 7-мегабайтном renderer_js.log
                // обрезка по хвосту 512 КБ теряла звонки 6-часовой давности (отчёт NZ-2DCFFF, 13.12).
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                {
                    if (TryParseVoiceEndpoint(line) is not { } ep)
                        continue;

                    if (best is null || string.CompareOrdinal(ep.Time, best.Time) >= 0)
                        best = ep;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }

        return best;
    }

    /// <summary>
    /// Обзор адресов звука в журнале против списка — для <c>nz voice</c>, ничего не пишет.
    /// </summary>
    /// <remarks>
    /// По порядку первого появления. Время — из начала строки; строки без него
    /// (в другом виде журнала) считаются, но без времени.
    /// </remarks>
    public static IReadOnlyList<VoiceAddress> Survey(string log, IEnumerable<string> listLines)
    {
        var ranges = Ranges(listLines);
        var seen = new Dictionary<IPAddress, (int Count, string? Last)>();
        var order = new List<IPAddress>();

        foreach (Match match in TimedConnection.Matches(log))
            Count(match.Groups["ip"].Value, match.Groups["time"].Value);

        // Строки без времени в начале — тем же разбором, что у сторожа.
        if (seen.Count == 0)
        {
            foreach (var address in Connection.Matches(log).Select(m => m.Groups[1].Value))
                Count(address, null);
        }

        return order
            .Select(a => new VoiceAddress(a, seen[a].Count, seen[a].Last,
                ranges.FirstOrDefault(r => r.Range.Contains(a)).Text))
            .ToList();

        void Count(string text, string? time)
        {
            if (!IPAddress.TryParse(text, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
                return;

            if (!seen.TryGetValue(address, out var was))
                order.Add(address);

            seen[address] = (was.Count + 1, time ?? was.Last);
        }
    }

    /// <summary>Сети /<see cref="LearnPrefix"/> для адресов, которых список не покрывает.</summary>
    public static IReadOnlyList<string> Missing(IEnumerable<IPAddress> addresses, IEnumerable<string> listLines)
    {
        var ranges = Ranges(listLines).Select(r => r.Range).ToList();

        var missing = new List<string>();

        foreach (var address in addresses)
        {
            if (ranges.Any(r => r.Contains(address)))
                continue;

            var bytes = address.GetAddressBytes();
            uint value = (uint)bytes[0] << 24 | (uint)bytes[1] << 16 | (uint)bytes[2] << 8 | bytes[3];
            uint start = value & ~(uint.MaxValue >> LearnPrefix);
            var network = $"{start >> 24}.{(start >> 16) & 255}.{(start >> 8) & 255}.{start & 255}/{LearnPrefix}";

            // Сразу в покрытое: два адреса одной сети — одна строка.
            ranges.Add(IpCidrRange.Parse(network));
            missing.Add(network);
        }

        return missing;
    }

    /// <summary>
    /// Дописывает в список сети для адресов из журнала, которых в нём нет.
    /// </summary>
    /// <returns>Дописанные сети; пусто — всё и так покрыто.</returns>
    public static IReadOnlyList<string> Learn(string log, string? listPath = null, DateTime? when = null)
    {
        var path = listPath ?? ListPath;
        var lines = File.Exists(path) ? File.ReadAllLines(path) : [];
        var missing = Missing(Addresses(log), lines);

        LearnedNetworks.Append(path, missing, "из журнала Discord", when);

        return missing;
    }

    /// <summary>
    /// Обзор голоса текстом: журнал Discord против списка — что сторож окна
    /// (DiscordVoiceWatch) дописал бы. Ничего не пишет.
    /// </summary>
    /// <remarks>
    /// Один текст для <c>nz voice</c> и отчёта для разбора: чтобы проверить
    /// без звонков у того, у кого голос не идёт, и не просить его отдельно
    /// запускать nz (владелец 06.10).
    /// </remarks>
    /// <param name="appData">Папка, где лежат журналы Discord; <c>null</c> — %APPDATA%.</param>
    /// <param name="root">Корень установки; <c>null</c> — рабочий каталог.</param>
    /// <returns>Текст и нашёлся ли журнал вообще.</returns>
    public static (string Text, bool LogFound) Report(string? appData = null, string? root = null)
    {
        var text = new StringBuilder();
        var logs = LogPaths(appData).Where(File.Exists).ToList();

        text.AppendLine("Голос Discord — по журналу Discord, ничего не записывается");
        text.AppendLine();

        if (logs.Count == 0)
        {
            text.AppendLine("  журнала Discord нет — ни обычного, ни PTB, ни Canary");
            text.AppendLine(@"  (%APPDATA%\discord\logs\renderer_js.log)");
            return (text.ToString(), false);
        }

        var log = new StringBuilder();
        var recentLines = new Queue<string>(400);
        int updateFailures = 0;

        foreach (var path in logs)
        {
            text.AppendLine($"  журнал: {path} ({new FileInfo(path).Length / 1024.0 / 1024.0:0.0} МБ)");

            try
            {
                // Discord держит журнал открытым на запись — читаем построчно, отбирая
                // только строки с соединениями и статусами звонка, чтобы не держать десятки МБ.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                const long updateTailBytes = 512 * 1024;
                long updateCutoff = Math.Max(0, stream.Length - updateTailBytes);
                using var reader = new StreamReader(stream, Encoding.UTF8);

                while (reader.ReadLine() is { } line)
                {
                    if (stream.Position >= updateCutoff && line.Contains("update-failure", StringComparison.OrdinalIgnoreCase))
                        updateFailures++;

                    bool isConn = line.Contains("Creating connection to ", StringComparison.Ordinal);
                    if (isConn)
                        log.AppendLine(line);

                    if (IsRelevantVoiceLine(line))
                    {
                        if (recentLines.Count >= 400)
                            recentLines.Dequeue();
                        recentLines.Enqueue(line);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                text.AppendLine($"    не читается: {ex.Message}");
            }
        }

        string At(string relative) => string.IsNullOrEmpty(root) ? relative : Path.Combine(root, relative);

        var listPath = At(ListPath);
        var rulesPath = At(UserRulesFile.DefaultPath);
        var list = File.Exists(listPath) ? File.ReadAllLines(listPath) : [];
        IReadOnlyList<UserRuleEntry> rules;
        try
        {
            rules = File.Exists(rulesPath) ? RulesShare.Read(rulesPath) : [];
        }
        catch (Exception ex) when (ex is RuleConfigurationException or IOException or UnauthorizedAccessException)
        {
            rules = [];
        }
        var mediaEntry = rules.FirstOrDefault(e => e.Enabled && e.Match == MatchKind.HostList && e.Matches("config/lists/discord-media.txt"));
        var voiceEntry = rules.FirstOrDefault(e => e.Enabled && e.Match == MatchKind.IpSet && e.Matches(ListPath));
        var fallbackEntry = rules.FirstOrDefault(e => e.Enabled && e.Match == MatchKind.IpSet && e.Matches("config/lists/ipset-discord.txt"));

        bool mediaVpn = mediaEntry is { Off: false, Mode: RoutingMode.Proxy };
        bool vpn = RoutedToVpn(rules);
        bool learn = AppSettings.Load(At(AppSettings.DefaultPath)).LearnDiscordVoice;

        var mediaWord = DescribeVoicePart(mediaEntry, defaultWord: "десинк (по умолчанию)");
        var voiceWord = vpn
            ? "через VPN"
            : $"{DescribeVoicePart(voiceEntry, defaultWord: "напрямую (по умолчанию)")} — не через VPN — сторож не дописывает";
        var fallbackWord = DescribeVoicePart(fallbackEntry, defaultWord: "десинк (по умолчанию)");

        text.AppendLine($"  часть «Голос» (discord-media.txt): {mediaWord}");
        text.AppendLine($"  часть «Звук голоса (адреса)»: {voiceWord}");
        text.AppendLine($"  часть «Запасной путь по адресам» (ipset-discord.txt): {fallbackWord}");
        if (mediaVpn != vpn)
            text.AppendLine("  внимание: маршруты «Голоса» и «Звука голоса (адреса)» расходятся (для стабильного VPN переведите обе части)");
        text.AppendLine($"  «Дописывать адреса голоса Discord»: {(learn ? "включено" : "выключено («Маршруты» → «Настройки»)")}");
        if (updateFailures > 0)
            text.AppendLine($"  ошибок обновления (update-failure) в хвосте журнала: {updateFailures}");
        text.AppendLine();

        var survey = Survey(log.ToString(), list);

        if (survey.Count == 0)
        {
            text.AppendLine("  звонков в журнале нет: строк «Creating connection to» не нашлось");
            return (text.ToString(), true);
        }

        var outside = survey.Where(a => a.CoveredBy is null).ToList();

        text.AppendLine($"  адресов звука: {survey.Count}");

        foreach (var group in survey.Where(a => a.CoveredBy is not null).GroupBy(a => a.CoveredBy))
            text.AppendLine($"    в списке по {group.Key}: {group.Count()}, последний {group.MaxBy(a => a.LastSeen)?.LastSeen ?? "—"}");

        if (outside.Count > 0)
        {
            text.AppendLine($"    вне списка: {outside.Count}");

            foreach (var address in outside.OrderByDescending(a => a.LastSeen).Take(20))
                text.AppendLine($"      {address.Address,-16} ×{address.Seen,-3} последний {address.LastSeen ?? "—"}");

            if (outside.Count > 20)
                text.AppendLine($"      … и ещё {outside.Count - 20}");
        }

        var attempts = RecentAttempts(recentLines, list, max: 6);
        if (attempts.Count > 0)
        {
            text.AppendLine();
            text.AppendLine("  последние попытки звонка (из журнала Discord):");
            foreach (var a in attempts.Reverse())
            {
                var when = a.Time ?? "—";
                var cov = a.CoveredBy is not null ? $"список {a.CoveredBy}" : "вне списка";
                text.AppendLine($"    [{when}] {a.Address}:{a.Port} ({cov}) → {a.Outcome}");
            }
        }

        var missing = Missing(survey.Select(a => a.Address), list);

        text.AppendLine();
        text.AppendLine(missing.Count == 0
            ? "  дописывать нечего: все адреса покрыты списком"
            : $"  сторож дописал бы: {string.Join(", ", missing)}");
        text.AppendLine("  (сторож читает только новые строки журнала, пока голос «через VPN»;");
        text.AppendLine("   здесь — журнал целиком, со всеми прошлыми звонками)");

        return (text.ToString(), true);
    }

    private static string DescribeVoicePart(UserRuleEntry? entry, string defaultWord) => entry switch
    {
        null => defaultWord,
        { Off: true } => "выключено",
        { Mode: RoutingMode.Proxy } => "через VPN",
        { Mode: RoutingMode.Direct } => "напрямую",
        { Mode: RoutingMode.Desync } => "десинк",
        _ => entry.Mode.ToString(),
    };

    /// <summary>
    /// Стоит ли голос «через VPN» — только тогда дописанное что-то меняет.
    /// </summary>
    /// <remarks>
    /// На десинке или «напрямую» список голоса в туннель не ведёт, и молча
    /// расширять его незачем: это не та дорога, которую человек выбрал.
    /// </remarks>
    public static bool RoutedToVpn(IEnumerable<UserRuleEntry> rules) =>
        rules.FirstOrDefault(e => e.Enabled && e.Match == MatchKind.IpSet && e.Matches(ListPath)) is { Off: false, Mode: RoutingMode.Proxy };
}

/// <summary>
/// Новые строки журналов — с того места, где остановились в прошлый раз.
/// </summary>
/// <remarks>
/// Журнал Discord — мегабайты (у владельца 04.10 — 5,8 МБ), и перечитывать
/// его целиком раз в полминуты незачем. В первый раз берётся хвост: в нём
/// последние звонки, а старые адреса — уже ушедшие серверы. Файл стал короче —
/// Discord начал журнал заново, читаем с начала.
/// </remarks>
public sealed class LogTail
{
    /// <summary>Сколько брать в первый раз.</summary>
    public const int FirstTail = 512 * 1024;

    private readonly Dictionary<string, long> _read = new(StringComparer.OrdinalIgnoreCase);

    public string ReadNew(IEnumerable<string> paths)
    {
        var list = paths as IList<string> ?? paths.ToList();
        var text = new StringBuilder();

        // Убираем пути удалённых/устаревших журналов (у Roblox каждый запуск — новый файл),
        // чтобы словарь не рос неделями.
        if (_read.Count > 0)
        {
            var current = new HashSet<string>(list, StringComparer.OrdinalIgnoreCase);
            List<string>? stale = null;

            foreach (var key in _read.Keys)
            {
                if (!current.Contains(key))
                    (stale ??= []).Add(key);
            }

            if (stale is not null)
            {
                foreach (var key in stale)
                    _read.Remove(key);
            }
        }

        foreach (var path in list)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    continue;

                // Быстрая проверка длины до открытия FileStream: если журнал не вырос,
                // не открываем дескриптор на каждом круге опроса.
                if (_read.TryGetValue(path, out var known) && info.Length == known)
                    continue;

                // Discord держит файл открытым на запись — читаем, не мешая ему.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

                long length = stream.Length;
                long from = _read.TryGetValue(path, out var seen) && seen <= length
                    ? seen
                    : Math.Max(0, length - FirstTail);

                if (from >= length)
                    continue;

                // Ограничиваем разовый дочит, чтобы всплеск лога на десятки МБ не раздувал память.
                const long MaxChunk = 2 * 1024 * 1024;

                if (length - from > MaxChunk)
                    from = length - MaxChunk;

                stream.Seek(from, SeekOrigin.Begin);

                var bytes = new byte[length - from];
                int got = 0;

                while (got < bytes.Length && stream.Read(bytes, got, bytes.Length - got) is > 0 and var n)
                    got += n;

                // До последнего перевода строки: строку, которую Discord дописывает
                // прямо сейчас, разрезало бы пополам, и адрес в ней пропал бы.
                int end = Array.LastIndexOf(bytes, (byte)'\n', Math.Max(0, got - 1));

                if (end < 0)
                    continue;

                text.Append(Encoding.UTF8.GetString(bytes, 0, end + 1));
                _read[path] = from + end + 1;
            }
            catch (IOException)
            {
                // Занят или пропал посреди чтения — заглянем в следующий раз.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        return text.ToString();
    }
}
