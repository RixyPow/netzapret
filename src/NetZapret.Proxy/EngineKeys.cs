using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>
/// Пароли служебных входов движка: секрет Clash API и учётка входа проверки.
/// </summary>
/// <remarks>
/// <para>
/// Заведено 27.09 по статье вики Zapret «Критическая уязвимость VLESS-клиентов:
/// неаутентифицированный SOCKS5 на localhost». Любая программа на машине
/// сканирует порты петли за секунды и через открытый прокси узнаёт выходной
/// адрес VPN — а по нему сервер блокируют. У нас без пароля стояли вход
/// проверки <c>health-in</c> (mixed, 127.0.0.1:21090) и Clash API
/// (127.0.0.1:9090). Второй опаснее: запрос замера задержки выхода
/// с адресом на свой сервер приводит туда соединение с адреса VPN, а список
/// соединений выдаёт, куда ходит человек. Это вывод из устройства Clash API,
/// вживую не проверялся.
/// </para>
/// <para>
/// Пароли новые при каждой сборке конфига и живут только в нём. Окно, <c>nz</c>
/// и сторож читают их оттуда же, а не держат своей копии: иначе копии
/// разошлись бы с движком после первой пересборки.
/// </para>
/// <para>
/// От целевой атаки это не защищает: программа, знающая NetZapret, прочтёт
/// конфиг — в нём и адреса серверов. Закрывает это права на папку, а не пароль.
/// Пароль закрывает массовый приём — перебор портов петли с чужой методичкой.
/// </para>
/// </remarks>
public sealed record EngineKeys(string ClashSecret, string User, string Password)
{
    /// <summary>Путь к конфигу работающего движка, от корня установки.</summary>
    public static string DefaultConfigPath => AppPaths.RuntimePath("singbox.json");

    /// <summary>Новые случайные пароли — для очередной сборки конфига.</summary>
    public static EngineKeys Generate() => new(Random(32), "nz-" + Random(8), Random(24));

    /// <summary>Заголовок для Clash API; <c>null</c> — секрета нет.</summary>
    public AuthenticationHeaderValue? Bearer =>
        ClashSecret.Length == 0 ? null : new AuthenticationHeaderValue("Bearer", ClashSecret);

