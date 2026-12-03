using System.Net;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Subscriptions;

namespace NetZapret.Proxy;

/// <summary>
/// Обстановка, в которой снят замер: через что ходим и куда выходим.
/// </summary>
/// <remarks>
/// <para>
/// Отчёт без этого нечем сравнить с другим отчётом. Проверка снимает
/// не свойства сети, а поведение сети под конкретной настройкой, и два
/// прогона под разными пресетами дают разные строки — при том что оба
/// выглядят одинаково достоверно.
/// </para>
/// <para>
/// Лежит в библиотеке, а не во фронте, и это не вкусовщина. До 17.09 всё это
/// было приватными методами консольной команды, а окно не имело ничего —
/// ни состояния туннеля, ни страны выхода. Раз консоль решено убрать,
/// переносить её приватные методы в окно значило бы завести вторую копию
/// там же, где первая как раз и умирает. Общее место — единственный способ
/// не дать им разойтись.
/// </para>
/// </remarks>
public static class TunnelStatus
{
    /// <summary>Порт, на котором движок держит Clash API.</summary>
    public const int DefaultClashPort = 9090;

    private static readonly HttpClient LocalHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        UseProxy = false,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    private static readonly HttpClient ExternalHttp = new(new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>
    /// Как подключённый сервер соотносится с выбором в настройках.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Прежде «закреплён» говорилось про всякий сервер, на который селектор
    /// указывает прямо. До 28.09 это и значило «выбран руками». Но с 28.09
    /// сторож сам ставит серверы прямо в селектор — при прогреве и при замене
    /// умершего, — и при автоподборе <c>nz status</c> и вкладка VPN стали
    /// писать «закреплён» про сервер, которого никто не выбирал.
    /// </para>
    /// <para>
    /// 30.09 это стоило неверного вывода: заминки туннеля я объяснил тем, что
    /// сторож не переключает закреплённый сервер, — а у владельца стоял
    /// автоподбор, и проверка подключённого сервера была выключена вовсе.
    /// Закреплён ли сервер, знают только настройки.
    /// </para>
    /// </remarks>
    /// <param name="server">Через что идёт трафик, по ответу движка.</param>
    /// <param name="preferred">Сервер, выбранный в настройках; пусто — автоподбор.</param>
    public static ExitStanding Standing(string? server, string? preferred) =>
        string.IsNullOrWhiteSpace(preferred)
            ? ExitStanding.Auto
            : server == preferred ? ExitStanding.Pinned : ExitStanding.Other;

    /// <summary>
    /// Как назвать выход в <c>nz status</c> и в отчёте: закреплён, автоподбор
    /// или временная замена — теми словами, что выведены из <see cref="Standing"/>.
    /// </summary>
    /// <param name="automatic">Селектор движка стоит на группе автоподбора, а не прямо на сервере.</param>
    /// <param name="remark">Примечание надзора к sing-box — им он называет замену выбранному серверу.</param>
    public static string StandingWord(string? server, bool automatic, string? preferred, string? remark) =>
        Standing(server, preferred) switch
        {
            ExitStanding.Pinned => "закреплён",
            ExitStanding.Other =>
                remark ?? $"в настройках выбран «{preferred}» — применится при запуске движков",
            _ => automatic ? "автоподбор" : "автоподбор, поставлен сторожем",
        };

    /// <summary>
    /// Строка «Сервер» на «Главной»: имя выхода, а при автоподборе — «(авто)» следом.
    /// </summary>
    /// <remarks>
    /// Владелец 01.10: прежде строка была «выбранное в настройках · сейчас
    /// живое», с флагом буквами — «IT Италия · сейчас Cloudflare WARP», — и при
    /// включённом WARP называла выбранным сервер подписки, которая на паузе.
    /// Теперь одно имя: живое, когда движок ответил, иначе выбранное
    /// (Warp.PreferredExit — при WARP это он). «(временно)» — когда движок
    /// держит не выбранный: замена молчащему либо выбор ещё не применён.
    /// </remarks>
    /// <param name="live">Через что идёт трафик по ответу движка; <c>null</c> — движки стоят или не ответили.</param>
    public static string ServerLine(AppSettings settings, string? live)
    {
        var preferred = Warp.PreferredExit(settings);

        if (live is null)
            return preferred is null ? "Автоподбор" : NameOf(preferred);

        return Standing(live, preferred) switch
        {
            ExitStanding.Auto => $"{NameOf(live)} (авто)",
            ExitStanding.Pinned => NameOf(live),
            _ => $"{NameOf(live)} (временно)",
        };
    }

    /// <summary>Имя сервера без флага: «🇮🇹 Италия» → «Италия».</summary>
    public static string NameOf(string tag) =>
        CountryTag.Split(tag).Name is { Length: > 0 } name ? name : tag;

    /// <summary>
    /// Через какой сервер движок ходит прямо сейчас.
    /// </summary>
    /// <remarks>
    /// Спрашивается у самого движка, а не берётся из настроек: в настройках
    /// стоит «авто», а работает в этот момент один определённый, и назвать
    /// надо его.
    /// </remarks>
    public static async Task<string?> CurrentServerAsync(
        CancellationToken cancellationToken,
        int? clashPort = null) =>
        (await CurrentExitAsync(cancellationToken, clashPort).ConfigureAwait(false)).Server;

    /// <summary>
    /// Сервер прямо сейчас и выбран ли он автоподбором, а не закреплён.
    /// </summary>
    /// <remarks>
    /// Второе важно не меньше первого. 23.09 в настройках стояло «авто»,
    /// а движок держался WARP из своего кэша, и Telegram висел; заметить это
    /// можно было, только спросив движок, — теперь это видно в <c>nz status</c>.
    /// </remarks>
    public static async Task<(string? Server, bool Automatic)> CurrentExitAsync(
        CancellationToken cancellationToken,
        int? clashPort = null) =>
        await CurrentExitAsync(cancellationToken, clashPort, configPath: null).ConfigureAwait(false);

    internal static async Task<(string? Server, bool Automatic)> CurrentExitAsync(
        CancellationToken cancellationToken,
        int? clashPort,
        string? configPath)
    {
        int port = clashPort ?? EnginePorts.CurrentClashPort(configPath);

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(3));

            var json = await GetAsync(LocalHttp, $"http://127.0.0.1:{port}/proxies/auto", cts.Token).ConfigureAwait(false);

            using var document = JsonDocument.Parse(json);

            if (!document.RootElement.TryGetProperty("now", out var now))
                return (null, false);

            var name = Named(now);

            // Селектор может указывать на группу, а не на сервер. Тогда
            // спрашиваем ещё раз у неё — иначе получится «auto-latency»,
            // что не ответ на вопрос «через что мы сейчас ходим».
            if (IsServiceGroupTag(name))
            {
                // Прежде сюда подставлялся аргумент clashPort, и при null
                // в URL уходило «127.0.0.1:/proxies/...» — в реальной работе
                // (без тестового порта) движок при автоподборе казался молчащим.
                var inner = await GetAsync(
                    LocalHttp, $"http://127.0.0.1:{port}/proxies/{Uri.EscapeDataString(name!)}", cts.Token).ConfigureAwait(false);

                using var group = JsonDocument.Parse(inner);

                // Пустой ответ означает, что группа ещё не выбрала: она
                // из тех, что меряют задержку, и до первого замера ей выбирать
                // не из чего. Возвращаем имя самой группы, а не пустоту —
                // по нему хотя бы можно спросить состояние.
                return Remember((group.RootElement.TryGetProperty("now", out var chosen)
                    ? Named(chosen) ?? name
                    : name, true));
            }

            return Remember((name, false));
        }
        catch (Exception)
        {
            // Движок мог не поднять Clash API либо ещё не успеть. Незнание
            // честнее выдуманного имени сервера.
            return (null, false);
        }
    }

    /// <summary>Служебная группа селектора/автоподбора (а не живой сервер, даже если его имя начинается на «Auto»).</summary>
    internal static bool IsServiceGroupTag(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag))
            return false;

        var trimmed = tag.Trim();
        return string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "auto-latency", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "proxy", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, SingBoxOptions.ProxyExitTag, StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "dns-path", StringComparison.OrdinalIgnoreCase)
            || trimmed.StartsWith(ServerPools.SelectorPrefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Отмечает выход в журнале недавних (ExitHistory) и отдаёт ответ как есть.</summary>
    /// <remarks>
    /// Служебные имена — не выходы: группа, ещё не выбравшая сервер, и обход
    /// мимо туннеля (<c>direct</c>).
    /// </remarks>
    private static (string? Server, bool Automatic) Remember((string? Server, bool Automatic) answer)
    {
        if (answer.Server is { } server
            && !IsServiceGroupTag(server)
            && !string.Equals(server, "direct", StringComparison.OrdinalIgnoreCase))
        {
            ExitHistory.Note(server, DateTimeOffset.Now);
        }

        return answer;
    }

    /// <summary>Запрос к Clash API с секретом движка (с 27.09 без него — 401).</summary>
    private static async Task<string> GetAsync(HttpClient http, string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        EngineKeys.Authorize(request, EngineKeys.Current());

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Имя из ответа движка; пустая строка считается отсутствием имени.
    /// </summary>
    /// <remarks>
    /// Разница видна в отчёте. Группа, меряющая задержку, до первого замера
    /// отвечает пустым <c>now</c>, а не отсутствующим, — и проверка, начатая
    /// сразу после запуска движков, писала в шапку «Сервер: » с пустотой
    /// после двоеточия и «Туннель: состояние не выяснено». Замер 17.09 17:44:
    /// движки подняты в 17:43:28, отчёт снят через полминуты, а в 17:46 та же
    /// группа уже называла «Германия — TLS XHTTP».
    /// </remarks>
    private static string? Named(JsonElement element) =>
        element.ValueKind == JsonValueKind.String
            && element.GetString() is { Length: > 0 } name
            && !string.IsNullOrWhiteSpace(name)
                ? name
                : null;

    /// <summary>
    /// Проходит ли трафик через названный выход.
    /// </summary>
    /// <remarks>
    /// Спрашивается у самого движка его же диагностикой: он отвечает 200
    /// с задержкой, когда проба дошла, и 5xx, когда не дошла. Разбирать тело
    /// незачем — сам факт неуспеха и означает, что через этот выход трафик
    /// не идёт.
    /// </remarks>
    public static async Task<TunnelState> StateAsync(
        string? server,
        CancellationToken cancellationToken,
        int? clashPort = null)
    {
        int port = clashPort ?? EnginePorts.CurrentClashPort();

        // Имени нет — спрашиваем селектор. Он есть всегда, пока движок жив,
        // и запрос задержки к нему заставляет группу выбрать. Прежде здесь
        // возвращалось «состояние не выяснено», и отчёт, снятый сразу после
        // запуска движков, молчал о туннеле при живом туннеле.
        var target = string.IsNullOrWhiteSpace(server) ? "auto" : server;

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(12));

            var url = $"http://127.0.0.1:{port}/proxies/{Uri.EscapeDataString(target)}/delay"
                + "?timeout=5000&url=" + Uri.EscapeDataString("https://www.gstatic.com/generate_204");

            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            EngineKeys.Authorize(request, EngineKeys.Current());

            using var response = await LocalHttp.SendAsync(request, cts.Token).ConfigureAwait(false);

            return response.IsSuccessStatusCode ? TunnelState.Alive : TunnelState.Dead;
        }
        catch (Exception)
        {
            // Движок мог не поднять Clash API. Это незнание, а не приговор:
            // объявить туннель мёртвым по недоступности его же диагностики
            // значило бы обвинить исправную трубу.
            return TunnelState.Unknown;
        }
    }

    /// <summary>Имя, по которому проверяется внешний адрес.</summary>
    private const string ExitProbe = "api.ipify.org";

    /// <summary>
    /// Внешний адрес, страна и то, через что всё это получено.
    /// </summary>
    /// <remarks>
    /// Третье не менее важно первых двух. С поднятым туннелем ответ службы
    /// определения адреса может прийти и по домашнему каналу, и тогда
    /// «страна выхода» описывает провайдера, а не сервер подписки.
    /// </remarks>
    public static async Task<ExitReading> ReadExitAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(TimeSpan.FromSeconds(6));

            var address = (await ExternalHttp.GetStringAsync($"https://{ExitProbe}", cts.Token).ConfigureAwait(false)).Trim();
            var country = (await ExternalHttp.GetStringAsync("https://ipinfo.io/country", cts.Token).ConfigureAwait(false)).Trim();

            return new ExitReading
            {
                Address = address,
                Country = country,
                Tunnelled = await WentThroughTunnelAsync(ExitProbe, cts.Token).ConfigureAwait(false),
            };
        }
        catch (Exception)
        {
            // Не выяснилось — молчим. Отсутствие сведений хуже ложных,
            // но ложные здесь стоили бы смены рабочего сервера ни за чем.
            return new ExitReading { Tunnelled = false };
        }
    }

    /// <summary>Разрешается ли имя в fakeip — то есть уйдёт ли оно в туннель.</summary>
    private static async Task<bool> WentThroughTunnelAsync(string host, CancellationToken cancellationToken)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);

            return addresses.Any(a => TunnelHealth.IsFakeIp(a));
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Путь к движку sing-box рядом с программой.
    /// </summary>
    /// <remarks>
    /// Нужен тем проверкам, которые поднимают свой экземпляр движка вместо
    /// того, чтобы трогать работающий, — см. <see cref="TunnelReach"/>.
    /// Подъём по каталогам нужен только разработчику: в поставке первая же
    /// проверка попадает в цель.
    /// </remarks>
    public static string? FindSingBox()
    {
        var beside = Path.Combine(AppContext.BaseDirectory, "engines", "sing-box", "sing-box.exe");

        if (File.Exists(beside))
            return beside;

        // В рабочем каталоге (обычно корень проекта или установки) и на несколько
        // уровней вверх от BaseDirectory — только известные подкаталоги, без
        // рекурсивного обхода всего диска C:\ при отсутствующем файле.
        string[] relativeCandidates =
        [
            Path.Combine("engines", "sing-box", "sing-box.exe"),
            Path.Combine("build", "engines", "sing-box", "sing-box.exe"),
            Path.Combine("runtime", "engines", "sing-box", "sing-box.exe"),
        ];

        var roots = new List<string> { Directory.GetCurrentDirectory() };
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        for (int depth = 0; directory is not null && depth < 6; depth++, directory = directory.Parent)
            roots.Add(directory.FullName);

        foreach (var root in roots)
        {
            foreach (var rel in relativeCandidates)
            {
                var candidate = Path.Combine(root, rel);
                if (File.Exists(candidate))
                    return candidate;
            }
        }

        // Запасной поиск внутри папки engines\ рядом с проектом (если движок лежит
        // в подкаталоге версии engines\sing-box-1.x\sing-box.exe).
        foreach (var root in roots)
        {
            var engines = Path.Combine(root, "engines");
            if (!Directory.Exists(engines))
                continue;

            try
            {
                var found = Directory.EnumerateFiles(engines, "sing-box.exe", SearchOption.AllDirectories).FirstOrDefault();
                if (found is not null)
                    return found;
            }
            catch (Exception)
            {
            }
        }

        return null;
    }
}

/// <summary>Как подключённый сервер соотносится с выбором в настройках.</summary>
public enum ExitStanding
{
    /// <summary>В настройках автоподбор — сервер выбран им либо поставлен сторожем.</summary>
    Auto,

    /// <summary>Тот самый сервер, что выбран руками.</summary>
    Pinned,

    /// <summary>
    /// Выбран один, а трафик идёт через другой: временная замена либо выбор,
    /// который применится при следующем запуске движков.
    /// </summary>
    Other,
}
