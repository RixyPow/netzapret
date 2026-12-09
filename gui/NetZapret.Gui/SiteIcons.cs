using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows.Media.Imaging;

namespace NetZapret.Gui;

/// <summary>
/// Значки сайтов, взятые у самих сайтов.
/// </summary>
/// <remarks>
/// <para>
/// У самих, а не у службы значков Google или подобной. Такая служба получила бы
/// список имён, которые человек настраивает в средстве обхода блокировок, —
/// то есть перечень того, что у него закрыто и чем он пользуется. Удобство
/// показа такой цены не стоит.
/// </para>
/// <para>
/// Отсюда и особенность: значок закрытого сайта не загрузится, пока обход
/// выключен. Это честно — мы ходим тем же путём, что и браузер, и если
/// не дошли, то не дошли. Вместо значка остаётся буква.
/// </para>
/// <para>
/// Спрашивается в два захода: сначала <c>/favicon.ico</c>, а если там пусто —
/// то, что страница объявляет в <c>link rel="icon"</c>. Одного первого мало:
/// Figma по этому пути отвечает 404 и объявляет значок в разметке, Miro
/// держит его вообще на чужом имени. Замер 2026-09-08.
/// </para>
/// <para>
/// Кэш на диске, потому что просить одно и то же при каждом открытии раздела
/// значит гонять сеть впустую. Мёртвые ответы тоже запоминаются: имя без
/// значка иначе опрашивалось бы вечно.
/// </para>
/// </remarks>
public static class SiteIcons
{
    private static readonly Dictionary<string, BitmapSource?> Loaded = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, Task<BitmapSource?>> InFlight = new(StringComparer.OrdinalIgnoreCase);

    private static readonly HttpClient SharedHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(4);

    private static string Folder => Path.Combine("runtime", "icons");

    /// <summary>
    /// Уже загруженный значок только из памяти (без обращения к диску — безопасно в потоке окна).
    /// </summary>
    public static BitmapSource? FromMemory(string host)
    {
        lock (Loaded)
            return Loaded.TryGetValue(host, out var known) ? known : null;
    }

    /// <summary>
    /// Уже загруженный значок — из памяти, а если там пусто, то с диска.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Раздел с маршрутами пересоздаётся при каждом заходе, и без памяти он
    /// каждый раз начинал бы с букв, а значки проступали бы по одному
    /// заново — при живом кэше. Мигание на ровном месте: данные есть,
    /// а показываются так, будто их нет.
    /// </para>
    /// <para>
    /// Диск добавлен потому, что после перезапуска памяти нет вовсе, и
    /// то же мигание возвращалось при полном кэше на диске: восемьдесят пять
    /// файлов лежат, а список открывается буквами и наливается значками
    /// секунду спустя. Снаружи это читается как «значки не сохраняются».
    /// </para>
    /// <para>
    /// Чтение по одному имени, а не обходом папки: имя файла получается
    /// из хоста с заменой недопустимых знаков, и обратно оно не выводится —
    /// <c>104.244.42.0_24</c> это и подсеть, и имя с подчёркиванием.
    /// Прочитанное запоминается, так что на каждое имя приходится одно
    /// обращение к диску за весь сеанс.
    /// </para>
    /// </remarks>
    public static BitmapSource? Cached(string host)
    {
        lock (Loaded)
        {
            if (Loaded.TryGetValue(host, out var known))
                return known;
        }

        try
        {
            if (!TryFromDisk(host, out var image))
                return null;

            // В память кладётся и пустышка (0 байт — значка у сайта нет),
            // иначе Known(host) оставался false и сайт опрашивался заново
            // при каждом запуске.
            lock (Loaded)
                Loaded[host] = image;

            return image;
        }
        catch (Exception)
        {
            // Испорченный файл кэша не повод не показать раздел: значок
            // просто уступит место букве, а дозагрузка попробует ещё раз.
            return null;
        }
    }

    /// <summary>Спрашивали ли уже про это имя.</summary>
    public static bool Known(string host)
    {
        lock (Loaded)
            return Loaded.ContainsKey(host);
    }

