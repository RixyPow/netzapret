namespace NetZapret.ModApi;

/// <summary>
/// Версия контракта модов, которую предоставляет NetZapret.
/// </summary>
/// <remarks>
/// <para>
/// Мод указывает минимально требуемую версию контракта в поле <c>apiVersion</c> своего
/// <c>mod.json</c>: хост принимает диапазон <see cref="MinSupported"/>..<see cref="Current"/>,
/// сохраняя обратную совместимость с модами <c>apiVersion: 1</c>, а более старые сборки
/// NetZapret (например, 1.13.1 с поддержкой только v1) автоматически блокируют установку
/// модов <c>apiVersion: 2</c>, которым нужен новый фасад <see cref="IModProxyTools"/>.
/// </para>
/// </remarks>
public static class ModApiVersion
{
    /// <summary>Минимальная поддерживаемая версия API модов (обратная совместимость).</summary>
    public const int MinSupported = 1;

    /// <summary>Текущая версия API модов (с NetZapret 1.14.0 — добавлен IModProxyTools).</summary>
    public const int Current = 2;
}
