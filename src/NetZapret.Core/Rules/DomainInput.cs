using System.Globalization;

namespace NetZapret.Core.Rules;

/// <summary>
/// Имя сайта из того, что человек вписал в поле: ссылки, имени со звёздочкой, с косой.
/// </summary>
/// <remarks>
/// Жило в окне, в добавлении своего домена. С 23.09 поле «Свой домен»
/// и поиск в «Маршрутах» — одно поле, и один и тот же текст надо и искать,
/// и узнавать как имя для добавления; разбор должен быть один.
/// </remarks>
public static class DomainInput
{
    /// <summary>
    /// Имя сайта в нижнем регистре; <c>null</c> — на имя не похоже.
    /// </summary>
    /// <remarks>
    /// Из адреса берётся только имя: люди вставляют ссылку целиком, и правило
    /// на «https://example.com/page» не совпало бы ни с чем. Имя без точки —
    /// это поиск («дискорд», «youtube»), а не сайт.
    /// </remarks>
    public static string? Normalize(string? text)
    {
        // Адрес и подсеть — не имя (AddressInput): «45.82.160.0/24» прежде
        // проходило сюда именем «45.82.160.0», без маски.
        if (AddressInput.Normalize(text) is not null)
            return null;

        var raw = (text ?? string.Empty).Trim().Trim('/').ToLowerInvariant();

        int scheme = raw.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
            raw = raw[(scheme + 3)..];

        raw = raw.Split('/')[0].Split('?')[0].Split('#')[0].TrimStart('*', '.');

        // Порт в ссылке — не часть имени.
        int colon = raw.LastIndexOf(':');
        if (colon > 0 && raw[(colon + 1)..].All(char.IsDigit))
            raw = raw[..colon];

        // Проверяем и после снятия схемы/пути/порта: ссылка вида «http://1.2.3.4:8080/» — адрес, не домен.
        if (AddressInput.Normalize(raw) is not null)
            return null;

        if (raw.Length == 0
            || !raw.Contains('.')
            || raw.EndsWith('.')
            || raw.Contains("..", StringComparison.Ordinal)
            || raw.Contains('@')
            || raw.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return null;
        }

        return ToAsciiHost(raw);
    }

    /// <summary>
    /// Переводит IDN-имя (например, кириллический домен <c>.рф</c>) в канонический ASCII punycode (<c>xn--…</c>).
    /// Для чистого ASCII идёт быстрым путём без аллокации <see cref="IdnMapping"/>; при битых метках возвращает <c>null</c>.
    /// </summary>
    public static string? ToAsciiHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return null;

        var trimmed = host.Trim().TrimEnd('.');
        if (trimmed.Length == 0 || trimmed.StartsWith('.') || trimmed.Contains("..", StringComparison.Ordinal))
            return null;

        bool hasNonAscii = false;
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch) || char.IsWhiteSpace(ch))
                return null;

            if (ch > 127)
                hasNonAscii = true;
        }

        if (!hasNonAscii)
            return trimmed.ToLowerInvariant();

        try
        {
            // Новый экземпляр на редкий не-ASCII вызов потокобезопасен и избегает
            // культура-зависимого ToLower до конвертации.
            return new IdnMapping().GetAscii(trimmed).ToLowerInvariant();
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Переводит доменный шаблон (включая маску вида <c>*.президент.рф</c>) в ASCII punycode.
    /// </summary>
    public static string? ToAsciiPattern(string? pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return null;

        var trimmed = pattern.Trim();
        if (trimmed.StartsWith("*.", StringComparison.Ordinal))
        {
            var inner = ToAsciiHost(trimmed[2..]);
            return inner is null ? null : "*." + inner;
        }

        return ToAsciiHost(trimmed);
    }

    /// <summary>
    /// Строка для поиска в «Маршрутах»: из вставленной ссылки, имени со звёздочкой
    /// или префиксом <c>www.</c> извлекает сам домен или адрес; обычный текстовый запрос
    /// («споти», «дискорд», «game-filter») и подсети (<c>203.0.113.0/24</c>) не трогает.
    /// </summary>
    /// <remarks>
    /// При вставке полной ссылки (<c>https://open.spotify.com/desktop/auth/success</c>)
    /// в поиск правило создавалось как <c>*.open.spotify.com</c>, но поиск по сырой ссылке
    /// не находил ни уже существующее правило, ни только что добавленное — человеку
    /// приходилось стирать ссылку и вбивать домен вручную.
    /// </remarks>
    public static string SearchNeedle(string? text)
    {
        var trimmed = (text ?? string.Empty).Trim();

        if (trimmed.Length == 0)
            return string.Empty;

        // Готовый адрес или подсеть (в том числе 203.0.113.5/24 → 203.0.113.0/24) не режем как URL.
        if (AddressInput.Normalize(trimmed) is { } address)
            return address;

        bool looksLikeUrlOrWildcard =
            trimmed.Contains("://", StringComparison.Ordinal)
            || trimmed.Contains('/')
            || trimmed.Contains('?')
            || trimmed.Contains('#')
            || trimmed.StartsWith("*.", StringComparison.Ordinal)
            || trimmed.StartsWith("www.", StringComparison.OrdinalIgnoreCase)
            || HasPortSuffix(trimmed);

        if (!looksLikeUrlOrWildcard)
            return trimmed;

        if (Normalize(trimmed) is { } host)
        {
            // То же снятие www., что в UserRulesFile.AddOwnDomain — чтобы после добавления
            // правило «example.com» сразу находилось тем же запросом.
            if (host.StartsWith("www.", StringComparison.Ordinal) && host.IndexOf('.', 4) > 0)
                host = host[4..];

            return host;
        }

        // Ссылка на IP-адрес вроде «http://1.2.3.4:8080/path».
        var raw = trimmed.Trim('/').ToLowerInvariant();
        int scheme = raw.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0)
            raw = raw[(scheme + 3)..];

        raw = raw.Split('/')[0].Split('?')[0].Split('#')[0];

        int colon = raw.LastIndexOf(':');
        if (colon > 0 && raw[(colon + 1)..].All(char.IsDigit))
            raw = raw[..colon];

        return AddressInput.Normalize(raw) ?? trimmed;
    }

    private static bool HasPortSuffix(string text)
    {
        int colon = text.LastIndexOf(':');
        return colon > 0 && colon < text.Length - 1 && text[(colon + 1)..].All(char.IsDigit);
    }
}
