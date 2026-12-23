using System.Globalization;
using System.IO;
using System.Net;

namespace NetZapret.AdBlockMod;

/// <summary>Результат разбора текстового списка фильтров.</summary>
internal sealed record ParsedFilterList(HashSet<string> Blocked, HashSet<string> Allowed);

/// <summary>
/// Разбор популярных форматов DNS-фильтров (AdGuard/ABP, hosts, wildcard, plain domain)
/// и нормализация пользовательских доменов/ссылок для исключений и чёрного списка.
/// </summary>
internal static class AdBlockListParser
{
    private static readonly IdnMapping Idn = new();

    private static readonly HashSet<string> IgnoredHostsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "localhost",
        "localhost.localdomain",
        "local",
        "broadcasthost",
        "ip6-localhost",
        "ip6-loopback",
        "ip6-localnet",
        "ip6-mcastprefix",
        "ip6-allnodes",
        "ip6-allrouters",
        "ip6-allhosts",
    };

    /// <summary>
    /// Преобразует пользовательский ввод (домен, поддомен, <c>*.example.com</c> или полный URL)
    /// в каноническое ASCII-имя домена в нижнем регистре.
    /// </summary>
    public static bool TryNormalizeDomain(string? raw, out string domain)
    {
        domain = string.Empty;
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        var text = raw.Trim();

        // Поддерживаем вставку полных ссылок вида https://site.ru/path?x=1.
        if (text.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(text, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
                text = uri.Host;
            else
                return false;
        }
        else
        {
            // Отрезаем путь, запрос и фрагмент, если ввели site.ru/ads.
            int slash = text.IndexOfAny(['/', '?', '#']);
            if (slash >= 0)
                text = text[..slash];

            // Отрезаем порт (:443), если он указан.
            int colon = text.IndexOf(':');
            if (colon >= 0)
                text = text[..colon];
        }

        text = text.Trim();

        // Убираем префиксы масок: *.example.com, .example.com, ||example.com^.
        if (text.StartsWith("@@", StringComparison.Ordinal))
            text = text[2..];
        while (text.StartsWith('|'))
            text = text[1..];
        if (text.StartsWith("*.", StringComparison.Ordinal))
            text = text[2..];
        text = text.TrimStart('.').TrimEnd('.', '^');

        if (text.Length is < 3 or > 253)
            return false;

        // IP-адреса в доменные списки не принимаем.
        if (IPAddress.TryParse(text, out _))
            return false;

        if (!text.Contains('.'))
            return false;

        // IDN (кириллические домены вроде пример.рф -> xn--...) приводим к ASCII.
        if (!IsAscii(text))
        {
            try
            {
                text = Idn.GetAscii(text);
            }
            catch (Exception)
            {
                return false;
            }
        }

        text = text.ToLowerInvariant();

        if (IgnoredHostsNames.Contains(text))
            return false;

        if (!IsValidDomainName(text))
            return false;

        domain = text;
        return true;
    }

    /// <summary>
    /// Преобразует ASCII-домен с Punycode (<c>xn--c1awj.xn--p1ai</c>) обратно в читаемый
    /// Unicode-вид (<c>гос.рф</c>) для отображения пользователю в интерфейсе.
    /// Для DNS и <c>sing-box</c> внутри по-прежнему используется ASCII Punycode.
    /// </summary>
    public static string FormatForDisplay(string domain)
    {
        if (string.IsNullOrWhiteSpace(domain) ||
            !domain.Contains("xn--", StringComparison.OrdinalIgnoreCase))
        {
            return domain;
        }

        try
        {
            return Idn.GetUnicode(domain);
        }
        catch (Exception)
        {
            return domain;
        }
    }

    /// <summary>
    /// Разбирает пользовательский ввод, в котором может быть сразу несколько доменов
    /// через пробел, запятую, точку с запятой или перенос строки.
    /// </summary>
    public static List<string> ParseUserInput(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var tokens = text.Split([' ', '\t', '\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries);

        foreach (var token in tokens)
        {
            if (TryNormalizeDomain(token, out var domain) && seen.Add(domain))
                result.Add(domain);
        }

        return result;
    }

    /// <summary>
    /// Разбирает текстовый файл фильтра (AdGuard DNS, hosts, OISD wildcard, plain domains).
    /// Правила уровня URL/HTML-косметики пропускаются, чтобы не блокировать целые сайты ошибочно.
    /// </summary>
    public static ParsedFilterList ParseFilterText(string content)
    {
        var blocked = new HashSet<string>(StringComparer.Ordinal);
        var allowed = new HashSet<string>(StringComparer.Ordinal);

        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
            ParseLine(line, blocked, allowed);

        return new ParsedFilterList(blocked, allowed);
    }

    private static void ParseLine(string rawLine, HashSet<string> blocked, HashSet<string> allowed)
    {
        var span = rawLine.AsSpan().Trim();
        if (span.IsEmpty)
            return;

        // Комментарии и заголовки Adblock/hosts.
        char first = span[0];
        if (first is '!' or '#' or '[')
            return;

        // Комментарий hosts (# ...) допускается только после пробела или табуляции.
        // Любой # без предшествующего пробела — косметика/скриптлет ABP/AdGuard (##, #@#, #?#, #$#, #%#, #div)
        // или якорь URL — такую строку пропускаем целиком, чтобы не заблокировать сам домен сайта.
        int hash = span.IndexOf('#');
        if (hash >= 0)
        {
            if (hash == 0 || span[hash - 1] is not (' ' or '\t'))
                return;

            span = span[..hash].Trim();
            if (span.IsEmpty)
                return;
        }

        var line = span.ToString();

        // Пропускаем регулярные выражения /.../ и правила с путями URL.
        if (line.StartsWith('/') && line.EndsWith('/'))
            return;

        // 1. Формат AdGuard / ABP: @@||domain^ (исключение) или ||domain^ (блокировка).
        if (line.StartsWith("@@||", StringComparison.Ordinal) || line.StartsWith("||", StringComparison.Ordinal))
        {
            bool isException = line.StartsWith("@@", StringComparison.Ordinal);
            var body = isException ? line[4..] : line[2..];

            if (!TryExtractAdGuardDomain(body, out var domain))
                return;

            if (isException)
                allowed.Add(domain);
            else
                blocked.Add(domain);
            return;
        }

        // Другие исключения @@ — пропускаем, если не чисто доменные.
        if (line.StartsWith("@@", StringComparison.Ordinal))
            return;

        // 2. Формат hosts: "0.0.0.0 domain1 domain2" или "127.0.0.1 domain" или ":: domain".
        if (TryParseHostsLine(line, blocked))
            return;

        // 3. Обычный список доменов или wildcard (*.domain.com, .domain.com, domain.com).
        // Пропускаем строки с пробелами, путями, параметрами $ или подстановками посередине.
        if (line.Contains(' ') || line.Contains('\t') || line.Contains('/') || line.Contains('$'))
            return;

        var candidate = line;
        if (candidate.StartsWith("*.", StringComparison.Ordinal))
            candidate = candidate[2..];
        else if (candidate.StartsWith('.'))
            candidate = candidate[1..];

        if (candidate.Contains('*'))
            return;

        if (TryNormalizeDomain(candidate, out var plainDomain))
            blocked.Add(plainDomain);
    }

    private static bool TryExtractAdGuardDomain(string body, out string domain)
    {
        domain = string.Empty;

        // Отделяем модификаторы ($important, $dnstype=..., $third-party и т. д.).
        string hostPart = body;
        string? modifiers = null;
        int dollar = body.IndexOf('$');
        if (dollar >= 0)
        {
            hostPart = body[..dollar];
            modifiers = body[(dollar + 1)..];
        }

        // Если есть модификаторы, несовместимые с простым DNS-баном домена целиком — пропускаем.
        if (!string.IsNullOrEmpty(modifiers) && !AreModifiersDnsSafe(modifiers))
            return false;

        // Если указан путь, запрос, подстановка или порт (например, ||example.com/ads.js^ или ||example.com:8080^),
        // блокировать весь домен на уровне DNS нельзя — сломаем сам сайт.
        if (hostPart.Contains('/') || hostPart.Contains('?') || hostPart.Contains('*') || hostPart.Contains(':'))
            return false;

        // Убираем завершающий разделитель ^ или | (в AdGuard DNS: ||ads.example.com^).
        hostPart = hostPart.TrimEnd('^', '|');
        return TryNormalizeDomain(hostPart, out domain);
    }

    private static bool AreModifiersDnsSafe(string modifiers)
    {
        // Для чистого DNS-правила без условий по клиенту/типу безопасны только $important
        // и чисто информативные флаги. Специфичные $badfilter, $dnsrewrite, $denyallow,
        // $domain=..., $third-party, $script требуют движка AdGuard или HTTP-фильтра — пропускаем.
        foreach (var mod in modifiers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (mod.Equals("important", StringComparison.OrdinalIgnoreCase))
                continue;

            return false;
        }

        return true;
    }

    private static bool TryParseHostsLine(string line, HashSet<string> blocked)
    {
        int firstSep = line.IndexOfAny([' ', '\t']);
        if (firstSep <= 0)
            return false;

        var ipToken = line[..firstSep];
        if (ipToken is not ("0.0.0.0" or "127.0.0.1" or "::" or "::1" or "::0"))
            return false;

        var rest = line[(firstSep + 1)..].Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var token in rest)
        {
            if (TryNormalizeDomain(token, out var domain))
                blocked.Add(domain);
        }

        return true;
    }

    /// <summary>
    /// Убирает избыточные поддомены, если их родительский домен уже присутствует в наборе
    /// (так как в rule_set используется <c>domain_suffix</c>, родитель и так покрывает все поддомены).
    /// </summary>
    public static List<string> CollapseSubdomains(IReadOnlySet<string> domains)
    {
        var result = CollapseSubdomainsUnsorted(domains);
        result.Sort(StringComparer.Ordinal);
        return result;
    }

    internal static List<string> CollapseSubdomainsUnsorted(IReadOnlySet<string> domains)
    {
        if (domains.Count == 0)
            return [];

        var result = new List<string>(domains.Count);

        foreach (var domain in domains)
        {
            if (!HasParentInSet(domain, domains))
                result.Add(domain);
        }

        return result;
    }

    /// <summary>
    /// Возвращает первый совпавший домен (точное имя или суффикс) в наборе <paramref name="suffixSet"/>,
    /// либо <c>null</c>, если домен не покрывается.
    /// </summary>
    public static string? MatchSuffix(string domain, IReadOnlySet<string> suffixSet)
    {
        if (suffixSet.Count == 0)
            return null;

        if (suffixSet.Contains(domain))
            return domain;

        int dot = domain.IndexOf('.');
        while (dot >= 0 && dot + 1 < domain.Length)
        {
            var parent = domain[(dot + 1)..];
            if (suffixSet.Contains(parent))
                return parent;
            dot = domain.IndexOf('.', dot + 1);
        }

        return null;
    }

    private static bool HasParentInSet(string domain, IReadOnlySet<string> set)
    {
        int dot = domain.IndexOf('.');
        while (dot >= 0 && dot + 1 < domain.Length)
        {
            var parent = domain[(dot + 1)..];
            if (set.Contains(parent))
                return true;
            dot = domain.IndexOf('.', dot + 1);
        }

        return false;
    }

    private static bool IsAscii(string s)
    {
        foreach (char c in s)
        {
            if (c > 0x7F)
                return false;
        }

        return true;
    }

    private static bool IsValidDomainName(string domain)
    {
        var span = domain.AsSpan();
        int labels = 0;
        int start = 0;
        int lastStart = 0;
        int lastLen = 0;

        for (int i = 0; i <= span.Length; i++)
        {
            if (i < span.Length && span[i] != '.')
                continue;

            int len = i - start;
            if (len is 0 or > 63)
                return false;

            if (span[start] == '-' || span[i - 1] == '-')
                return false;

            for (int j = start; j < i; j++)
            {
                char c = span[j];
                bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c is '-' or '_';
                if (!ok)
                    return false;
            }

            labels++;
            lastStart = start;
            lastLen = len;
            start = i + 1;
        }

        if (labels < 2 || lastLen < 2)
            return false;

        // Последняя метка (TLD) не может состоять только из цифр.
        bool allDigits = true;
        for (int j = lastStart; j < lastStart + lastLen; j++)
        {
            if (!char.IsDigit(span[j]))
            {
                allDigits = false;
                break;
            }
        }

        return !allDigits;
    }
}
