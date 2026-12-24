using System.Text.RegularExpressions;

namespace NetZapret.Supervisor;

/// <summary>
/// Ключи и прочие секреты в строке журнала: значение прячется, имя поля и строка остаются.
/// </summary>
/// <remarks>
/// <para>
/// Применяется при записи — в <see cref="RollingLog"/> (вывод движков и строки надзора)
/// и в <see cref="SharedLogWriter"/> (журнал окна), — чтобы ключ не ложился на диск
/// вовсе, а не только вычищался из отчёта (<see cref="SupportReport.Redact"/> зовёт
/// то же поверх своего). Решение владельца 05.11: структура в журнале остаётся,
/// секрет — нет.
/// </para>
/// <para>
/// Пути профиля и адреса страниц здесь не трогаются: секретом они не являются,
/// а для разбора на своей машине нужны. Их прячет только отчёт.
/// </para>
/// </remarks>
public static class LogSecrets
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    private const string ProxySchemeList =
        @"vless|vmess|trojan|ss|ssr|shadowsocks|hysteria2?|hy2|tuic|juicity|wireguard|wg|vpn|socks(?:4a?|5h?)?|anytls|naive\+https|naive\+quic|molt|happ|clash|mihomo|sn|snell|shadowtls";

    /// <summary>Ссылки прокси целиком: в них ключ стоит до адреса (закрывающие скобки/кавычки вокруг ссылки не съедаются).</summary>
    private static readonly Regex ProxyLink = new(
        @"\b(?:" + ProxySchemeList + @")://[^\s)\]""'<>]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Ссылки прокси в JSON-экранировании (<c>vless:\/\/…</c>, <c>vless:\u002F\u002F…</c>) и percent-encoding (<c>vless%3A%2F%2F…</c>).</summary>
    private static readonly Regex EscapedProxyLink = new(
        @"\b(?:" + ProxySchemeList + @")(?::\\/\\/|:\\u002[fF]\\u002[fF]|%3[aA]%2[fF]%2[fF])[^\s)\]""'<>]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Ссылки прокси в Base64 (обычном и URL-safe): начинаются с точного Base64-префикса схемы с <c>://</c>.</summary>
    private static readonly Regex Base64ProxyLink = new(
        @"(?<![A-Za-z0-9+/_=-])(?:dmxlc3M6Ly8|dm1lc3M6Ly8|dHJvamFuOi8v|c3M6Ly8|aHlzdGVyaWEyOi8v|aHlzdGVyaWE6Ly8|aHkyOi8v|dHVpYzovLw|d2c6Ly8|d2lyZWd1YXJkOi8v|YW55dGxzOi8v|c2hhZG93c29ja3M6Ly8)[A-Za-z0-9+/_=-]{6,}",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Учётные данные в HTTP(S)-ссылке (user:pass@host, в том числе с «@»/«:»/«#» в пароле) — имя узла сохраняется.</summary>
    private static readonly Regex HttpCredentials = new(
        @"\b(https?://)[^\s/""'<>]+@",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Учётные данные в JSON-экранированной HTTP(S)-ссылке (<c>https:\/\/user:pass@host</c> или <c>https:\u002F\u002F…</c>).</summary>
    private static readonly Regex EscapedSlashHttpCredentials = new(
        @"\b(https?(?::\\/\\/|:\\u002[fF]\\u002[fF]))[^\s/\\""'<>]+@",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Учётные данные в percent-encoded HTTP(S)-ссылке (<c>https%3A%2F%2Fuser%3Apass%40host</c>).</summary>
    private static readonly Regex PercentHttpCredentials = new(
        @"\b(https?%3[aA]%2[fF]%2[fF])(?:[^%\s""'<>]|%(?!2[fF]))+(?:%40|@)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>
    /// Секрет прокси Telegram: прокси печатает его при запуске («Secret: …»)
    /// и в ссылке («secret=dd…» / «secret=ee…», в том числе tg://proxy).
    /// </summary>
    private static readonly Regex TelegramSecret = new(
        @"((?:Secret:\s+|secret=)(?:dd|ee)?)[0-9a-fA-F]{32,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex Uuid = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Поля с ключами в JSON, YAML, .conf, заголовках и дампе WireGuard: значение прячется, имя поля остаётся.</summary>
    private static readonly Regex KeyField = new(
        @"((?:\\?[""'])?(?:password|passwd|passphrase|private[_-]?key|public[_-]?key|pre[_-]?shared[_-]?key|header[_-]?protection[_-]?key|secret[_-]?key|access[_-]?key|master[_-]?key|psk|pbk|short[_-]?id|shortId|uuid|token|gate[_-]?token|(?:server|client)[_-]?priv(?:ate)?(?:[_-]?key)?|reality[_-]?priv(?:ate)?(?:[_-]?key)?|x[_-]?api[_-]?key|api[_-]?key|auth[_-]?key|secret|auth[_-]?str|obfs[_-]?password|(?:proxy[_-])?authorization)(?:\\?[""'])?\s*[:=]\s*)(?!(?:Bearer|Basic)\b)(\\""[^""]*\\""|""[^""]*""|'[^']*'|[^\s,}\]]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Токен авторизации вида <c>Bearer &lt;token&gt;</c> в заголовках и логах.</summary>
    private static readonly Regex BearerToken = new(
        @"\b(Bearer\s+)[^\s""',;}\]]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Заголовок HTTP Basic-авторизации (<c>Basic &lt;base64&gt;</c>, включая короткие значения и padding «=»).</summary>
    private static readonly Regex BasicAuth = new(
        @"\b(Basic\s+)[A-Za-z0-9+/]{4,}={0,2}(?![A-Za-z0-9+/=])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>Секреты в аргументах командной строки вида <c>--password secret</c> и <c>--token=secret</c>.</summary>
    private static readonly Regex CliSecretFlag = new(
        @"(--(?:password|passwd|passphrase|token|secret|api-key|auth-key|private-key)(?:\s+|=))(""[^""]*""|'[^']*'|[^\s""']+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexTimeout);

    [Flags]
    private enum ScanFlags
    {
        None = 0,
        PlainLink = 1 << 0,
        EscapedSlashLink = 1 << 1,
        PercentLink = 1 << 2,
        Base64Link = 1 << 3,
        AtSign = 1 << 4,
        PercentAt = 1 << 5,
        SecretWord = 1 << 6,
        KeyHint = 1 << 7,
        BearerWord = 1 << 8,
        BasicWord = 1 << 9,
        DoubleDash = 1 << 10,
        UuidCandidate = 1 << 11,
    }

    /// <summary>Строка (или кусок журнала) без секретов; где их нет — та же строка.</summary>
    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var flags = ScanHints(text.AsSpan());
        if (flags == ScanFlags.None)
            return text;

        var result = text;

        if ((flags & ScanFlags.PlainLink) != 0)
        {
            result = ReplaceSafe(ProxyLink, result, "<ссылка прокси скрыта>");

            if ((flags & ScanFlags.AtSign) != 0)
                result = ReplaceSafe(HttpCredentials, result, "$1<учётка скрыта>@");
        }

        if ((flags & ScanFlags.EscapedSlashLink) != 0)
        {
            result = ReplaceSafe(EscapedProxyLink, result, "<ссылка прокси скрыта>");

            if ((flags & ScanFlags.AtSign) != 0)
                result = ReplaceSafe(EscapedSlashHttpCredentials, result, "$1<учётка скрыта>@");
        }

        if ((flags & ScanFlags.PercentLink) != 0)
        {
            result = ReplaceSafe(EscapedProxyLink, result, "<ссылка прокси скрыта>");

            if ((flags & (ScanFlags.AtSign | ScanFlags.PercentAt)) != 0)
                result = ReplaceSafe(PercentHttpCredentials, result, "$1<учётка скрыта>@");
        }

        if ((flags & ScanFlags.Base64Link) != 0)
            result = ReplaceSafe(Base64ProxyLink, result, "<ссылка прокси скрыта>");

        if ((flags & ScanFlags.SecretWord) != 0)
            result = ReplaceSafe(TelegramSecret, result, "$1<скрыт>");

        if ((flags & ScanFlags.KeyHint) != 0)
        {
            // Bearer/Basic прогоняем ДО KeyField, чтобы «Authorization: Bearer <token>»
            // чистился как Bearer и не оставлял второй токен открытым.
            if ((flags & ScanFlags.BearerWord) != 0)
                result = ReplaceSafe(BearerToken, result, "$1<скрыто>");

            if ((flags & ScanFlags.BasicWord) != 0)
                result = ReplaceSafe(BasicAuth, result, "$1<скрыто>");

            result = ReplaceSafe(KeyField, result, "$1\"<скрыто>\"");

            if ((flags & ScanFlags.DoubleDash) != 0)
                result = ReplaceSafe(CliSecretFlag, result, "$1<скрыто>");
        }

        if ((flags & ScanFlags.UuidCandidate) != 0)
            result = ReplaceSafe(Uuid, result, "<uuid>");

        return result;
    }

    private static string ReplaceSafe(Regex regex, string input, string replacement)
    {
        try
        {
            return regex.Replace(input, replacement);
        }
        catch (RegexMatchTimeoutException)
        {
            return input;
        }
    }

    /// <summary>
    /// Однопроходная проверка без выделений памяти: определяет за один проход по <paramref name="s"/>,
    /// какие регулярные выражения вообще имеют шанс сработать (вместо 14 отдельных сканов).
    /// </summary>
    private static ScanFlags ScanHints(ReadOnlySpan<char> s)
    {
        int len = s.Length;
        ScanFlags flags = ScanFlags.None;

        for (int i = 0; i < len; i++)
        {
            char c = s[i];
            switch (c)
            {
                case ':':
                    if (i + 2 < len)
                    {
                        char n1 = s[i + 1];
                        if (n1 == '/' && s[i + 2] == '/')
                        {
                            flags |= ScanFlags.PlainLink;
                        }
                        else if (n1 == '\\')
                        {
                            char n2 = s[i + 2];
                            if ((n2 == '/' && i + 4 < len && s[i + 3] == '\\' && s[i + 4] == '/')
                                || (n2 == 'u' && i + 6 < len && s[i + 3] == '0' && s[i + 4] == '0' && s[i + 5] == '2' && (s[i + 6] | 0x20) == 'f'))
                            {
                                flags |= ScanFlags.EscapedSlashLink;
                            }
                        }
                    }

                    break;

                case '%':
                    if (i + 2 < len)
                    {
                        char n1 = s[i + 1];
                        if (n1 == '4' && s[i + 2] == '0')
                        {
                            flags |= ScanFlags.PercentAt;
                        }
                        else if (n1 == '3' && (s[i + 2] | 0x20) == 'a'
                            && i + 8 < len && s[i + 3] == '%' && s[i + 4] == '2' && (s[i + 5] | 0x20) == 'f'
                            && s[i + 6] == '%' && s[i + 7] == '2' && (s[i + 8] | 0x20) == 'f')
                        {
                            flags |= ScanFlags.PercentLink;
                        }
                    }

                    break;

                case '@':
                    flags |= ScanFlags.AtSign;
                    break;

                case '-':
                    if (i + 1 < len && s[i + 1] == '-')
                        flags |= ScanFlags.DoubleDash;

                    if ((flags & ScanFlags.UuidCandidate) == 0
                        && i >= 8 && i + 27 < len
                        && s[i + 5] == '-' && s[i + 10] == '-' && s[i + 15] == '-'
                        && IsHex(s[i - 1]) && IsHex(s[i + 1]))
                    {
                        flags |= ScanFlags.UuidCandidate;
                    }

                    break;

                case '6':
                    if ((flags & ScanFlags.Base64Link) == 0
                        && i + 3 < len && s[i + 1] == 'L' && s[i + 2] == 'y' && s[i + 3] == '8')
                    {
                        flags |= ScanFlags.Base64Link;
                    }

                    break;

                case 'O':
                    if ((flags & ScanFlags.Base64Link) == 0
                        && i + 3 < len && s[i + 1] == 'i' && s[i + 2] == '8' && s[i + 3] == 'v')
                    {
                        flags |= ScanFlags.Base64Link;
                    }

                    break;

                case 'o':
                    if ((flags & ScanFlags.Base64Link) == 0
                        && i + 3 < len && s[i + 1] == 'v' && s[i + 2] == 'L' && s[i + 3] == 'w')
                    {
                        flags |= ScanFlags.Base64Link;
                    }

                    break;

                case 'k':
                case 'K':
                    if ((flags & ScanFlags.KeyHint) == 0
                        && i + 2 < len && (s[i + 1] | 0x20) == 'e' && (s[i + 2] | 0x20) == 'y')
                    {
                        flags |= ScanFlags.KeyHint;
                    }

                    break;

                case 's':
                case 'S':
                    if (i + 5 < len
                        && (s[i + 1] | 0x20) == 'e' && (s[i + 2] | 0x20) == 'c'
                        && (s[i + 3] | 0x20) == 'r' && (s[i + 4] | 0x20) == 'e' && (s[i + 5] | 0x20) == 't')
                    {
                        flags |= ScanFlags.KeyHint | ScanFlags.SecretWord;
                    }
                    else if ((flags & ScanFlags.KeyHint) == 0
                        && i + 4 < len
                        && (s[i + 1] | 0x20) == 'h' && (s[i + 2] | 0x20) == 'o'
                        && (s[i + 3] | 0x20) == 'r' && (s[i + 4] | 0x20) == 't')
                    {
                        flags |= ScanFlags.KeyHint;
                    }

                    break;

                case 'p':
                case 'P':
                    if ((flags & ScanFlags.KeyHint) == 0 && i + 2 < len)
                    {
                        int c1 = s[i + 1] | 0x20;
                        int c2 = s[i + 2] | 0x20;
                        if ((c1 == 's' && c2 == 'k')
                            || (c1 == 'b' && c2 == 'k')
                            || (i + 3 < len && c1 == 'a' && c2 == 's' && (s[i + 3] | 0x20) == 's')
                            || (i + 3 < len && c1 == 'r' && c2 == 'i' && (s[i + 3] | 0x20) == 'v'))
                        {
                            flags |= ScanFlags.KeyHint;
                        }
                    }

                    break;

                case 'u':
                case 'U':
                    if ((flags & ScanFlags.KeyHint) == 0
                        && i + 3 < len
                        && (s[i + 1] | 0x20) == 'u' && (s[i + 2] | 0x20) == 'i' && (s[i + 3] | 0x20) == 'd')
                    {
                        flags |= ScanFlags.KeyHint;
                    }

                    break;

                case 't':
                case 'T':
                    if ((flags & ScanFlags.KeyHint) == 0
                        && i + 4 < len
                        && (s[i + 1] | 0x20) == 'o' && (s[i + 2] | 0x20) == 'k'
                        && (s[i + 3] | 0x20) == 'e' && (s[i + 4] | 0x20) == 'n')
                    {
                        flags |= ScanFlags.KeyHint;
                    }

                    break;

                case 'a':
                case 'A':
                    if ((flags & ScanFlags.KeyHint) == 0
                        && i + 3 < len
                        && (s[i + 1] | 0x20) == 'u' && (s[i + 2] | 0x20) == 't' && (s[i + 3] | 0x20) == 'h')
                    {
                        flags |= ScanFlags.KeyHint;
                    }

                    break;

                case 'b':
                case 'B':
                    if (i + 4 < len)
                    {
                        int c1 = s[i + 1] | 0x20;
                        if (c1 == 'e' && i + 5 < len
                            && (s[i + 2] | 0x20) == 'a' && (s[i + 3] | 0x20) == 'r'
                            && (s[i + 4] | 0x20) == 'e' && (s[i + 5] | 0x20) == 'r')
                        {
                            flags |= ScanFlags.KeyHint | ScanFlags.BearerWord;
                        }
                        else if (c1 == 'a'
                            && (s[i + 2] | 0x20) == 's' && (s[i + 3] | 0x20) == 'i' && (s[i + 4] | 0x20) == 'c')
                        {
                            flags |= ScanFlags.KeyHint | ScanFlags.BasicWord;
                        }
                    }

                    break;
            }
        }

        return flags;
    }

    private static bool IsHex(char c) =>
        (uint)(c - '0') <= 9 || (uint)((c | 0x20) - 'a') <= 5;
}
