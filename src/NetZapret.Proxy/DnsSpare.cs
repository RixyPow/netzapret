namespace NetZapret.Proxy;

/// <summary>
/// Запасной резолвер движка: на него уходят имена, пока выбранный не отвечает.
/// </summary>
/// <remarks>
/// <para>
/// 25.10 у владельца Comss DNS (83.220.169.155) перестал принимать соединения —
/// TCP на 443 и 853 ноль из трёх, хотя на ping отвечал, — а путь DNS стоял
/// «напрямую». Движок спрашивал только его: каждое имя ждало 11–12 с, Steam
/// открывался по 11 с на запрос, панели подписок не укладывались в свои 12 с,
/// «всё виснет». Программа об этом не говорила нигде. С Quad9 тот же движок
/// отвечал за 35–186 мс.
/// </para>
/// <para>
/// Google — потому что его DoH на 8.8.4.4 у владельца отвечает с 30.09
/// (5 из 5 за 0,07–0,10 с) и он же резолвер по умолчанию. Если выбран сам
/// Google, запасной — Cloudflare: запасной должен быть у другого хозяина,
/// иначе он ляжет вместе с выбранным.
/// </para>
/// </remarks>
public static class DnsSpare
{
    /// <summary>Сколько времени вердикт из <c>resolver-verdicts.json</c> считается свежим для автовыбора запасного.</summary>
    public static readonly TimeSpan VerdictFreshness = TimeSpan.FromDays(7);

    /// <summary>
    /// Порядок кандидатов для автовыбора запасного DoH-резолвера (отчёт NZ-035D40, 14.12):
    /// разные независимые операторы, без посредников. Первым остаётся Google, при выборе Google —
    /// Cloudflare, а если свежий обзор отметил их заблокированными (как на МГТС), выбор сам
    /// уходит на Quad9, AdGuard или Яндекс.
    /// </summary>
    private static readonly string[] AutoCandidateAddresses =
    [
        "8.8.4.4",
        "1.1.1.1",
        "9.9.9.9",
        "94.140.14.14",
        "77.88.8.8",
    ];

    /// <summary>
    /// Запасной к резолверу <paramref name="primary"/>: выбранный человеком <paramref name="spare"/>,
    /// если он годится туннелю и не совпадает с основным, иначе <see cref="AutoFor(string?)"/>.
    /// </summary>
    public static DnsProvider For(string? primary, string? spare = null) =>
        For(primary, spare, verdicts: null);

    /// <summary>То же с явно переданными пометками обзора (для тестов и окна без повторного чтения диска).</summary>
    public static DnsProvider For(
        string? primary,
        string? spare,
        IReadOnlyDictionary<string, ResolverVerdict>? verdicts,
        DateTime? now = null)
    {
        var primaryAddress = DnsSurvey.ByAddress(primary)?.TlsAddress ?? primary;

        if (!string.IsNullOrWhiteSpace(spare)
            && DnsSurvey.ByAddress(spare) is { Choosable: true } chosen
            && !string.Equals(chosen.TlsAddress, primaryAddress, StringComparison.Ordinal))
        {
            return chosen;
        }

        return AutoFor(primaryAddress, verdicts, now);
    }

    /// <summary>Запасной по умолчанию к резолверу <paramref name="primary"/> с учётом свежих пометок обзора.</summary>
    public static DnsProvider AutoFor(string? primary) =>
        AutoFor(primary, verdicts: null);

    /// <summary>
    /// Запасной по умолчанию к резолверу <paramref name="primary"/> с учётом переданных пометок
    /// (если <paramref name="verdicts"/> — <c>null</c>, читается <see cref="ResolverVerdicts.DefaultPath"/>).
    /// </summary>
    /// <remarks>
    /// Пометка <see cref="ResolverVerdictKind.UdpSpoofed"/> кандидата НЕ исключает: она говорит
    /// только о подмене открытого порта 53, тогда как запасной движка ходит по DoH (443) и работает.
    /// Отсекается только свежий <see cref="ResolverVerdictKind.Blocked"/> (отказ DoH).
    /// </remarks>
    public static DnsProvider AutoFor(
        string? primary,
        IReadOnlyDictionary<string, ResolverVerdict>? verdicts,
        DateTime? now = null)
    {
        var primaryAddress = ResolveCanonicalAddress(primary);
        var map = verdicts ?? ResolverVerdicts.Load();
        var referenceNow = now ?? DateTime.Now;

        foreach (var address in AutoCandidateAddresses)
        {
            if (string.Equals(address, primaryAddress, StringComparison.Ordinal))
                continue;

            var candidate = DnsSurvey.Providers.FirstOrDefault(p => p.TlsAddress == address && p.Choosable);
            if (candidate is null)
                continue;

            if (!IsFreshBlocked(candidate, map, referenceNow))
                return candidate;
        }

        // Если все 5 основных кандидатов помечены заблокированными — пробуем любого другого
        // не-посредника из каталога с DoH, не помеченного свежим Blocked.
        foreach (var provider in DnsSurvey.Providers)
        {
            if (!provider.Choosable || provider.Group == DnsGroup.Intermediary)
                continue;

            if (string.Equals(provider.TlsAddress, primaryAddress, StringComparison.Ordinal))
                continue;

            if (!IsFreshBlocked(provider, map, referenceNow))
                return provider;
        }

        return primaryAddress is "8.8.4.4" or "8.8.8.8" ? Cloudflare : Google;
    }

    private static bool IsFreshBlocked(
        DnsProvider provider,
        IReadOnlyDictionary<string, ResolverVerdict> verdicts,
        DateTime now)
    {
        if (verdicts.Count == 0)
            return false;

        var key = ResolverVerdicts.Key(provider);
        if (!verdicts.TryGetValue(key, out var verdict))
            return false;

        return verdict.Kind == ResolverVerdictKind.Blocked
            && IsFreshVerdict(verdict.At, now);
    }

    /// <summary>Не устарела ли пометка обзора резолверов (окно <see cref="VerdictFreshness"/>).</summary>
    public static bool IsFreshVerdict(DateTime at, DateTime now) =>
        at <= now.AddMinutes(5) && now - at <= VerdictFreshness;

    /// <summary>Приводит адрес провайдера (в т. ч. второй UDP вроде 8.8.8.8 / 1.0.0.1) к каноническому TlsAddress.</summary>
    private static string? ResolveCanonicalAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return address;

        var provider = DnsSurvey.ByAddress(address)
            ?? DnsSurvey.Providers.FirstOrDefault(p => p.Udp.Contains(address, StringComparer.Ordinal));

        return provider?.TlsAddress ?? address;
    }

    private static DnsProvider Google => DnsSurvey.Providers.First(p => p.TlsAddress == "8.8.4.4");

    private static DnsProvider Cloudflare => DnsSurvey.Providers.First(p => p.TlsAddress == "1.1.1.1");

    /// <summary>Резолвер словами для человека: «Comss.one (83.220.169.155)».</summary>
    public static string Describe(string address) =>
        DnsSurvey.ByAddress(address) is { } provider ? $"{provider.Name} ({address})" : address;
}
