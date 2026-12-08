namespace NetZapret.Zapret;

/// <summary>
/// Game filter: десинк начала соединений игр к адресам облаков и хостингов.
/// </summary>
/// <remarks>
/// <para>
/// Перенесён 25.09 с zapret-discord-youtube (Flowseal), где это выключатель
/// в service.bat: пользователь попросил, у него с ним «всё работало быстро».
/// У Flowseal выключатель подставляет в две последние секции каждого .bat
/// порты 1024-65535; выключенный — порт-пустышку, и секции остаются
/// в строке. Здесь выключенный не дописывает ничего: строка запуска
/// побайтно та же, что без этой возможности, — это держит тест.
/// </para>
/// <para>
/// Секции встают последними: берут только то, что не взяла ни одна секция
/// пресета, щит и свои рецепты. Трогают первые четыре пакета соединения
/// (у Flowseal — --dpi-desync-cutoff=n4), дальше игра идёт нетронутой.
/// Отбор по ipset-all — список Flowseal: Cloudflare, облака, хостинги, —
/// и по своему <see cref="OwnList"/>: сети игр, которых у Flowseal нет.
/// </para>
/// <para>
/// <b>Сети Riot в нём есть — все.</b> Прежде здесь стояло обратное («проверено
/// 25.09 по пяти диапазонам»), и это было неверно: сверка 30.09 по всем
/// префиксам AS6507 (RIPEstat, <c>config/lists/riot-network.txt</c>) нашла
/// каждый из двенадцати слитых диапазонов в ipset-all. Значит, при включённом
/// game filter игровой UDP Valorant (порты 7000–8000) получает поддельные
/// пакеты в начале каждого потока, а TCP Riot на портах от 1024 без имени
/// из списка — fake и multisplit. Хорошо это или плохо, не замерено:
/// в обсуждении №4 game filter как раз починил человеку Riot Client.
/// Проверять Valorant — живым входом, см. CLAUDE.md.
/// </para>
/// <para>
/// Рецепты — перевод ALT11 на Zapret 2, как в пресете «Flowseal ALT11».
/// Помогают ли они играм, не проверено: выключатель экспериментальный
/// и по умолчанию выключен.
/// </para>
/// </remarks>
public static class GameFilter
{
    /// <summary>
    /// Свои игровые сети — <c>config/lists/game-net.txt</c>, в сборке <c>lists/nz-game-net.txt</c>.
    /// </summary>
    /// <remarks>
    /// Вторым <c>--ipset</c> к ipset-all: winws2 берёт объединение списков профиля.
    /// Свой файл, а не правка ipset-all — тот приходит из копии Zapret GUI
    /// и обновлением перезаписывается. Первые — сети Overwatch (обсуждение №54,
    /// 08.11): дописанные руками в ipset-all, они выровняли человеку пинг.
    /// </remarks>
    public const string OwnList = "lists/nz-game-net.txt";

    /// <summary>Порты игр — как у Flowseal при включённом game filter.</summary>
    public const string Ports = "1024-65535";

    /// <summary>Имена секций: по ним их узнают тесты, журнал и проверка блокировок.</summary>
    public const string TcpName = "NetZapret: игры TCP (game filter)";
    public const string UdpName = "NetZapret: игры UDP (game filter)";

    // Свои имена образцов, с приставкой: пресет мог объявить stun2 или
    // tls_max под теми же именами, а два объявления одного имени движок
    // не обязан переносить молча.
    private const string BlobStun = "nz_game_stun";
    private const string BlobTls = "nz_game_tls";
    private const string BlobUdp = "nz_game_udp";

    // Приветствие — www.sferum.ru, как у Flowseal с 1.10.4 (20.10): там
    // стандартная подделка TLS в ALT11, ALT12, EXP и в секциях game filter
    // сменена с max.ru на sferum, причина в выпуске не названа. Файл
    // приезжает из установки Zapret GUI вместе с прежним. Помогает ли
    // смена играм, не замерено — как и сам game filter.
    private static readonly string[] Globals =
    [
        $"--blob={BlobStun}:@bin/stun2.bin",
        $"--blob={BlobTls}:@bin/tls_clienthello_www_sferum_ru.bin",
        $"--blob={BlobUdp}:@bin/ACTIVE_GAME_UDP.bin",
    ];

    /// <summary>Модули, в которых объявлены fake и multisplit.</summary>
    private static readonly string[] Modules = ["zapret-lib.lua", "zapret-antidpi.lua"];