    /// <summary>
    /// Значок сайта; <c>null</c> — нет, и просить больше не будем.
    /// </summary>
    /// <remarks>
    /// Не бросает никогда: раздел с маршрутами должен открыться и без сети.
    /// </remarks>
    public static async Task<BitmapSource?> ForAsync(string host, CancellationToken cancellationToken)
    {
        lock (Loaded)
        {
            if (Loaded.TryGetValue(host, out var known))
                return known;
        }

        // Проверяем диск вне потока окна; найденный файл (включая 0-байтную
        // отметку «значка нет») закрывает вопрос без сети.
        var (onDisk, cached) = await Task.Run(() =>
        {
            try
            {
                return TryFromDisk(host, out var img) ? (true, img) : (false, (BitmapSource?)null);
            }
            catch (Exception)
            {
                return (false, (BitmapSource?)null);
            }
        }, CancellationToken.None).ConfigureAwait(false);

        if (onDisk)
        {
            lock (Loaded)
                Loaded[host] = cached;

            return cached;
        }

        // Дедупликация одновременных запросов по одному хосту: общий Task не привязывается
        // к токену первого вызвавшего, иначе закрытие одной вкладки отменяло бы загрузку
        // значка для всех остальных подписчиков; каждый ждёт со своим WaitAsync(ct).
        var task = InFlight.GetOrAdd(host, static h => FetchAndStoreAsync(h, CancellationToken.None));

        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static async Task<BitmapSource?> FetchAndStoreAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            var image = await FetchAsync(host, cancellationToken).ConfigureAwait(false);

            // При отмене результат не запоминаем — иначе уход со вкладки навсегда
            // оставлял бы сайт без значка.
            if (!cancellationToken.IsCancellationRequested)
            {
                lock (Loaded)
                    Loaded[host] = image;
            }

            return image;
        }
        finally
        {
            InFlight.TryRemove(host, out _);
        }
    }

    internal static bool TryFromDisk(string host, out BitmapSource? image, string? folder = null)
    {
        var path = Path.Combine(folder ?? Folder, Safe(host) + ".ico");

        if (!File.Exists(path))
        {
            image = null;
            return false;
        }

        // Пустышка (0 байт) означает «спрашивали, значка нет». Возвращаем true,
        // чтобы не опрашивать тот же сайт заново при каждом перезапуске.
        if (new FileInfo(path).Length == 0)
        {
            image = null;
            return true;
        }

        image = Decode(File.ReadAllBytes(path));
        return true;
    }

    private const string Agent = "Mozilla/5.0 (Windows NT 10.0; Win64; x64)";

    /// <summary>
    /// Спрашивает значок у сайта.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Сначала <c>/favicon.ico</c>: так его кладут чаще всего, и одного
    /// запроса хватает. Если там пусто или лежит не картинка — читается сама
    /// страница и берётся то, что она объявляет в <c>link rel="icon"</c>.
    /// </para>
    /// <para>
    /// Второй заход появился не от полноты, а по замеру 2026-09-08: у Figma
    /// по этому пути 404, а значок объявлен тремя строками ниже в разметке;
    /// у Miro он и вовсе лежит на чужом имени. У Reddit, GitHub и Spotify
    /// первого захода хватает — их-то я и проверил, прежде чем писать второй.
    /// </para>
    /// </remarks>
    private static async Task<BitmapSource?> FetchAsync(string host, CancellationToken cancellationToken)
    {
        byte[] bytes = [];
        BitmapSource? image = null;

        try
        {
            (image, bytes) = await TryAsync($"https://{host}/favicon.ico", cancellationToken).ConfigureAwait(false);

            if (image is null && !cancellationToken.IsCancellationRequested)
            {
                foreach (var url in await DeclaredAsync(host, cancellationToken).ConfigureAwait(false))
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;

                    (image, bytes) = await TryAsync(url, cancellationToken).ConfigureAwait(false);

                    if (image is not null)
                        break;
                }
            }
        }
        catch (Exception)
        {
            // Закрыт, молчит, значка нет — все три случая означают одно:
            // показывать нечего. Различать их здесь незачем, этим занята
            // проверка блокировок.
        }

        // При отмене ничего на диск не пишем: иначе 0-байтная пустышка
        // навсегда отравит кэш для сайта, который просто не успел загрузиться.
        if (cancellationToken.IsCancellationRequested)
            return null;

        string? temp = null;
        try
        {
            Directory.CreateDirectory(Folder);
            var target = Path.Combine(Folder, Safe(host) + ".ico");
            temp = $"{target}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(temp, bytes);
            File.Move(temp, target, overwrite: true);
            temp = null;
        }
        catch (IOException)
        {
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch (Exception) { }
            }
        }

        return image;
    }

    /// <summary>Забирает и разбирает; пусто — значит не вышло, причина неважна.</summary>
    private static async Task<(BitmapSource? Image, byte[] Bytes)> TryAsync(
        string url,
        CancellationToken cancellationToken)
    {
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.TryAddWithoutValidation("User-Agent", Agent);

            using var response = await SharedHttp.SendAsync(request, limit.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return (null, []);

            var body = await response.Content.ReadAsByteArrayAsync(limit.Token).ConfigureAwait(false);
            var image = Decode(body);

            return image is null ? (null, []) : (image, body);
        }
        catch (Exception)
        {
            return (null, []);
        }
    }

    /// <summary>Один тег link из разметки страницы.</summary>
    private static readonly Regex LinkTag = new(
        "<link\\s[^>]*>", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex Attribute = new(
        "(?<name>rel|href)\\s*=\\s*(\"(?<value>[^\"]*)\"|'(?<value>[^']*)')",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>
    /// Значки, которые страница объявляет сама.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Читается только начало страницы: объявления живут в head, а тянуть
    /// ради них мегабайт разметки незачем.
    /// </para>
    /// <para>
    /// Объявленный адрес может вести на чужое имя — сайты кладут значок
    /// на свою же раздачу. Это допускается: страницу мы уже запросили,
    /// и переход по её собственной ссылке ничего нового о человеке
    /// не сообщает. Запрещено другое — спрашивать значок у службы вроде
    /// Google, которой пришлось бы отдать весь список имён.
    /// </para>
    /// <para>
    /// SVG пропускается: WPF его не разбирает, и такой ответ засчитался бы
    /// за неудачу, оборвав перебор на первом же кандидате.
    /// </para>
    /// </remarks>
    private static async Task<IReadOnlyList<string>> DeclaredAsync(
        string host,
        CancellationToken cancellationToken)
    {
        string page;

        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(RequestTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{host}/");
            request.Headers.TryAddWithoutValidation("User-Agent", Agent);

            using var response = await SharedHttp.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
                return [];

            await using var stream = await response.Content.ReadAsStreamAsync(limit.Token).ConfigureAwait(false);

            var head = new byte[64 * 1024];
            int read = await stream.ReadAtLeastAsync(head, head.Length, false, limit.Token).ConfigureAwait(false);

            page = System.Text.Encoding.UTF8.GetString(head, 0, read);
        }
        catch (Exception)
        {
            return [];
        }

        var site = new Uri($"https://{host}/");
        var found = new List<(int Rank, string Url)>();

        foreach (Match tag in LinkTag.Matches(page))
        {
            string rel = string.Empty;
            string href = string.Empty;

            foreach (Match attribute in Attribute.Matches(tag.Value))
            {
                if (attribute.Groups["name"].Value.Equals("rel", StringComparison.OrdinalIgnoreCase))
                    rel = attribute.Groups["value"].Value;
                else
                    href = attribute.Groups["value"].Value;
            }

            if (href.Length == 0 || !rel.Contains("icon", StringComparison.OrdinalIgnoreCase))
                continue;

            if (href.EndsWith(".svg", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!Uri.TryCreate(site, href, out var absolute))
                continue;

            if (absolute.Scheme != Uri.UriSchemeHttp && absolute.Scheme != Uri.UriSchemeHttps)
                continue;

            // Обычный значок вперёд: он мельче и рисуется в наших двадцать два
            // пикселя чище, чем apple-touch-icon на сто восемьдесят.
            int rank = rel.Contains("apple", StringComparison.OrdinalIgnoreCase) ? 1 : 0;

            found.Add((rank, absolute.ToString()));
        }

        return found
            .OrderBy(x => x.Rank)
            .Select(x => x.Url)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(4)
            .ToList();
    }

    private static BitmapSource? Decode(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            if (decoder.Frames.Count == 0)
                return null;

            // Для многоразмерных .ico выбираем наименьший кадр не мельче 24 пкс,
            // чтобы не тащить 256×256 в 22-пиксельную ячейку и не брать мыльный 16×16.
            BitmapSource chosen = decoder.Frames
                .OrderBy(f => f.PixelWidth >= 24 ? 0 : 1)
                .ThenBy(f => f.PixelWidth >= 24 ? f.PixelWidth : -f.PixelWidth)
                .First();

            if (chosen.PixelWidth > 48 || chosen.PixelHeight > 48)
            {
                double scale = 48.0 / Math.Max(chosen.PixelWidth, chosen.PixelHeight);
                chosen = new System.Windows.Media.Imaging.TransformedBitmap(
                    chosen, new System.Windows.Media.ScaleTransform(scale, scale));
            }

            // WriteableBitmap держит только декодированные пиксели без ссылки
            // на MemoryStream и BitmapDecoder.
            var bitmap = new WriteableBitmap(chosen);
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception)
        {
            // Сайты отдают под именем favicon.ico что угодно, включая страницу
            // с ошибкой. Не разобралось — значит значка нет.
            return null;
        }
    }

    private static string Safe(string host) =>
        string.Concat(host.Select(c => char.IsLetterOrDigit(c) || c == '.' || c == '-' ? c : '_'));
}
