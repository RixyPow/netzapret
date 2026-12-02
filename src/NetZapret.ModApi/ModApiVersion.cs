namespace NetZapret.ModApi;

/// <summary>
/// Версия контракта модов, которую предоставляет NetZapret.
/// </summary>
/// <remarks>
/// Меняется только при несовместимом изменении интерфейсов. Мод указывает
/// ожидаемую версию в поле <c>apiVersion</c> своего <c>mod.json</c>: при
/// расхождении программа спокойно отказывает в загрузке вместо падения на
/// отсутствующем методе.
/// </remarks>
public static class ModApiVersion
{
    /// <summary>Текущая версия API модов.</summary>
    public const int Current = 1;
}