    /// <summary>Дописывает game filter к готовой строке запуска.</summary>
    public static void Apply(List<string> arguments)
    {
        // Глобальные ключи от места в строке не зависят (WinwsCommandLine.SplitGlobals),
        // поэтому идут в самое начало — там их не перепутать с ключами профиля.
        var head = new List<string>();

        foreach (var module in Modules)
        {
            if (!arguments.Any(a => a.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase)
                    && a.EndsWith(module, StringComparison.OrdinalIgnoreCase)))
            {
                head.Add($"--lua-init=@lua/{module}");
            }
        }

        head.AddRange(Globals);

        // Перехват шире на порты игр. Без этого WinDivert их не отдаст движку,
        // и секции ниже не увидели бы ни одного пакета. Если у пресета задан
        // целиком сырой фильтр --wf-raw=, порты к нему не дописываем.
        if (!arguments.Any(a => a.StartsWith("--wf-raw=", StringComparison.OrdinalIgnoreCase)))
        {
            Widen(arguments, head, "--wf-tcp-out=");
            Widen(arguments, head, "--wf-udp-out=");
        }

        arguments.InsertRange(0, head);

        // Перевод секций GameFilter из Flowseal/zapret-discord-youtube 2.0.0
        // (general (ALT11).bat, 03.12; перенесено 08.12): TCP разделён по виду
        // полезной нагрузки (tls_client_hello, http_req, unknown), tcp_ts=-600000,
        // seqovl=661 — точно под размер tls_clienthello_www_sferum_ru.bin (661 Б;
        // прежние 664 остались от max_ru.bin). Вживую в играх не проверялось.
        arguments.AddRange(
        [
            "--new",
            $"--name={TcpName}",
            $"--filter-tcp={Ports}",
            "--ipset=lists/ipset-all.txt",
            $"--ipset={OwnList}",
            "--ipset-exclude=lists/ipset-exclude.txt",
            "--out-range=-n4",
            "--payload=tls_client_hello",
            $"--lua-desync=fake:blob={BlobStun}:tcp_ts=-600000:repeats=8",
            $"--lua-desync=fake:blob={BlobTls}:tcp_ts=-600000:repeats=8",
            $"--lua-desync=multisplit:pos=1:seqovl=661:seqovl_pattern={BlobTls}",
            "--payload=http_req",
            $"--lua-desync=fake:blob={BlobTls}:tcp_ts=-600000:repeats=8",
            $"--lua-desync=multisplit:pos=1:seqovl=661:seqovl_pattern={BlobTls}",
            "--payload=unknown",
            $"--lua-desync=fake:blob={BlobStun}:tcp_ts=-600000:repeats=8:payload=all",
            $"--lua-desync=fake:blob={BlobTls}:tcp_ts=-600000:repeats=8:payload=all",
            $"--lua-desync=multisplit:pos=1:seqovl=661:seqovl_pattern={BlobTls}:payload=all",

            "--new",
            $"--name={UdpName}",
            $"--filter-udp={Ports}",
            "--ipset=lists/ipset-all.txt",
            $"--ipset={OwnList}",
            "--ipset-exclude=lists/ipset-exclude.txt",
            "--out-range=-n4",
            "--payload=all",
            $"--lua-desync=fake:blob={BlobUdp}:repeats=10:payload=all",
        ]);
    }

    /// <summary>
    /// Дописывает порты игр к ключу перехвата; нет ключа — заводит его.
    /// </summary>
    private static void Widen(List<string> arguments, List<string> head, string key)
    {
        int index = arguments.FindIndex(a => a.StartsWith(key, StringComparison.OrdinalIgnoreCase));

        if (index < 0)
        {
            head.Add(key + Ports);
            return;
        }

        // Уже покрыто (у V10 — 443-65535) — строку не трогаем.
        if (!Covers(arguments[index][key.Length..]))
            arguments[index] = arguments[index] + "," + Ports;
    }

    /// <summary>Покрывает ли список портов весь диапазон игр 1024-65535.</summary>
    public static bool Covers(string ports)
    {
        foreach (var part in ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (part == "*")
                return true;

            var bounds = part.Split('-');

            if (bounds.Length == 2
                && int.TryParse(bounds[0], out int low)
                && int.TryParse(bounds[1], out int high)
                && low <= 1024 && high >= 65535)
            {
                return true;
            }
        }

        return false;
    }
}
