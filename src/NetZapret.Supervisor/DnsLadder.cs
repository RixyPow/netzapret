namespace NetZapret.Supervisor;

/// <summary>
/// Ступени резолвера движка: у кого спрашивать имена, пока выбранный не отвечает,
/// и что об этом сказать человеку.
/// </summary>
/// <remarks>
/// <para>
/// Порядок: выбранный резолвер напрямую → он же по TCP (только «авто», 20.10) →
/// запасной (<see cref="Proxy.DnsSpare"/>, 25.10) → туннель (только «авто», 19.10).
/// Запасной раньше туннеля: он отдаёт адреса рядом с человеком, а не у выхода
/// VPN (замер 06.10: TLS 65–73 мс от прямого DoH против 141–151 от DoH через туннель).
/// </para>
/// <para>
/// 25.10 у владельца при пути «напрямую» умер Comss DNS, и ступеней не было
/// вовсе: каждое имя ждало 11–12 с, а «Главная» писала «Работает».
/// </para>
/// </remarks>
public static class DnsLadder
{
    public enum Step
    {
        /// <summary>Выбранный резолвер отвечает.</summary>
        Direct,

        /// <summary>Выбранный по TCP, DoH к нему молчит.</summary>
        Tcp,

        /// <summary>Запасной резолвер.</summary>
        Spare,

        /// <summary>Выбранный через туннель.</summary>
        Tunnel,

        /// <summary>Никто не отвечает: имена не разрешаются.</summary>
        None,
    }

    /// <param name="direct">Выбранный отвечает напрямую (возврат — после двух ответов подряд).</param>
    /// <param name="tcp">Выбранный отвечает по TCP.</param>
    /// <param name="spare">Запасной отвечает.</param>
    /// <param name="tunnel">Туннель пропускает трафик и путь DNS «авто».</param>
    public static Step Choose(bool direct, bool tcp, bool spare, bool tunnel) =>
        direct ? Step.Direct
        : tcp ? Step.Tcp
        : spare ? Step.Spare
        : tunnel ? Step.Tunnel
        : Step.None;

    /// <summary>Код ошибки в тексте <see cref="Notice"/>, когда исходящий DNS заблокирован WFP/брандмауэром.</summary>
    public const string FirewallBlockedCode = "NZ-FW-BLOCKED";

    /// <summary>Код в тексте <see cref="Notice"/>, когда на машине пропал прямой выход в интернет целиком.</summary>
    public const string NoInternetCode = "NZ-NO-INTERNET";

    /// <summary>
    /// Код в тексте <see cref="Notice"/>, когда российские контрольные серверы отвечают, а зарубежные
    /// молчат («белые списки» или сбой зарубежного канала провайдера — отчёт NZ-F20869, 31.12).
    /// </summary>
    public const string ForeignBlockedCode = "NZ-FOREIGN-BLOCKED";

    /// <summary>Маркер в тексте <see cref="Notice"/> и <c>NZ-START-TIMEOUT</c>, когда рядом поднят чужой VPN-туннель.</summary>
    public const string ForeignTunnelMarker = "поднят чужой туннель";

    /// <summary>
    /// Что сказать на «Главной» и в «Диагностике»; <c>null</c> — всё в порядке.
    /// </summary>
    /// <param name="primary">Выбранный резолвер словами: «Comss.one (83.220.169.155)».</param>
    /// <param name="spare">Запасной словами; <c>null</c> — его нет в конфиге.</param>
    /// <param name="blockedByFirewall">
    /// <c>true</c>, если проба получила <c>WSAEACCES / 10013</c> (отчёт NZ-CB0469, 12.12:
    /// Cloudflare WARP / WFP / брандмауэр режут исходящие подключения к резолверу).
    /// </param>
    /// <param name="noInternet">
    /// <c>true</c>, если контрольные узлы (Яндекс, 1.1.1.1, 8.8.8.8) не ответили по TCP мимо туннеля —
    /// отпал прямой интернет целиком, а не конкретный DNS-резолвер (отчёт NZ-DA0B43, 24.12).
    /// </param>
    /// <param name="foreignTunnel">
    /// Название поднятого рядом чужого VPN-туннеля (например, <c>Tailscale (Tailscale Tunnel)</c> —
    /// отчёт NZ-0B7883, 25.12): объясняет отказ прямых DNS без ложного совета менять резолвер и без тоста отчёта.
    /// </param>
    /// <param name="foreignBlocked">
    /// <c>true</c>, если российские контрольные узлы (Яндекс) отвечают по TCP, а зарубежные (1.1.1.1, 8.8.8.8)
    /// молчат, и у движка выбраны только зарубежные резолверы (отчёт NZ-F20869, 31.12).
    /// </param>
    public static string? Notice(
        Step step,
        string primary,
        string? spare,
        bool blockedByFirewall = false,
        bool noInternet = false,
        string? foreignTunnel = null,
        bool foreignBlocked = false) => step switch
    {
        Step.Direct => null,
        Step.Tcp => $"резолвер {primary} не отвечает по DoH — имена спрашиваются у него же по TCP",
        Step.Spare => $"резолвер {primary} не отвечает — имена спрашиваются у запасного {spare}",
        Step.Tunnel => $"резолвер {primary} не отвечает напрямую — имена спрашиваются через туннель",
        _ when blockedByFirewall =>
            $"[{FirewallBlockedCode}] исходящие запросы DNS ({primary}) блокирует брандмауэр, антивирус или сторонний VPN "
            + "(например, Cloudflare WARP) — отключите чужой VPN и проверьте исключения",
        _ when noInternet =>
            $"[{NoInternetCode}] нет прямого выхода в интернет (контрольные серверы не отвечают) — "
            + $"резолверы DNS ({primary}{(spare is null ? string.Empty : $", {spare}")}) недоступны; "
            + "проверьте подключение к сети, Wi-Fi или сторонний файрвол/VPN",
        _ when foreignBlocked =>
            $"[{ForeignBlockedCode}] зарубежные серверы сейчас недоступны (российские отвечают — похоже на «белые списки» "
            + $"или сбой зарубежного канала) — резолверы DNS ({primary}{(spare is null ? string.Empty : $", {spare}")}) не отвечают; "
            + "выберите российский резолвер (например, Яндекс 77.88.8.8) на вкладке DNS и перезапустите движки",
        _ when !string.IsNullOrWhiteSpace(foreignTunnel) =>
            $"резолвер {primary} не отвечает" + (spare is null ? string.Empty : $", запасной {spare} тоже")
            + $" — рядом {ForeignTunnelMarker} ({foreignTunnel}), отключите его и проверьте снова",
        _ => $"резолвер {primary} не отвечает" + (spare is null ? string.Empty : $", запасной {spare} тоже")
            + " — имена не разрешаются, сайты открываются с задержкой или не открываются",
    };
}
