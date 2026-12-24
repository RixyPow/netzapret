using System.Buffers;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace NetZapret.Proxy;

/// <summary>
/// Что ещё скачать с сайта, когда главная страница слишком мала, чтобы
/// показать заморозку.
/// </summary>
/// <remarks>
/// <para>
/// Заморозка ТСПУ встаёт на 12–20 КБ одного соединения
/// (<see cref="Signatures.FreezeFrom"/>, <see cref="Signatures.FreezeTo"/>),
/// а проба мерит главную страницу. У 7tv.io она 148 Б и проходит, тогда
/// как ответ API на 112 КБ замерзает на 0–3,6 КБ, 15 из 15 (замер 19.10).
/// Сайт звался доступным и не открывался.
/// </para>
/// <para>
/// Браузер за маленькой страницей тянет её скрипты и стили, и первый же
/// большой из них попадает под заморозку. Так же делает и проба: берёт из
/// разметки скрипт или стиль той же зоны и качает его отдельным
/// соединением — счётчик заморозки на новом соединении обнуляется
/// (ntc.party, «Zapret2», №1329, 11.10), и подресурс должен превысить
/// порог сам. Тот же приём у Ladon 3.1 (03.10).
/// </para>
/// <para>
/// Только своя зона: чужой хост — другое имя со своим вердиктом,
/// и обрыв на нём говорил бы не об этом сайте.
/// </para>
/// </remarks>
internal static class PageAssets
{
    /// <summary>Сколько подресурсов пробовать, прежде чем сдаться.</summary>
    /// <remarks>
    /// Два: первый скрипт бывает крошечной подгрузкой, второй — уже сборка.
    /// Больше — лишние соединения на каждое из полутора сотен имён.
    /// </remarks>
    public const int Tries = 2;

    /// <summary>Потолок разобранной разметки: ссылки стоят в начале страницы.</summary>
    private const int DecodedLimit = 1024 * 1024;

