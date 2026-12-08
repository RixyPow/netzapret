namespace NetZapret.Subscriptions;

/// <summary>
/// Кодирование UDP-пакетов VLESS (<c>packet_encoding</c>) так, как его понимает sing-box.
/// </summary>
/// <remarks>
/// <para>
/// Issue #102 (09.12): без <c>packet_encoding</c> sing-box открывает на каждый
/// UDP-пакет/назначение VLESS отдельное соединение без мультиплексирования XUDP,
/// и игры с интенсивным UDP (Photon/Unity, Albion Online, порт 5055) рвутся с
/// <c>listen packet connection using outbound/vless: context canceled</c>.
/// Xray-core и большинство серверов VLESS ожидают <c>xudp</c> по умолчанию.
/// </para>
/// <para>
/// Разбор пропускает только известные движку значения (<c>xudp</c>, <c>packetaddr</c>)
/// и явный отказ (<c>none</c>/<c>off</c>): незнакомое слово из чужой подписки не должно
/// ронять весь конфиг.
/// </para>
/// </remarks>
public static class VlessPacketEncoding
{
    public const string Xudp = "xudp";
    public const string PacketAddr = "packetaddr";
    public const string None = "none";

    /// <summary>
    /// Приводит значение из ссылки или конфига подписки к каноническому виду;
    /// <c>null</c> — не задано или неизвестно.
    /// </summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        return raw.Trim().ToLowerInvariant() switch
        {
            "xudp" => Xudp,
            "packetaddr" or "packet-addr" => PacketAddr,
            "none" or "off" or "disabled" => None,
            _ => null,
        };
    }

    /// <summary>
    /// Значение поля <c>packet_encoding</c> для исходящего VLESS в sing-box;
    /// <c>null</c> — поле не писать (явно отключено через <see cref="None"/>).
    /// </summary>
    public static string? ForSingBox(string? packetEncoding) => Normalize(packetEncoding) switch
    {
        None => null,
        PacketAddr => PacketAddr,
        _ => Xudp,
    };
}
