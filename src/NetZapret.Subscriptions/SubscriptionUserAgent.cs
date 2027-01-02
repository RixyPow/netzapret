// Частично основано на пресетах User-Agent и заголовках Mikan/Kabosu из
// Aclerr/netzapret-sub-ua-bridge (MIT License, Copyright (c) 2026 Acler).

using System.Text;

namespace NetZapret.Subscriptions;

/// <summary>Пресет заголовка <c>User-Agent</c> и сопутствующих заголовков для скачивания подписки.</summary>
public sealed record SubscriptionUserAgentPreset(
    string Id,
    string Label,
    string ShortLabel,
    string Description,
    string? UserAgent,
    IReadOnlyDictionary<string, string> ExtraHeaders,
    bool IsCustom = false);

/// <summary>Параметры клиента при запросе конкретной подписки (без секретов).</summary>
public sealed record SubscriptionFetchProfile(
    string? PresetId = null,
    string? CustomUserAgent = null)
{
    public bool IsAuto => SubscriptionUserAgent.Resolve(this).IsAuto;

    public string CacheKey => SubscriptionUserAgent.CacheKey(this);
}

/// <summary>
/// Пресеты <c>User-Agent</c> для панелей подписок.
/// </summary>
/// <remarks>
/// <para>
/// По умолчанию NetZapret представляется панели как <c>sing-box/1.14.0</c>
/// (с автоматическим откатом на <c>Happ/3.4.0</c> при 401/403/404, пустом ответе
/// или заглушке). Часть панелей (Remnawave, Marzban, Mikan, 3x-ui) скрывает
/// узлы VLESS XHTTP от стандартного <c>sing-box</c>, отдавая урезанный список
/// остальных узлов — при этом запасной <c>Happ</c> не срабатывает.
/// </para>
/// <para>
/// Выбор пресета на конкретной подписке позволяет запросить её под именем
/// <c>v2rayN</c>, <c>Kabosu</c> (с заголовками Mikan), <c>Clash Verge / Mihomo</c>,
/// <c>Happ</c>, строго <c>sing-box</c> или своим <c>User-Agent</c>, не меняя
/// поведение остальных подписок по умолчанию.
/// </para>
/// </remarks>
public static class SubscriptionUserAgent
{
    public const string Auto = "auto";
    public const string V2RayN = "v2rayn";
    public const string Kabosu = "kabosu";
    public const string Mihomo = "mihomo";
    public const string Happ = "happ";
    public const string SingBox = "singbox";
    public const string Custom = "custom";

    public const string DefaultSingBoxUserAgent = "sing-box/1.14.0";

