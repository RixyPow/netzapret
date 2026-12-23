using System.Globalization;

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
    internal const string BlobStun = "nz_game_stun";
    internal const string BlobTls = "nz_game_tls";
    internal const string BlobUdp = "nz_game_udp";

    internal const string BlobStunFile = "@bin/stun2.bin";
    internal const string BlobTlsFile = "@bin/tls_clienthello_www_sferum_ru.bin";
    internal const string BlobUdpFile = "@bin/ACTIVE_GAME_UDP.bin";

    // Приветствие — www.sferum.ru, как у Flowseal с 1.10.4 (20.10): там
    // стандартная подделка TLS в ALT11, ALT12, EXP и в секциях game filter
    // сменена с max.ru на sferum, причина в выпуске не названа. Файл
    // приезжает из установки Zapret GUI вместе с прежним. Помогает ли
    // смена играм, не замерено — как и сам game filter.
    internal static readonly IReadOnlyList<UdpRecipeBlob> AllBlobs =
    [
        new(BlobStun, BlobStunFile),
        new(BlobTls, BlobTlsFile),
        new(BlobUdp, BlobUdpFile),
    ];

    /// <summary>
    /// TCP-ступени Game Filter (Flowseal ALT11 2.0.0) — общие для глобального
    /// <see cref="Apply"/> и точечного игрового профиля отдельной программы (<c>--filter-applist</c>).
    /// </summary>
    internal static readonly IReadOnlyList<string> TcpSteps =
    [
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
    ];

    /// <summary>Модули, в которых объявлены fake, multisplit и udplen.</summary>
    private static readonly string[] Modules = ["zapret-lib.lua", "zapret-antidpi.lua"];

    /// <summary>
    /// Гарантирует, что нужные Lua-модули и образцы <c>--blob=</c> объявлены в глобальной части
    /// командной строки без дублей (при совмещении глобального и программного Game Filter).
    /// </summary>
    internal static void EnsureModulesAndBlobs(List<string> arguments, IEnumerable<UdpRecipeBlob> blobs)
    {
        var missingModules = new List<string>();

        foreach (var module in Modules)
        {
            if (!arguments.Any(a => a.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase)
                    && a.EndsWith(module, StringComparison.OrdinalIgnoreCase)))
            {
                missingModules.Add($"--lua-init=@lua/{module}");
            }
        }

        if (missingModules.Count > 0)
        {
            // Вставляем сразу после последнего --lua-init=, чтобы zapret-antidpi.lua
            // всегда грузился после уже подключённого в пресете zapret-lib.lua.
            int lastLua = arguments.FindLastIndex(a => a.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase));
            arguments.InsertRange(lastLua >= 0 ? lastLua + 1 : 0, missingModules);
        }

        var missingBlobs = new List<string>();
        var addedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var blob in blobs)
        {
            if (!addedNames.Add(blob.Name))
                continue;

            var prefix = $"--blob={blob.Name}:";
            if (!arguments.Any(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                missingBlobs.Add($"{prefix}{blob.File}");
        }

        if (missingBlobs.Count > 0)
        {
            int insertAt = arguments.FindLastIndex(a => a.StartsWith("--lua-init=", StringComparison.OrdinalIgnoreCase));
            arguments.InsertRange(insertAt >= 0 ? insertAt + 1 : 0, missingBlobs);
        }
    }

    /// <summary>
    /// Расширяет перехват WinDivert на игровые порты <c>1024-65535</c> для TCP и/или UDP,
    /// если в пресете не задан сырой фильтр <c>--wf-raw=</c>.
    /// </summary>
    internal static void WidenPorts(List<string> arguments, bool widenTcp, bool widenUdp)
    {
        if ((!widenTcp && !widenUdp)
            || arguments.Any(a => a.StartsWith("--wf-raw=", StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var head = new List<string>();

        if (widenTcp)
            Widen(arguments, head, "--wf-tcp-out=");

        if (widenUdp)
            Widen(arguments, head, "--wf-udp-out=");

        if (head.Count > 0)
            arguments.InsertRange(0, head);
    }

    /// <summary>
    /// Дописывает недостающие TCP-порты (например, 853 для DoT или нестандартный порт DoH)
    /// в <c>--wf-tcp-out=</c>, если в пресете не задан сырой фильтр <c>--wf-raw=</c>.
    /// </summary>
    internal static void EnsureTcpPorts(List<string> arguments, IEnumerable<int> extraPorts)
    {
        if (arguments.Any(a => a.StartsWith("--wf-raw=", StringComparison.OrdinalIgnoreCase)))
            return;

        var wanted = extraPorts.Where(p => p is > 0 and <= 65535).Distinct().OrderBy(p => p).ToList();
        if (wanted.Count == 0)
            return;

        const string key = "--wf-tcp-out=";
        // В winws2 при повторе ключа действует последний — расширяем именно его.
        int index = arguments.FindLastIndex(a => a.StartsWith(key, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
        {
            arguments.Insert(0, key + string.Join(',', wanted));
            return;
        }

        var existing = arguments[index][key.Length..];
        var updated = existing;
        bool changed = false;
        var toAppend = new List<int>();

        foreach (var port in wanted)
        {
            if (CoversPort(updated, port))
                continue;

            var stripped = UnexcludeRange(updated, port, port);
            if (!string.Equals(stripped, updated, StringComparison.Ordinal))
            {
                updated = stripped;
                changed = true;
            }

            if (!CoversPort(updated, port))
                toAppend.Add(port);
        }

        if (toAppend.Count > 0)
        {
            updated = string.IsNullOrEmpty(updated)
                ? string.Join(',', toAppend)
                : updated + "," + string.Join(',', toAppend);
            changed = true;
        }

        if (changed)
            arguments[index] = key + updated;
    }

    private static bool CoversPort(string ports, int port) =>
        SynSections.PortsInclude(ports, port);

    /// <summary>Дописывает game filter к готовой строке запуска.</summary>
    public static void Apply(List<string> arguments)
    {
        EnsureModulesAndBlobs(arguments, AllBlobs);

        // Перехват шире на порты игр. Без этого WinDivert их не отдаст движку,
        // и секции ниже не увидели бы ни одного пакета. Если у пресета задан
        // целиком сырой фильтр --wf-raw=, порты к нему не дописываем.
        WidenPorts(arguments, widenTcp: true, widenUdp: true);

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
            .. TcpSteps,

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
        // В winws2 при повторе ключа действует последний — расширяем именно его.
        int index = arguments.FindLastIndex(a => a.StartsWith(key, StringComparison.OrdinalIgnoreCase));

        if (index < 0)
        {
            head.Add(key + Ports);
            return;
        }

        // Уже покрыто (у V10 — 443-65535) — строку не трогаем.
        var existing = arguments[index][key.Length..];
        if (Covers(existing))
            return;

        // Снимаем/расщепляем конфликтующие отрицания (~порт), иначе в winws2
        // исключение ~5000 перекрывало бы дописанный 1024-65535.
        var updated = UnexcludeRange(existing, 1024, 65535);
        if (!Covers(updated))
            updated = string.IsNullOrEmpty(updated) ? Ports : updated + "," + Ports;

        arguments[index] = key + updated;
    }

    /// <summary>Покрывает ли список портов весь диапазон игр 1024-65535.</summary>
    public static bool Covers(string ports)
    {
        if (string.IsNullOrWhiteSpace(ports))
            return false;

        bool hasPositive = false;
        bool positiveCoversAll = false;
        bool hasNegative = false;

        foreach (var raw in ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (raw.StartsWith('~'))
            {
                hasNegative = true;
                var inner = raw[1..].Trim();

                if (TryParsePortBounds(inner, out int exLow, out int exHigh)
                    && exLow <= 65535 && exHigh >= 1024)
                {
                    return false;
                }

                continue;
            }

            hasPositive = true;

            if (TryParsePortBounds(raw, out int low, out int high)
                && low <= 1024 && high >= 65535)
            {
                positiveCoversAll = true;
            }
        }

        return hasPositive ? positiveCoversAll : hasNegative;
    }

    /// <summary>
    /// Убирает или расщепляет отрицания (<c>~</c>), пересекающиеся с <c>[rangeLow, rangeHigh]</c>,
    /// сохраняя остальные исключения.
    /// </summary>
    private static string UnexcludeRange(string spec, int rangeLow, int rangeHigh)
    {
        var tokens = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        bool hadPositive = false;
        bool hadNegative = false;
        var result = new List<string>(tokens.Length + 2);

        foreach (var raw in tokens)
        {
            if (!raw.StartsWith('~'))
            {
                hadPositive = true;
                result.Add(raw);
                continue;
            }

            hadNegative = true;
            var inner = raw[1..].Trim();

            if (!TryParsePortBounds(inner, out int exLow, out int exHigh))
            {
                result.Add(raw);
                continue;
            }

            if (exHigh < rangeLow || exLow > rangeHigh)
            {
                result.Add(raw);
                continue;
            }

            if (exLow < rangeLow)
                result.Add("~" + FormatRange(exLow, rangeLow - 1));

            if (exHigh > rangeHigh)
                result.Add("~" + FormatRange(rangeHigh + 1, exHigh));
        }

        // Если строка состояла только из отрицаний (~853) и все они сняты,
        // это означает «все порты» (*), а не пустой фильтр.
        if (!hadPositive && hadNegative && result.Count == 0)
            result.Add("*");

        return string.Join(',', result);
    }

    private static bool TryParsePortBounds(string token, out int low, out int high)
    {
        low = 0;
        high = 0;

        if (token == "*")
        {
            low = 1;
            high = 65535;
            return true;
        }

        int dash = token.IndexOf('-');
        if (dash < 0)
        {
            if (int.TryParse(token, NumberStyles.None, CultureInfo.InvariantCulture, out int single)
                && single is >= 1 and <= 65535)
            {
                low = single;
                high = single;
                return true;
            }

            return false;
        }

        if (int.TryParse(token[..dash], NumberStyles.None, CultureInfo.InvariantCulture, out int lo)
            && int.TryParse(token[(dash + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out int hi)
            && lo is >= 1 and <= 65535
            && hi is >= 1 and <= 65535
            && lo <= hi)
        {
            low = lo;
            high = hi;
            return true;
        }

        return false;
    }

    private static string FormatRange(int low, int high) =>
        low == high
            ? low.ToString(CultureInfo.InvariantCulture)
            : $"{low.ToString(CultureInfo.InvariantCulture)}-{high.ToString(CultureInfo.InvariantCulture)}";
}
