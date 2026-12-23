using System.Net;
using System.Net.Sockets;

namespace NetZapret.Zapret;

/// <summary>
/// Шаг пересчёта окна (<c>nz_first2:ramp</c>) — последним в каждую секцию TCP, когда пресет
/// занижает множитель окна в SYN (<c>nz_first2:syn:…:scale=1</c>).
/// </summary>
/// <remarks>
/// <para>
/// Множитель окна задаётся в SYN, когда имени соединения ещё нет, и SYN берёт секция
/// по адресам узлов видео. Дальше, на приветствии, winws2 отдаёт соединение секции по
/// его имени — и это не только googlevideo и youtube: те же узлы отдают обновления Chrome
/// (<c>gvt1.com</c>) и другое, а имя может забрать щит «напрямую», свой рецепт из
/// «Маршрутов», «Google (сервисы)». Windows о занижении не знает и шлёт окно в своём
/// масштабе; сервер читает его в нашем — в 128 раз меньше. Соединение, чья секция окно
/// не пересчитывает, почти встаёт: замер 11.11 — 45 КБ за 30 с у <c>dl.google.com</c>
/// через щит. Поэтому пресет пересчёт не пишет руками в каждую секцию (свои профили
/// и щит строит код), а его ставит сюда код.
/// </para>
/// <para>
/// Последним, под <c>--out-range=a</c> и <c>--payload=all</c>: шаг должен видеть каждый
/// исходящий пакет соединения до конца, пустые подтверждения тоже, а стоя последним,
/// не сдвигает диапазоны и отбор рецепта секции. Без <c>--payload=all</c> пустые пакеты
/// до lua не доходят: живой замер 14.11 — соединение с заниженным множителем шло на
/// 0,3 Мбит/с, с ним — 11,5–21,5 (64 КБ без множителя в тот же час — 5,1–9,2). Соединению
/// без заниженного множителя шаг не делает ничего и выключается на первом пакете.
/// </para>
/// <para>
/// Чисто адресным секциям, чьи сети не пересекаются с сетями секции <c>nz_first2:syn:…:scale=</c>
/// (например, <c>ipset-ru</c>, <c>ipset-telegram</c>, <c>ipset-hetzner</c>), и секциям без
/// пересечения по TCP-портам пересчёт не нужен: на таких соединениях множитель не занижался,
/// зато без <c>conntrack</c> шаг под <c>--out-range=a --payload=all</c> вызывал бы Lua на
/// каждом пакете (разбор 12.12).
/// </para>
/// </remarks>
public static class ScaleRamp
{
    /// <summary>Шаг пересчёта.</summary>
    public const string Step = "--lua-desync=nz_first2:ramp";

    /// <summary>Что встаёт в конец секции: диапазон, отбор и сам шаг.</summary>
    public static IReadOnlyList<string> Tail { get; } = ["--out-range=a", "--payload=all", Step];

    private const string Syn = "--lua-desync=nz_first2:syn";

    /// <summary>Занижает ли пресет множитель окна: шаг SYN с ключом <c>scale</c>.</summary>
    public static bool Needed(IReadOnlyList<string> arguments) => arguments.Any(IsScaleSynStep);

    /// <summary>Дописывает шаг в конец каждой подходящей секции TCP, кроме секции самого SYN.</summary>
    public static void Apply(List<string> arguments, string? zapretRoot = null)
    {
        if (!Needed(arguments))
            return;

        var scope = CollectScope(arguments, zapretRoot);

        // С конца, чтобы вставка не сдвигала ещё не пройденные границы секций.
        int end = arguments.Count;

        for (int i = arguments.Count - 1; i >= -1; i--)
        {
            if (i >= 0 && arguments[i] != "--new")
                continue;

            int start = i + 1;
            var section = arguments.GetRange(start, end - start);

            if (NeedsRamp(section, scope, zapretRoot) && !section.Contains(Step))
                arguments.InsertRange(end, Tail);

            end = i;
        }
    }