    private static readonly IReadOnlyDictionary<string, string> EmptyHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static readonly IReadOnlyDictionary<string, string> MikanHeaders =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["X-Mikan-App"] = "kabosu/1.0.0",
            ["X-Mikan-Features"] = "groups,conn,sections",
        };

    public static IReadOnlyList<SubscriptionUserAgentPreset> All { get; } =
    [
        new(
            Auto,
            "Авто (sing-box → Happ)",
            "Авто",
            "Стандартный режим NetZapret: сначала sing-box/1.14.0, при отказе или заглушке — Happ/3.4.0.",
            UserAgent: null,
            EmptyHeaders),
        new(
            V2RayN,
            "v2rayN (для VLESS XHTTP)",
            "v2rayN",
            "Запрашивает список URI под v2rayN/7.10.0 — панели обычно отдают полный список с XHTTP.",
            "v2rayN/7.10.0",
            EmptyHeaders),
        new(
            Kabosu,
            "Kabosu (Mikan YAML)",
            "Kabosu",
            "Формат панелей Mikan: User-Agent kabosu:// и заголовки X-Mikan-App / X-Mikan-Features.",
            "kabosu://",
            MikanHeaders),
        new(
            Mihomo,
            "Clash Verge / Mihomo",
            "Mihomo",
            "Запрашивает конфиг Mihomo/Clash YAML под clash-verge/v2.0.0.",
            "clash-verge/v2.0.0",
            EmptyHeaders),
        new(
            Happ,
            "Happ",
            "Happ",
            "Сразу представляется как Happ/3.4.0 без предварительного запроса под sing-box.",
            SubscriptionClient.FallbackUserAgent,
            EmptyHeaders),
        new(
            SingBox,
            "sing-box (без отката на Happ)",
            "sing-box",
            "Всегда отправляет только sing-box/1.14.0 без переключения на Happ.",
            DefaultSingBoxUserAgent,
            EmptyHeaders),
        new(
            Custom,
            "Свой User-Agent",
            "Свой",
            "Произвольное значение заголовка User-Agent (только печатные ASCII-символы).",
            UserAgent: null,
            EmptyHeaders,
            IsCustom: true),
    ];

    /// <summary>Находит пресет по идентификатору; при неизвестном или пустом возвращает «Авто».</summary>
    public static SubscriptionUserAgentPreset Find(string? presetId)
    {
        if (!string.IsNullOrWhiteSpace(presetId))
        {
            var trimmed = presetId.Trim();
            foreach (var preset in All)
            {
                if (preset.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
                    return preset;
            }
        }

        return All[0];
    }

    /// <summary>
    /// Приводит идентификатор пресета к каноническому виду для сохранения в JSON;
    /// для «Авто» возвращает <c>null</c>, чтобы не засорять файл подписками по умолчанию.
    /// </summary>
    public static string? NormalizePresetId(string? presetId)
    {
        var preset = Find(presetId);
        return preset.Id.Equals(Auto, StringComparison.OrdinalIgnoreCase) ? null : preset.Id;
    }

    /// <summary>Очищает значение HTTP-заголовка до печатных ASCII (0x20..0x7E) без управляющих символов.</summary>
    public static string SanitizeHeaderValue(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var trimmed = raw.Trim();
        var sb = new StringBuilder(Math.Min(trimmed.Length, 256));

        foreach (char c in trimmed)
        {
            if (c is >= (char)0x20 and <= (char)0x7E)
            {
                sb.Append(c);
                if (sb.Length >= 256)
                    break;
            }
        }

        return sb.ToString().Trim();
    }

    /// <summary>Разбирает профиль в конкретные параметры запроса HTTP.</summary>
    public static (bool IsAuto, string? FixedUserAgent, IReadOnlyDictionary<string, string> ExtraHeaders) Resolve(
        SubscriptionFetchProfile? profile)
    {
        if (profile is null)
            return (true, null, EmptyHeaders);

        var preset = Find(profile.PresetId);

        if (preset.Id.Equals(Auto, StringComparison.OrdinalIgnoreCase))
            return (true, null, EmptyHeaders);

        if (preset.IsCustom)
        {
            var custom = SanitizeHeaderValue(profile.CustomUserAgent);
            return custom.Length == 0
                ? (true, null, EmptyHeaders)
                : (false, custom, EmptyHeaders);
        }

        return (false, preset.UserAgent ?? DefaultSingBoxUserAgent, preset.ExtraHeaders);
    }

    /// <summary>Ключ кэша для проверки, не сменился ли User-Agent подписки после последнего чтения.</summary>
    public static string CacheKey(SubscriptionFetchProfile? profile)
    {
        var (isAuto, fixedUa, extraHeaders) = Resolve(profile);
        if (isAuto)
            return Auto;

        var preset = Find(profile?.PresetId);
        if (preset.IsCustom)
            return $"custom:{fixedUa}";

        return extraHeaders.Count > 0 ? $"{preset.Id}:hdr" : preset.Id;
    }

    /// <summary>Короткая подпись пресета для строки подписки в окне; <c>null</c> для «Авто».</summary>
    public static string? BadgeText(string? presetId, string? customUserAgent)
    {
        var (isAuto, fixedUa, _) = Resolve(new SubscriptionFetchProfile(presetId, customUserAgent));
        if (isAuto)
            return null;

        var preset = Find(presetId);
        if (!preset.IsCustom)
            return preset.ShortLabel;

        var clean = fixedUa ?? string.Empty;
        return clean.Length > 24 ? clean[..24] + "…" : clean;
    }
}
