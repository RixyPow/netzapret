using System.Text.RegularExpressions;
using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>Что движок сказал про попытку соединения.</summary>
public sealed record EngineComplaint
{
    /// <summary>Имя, к которому шли.</summary>
    public required string Host { get; init; }

    /// <summary>Через какой выход шли — тег из группы.</summary>
    public required string Outbound { get; init; }

    /// <summary>Чем кончилось, словами движка.</summary>
    public required string Error { get; init; }
}

/// <summary>
/// Читает журнал sing-box и достаёт оттуда причину недоставки.
/// </summary>
/// <remarks>
/// <para>
/// Самый прямой источник, который у нас есть, и до сих пор мы в него
/// не смотрели. Проба снаружи видит, что соединение не встало; движок изнутри
/// знает, к какому имени шёл, через какой выход и что ответила труба.
/// Разница между «туннель не доставил» и «через 🇺🇸 США: timeout: no recent
/// network activity» — это разница между догадкой и починкой.
/// </para>
/// <para>
/// Строка вида
/// <c>ERROR ... connection: open connection to web.whatsapp.com:443 using
/// outbound/hysteria2[🇺🇸 Hysteria2 | США]: timeout: no recent network
/// activity</c> отвечает сразу на два вопроса, которые мы гадали неделю:
/// имя из рукопожатия движок разобрал верно — значит десинк его не портил, —
/// а выход, через который шло, оказался не тем, который назван в шапке.
/// </para>
/// <para>
/// Читается хвост, а не весь файл: журнал вырастает до мегабайтов за сутки,
/// а нас занимает только что было сейчас.
/// </para>
/// </remarks>
public static class EngineLog
{
    /// <summary>Где движок обычно ведёт журнал.</summary>
    public static string DefaultPath => AppPaths.RuntimePath("sing-box.log");

    /// <summary>Сколько последних строк смотреть.</summary>
    private const int Tail = 4000;

    /// <summary>
    /// Строка неудачи: имя с портом, выход в скобках, причина после двоеточия.
    /// </summary>
    /// <remarks>
    /// Тег выхода берётся из квадратных скобок целиком — в нём бывают
    /// и пробелы, и флаги, и скобки внутри. Ленивый захват остановился бы
    /// на первой закрывающей, а она может стоять внутри имени сервера.
    /// </remarks>
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly Regex Failure = new(
        @"open connection to (?<host>[^\s:]+):(?<port>\d+) using outbound/[^\[]*\[(?<out>.+)\]: (?<err>.+)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    private static readonly Regex AnsiStrip = new(
        @"\x1B\[[0-9;]*m",
        RegexOptions.Compiled | RegexOptions.CultureInvariant,
        RegexTimeout);

