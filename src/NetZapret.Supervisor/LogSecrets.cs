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
    /// <summary>Ссылки прокси целиком: в них ключ стоит до адреса (закрывающие скобки/кавычки вокруг ссылки не съедаются).</summary>
    private static readonly Regex ProxyLink = new(
        @"\b(?:vless|vmess|trojan|ss|ssr|shadowsocks|hysteria2?|hy2|tuic|juicity|wireguard|wg|vpn|socks(?:4a?|5h?)?|anytls|naive\+https|naive\+quic|molt|happ|clash|mihomo|sn|snell|shadowtls)://[^\s)\]""'<>]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Учётные данные в HTTP(S)-ссылке (user:pass@host, в том числе с «@» в пароле) — имя узла сохраняется.</summary>
    private static readonly Regex HttpCredentials = new(
        @"\b(https?://)[^\s/""'<>]+@",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Секрет прокси Telegram: прокси печатает его при запуске («Secret: …»)
    /// и в ссылке («secret=dd…» / «secret=ee…», в том числе tg://proxy).
    /// </summary>
    /// <remarks>
    /// Снаружи он бесполезен — прокси слушает только 127.0.0.1, — но чужой
    /// секрет в присланном архиве незачем, а со сменой адреса прослушивания
    /// он перестал бы быть безобидным.
    /// </remarks>
    private static readonly Regex TelegramSecret = new(
        @"((?:Secret:\s+|secret=)(?:dd|ee)?)[0-9a-fA-F]{32,}",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex Uuid = new(
        @"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b",
        RegexOptions.Compiled);

    /// <summary>Поля с ключами в JSON, YAML, .conf, заголовках и дампе WireGuard: значение прячется, имя поля остаётся.</summary>
    /// <remarks>
    /// Не справился с настройкой WireGuard — sing-box печатает в журнал весь дамп
    /// устройства строками «имя=значение» (опыт 05.11, AmneziaWG 3 с малым S3):
    /// <c>private_key</c>, <c>public_key</c>, <c>preshared_key</c> (без второго «_»,
    /// как в UAPI WireGuard) и <c>header_protection_key</c> — шестнадцатеричными.
    /// Структура дампа — jc, s3, endpoint, allowed_ip — остаётся: по ней и разбирают.
    /// </remarks>
    private static readonly Regex KeyField = new(
        @"((?:\\?[""'])?(?:password|passwd|passphrase|private[_-]?key|public[_-]?key|pre[_-]?shared[_-]?key|header[_-]?protection[_-]?key|secret[_-]?key|access[_-]?key|master[_-]?key|psk|short[_-]?id|shortId|uuid|token|gate[_-]?token|(?:server|client)[_-]?priv(?:ate)?(?:[_-]?key)?|reality[_-]?priv(?:ate)?(?:[_-]?key)?|x[_-]?api[_-]?key|api[_-]?key|auth[_-]?key|secret|auth[_-]?str|obfs[_-]?password|(?:proxy[_-])?authorization)(?:\\?[""'])?\s*[:=]\s*)(?!(?:Bearer|Basic)\b)(\\""[^""]*\\""|""[^""]*""|'[^']*'|[^\s,}\]]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Токен авторизации вида <c>Bearer &lt;token&gt;</c> в заголовках и логах.</summary>
    private static readonly Regex BearerToken = new(
        @"\b(Bearer\s+)[^\s""',;}\]]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Заголовок HTTP Basic-авторизации (<c>Basic &lt;base64&gt;</c>, включая короткие значения и padding «=»).</summary>
    private static readonly Regex BasicAuth = new(
        @"\b(Basic\s+)[A-Za-z0-9+/]{4,}={0,2}(?![A-Za-z0-9+/=])",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Секреты в аргументах командной строки вида <c>--password secret</c> и <c>--token=secret</c>.</summary>
    private static readonly Regex CliSecretFlag = new(
        @"(--(?:password|passwd|passphrase|token|secret|api-key|auth-key|private-key)(?:\s+|=))(""[^""]*""|'[^']*'|[^\s""']+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Без этих кусков полей-ключей в строке нет — дешёвая проверка до регулярок.
    /// </summary>
    /// <remarks>
    /// winws2 пишет строку на соединение, и прогонять каждую через четыре
    /// регулярки незачем: почти все отсеиваются здесь. Дефис «-» сюда класть
    /// нельзя (был до 02.12): он есть в датах и именах движков каждой строки
    /// и полностью выключал быстрый путь; UUID проверяется отдельно.
    /// </remarks>
    private static readonly string[] KeyHints =
    [
        "key", "secret", "pass", "psk", "short", "uuid", "token", "auth", "priv", "bearer", "basic",
    ];

    /// <summary>Строка (или кусок журнала) без секретов; где их нет — та же строка.</summary>
    public static string Scrub(string text)
    {
        if (string.IsNullOrEmpty(text))
            return text;

        var result = text;

        if (result.Contains("://", StringComparison.Ordinal))
        {
            result = ProxyLink.Replace(result, "<ссылка прокси скрыта>");

            if (result.Contains('@'))
                result = HttpCredentials.Replace(result, "$1<учётка скрыта>@");
        }

        if (result.Contains("secret", StringComparison.OrdinalIgnoreCase))
            result = TelegramSecret.Replace(result, "$1<скрыт>");

        if (HasKeyHint(result))
        {
            // Bearer/Basic прогоняем ДО KeyField, чтобы «Authorization: Bearer <token>»
            // чистился как Bearer и не оставлял второй токен открытым.
            if (result.Contains("bearer", StringComparison.OrdinalIgnoreCase))
                result = BearerToken.Replace(result, "$1<скрыто>");

            if (result.Contains("basic", StringComparison.OrdinalIgnoreCase))
                result = BasicAuth.Replace(result, "$1<скрыто>");

            result = KeyField.Replace(result, "$1\"<скрыто>\"");

            if (result.Contains("--", StringComparison.Ordinal))
                result = CliSecretFlag.Replace(result, "$1<скрыто>");
        }

        if (HasUuidCandidate(result))
            result = Uuid.Replace(result, "<uuid>");

        return result;
    }

    private static bool HasKeyHint(string text)
    {
        foreach (var hint in KeyHints)
        {
            if (text.Contains(hint, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>Быстрая проверка без выделений: есть ли в строке шаблон 8-4-4-4-12 с дефисами.</summary>
    private static bool HasUuidCandidate(string text)
    {
        if (text.Length < 36)
            return false;

        int limit = text.Length - 28;

        for (int i = 8; i <= limit; i++)
        {
            if (text[i] == '-'
                && text[i + 5] == '-'
                && text[i + 10] == '-'
                && text[i + 15] == '-'
                && IsHex(text[i - 1])
                && IsHex(text[i + 1]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsHex(char c) =>
        (uint)(c - '0') <= 9 || (uint)((c | 0x20) - 'a') <= 5;
}
