using NetZapret.Core.Updates;

namespace NetZapret.Core;

/// <summary>Чужой компонент в составе поставки.</summary>
/// <param name="Name">Как он называется у себя.</param>
/// <param name="Role">Что он делает у нас — одной фразой.</param>
/// <param name="License">Лицензия, коротко.</param>
/// <param name="Source">Где лежит исходный код или страница проекта.</param>
/// <param name="Site">Сайт проекта, если он отдельно от исходников; <c>null</c> — нет.</param>
public sealed record Component(string Name, string Role, string License, string Source, string? Site = null);

/// <summary>
/// Кто делает программу и из чего она собрана — для карточки «О программе».
/// </summary>
/// <remarks>
/// Просьба из обсуждения #2. Разбор лицензий лежит в <c>docs/THIRD-PARTY.md</c>,
/// но пользователь архива этого файла не видит, а для sing-box и WinDivert
/// указать, где взять исходники, — условие их лицензий. Список держим здесь,
/// а не в разметке окна: сверку с <c>THIRD-PARTY.md</c> делает тест, и она
/// не должна зависеть от окна.
/// </remarks>
public static class About
{
    public const string Author = "RixyPow";

    public const string Repository = "https://github.com/" + UpdateCheck.Repository;

    public const string MirrorRepository = "https://" + UpdateCheck.MirrorHost + "/" + UpdateCheck.MirrorRepository;

    public const string Wiki = "https://github.com/" + Author + "/netzapret-wiki";

    /// <summary>Вводная статья вики: как открывается сайт, виды блокировок и чем лечится каждый.</summary>
    public static readonly string WikiBasics =
        Wiki + "/blob/master/" + Uri.EscapeDataString("Как устроены блокировки и обход.md");

    public const string Issues = Repository + "/issues";

    public const string Discussions = Repository + "/discussions";

    public const string Telegram = "https://t.me/netzapret23";

    /// <summary>Телеграм-канал автора арта тем «Слойка», которые едут в поставке.</summary>
    public const string SloykaTelegram = "https://t.me/cn0uka";

    public const string Support = "https://t.me/tribute/app?startapp=g6vq";

    /// <summary>Партнёрская ссылка на ClaudeHub (подписки Claude Code / Codex без VPN).</summary>
    public const string ClaudeHub = "https://claude-hub.ru/?ref=8g7w6csz";

    /// <summary>
    /// Состав поставки, в порядке важности для работы.
    /// </summary>
    /// <remarks>
    /// Ссылки — на исходники именно той сборки, что едет в архиве. У sing-box
    /// это форк extended, а не основной проект: GPL требует назвать источник
    /// изменённой сборки.
    /// </remarks>
    public static IReadOnlyList<Component> Components { get; } =
    [
        new("sing-box extended",
            "Туннель: VPN-серверы подписки и WARP",
            "GPL v3",
            "https://github.com/shtorm-7/sing-box-extended"),

        new("Zapret 2",
            "Десинк: winws2 и его библиотека lua",
            "MIT",
            "https://github.com/bol-van/zapret2"),

        // С 07.10 winws2 в архиве — его сборка под Windows без Cygwin: исходники
        // bol-van, прослойка вместо cygwin1.dll своя (docs/THIRD-PARTY.md).
        new("zapret2-fork",
            "Родная сборка winws2 под Windows, без Cygwin — автор loop-uh",
            "MIT",
            "https://git.zapret.moe/zapretdiscordyoutube/zapret2-fork"),

        // До 30.09 всё, что едет рядом с winws2, было приписано bol-van.
        // Сценарии lua сверх шести его модулей, списки, пресеты и каталог
        // адресов — из Zapret GUI; автора назвал владелец, лицензия и подпись
        // коммитов сверены по репозиторию (docs/THIRD-PARTY.md).
        new("Zapret GUI",
            "Сценарии десинка на lua, списки доменов и адресов, пресеты, каталог адресов — автор loop-uh",
            "MIT",
            "https://git.zapret.moe/zapretdiscordyoutube/zapretgui",
            "https://wiki.zapret.moe/"),

        // Game filter — перенос его выключателя и секций ALT11 (GameFilter, с 08.12 —
        // правки 2.0.0); список ipset-all и три образца пакетов сверены с его репозиторием
        // 30.09, приветствия V3nilla из 1.10.4, модуль quic-upgrade.lua и 4 образца Google — из 2.0.0.
        new("zapret-discord-youtube",
            "Game filter: секции игр (2.0.0), список ipset-all, образцы пакетов (1.10.4 и 2.0.0) и quic-upgrade.lua — автор Flowseal",
            "MIT",
            "https://github.com/Flowseal/zapret-discord-youtube"),

        // Вкладка «TG Proxy» с 07.10: порт на Rust едет исполняемым файлом
        // выпуска, а оригинал Flowseal назван рядом — порт сделан с него.
        new("tg-ws-proxy-rs",
            "Прокси для Telegram Desktop без VPN — автор valnesfjord, порт tg-ws-proxy (Flowseal)",
            "MIT",
            "https://github.com/valnesfjord/tg-ws-proxy-rs",
            "https://github.com/Flowseal/tg-ws-proxy"),

        new("dnscrypt-proxy",
            "Шифрованные резолверы вкладки DNS: DNSCrypt и ODoH — автор Frank Denis",
            "ISC",
            "https://github.com/DNSCrypt/dnscrypt-proxy"),

        new("WinDivert",
            "Перехват пакетов для winws2",
            "LGPL v3 / GPL v2",
            "https://github.com/basil00/WinDivert"),

        new("Wintun",
            "Сетевой адаптер туннеля",
            "Проприетарная, WireGuard LLC",
            "https://www.wintun.net/"),

        // Встроена в программу с 01.10 (KeyImport); до 20.10 карточка о ней
        // молчала, хотя README обещал здесь тот же список, что у себя.
        new("ZXing.Net",
            "Чтение QR-кодов с ключами",
            "Apache 2.0",
            "https://github.com/micjahn/ZXing.Net"),

        // С 20.10 шрифт едет ресурсом в окне (BundledFonts) — в списке
        // «Оформления» он есть и у тех, у кого его нет в Windows.
        new("Manrope",
            "Шрифт в списке «Оформления» — автор Михаил Шаранда",
            "SIL OFL 1.1",
            "https://github.com/googlefonts/manrope"),
    ];
}