    /// <summary>
    /// Длина журнала сейчас — метка, от которой читать потом.
    /// </summary>
    /// <remarks>
    /// Снимается перед прогоном и передаётся в <see cref="Complaints"/>.
    /// По длине, а не по времени: движок пишет секунды от собственного старта,
    /// а не часы, и отличить вчерашнюю запись от сегодняшней по содержимому
    /// строки нельзя.
    /// </remarks>
    public static long Position(string? path = null)
    {
        var target = path ?? DefaultPath;

        try
        {
            return File.Exists(target) ? new FileInfo(target).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Ищет в журнале жалобы про названные имена.
    /// </summary>
    /// <param name="hosts">Имена, о которых проверка сказала «не доставил».</param>
    /// <param name="path">Журнал; по умолчанию — движка под супервизором.</param>
    /// <param name="since">
    /// Откуда читать — метка, снятая <see cref="Position"/> перед прогоном.
    /// </param>
    /// <remarks>
    /// <para>
    /// Совпадение по зоне, а не по точному имени. Проверка стучится
    /// в <c>whatsapp.com</c>, а приложение и браузер ходят на
    /// <c>web.whatsapp.com</c> и <c>static.whatsapp.net</c>; жалоба про них
    /// относится к тому же сервису и объясняет ровно то, что мы измеряли.
    /// </para>
    /// <para>
    /// Метка обязательна, и это исправление. Без неё читался хвост файла
    /// целиком, и жалобы прошлых запусков выдавались за нынешние. Стоило
    /// это прямой ошибки в отчёте 16.09 в 21:44: движок за прогон не записал
    /// ни строки — журнал стоял с 21:30, а движки перезапустили в 21:43, —
    /// а раздел показал четыре жалобы про <c>direct</c>, оставшиеся
    /// от позапрошлого запуска. По ним едва не была построена причина,
    /// которой нет.
    /// </para>
    /// <para>
    /// По длине файла, а не по времени в строке: движок пишет секунды
    /// от собственного старта, и они начинаются заново при каждом запуске —
    /// по ним прошлое от нынешнего не отличить вовсе.
    /// </para>
    /// </remarks>
    public static IReadOnlyList<EngineComplaint> Complaints(
        IReadOnlyCollection<string> hosts,
        string? path = null,
        long since = 0)
    {
        var target = path ?? DefaultPath;

        if (hosts.Count == 0 || !File.Exists(target))
            return [];

        string[] lines;

        try
        {
            // Открываем с общим доступом (включая FileShare.Delete, чтобы не мешать обороту RollingLog).
            using var stream = new FileStream(
                target, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

            // Файл короче метки — значит его подменили при обороте журнала,
            // и метка указывает в никуда. Тогда читаем с начала: это хуже
            // точного отсчёта, но лучше пустоты.
            if (since > 0 && stream.Length >= since)
                stream.Seek(since, SeekOrigin.Begin);

            using var reader = new StreamReader(stream);
            lines = ReadTail(reader, Tail);
        }
        catch (IOException)
        {
            return [];
        }

        var zones = hosts.Select(h => h.TrimStart('*', '.')).ToList();
        var found = new Dictionary<string, EngineComplaint>(StringComparer.OrdinalIgnoreCase);

        // Снизу вверх: интересна последняя жалоба про имя, а не первая.
        // Сервер могли сменить посреди прогона, и старая запись рассказала бы
        // про выход, которого уже нет.
        for (int i = lines.Length - 1; i >= 0; i--)
        {
            var rawLine = lines[i];
            if (!rawLine.Contains("open connection to ", StringComparison.Ordinal))
                continue;

            Match match;
            try
            {
                match = Failure.Match(Strip(rawLine));
            }
            catch (RegexMatchTimeoutException)
            {
                continue;
            }

            if (!match.Success)
                continue;

            var host = match.Groups["host"].Value.TrimEnd('.');
            var zone = zones.FirstOrDefault(z => Covers(z, host));

            if (zone is null || found.ContainsKey(zone))
                continue;

            found[zone] = new EngineComplaint
            {
                Host = host,
                Outbound = ProxyLogScrubber.Scrub(match.Groups["out"].Value.Trim()),
                Error = ProxyLogScrubber.Scrub(match.Groups["err"].Value.Trim()),
            };
        }

        return found.Values.ToList();
    }

    /// <summary>Покрывает ли зона имя — сама себя или как суффикс.</summary>
    private static bool Covers(string zone, string host) =>
        host.Equals(zone, StringComparison.OrdinalIgnoreCase)
        || host.EndsWith("." + zone, StringComparison.OrdinalIgnoreCase)

        // И наоборот: проверяли web.whatsapp.com, а жалоба про whatsapp.com.
        || zone.EndsWith("." + host, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Убирает управляющие последовательности цвета.
    /// </summary>
    /// <remarks>
    /// Движок красит вывод даже при записи в файл, и разбирать строку
    /// с <c>ESC[31m</c> посреди слова — верный способ не найти ничего.
    /// </remarks>
    private static string Strip(string line)
    {
        if (!line.Contains('\x1B'))
            return line;

        try
        {
            return AnsiStrip.Replace(line, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            return line;
        }
    }

    /// <summary>Последние строки файла без чтения его целиком в память.</summary>
    private static string[] ReadTail(StreamReader reader, int count)
    {
        var ring = new string[count];
        int written = 0;

        while (reader.ReadLine() is { } line)
            ring[written++ % count] = line;

        if (written <= count)
            return ring.Take(written).ToArray();

        // Кольцо переполнилось: восстанавливаем порядок от самой старой.
        return Enumerable.Range(0, count)
            .Select(i => ring[(written + i) % count])
            .ToArray();
    }
}