    /// <summary>
    /// Пути скриптов и стилей той же зоны: сборки, прочие скрипты, стили.
    /// </summary>
    /// <remarks>
    /// Порядок — по ожидаемому размеру, потому что проб всего <see cref="Tries"/>.
    /// У www.hetzner.com первые два скрипта в разметке — matomo.js на 372 Б
    /// и его менеджер меток, а vendors.js на 154 КБ стоит восьмым (20.10):
    /// в порядке разметки заморозку не поймать. Сборка узнаётся по имени
    /// файла (<see cref="BundleWords"/>). Стили — последними: они меньше.
    /// Только https-ссылки на тот же хост либо относительные.
    /// </remarks>
    public static IReadOnlyList<string> SameSite(string host, string html)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrEmpty(html))
            return [];

        if (!Uri.TryCreate($"https://{host}/", UriKind.Absolute, out var baseUri))
            return [];

        var scriptTags = new List<string>();
        var preloadScripts = new List<string>();
        var styles = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        HtmlTagScanner.Scan(html, skipComments: false, onlyScriptsAndLinks: true, (kind, attrs) =>
        {
            if (kind == HtmlTagScanner.TagKind.Script)
            {
                if (!attrs.Src.IsEmpty)
                    Add(baseUri, host, attrs.Src.ToString(), scriptTags, seen);
            }
            else if (kind == HtmlTagScanner.TagKind.Link && !attrs.Href.IsEmpty && !attrs.Rel.IsEmpty)
            {
                // Предзагрузка модуля — тоже скрипт: так грузят сборку SvelteKit
                // и Vite, у 7tv.app в разметке нет ни одного <script src> своей
                // зоны, только modulepreload (20.10).
                if (HtmlTagScanner.HasRelToken(attrs.Rel, "modulepreload"))
                    Add(baseUri, host, attrs.Href.ToString(), preloadScripts, seen);
                else if (HtmlTagScanner.HasRelToken(attrs.Rel, "stylesheet"))
                    Add(baseUri, host, attrs.Href.ToString(), styles, seen);
            }
        });

        var result = new List<string>(scriptTags.Count + preloadScripts.Count + styles.Count);

        foreach (var p in scriptTags)
        {
            if (LooksLikeBundle(p))
                result.Add(p);
        }

        foreach (var p in preloadScripts)
        {
            if (LooksLikeBundle(p))
                result.Add(p);
        }

        foreach (var p in scriptTags)
        {
            if (!LooksLikeBundle(p))
                result.Add(p);
        }

        foreach (var p in preloadScripts)
        {
            if (!LooksLikeBundle(p))
                result.Add(p);
        }

        result.AddRange(styles);
        return result;
    }

    /// <summary>Слова в пути, по которым скрипт похож на сборку.</summary>
    private static readonly string[] BundleWordsInPath =
        ["bundle", "chunk", "runtime", "framework", "entry"];

    /// <summary>
    /// Слова только в имени файла: в папках «app» и «vendor» лежит что угодно
    /// (у www.hetzner.com в <c>/_resources/vendor/…</c> — i18n.js на 875 Б).
    /// </summary>
    private static readonly string[] BundleWordsInName = ["vendor", "app", "main", "index"];

    internal static bool LooksLikeBundle(string path)
    {
        var span = path.AsSpan();
        int q = span.IndexOf('?');
        var file = q >= 0 ? span[..q] : span;
        int slash = file.LastIndexOf('/');
        var name = slash >= 0 ? file[(slash + 1)..] : file;

        for (int i = 0; i < BundleWordsInPath.Length; i++)
        {
            if (file.IndexOf(BundleWordsInPath[i].AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }

        for (int i = 0; i < BundleWordsInName.Length; i++)
        {
            if (name.IndexOf(BundleWordsInName[i].AsSpan(), StringComparison.OrdinalIgnoreCase) >= 0)
                return true;
        }

        return false;
    }

    private static void Add(Uri baseUri, string host, string raw, List<string> found, HashSet<string> seen)
    {
        var path = SameSitePath(baseUri, host, raw);

        if (path is not null && seen.Add(path))
            found.Add(path);
    }

    /// <summary>
    /// Путь ссылки, если она ведёт на тот же хост; иначе <c>null</c>.
    /// </summary>
    internal static string? SameSitePath(string host, string raw) =>
        Uri.TryCreate($"https://{host}/", UriKind.Absolute, out var baseUri)
            ? SameSitePath(baseUri, host, raw)
            : null;

    private static string? SameSitePath(Uri baseUri, string host, string raw)
    {
        var trimmed = raw.Trim();
        var text = trimmed.Contains('&') ? System.Net.WebUtility.HtmlDecode(trimmed) : trimmed;

        if (text.Length == 0 || text.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || text.StartsWith('#'))
        {
            return null;
        }

        // Ссылка без схемы — «//cdn.example.com/a.js» — это чужой или свой
        // хост по той же схеме, что страница; у нас страница всегда https.
        if (text.StartsWith("//", StringComparison.Ordinal))
            text = "https:" + text;

        if (!Uri.TryCreate(baseUri, text, out var uri))
            return null;

        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort
            || !uri.Host.Equals(host, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var pathAndQuery = uri.GetComponents(UriComponents.PathAndQuery, UriFormat.UriEscaped);
        if (string.IsNullOrEmpty(pathAndQuery) || pathAndQuery == "/" || pathAndQuery.IndexOfAny(['\r', '\n']) >= 0)
            return null;

        return pathAndQuery;
    }

    /// <summary>
    /// Тело ответа как текст: собранное из кусков и распакованное.
    /// </summary>
    /// <returns><c>null</c>, если тело не разобрать — тогда подресурсов не будет.</returns>
    /// <remarks>
    /// Проба просит сжатие, как браузер (см. <see cref="BlockCheck"/>), и тело
    /// приходит gzip, deflate или brotli. Разбирается только ради ссылок;
    /// ошибка распаковки — не поломка сайта, а повод обойтись без подресурса.
    /// </remarks>
    public static string? Decode(byte[] body, bool chunked, string? contentEncoding) =>
        Decode(body.AsMemory(), chunked, contentEncoding);

    public static string? Decode(ReadOnlyMemory<byte> body, bool chunked, string? contentEncoding)
    {
        try
        {
            ReadOnlyMemory<byte> raw;
            if (chunked)
            {
                if (!TryUnchunk(body.Span, out raw))
                    return null;
            }
            else
            {
                raw = body;
            }

            return InflateToString(raw, contentEncoding);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// Склеивает тело из кусков «размер\r\nданные\r\n».
    /// </summary>
    /// <returns><c>null</c> при испорченной разметке кусков.</returns>
    internal static byte[]? Unchunk(byte[] body) =>
        TryUnchunk(body.AsSpan(), out var unchunked) ? unchunked.ToArray() : null;

    private static bool TryUnchunk(ReadOnlySpan<byte> body, out ReadOnlyMemory<byte> result)
    {
        var output = new MemoryStream(Math.Min(body.Length, DecodedLimit));
        int pos = 0;

        while (true)
        {
            int rel = body[pos..].IndexOf("\r\n"u8);
            if (rel < 0)
            {
                if (output.Length > 0)
                {
                    result = output.GetBuffer().AsMemory(0, (int)output.Length);
                    return true;
                }

                result = default;
                return false;
            }

            var headerLine = body.Slice(pos, rel);
            if (!TryParseChunkSize(headerLine, out int size) || size > 16 * 1024 * 1024)
            {
                if (output.Length > 0)
                {
                    result = output.GetBuffer().AsMemory(0, (int)output.Length);
                    return true;
                }

                result = default;
                return false;
            }

            pos += rel + 2;

            if (size == 0)
                break;

            int remaining = body.Length - pos;
            if (size > remaining)
            {
                // Последний кусок не дошёл целиком — берём, что есть: ссылки
                // стоят в начале, а дальше читать уже некому.
                output.Write(body.Slice(pos, remaining));
                break;
            }

            output.Write(body.Slice(pos, size));
            pos += size;

            // После данных куска положен CRLF; его может не быть, если тело
            // оборвано ровно на границе.
            if (pos + 2 <= body.Length && body[pos] == '\r' && body[pos + 1] == '\n')
                pos += 2;
        }

        result = output.GetBuffer().AsMemory(0, (int)output.Length);
        return true;
    }

    private static bool TryParseChunkSize(ReadOnlySpan<byte> line, out int size)
    {
        int semi = line.IndexOf((byte)';');
        var sizeSpan = semi >= 0 ? line[..semi] : line;

        int start = 0;
        int end = sizeSpan.Length - 1;
        while (start <= end && sizeSpan[start] is (byte)' ' or (byte)'\t')
            start++;
        while (end >= start && sizeSpan[end] is (byte)' ' or (byte)'\t')
            end--;

        if (start > end)
        {
            size = 0;
            return false;
        }

        long value = 0;
        for (int i = start; i <= end; i++)
        {
            byte b = sizeSpan[i];
            int digit = b switch
            {
                >= (byte)'0' and <= (byte)'9' => b - '0',
                >= (byte)'a' and <= (byte)'f' => b - 'a' + 10,
                >= (byte)'A' and <= (byte)'F' => b - 'A' + 10,
                _ => -1,
            };

            if (digit < 0)
            {
                size = 0;
                return false;
            }

            value = (value << 4) | (uint)digit;
            if (value > 16 * 1024 * 1024)
            {
                size = 0;
                return false;
            }
        }

        size = (int)value;
        return true;
    }

    private static string? InflateToString(ReadOnlyMemory<byte> raw, string? contentEncoding)
    {
        var encoding = contentEncoding?.Trim() ?? string.Empty;

        if (encoding.Length == 0 || encoding.Equals("identity", StringComparison.OrdinalIgnoreCase))
        {
            var slice = raw.Span.Length <= DecodedLimit ? raw.Span : raw.Span[..DecodedLimit];
            return Encoding.UTF8.GetString(slice);
        }

        bool isGzip = encoding.Equals("gzip", StringComparison.OrdinalIgnoreCase)
            || encoding.Equals("x-gzip", StringComparison.OrdinalIgnoreCase);
        bool isBr = !isGzip && encoding.Equals("br", StringComparison.OrdinalIgnoreCase);
        bool isDeflate = !isGzip && !isBr && encoding.Equals("deflate", StringComparison.OrdinalIgnoreCase);

        if (!isGzip && !isBr && !isDeflate)
            return null;

        using var input = CreateReadOnlyStream(raw);
        Stream decoder = isGzip ? new GZipStream(input, CompressionMode.Decompress)
            : isBr ? new BrotliStream(input, CompressionMode.Decompress)
            // «deflate» в HTTP — это zlib с заголовком, но часть серверов
            // шлёт голый deflate; пробуются оба.
            : new ZLibStream(input, CompressionMode.Decompress);

        try
        {
            using (decoder)
            {
                return ReadUpToUtf8(decoder, DecodedLimit, allowTruncated: true);
            }
        }
        catch (InvalidDataException) when (isDeflate)
        {
            using var again = CreateReadOnlyStream(raw);
            using var bare = new DeflateStream(again, CompressionMode.Decompress);

            return ReadUpToUtf8(bare, DecodedLimit, allowTruncated: true);
        }
    }

    private static MemoryStream CreateReadOnlyStream(ReadOnlyMemory<byte> raw) =>
        MemoryMarshal.TryGetArray(raw, out var seg) && seg.Array is not null
            ? new MemoryStream(seg.Array, seg.Offset, seg.Count, writable: false)
            : new MemoryStream(raw.ToArray(), writable: false);

    private static string ReadUpToUtf8(Stream stream, int limit, bool allowTruncated = false)
    {
        var output = new MemoryStream(16 * 1024);
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);

        try
        {
            while (output.Length < limit)
            {
                int read = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, limit - output.Length));

                if (read <= 0)
                    break;

                output.Write(buffer, 0, read);
            }
        }
        catch (Exception ex) when (allowTruncated && output.Length > 0 && ex is InvalidDataException or EndOfStreamException)
        {
            // Тело могло быть обрезано по KeptCap (64 КБ) или на сетевом разрыве:
            // уже распакованный префикс HTML содержит ссылки и текст отказа.
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
    }
}
