using NetZapret.Core;

namespace NetZapret.Subscriptions;

/// <summary>
/// Бесплатный выход Cloudflare WARP.
/// </summary>
/// <remarks>
/// <para>
/// Выход один — MASQUE, и от нас ему не нужно ничего: движок в поставке несёт
/// готовый клиент Cloudflare, сам регистрируется и сам хранит запись в своём
/// кэше. Нам остаётся поставить его выходом туннеля, когда он включён: с 01.10
/// WARP и подписки — одно из двух, а не запасной к ним (<see cref="TunnelExits"/>).
/// </para>
/// <para>
/// Второй выход, по WireGuard, здесь был и убран. Он не мог работать
/// в принципе: Cloudflare кладёт идентификатор записи в поле <c>reserved</c>
/// каждого пакета, а sing-box 1.14 убрал это поле из настройки пира вовсе —
/// в структуре остались адрес, порт, ключи, allowed_ips и keepalive.
/// Проверено на живой сети: рукопожатие проходит, данные не возвращаются
/// ни на 2408, ни на 500, 4500, 1701, 908. В списке он держался вечным
/// «не отвечает», а закреплённый по ошибке — обрывал сеть целиком.
/// </para>
/// <para>
/// Вместе с ним ушла и вся обвязка: заведение ключей движком, регистрация
/// в Cloudflare, разрезанное приветствие TLS для обхода закрытого домена
/// регистрации и файл <c>config/warp.json</c>, где хранилась запись. Ничего
/// из этого MASQUE не требует — он делает это сам, внутри движка.
/// </para>
/// </remarks>
public static class Warp
{
    /// <summary>Имя выхода в списке серверов.</summary>
    public const string MasqueTag = "Cloudflare WARP";

    /// <summary>Что выход MASQUE пишет на каждое соединение, пока учётной записи нет.</summary>
    public const string NotRegisteredMark = "tunnel not initialized";

    /// <summary>
    /// Не заводится ли учётная запись сейчас — по свежему концу журнала движка.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Регистрация нужна один раз, и из России она часто не проходит (см. выше
    /// и <c>docs/warp.md</c>): без записи в кэше выход отвечает
    /// «tunnel not initialized» на каждое соединение, и WARP не поднимается
    /// вовсе. Человек видит только «подключается» без конца.
    /// </para>
    /// <para>
    /// Смотрится только конец журнала (64 КБ): журнал движка быстро
    /// дописывается, и давняя неудача, после которой запись завелась,
    /// туда уже не попадёт.
    /// </para>
    /// </remarks>
    public static bool RegistrationFailing(string logPath)
    {
        const int Tail = 64 * 1024;

        try
        {
            using var stream = new FileStream(logPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            stream.Seek(Math.Max(0, stream.Length - Tail), SeekOrigin.Begin);

            using var reader = new StreamReader(stream);
            return reader.ReadToEnd().Contains(NotRegisteredMark, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>
    /// Выходы WARP — сами по себе, без серверов подписок.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Туннелю они достаются вместо подписок, когда WARP включён
    /// (<see cref="TunnelExits"/>); здесь — сам список, его же мерят
    /// и показывают на вкладке VPN. До 01.10 они подмешивались к серверам
    /// подписки запасным.
    /// </para>
    /// <para>
    /// Своей подпиской WARP не стал и тогда: конфиг движка собирался по одной
    /// ссылке, и WARP отдельной строкой в списке подписок занимал её место —
    /// выбор его выхода отключал рабочий VPN целиком.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<ProxyServer> Exits() => [MasqueServer()];

    /// <summary>
    /// Выходы туннеля: только WARP, когда он включён, иначе только подписки.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Одно из двух, а не вместе (владелец, 01.10). До того WARP подмешивался
    /// к серверам подписок запасным: в автоподбор входил, когда живых серверов
    /// подписки не оставалось. Со стороны это читалось плохо — включённый WARP
    /// почти никогда не работал, а выбранный руками соседствовал с подписками,
    /// и надзор при заминке уводил с него на автоподбор подписок.
    /// </para>
    /// <para>
    /// Теперь выключатель WARP — это выбор пути: включён — туннель идёт только
    /// через WARP, подписки на паузе и не запрашиваются; выключен — только
    /// подписки. Сам с одного на другое туннель не переходит: при мёртвом
    /// выходе работает обход, как и прежде.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<ProxyServer> TunnelExits(AppSettings settings, IReadOnlyList<ProxyServer> subscriptions) =>
        settings.WarpEnabled ? Exits() : subscriptions;

    /// <summary>
    /// Выход, который ставить в селектор первым: WARP, когда включён он, иначе выбранный сервер подписки.
    /// </summary>
    /// <remarks>
    /// Выбранный сервер подписки в настройках сохраняется и при включённом WARP:
    /// выключили WARP — туннель возвращается туда, где был.
    /// </remarks>
    public static string? PreferredExit(AppSettings settings) =>
        settings.WarpEnabled ? MasqueTag : settings.PreferredServer;

    /// <summary>
    /// Выход MASQUE: тот же WARP, поверх HTTP/2 на 443 порту (с 23.09; по QUIC не доходил).
    /// </summary>
    /// <remarks>
    /// Адрес и порт здесь условны: движок выбирает узел сам и полей для них
    /// не принимает вовсе. Держим их ради общей модели — показу нужно что-то
    /// написать в подписи строки.
    /// </remarks>
    public static ProxyServer MasqueServer() => new()
    {
        Protocol = ProxyProtocol.Masque,
        Tag = MasqueTag,
        Host = "cloudflareclient.com",
        Port = 443,
        Credential = string.Empty,
        Transport = "h2",
        Security = "tls",
    };
}
