namespace NetZapret.Core;

/// <summary>
/// Стек обработки пакетов внутри TUN-адаптера sing-box (<c>inbounds[].stack</c>).
/// </summary>
/// <remarks>
/// Issue #102 (09.12): по умолчанию используется <see cref="Gvisor"/>; часть UDP-игр
/// (Photon/Unity, Albion Online) может вести себя стабильнее на <see cref="System"/>
/// или <see cref="Mixed"/>, поэтому стек вынесен в «Настройки туннеля».
/// </remarks>
public enum TunStack
{
    /// <summary>Полностью пользовательский стек gVisor (по умолчанию).</summary>
    Gvisor,

    /// <summary>Системный стек для TCP и gVisor для UDP.</summary>
    Mixed,

    /// <summary>Системный стек Windows для TCP и UDP.</summary>
    System,
}

/// <summary>Преобразование <see cref="TunStack"/> в строку конфига sing-box.</summary>
public static class TunStacks
{
    public static string ForSingBox(TunStack stack) => stack switch
    {
        TunStack.Mixed => "mixed",
        TunStack.System => "system",
        _ => "gvisor",
    };
}

/// <summary>
/// Режим IPv6 внутри TUN-адаптера и FakeIP (<c>inet6_range</c>).
/// </summary>
/// <remarks>
/// Issue #102 (09.12): когда IPv6 снят галочкой на сетевом адаптере Windows (в <c>ncpa.cpl</c>),
/// но не запрещён в реестре, sing-box раньше всё равно вешал на TUN адрес IPv6 и раздавал
/// подставные адреса <c>fc00::/18</c>. Игры на Unity/Photon получали AAAA-запись и стучались
/// в IPv6 мимо рабочего IPv4. В режиме <see cref="Auto"/> проверяются и реестр, и активные
/// сетевые адаптеры; <see cref="Off"/> принудительно оставляет только IPv4.
/// </remarks>
public enum TunnelIpv6Mode
{
    /// <summary>Включать IPv6 в TUN, только если он не отключён в реестре и включён на активном адаптере.</summary>
    Auto,

    /// <summary>Включать IPv6 в TUN всегда (если только не запрещён в реестре Windows для TUN).</summary>
    On,

    /// <summary>Только IPv4: без адреса IPv6 на TUN и без FakeIPv6 (<c>fc00::/18</c>).</summary>
    Off,
}