    /// <summary>
    /// Убирает уже дописанный хвост <see cref="Tail"/> с TCP-секций, которые гарантированно не
    /// пересекаются с сетями и портами <c>nz_first2:syn:…:scale=</c>.
    /// </summary>
    /// <returns>Сколько секций освобождено от лишнего шага.</returns>
    public static int StripRedundant(List<string> arguments, string? zapretRoot)
    {
        if (!Needed(arguments))
            return 0;

        var scope = CollectScope(arguments, zapretRoot);
        int removed = 0;
        int end = arguments.Count;

        for (int i = arguments.Count - 1; i >= -1; i--)
        {
            if (i >= 0 && arguments[i] != "--new")
                continue;

            int start = i + 1;
            int count = end - start;

            if (count >= Tail.Count
                && EndsWithTail(arguments, end)
                && !NeedsRamp(arguments.GetRange(start, count - Tail.Count), scope, zapretRoot))
            {
                arguments.RemoveRange(end - Tail.Count, Tail.Count);
                removed++;
            }

            end = i;
        }

        return removed;
    }

    private static bool IsScaleSynStep(string argument) =>
        argument.StartsWith(Syn, StringComparison.Ordinal)
        && argument.Split(':').Skip(2).Any(part => part.StartsWith("scale=", StringComparison.Ordinal));