    /// <summary>Значение <c>Proxy-Authorization</c> для HTTP CONNECT ко входу.</summary>
    public string ProxyBasic => "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Password}"));

    /// <summary>Прокси для <c>HttpClient</c> через вход <c>mixed</c> на петле.</summary>
    /// <remarks>
    /// SOCKS5, а не HTTP. Учётку по HTTP .NET 8 предъявляет только в ответ
    /// на 407 и повторяет CONNECT в том же соединении, а sing-box после 407
    /// его рвёт: «удалённый хост принудительно разорвал подключение». Замер
    /// 27.09: HTTP с учёткой — разрыв, SOCKS5 с той же учёткой — 204, curl
    /// с -U (шлёт сразу) — 204. В SOCKS5 учётка идёт в рукопожатии, повтора
    /// нет. Сторож на этом объявил живой туннель мёртвым в первый же запуск.
    /// </remarks>
    public WebProxy Proxy(int port) => Loopback(port, this);

    /// <summary>То же для входа без пароля (<paramref name="keys"/> — <c>null</c> или пустые).</summary>
    public static WebProxy Loopback(int port, EngineKeys? keys) =>
        new($"socks5://127.0.0.1:{port}")
        {
            Credentials = keys is { User.Length: > 0 } ? new NetworkCredential(keys.User, keys.Password) : null,
        };

    /// <summary>
    /// Пароли работающего движка — из его конфига; <c>null</c> — конфига нет
    /// или он собран прежней версией, без паролей.
    /// </summary>
    /// <remarks>
    /// Файл перечитывается, только когда изменился: строку «Сервер» на «Главной»
    /// окно обновляет по таймеру, и разбирать шестьдесят килобайт JSON на каждый
    /// тик незачем.
    /// </remarks>
    /// <summary>Сбрасывает кэш паролей при перезаписи <c>singbox.json</c> (защита от совпадения mtime и длины).</summary>
    public static void Invalidate(string? configPath = null)
    {
        lock (Cache)
        {
            if (configPath is null)
                Cache.Clear();
            else
                Cache.Remove(Path.GetFullPath(configPath));
        }
    }

    public static EngineKeys? Current(string? configPath = null)
    {
        var path = Path.GetFullPath(configPath ?? DefaultConfigPath);

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                lock (Cache)
                    Cache.Remove(path);
                return null;
            }

            var stamp = info.LastWriteTimeUtc;
            var length = info.Length;
            // Свежий файл (< 2 с) не кэшируем: при быстрой перезаписи другим процессом
            // в ту же секунду с той же длиной (смена секрета той же длины) mtime может совпасть.
            bool cacheable = (DateTime.UtcNow - stamp) > TimeSpan.FromSeconds(2);

            if (cacheable)
            {
                lock (Cache)
                {
                    if (Cache.TryGetValue(path, out var cached) && cached.Stamp == stamp && cached.Length == length)
                        return cached.Keys;
                }
            }

            // Повторы чтения защищают от кратковременного sharing violation во время AtomicFile.WriteAllText.
            var keys = Parse(Core.AtomicFile.ReadAllTextWithRetry(path, attempts: 3, delayMs: 15));

            if (cacheable)
            {
                lock (Cache)
                    Cache[path] = (stamp, length, keys);
            }

            return keys;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Пароли из текста конфига; <c>null</c> — их там нет.</summary>
    public static EngineKeys? Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return null;

        string secret = root.TryGetProperty("experimental", out var experimental)
            && experimental.ValueKind == JsonValueKind.Object
            && experimental.TryGetProperty("clash_api", out var clash)
            && clash.ValueKind == JsonValueKind.Object
            && clash.TryGetProperty("secret", out var value)
            && value.ValueKind == JsonValueKind.String
                ? value.GetString() ?? string.Empty
                : string.Empty;

        string user = string.Empty;
        string password = string.Empty;

        if (root.TryGetProperty("inbounds", out var inbounds) && inbounds.ValueKind == JsonValueKind.Array)
        {
            foreach (var inbound in inbounds.EnumerateArray())
            {
                if (inbound.ValueKind == JsonValueKind.Object
                    && inbound.TryGetProperty("tag", out var tag)
                    && tag.ValueKind == JsonValueKind.String
                    && tag.GetString() == "health-in"
                    && inbound.TryGetProperty("users", out var users)
                    && users.ValueKind == JsonValueKind.Array
                    && users.GetArrayLength() > 0
                    && users[0].ValueKind == JsonValueKind.Object)
                {
                    user = users[0].TryGetProperty("username", out var u) && u.ValueKind == JsonValueKind.String
                        ? u.GetString() ?? string.Empty
                        : string.Empty;
                    password = users[0].TryGetProperty("password", out var p) && p.ValueKind == JsonValueKind.String
                        ? p.GetString() ?? string.Empty
                        : string.Empty;
                }
            }
        }

        return secret.Length == 0 && user.Length == 0 ? null : new EngineKeys(secret, user, password);
    }

    /// <summary>Подписывает запрос к Clash API, если секрет известен.</summary>
    public static void Authorize(HttpRequestMessage request, EngineKeys? keys)
    {
        if (keys?.Bearer is { } bearer)
            request.Headers.Authorization = bearer;
    }

    private static string Random(int length)
    {
        const string alphabet = "abcdefghijkmnpqrstuvwxyz23456789";
        var bytes = RandomNumberGenerator.GetBytes(length);
        var chars = new char[length];

        for (int i = 0; i < length; i++)
            chars[i] = alphabet[bytes[i] % alphabet.Length];

        return new string(chars);
    }

    private static readonly Dictionary<string, (DateTime Stamp, long Length, EngineKeys? Keys)> Cache =
        new(StringComparer.OrdinalIgnoreCase);
}
