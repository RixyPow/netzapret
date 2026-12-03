using System.Net;
using System.Text;
using System.Text.Json;

namespace NetZapret.Proxy;

/// <summary>
/// Свои резолверы — те, которых нет во встроенном списке.
/// </summary>
/// <remarks>
/// <para>
/// Просьба владельца 26.09, после отзыва в обсуждении #7: человек знает
/// резолвер, который у него работает, а выбрать его было нельзя — только
/// из восемнадцати вписанных в код.
/// </para>
/// <para>
/// Лежат в <c>config/dns.user.json</c>: файл личный, как rules.user.yaml,
/// в git и в поставку не идёт. Встают в тот же список, что и встроенные
/// (<see cref="DnsSurvey.All"/>): их меряет обзор, их видит автовыбор,
/// их можно выбрать апстримом туннеля — если у них есть DoH.
/// </para>
/// <para>
/// Апстрим sing-box — только DoH по адресу, и имя в сертификате обязательно:
/// без него проверка сертификата по адресу не пройдёт. Резолвер без DoH
/// добавить можно — обзор его измерит, — но выбрать для туннеля нельзя,
/// и окно говорит об этом прямо, а не прячет строку.
/// </para>
/// </remarks>
public static class CustomDns
{
    public static string DefaultPath => Path.Combine("config", "dns.user.json");