    private static bool EndsWithTail(List<string> arguments, int end)
    {
        int offset = end - Tail.Count;

        for (int i = 0; i < Tail.Count; i++)
        {
            if (!string.Equals(arguments[offset + i], Tail[i], StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private sealed record ScaleScope(
        bool AllPorts,
        IReadOnlyList<(int First, int Last)> Ports,
        bool AllAddresses,
        (UInt128 First, UInt128 Last)[] V4Ranges,
        (UInt128 First, UInt128 Last)[] V6Ranges);

    private readonly record struct AddressSpan(AddressFamily Family, UInt128 First, UInt128 Last);

    private static ScaleScope CollectScope(IReadOnlyList<string> arguments, string? zapretRoot)
    {
        bool allPorts = false;
        var ports = new List<(int First, int Last)>();
        bool allAddresses = false;
        var ranges = new List<AddressSpan>();

        int start = 0;

        for (int i = 0; i <= arguments.Count; i++)
        {
            if (i < arguments.Count && arguments[i] != "--new")
                continue;

            var section = Slice(arguments, start, i - start);
            start = i + 1;

            if (!section.Any(IsScaleSynStep))
                continue;

            if (!TryParseTcpPorts(section, out var sectionPorts))
                allPorts = true;
            else
                ports.AddRange(sectionPorts);

            if (!TryReadAddressSpans(section, zapretRoot, out var sectionRanges))
                allAddresses = true;
            else
                ranges.AddRange(sectionRanges);
        }

        // Сортируем и сливаем интервалы один раз на вызов: дальнейшая проверка пересечения
        // с крупными ipset-списками идёт двоичным поиском за O(N log M) вместо O(N * M).
        var v4 = MergeSpans(ranges, AddressFamily.InterNetwork);
        var v6 = MergeSpans(ranges, AddressFamily.InterNetworkV6);

        return new ScaleScope(
            allPorts || ports.Count == 0,
            ports,
            allAddresses || (v4.Length == 0 && v6.Length == 0),
            v4,
            v6);
    }

    private static bool NeedsRamp(IReadOnlyList<string> section, ScaleScope scope, string? zapretRoot)
    {
        if (!section.Any(a => a.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase)))
            return false;

        if (section.Any(a => a.StartsWith(Syn, StringComparison.Ordinal)))
            return false;

        // Профили по процессам (--filter-applist=) и профиль серверов VPN стоят выше секции SYN scale=1:
        // пересчёт окна узлов видео им не нужен и тянул бы Lua на каждом пустом ACK.
        if (section.Any(a => a.StartsWith("--filter-applist", StringComparison.OrdinalIgnoreCase)
            || a.StartsWith($"--name={TunnelServerDesync.ProfileNamePrefix}", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        if (!scope.AllPorts && TryParseTcpPorts(section, out var sectionPorts) && !PortsOverlap(sectionPorts, scope.Ports))
            return false;

        // Чисто адресная секция (без hostlist): если все её сети читаются и не пересекаются
        // с сетями секции SYN scale=1, множитель окна в этих соединениях никогда не занижался.
        if (!scope.AllAddresses
            && !section.Any(a => a.StartsWith("--hostlist", StringComparison.OrdinalIgnoreCase))
            && TryReadAddressSpans(section, zapretRoot, out var sectionRanges)
            && !SpansOverlap(sectionRanges, scope))
        {
            return false;
        }

        return true;
    }

    private static List<string> Slice(IReadOnlyList<string> arguments, int start, int count)
    {
        var result = new List<string>(count);

        for (int i = 0; i < count; i++)
            result.Add(arguments[start + i]);

        return result;
    }

    /// <summary>
    /// Извлекает положительные диапазоны TCP-портов секции; <c>false</c>, если есть отрицания
    /// (<c>~</c>) или порты не разобрались — в таком случае безопаснее считать, что пересечение есть.
    /// </summary>
    private static bool TryParseTcpPorts(IReadOnlyList<string> section, out List<(int First, int Last)> ranges)
    {
        ranges = [];
        var specs = section
            .Where(a => a.StartsWith("--filter-tcp=", StringComparison.OrdinalIgnoreCase))
            .Select(a => a["--filter-tcp=".Length..])
            .ToList();

        if (specs.Count == 0)
            return false;

        var combined = string.Join(',', specs);

        if (combined.Contains('~'))
            return false;

        ranges = PresetCapture.Ranges(combined);
        return ranges.Count > 0;
    }

    private static bool PortsOverlap(
        IReadOnlyList<(int First, int Last)> left,
        IReadOnlyList<(int First, int Last)> right)
    {
        foreach (var a in left)
        {
            foreach (var b in right)
            {
                if (a.First <= b.Last && b.First <= a.Last)
                    return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Читает все положительные IP-диапазоны секции (из <c>--ipset-ip=</c> и <c>--ipset=</c>).
    /// Возвращает <c>false</c>, если списков нет или хотя бы один файл не удалось надёжно прочитать.
    /// </summary>
    private static bool TryReadAddressSpans(
        IReadOnlyList<string> section,
        string? zapretRoot,
        out List<AddressSpan> spans)
    {
        spans = [];
        var cidrs = new List<string>();
        bool hasInclude = false;

        foreach (var argument in section)
        {
            if (argument.StartsWith("--ipset-ip=", StringComparison.OrdinalIgnoreCase))
            {
                hasInclude = true;

                foreach (var token in argument["--ipset-ip=".Length..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    cidrs.Add(token);
            }
            else if (argument.StartsWith("--ipset=", StringComparison.OrdinalIgnoreCase))
            {
                hasInclude = true;
                var path = argument["--ipset=".Length..].Trim().Trim('"');

                if (string.IsNullOrEmpty(path))
                    return false;

                var expanded = AddressListReader.Expand([path], zapretRoot, out var problems);

                if (problems.Count > 0 || expanded.Count == 0)
                    return false;

                cidrs.AddRange(expanded);
            }
        }

        if (!hasInclude || cidrs.Count == 0)
            return false;

        foreach (var cidr in cidrs)
        {
            if (TunnelCapture.Span(cidr) is not var (family, first, last))
                return false;

            spans.Add(new AddressSpan(family, first, last));
        }

        return spans.Count > 0;
    }

    private static (UInt128 First, UInt128 Last)[] MergeSpans(List<AddressSpan> spans, AddressFamily family)
    {
        var list = new List<(UInt128 First, UInt128 Last)>();

        foreach (var span in spans)
        {
            if (span.Family == family)
                list.Add((span.First, span.Last));
        }

        if (list.Count <= 1)
            return list.ToArray();

        list.Sort((a, b) =>
        {
            int cmp = a.First.CompareTo(b.First);
            return cmp != 0 ? cmp : b.Last.CompareTo(a.Last);
        });

        var merged = new List<(UInt128 First, UInt128 Last)>(list.Count);

        foreach (var (first, last) in list)
        {
            if (merged.Count == 0)
            {
                merged.Add((first, last));
                continue;
            }

            var prev = merged[^1];

            if (prev.Last == UInt128.MaxValue || first <= prev.Last || first <= prev.Last + 1)
            {
                if (last > prev.Last)
                    merged[^1] = (prev.First, last);
            }
            else
            {
                merged.Add((first, last));
            }
        }

        return merged.ToArray();
    }

    private static bool SpansOverlap(IReadOnlyList<AddressSpan> candidates, ScaleScope scope)
    {
        foreach (var candidate in candidates)
        {
            var sorted = candidate.Family == AddressFamily.InterNetwork ? scope.V4Ranges : scope.V6Ranges;
            if (OverlapsSorted(candidate.First, candidate.Last, sorted))
                return true;
        }

        return false;
    }

    private static bool OverlapsSorted(UInt128 first, UInt128 last, (UInt128 First, UInt128 Last)[] sorted)
    {
        int lo = 0;
        int hi = sorted.Length - 1;

        while (lo <= hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            var (s, e) = sorted[mid];

            if (last < s)
                hi = mid - 1;
            else if (first > e)
                lo = mid + 1;
            else
                return true;
        }

        return false;
    }
}
