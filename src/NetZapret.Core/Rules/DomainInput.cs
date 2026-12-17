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

        if (raw.Length == 0 || !raw.Contains('.') || raw.EndsWith('.') || raw.Any(char.IsWhiteSpace))
            return null;

        return raw;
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