    private sealed record CachedCustomDns(DateTime WriteUtc, long Length, IReadOnlyList<DnsProvider> Providers);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, CachedCustomDns> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Свои резолверы; пусто, если файла нет или он не читается.</summary>
    public static IReadOnlyList<DnsProvider> Load(string? path = null)
    {
        var target = Path.GetFullPath(path ?? DefaultPath);

        try
        {
            var info = new FileInfo(target);

            if (!info.Exists)
            {
                Cache.TryRemove(target, out _);
                return [];
            }

            if (Cache.TryGetValue(target, out var hit)
                && hit.WriteUtc == info.LastWriteTimeUtc
                && hit.Length == info.Length)
            {
                return hit.Providers;
            }

            var raw = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(target), Json) ?? [];

            var list = raw
                .Select(e => Build(e.Name, e.Address, e.DohName, e.DohPath, e.Secondary, e.Intermediary == true).Provider)
                .OfType<DnsProvider>()
                .ToList();

            Cache[target] = new CachedCustomDns(info.LastWriteTimeUtc, info.Length, list);
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Испорченный файл не должен ронять вкладку и обзор: без своих
            // резолверов всё работает, как работало до них.
            return [];
        }
    }

    /// <summary>
    /// Собирает резолвер из введённого; <c>Problem</c> — почему не вышло.
    /// </summary>
    /// <param name="address">Адрес резолвера — IPv4 или IPv6.</param>
    /// <param name="dohName">Имя в сертификате DoH; пусто — DoH нет.</param>
    /// <param name="dohPath">Путь DoH; пусто — <c>/dns-query</c>.</param>
    /// <param name="secondary">Второй адрес для обычного DNS; пусто — нет.</param>
    /// <param name="intermediary">
    /// Добавить также в живой список посредников («Маршруты» → «Пин посредника» и автозамена пинов).
    /// Требует имени или ссылки DoH.
    /// </param>
    public static (DnsProvider? Provider, string? Problem) Build(
        string? name,
        string? address,
        string? dohName,
        string? dohPath,
        string? secondary = null,
        bool intermediary = false)
    {
        var title = name?.Trim() ?? string.Empty;

        if (!IPAddress.TryParse(address?.Trim(), out var ip))
            return (null, "Адрес нужен цифрами, например 111.88.96.54: имя резолвера туннелю не подходит — его самого нечем разрешить.");

        var udp = new List<string> { ip.ToString() };

        if (!string.IsNullOrWhiteSpace(secondary))
        {
            if (!IPAddress.TryParse(secondary.Trim(), out var second))
                return (null, "Второй адрес — тоже цифрами, либо оставьте поле пустым.");

            if (!second.Equals(ip))
                udp.Add(second.ToString());
        }

        if (title.Length == 0)
            title = ip.ToString();

        var host = dohName?.Trim().Trim('/').ToLowerInvariant();

        // Люди вставляют ссылку целиком — https://dns.example.com/dns-query.
        // Путь из неё берётся, если отдельно не задан.
        if (host is { Length: > 0 } && host.Contains("://"))
        {
            if (!Uri.TryCreate(host, UriKind.Absolute, out var link))
                return (null, "Ссылка DoH не разбирается — впишите одно имя, например dns.example.com.");

            host = link.Host;

            if (string.IsNullOrWhiteSpace(dohPath) && link.AbsolutePath.Length > 1)
                dohPath = link.AbsolutePath;
        }

        if (host is { Length: > 0 } && (!host.Contains('.') || host.Contains(' ')))
            return (null, "Имя для DoH — вида dns.example.com, без пути и пробелов.");

        if (intermediary && string.IsNullOrEmpty(host))
            return (null, "Для «Пина посредника» нужно имя или ссылка DoH (например dns.example.com): посредников NetZapret спрашивает по DoH.");

        var route = string.IsNullOrWhiteSpace(dohPath) ? "/dns-query" : "/" + dohPath.Trim().TrimStart('/');
        var note = intermediary ? "свой · посредник для пинов"
            : host is { Length: > 0 } ? "свой"
            : "свой · без DoH — только для обзора";

        return (new DnsProvider(
            title,
            udp,
            TlsAddress: host is { Length: > 0 } ? ip.ToString() : null,
            TlsName: host is { Length: > 0 } ? host : null,
            DohPath: host is { Length: > 0 } ? route : null,
            Note: note,
            Own: true,
            Intermediary: intermediary), null);
    }

    /// <summary>
    /// Собирает своего DoH-посредника из ввода пользователя: если IP-адрес не указан,
    /// узнаёт IPv4 по имени DoH через честный резолвер (<see cref="DnsSurvey.HonestAsync"/>).
    /// </summary>
    public static async Task<(DnsProvider? Provider, string? Problem)> BuildIntermediaryAsync(
        string? name,
        string? dohInput,
        string? address = null,
        CancellationToken cancellationToken = default)
    {
        var rawDoh = dohInput?.Trim();

        if (string.IsNullOrWhiteSpace(rawDoh))
            return (null, "Укажите имя или ссылку DoH посредника, например https://dns.example.com/dns-query.");

        var resolvedAddress = address?.Trim();

        if (string.IsNullOrWhiteSpace(resolvedAddress))
        {
            var host = rawDoh.Trim('/').ToLowerInvariant();

            if (host.Contains("://", StringComparison.Ordinal))
            {
                if (!Uri.TryCreate(host, UriKind.Absolute, out var link))
                    return (null, "Ссылка DoH не разбирается — впишите адрес вида https://dns.example.com/dns-query или dns.example.com.");

                host = link.Host;
            }

            if (string.IsNullOrEmpty(host) || !host.Contains('.') || host.Contains(' '))
                return (null, "Имя для DoH — вида dns.example.com, без пробелов.");

            var answer = await DnsSurvey.HonestAsync(host, DnsWire.TypeA, DnsSurvey.PhysicalInterface(), cancellationToken).ConfigureAwait(false);
            var ipv4 = answer is { Code: 0 }
                ? answer.Addresses.FirstOrDefault(ip => ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                : null;

            if (ipv4 is null)
                return (null, $"Не удалось узнать IPv4 для {host} — впишите IP-адрес посредника вручную.");

            resolvedAddress = ipv4.ToString();
        }

        var title = string.IsNullOrWhiteSpace(name) ? rawDoh : name;

        if (string.IsNullOrWhiteSpace(name) && Uri.TryCreate(
                rawDoh.Contains("://", StringComparison.Ordinal) ? rawDoh : "https://" + rawDoh,
                UriKind.Absolute, out var titleUri) && !string.IsNullOrEmpty(titleUri.Host))
        {
            title = titleUri.Host;
        }

        return Build(title, resolvedAddress, rawDoh, dohPath: null, secondary: null, intermediary: true);
    }

    /// <summary>
    /// Добавляет резолвер; с тем же адресом — заменяет.
    /// </summary>
    /// <remarks>
    /// По адресу, а не по названию: два названия одного адреса — одна строка
    /// в выборе, и отличить их можно было бы только по подписи.
    /// </remarks>
    public static void Save(DnsProvider provider, string? path = null)
    {
        var target = path ?? DefaultPath;
        var entries = Read(target);

        entries.RemoveAll(e => string.Equals(e.Address, provider.Udp[0], StringComparison.Ordinal));
        entries.Add(new Entry
        {
            Name = provider.Name,
            Address = provider.Udp[0],
            Secondary = provider.Udp.Count > 1 ? provider.Udp[1] : null,
            DohName = provider.TlsName,
            DohPath = provider.TlsName is null ? null : provider.DohPath,
            Intermediary = provider.Intermediary ? true : null,
        });

        Write(target, entries);
    }

    /// <summary>Убирает свой резолвер по адресу; встроенные не трогаются по построению.</summary>
    public static bool Remove(string address, string? path = null)
    {
        var target = path ?? DefaultPath;
        var entries = Read(target);

        if (entries.RemoveAll(e => string.Equals(e.Address, address, StringComparison.Ordinal)) == 0)
            return false;

        Write(target, entries);
        return true;
    }

    private static List<Entry> Read(string target)
    {
        if (!File.Exists(target))
            return [];

        try
        {
            return JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(target), Json) ?? [];
        }
        catch (JsonException)
        {
            // Не разобрался — отодвигаем, а не затираем: в нём могла быть
            // правка руками, и следующая запись стёрла бы её молча.
            File.Move(target, target + ".broken", overwrite: true);
            return [];
        }
    }

    private static void Write(string target, List<Entry> entries)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(target));

        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var temp = $"{target}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(entries, Json), new UTF8Encoding(false));
            File.Move(temp, target, overwrite: true);
            temp = null;
            Cache.TryRemove(Path.GetFullPath(target), out _);
        }
        finally
        {
            if (temp is not null)
            {
                try { File.Delete(temp); }
                catch (Exception) { }
            }
        }
    }

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class Entry
    {
        public string? Name { get; set; }
        public string? Address { get; set; }
        public string? Secondary { get; set; }
        public string? DohName { get; set; }
        public string? DohPath { get; set; }
        public bool? Intermediary { get; set; }
    }
}
