using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using NetZapret.Core;

namespace NetZapret.Proxy;

/// <summary>Рабочий домен Cloudflare для прокси Telegram, его время ответа, проверенный IPv4 и транспорт (TLS/HTTP:80).</summary>
public sealed record TgBridge(string Domain, int Ms, string? Address = null, bool PlainHttp = false);

/// <summary>Итог автонастройки прокси Telegram.</summary>
/// <param name="Direct">Прямой путь к DC2 и DC4 (149.154.167.220) отвечает переходом на WebSocket.</param>
/// <param name="Bridges">Домены Cloudflare, ответившие переходом, — быстрые первыми.</param>
/// <param name="Tried">Сколько доменов проверено.</param>
/// <param name="CfTls">Режим TLS для Cloudflare, в котором выполнялся замер.</param>
public sealed record TgProxyTuning(
    DateTimeOffset At,
    bool Direct,
    int? DirectMs,
    IReadOnlyList<TgBridge> Bridges,
    int Tried,
    TgCfTlsMode CfTls = TgCfTlsMode.Tls);

/// <summary>
/// Автонастройка прокси Telegram: какие пути к Telegram сейчас живы.
/// </summary>
/// <remarks>
/// <para>
/// Владелец 03.11: «давай сделаем» — по образцу Zapret-Zen (<c>tg_proxy_tuner.py</c>).
/// Прокси (<c>--default-domains</c>) сам скачивает общий список доменов Flowseal
/// и перебирает его по порядку. Замер 03.11 у владельца: из 20 доменов 16
/// отвечают на переход к <c>kws2.&lt;домен&gt;/apiws</c> кодом 503 (рейтлимит
/// Cloudflare, Flowseal на ntc.party 22.10), первые тринадцать в списке —
/// мёртвые; переход прошёл у havegreatday, pomogite, fixtelega и onedaychamp
/// за 130–176 мс. Прямой путь к 149.154.167.220 (kws2 и kws4.web.telegram.org) —
/// 101 за 410–473 мс, а выключен он был по умолчанию: у кого адрес закрыт,
/// первое соединение ждало бы таймаут.
/// </para>
/// <para>
/// Поэтому проверяем тем же, что делает прокси, — переходом на WebSocket, а не
/// одним TCP, как Zapret-Zen: соединение встаёт и у домена, отвечающего 503.
/// Прямой путь включается, только если ответил; рабочие домены идут первыми
/// ключом <c>--cf-domain</c>, а общий список остаётся за ними запасом — прокси
/// ставит <c>--cf-domain</c> перед списком <c>--default-domains</c> (проверено
/// на 2.6.0: в шапке запуска сперва свои, затем 20 общих).
/// </para>
/// <para>
/// Проба идёт обычным сокетом и системным DNS — как ходит сам прокси, и через
/// десинк, если он поднят. Перед каждым запуском прокси и кнопкой на вкладке,
/// а не раз в сутки: живые домены меняются за минуты. 03.11 у владельца в 16:00
/// живы были 4 из 20 (havegreatday, pomogite, fixtelega, onedaychamp), в 16:20 —
/// 8 из 20, и первым встал pclead, двадцатью минутами раньше отвечавший 503.
/// Проверка — 20 рукопожатий с Cloudflare и одно с Telegram, 2,6 с.
/// Не ответило ничего — берётся прошлый итог: это скорее сеть, чем Telegram.
/// </para>
/// </remarks>
public static class TgProxyTune
{
    /// <summary>Сколько рабочих доменов ставить первыми.</summary>
    public const int Keep = 5;

    /// <summary>Сколько проверенных крайних IPv4 Cloudflare передавать в <c>--cf-ip</c>.</summary>
    public const int KeepIps = 3;

    private static readonly HttpClient SharedDohHttp = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>Где лежит итог.</summary>
    public static string StatePath => Path.Combine("runtime", "tg-proxy-tune.json");

    /// <summary>Прямой адрес DC2 и DC4 — тот же, что <see cref="TgWsProxy.DirectMain"/>.</summary>
    private const string DirectAddress = "149.154.167.220";

    /// <summary>Список Flowseal и его зеркало (jsDelivr) — тем, у кого закрыт raw.githubusercontent.com.</summary>
    private static readonly string[] ListUrls =
    [
        "https://raw.githubusercontent.com/Flowseal/tg-ws-proxy/main/.github/cfproxy-domains.txt",
        "https://cdn.jsdelivr.net/gh/Flowseal/tg-ws-proxy@main/.github/cfproxy-domains.txt",
    ];

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Общий предел автонастройки при запуске прокси: когда домены Cloudflare
    /// перекрыты у провайдера (Issue #88, 32 с на 20 доменах), старт движков не
    /// должен ждать полминуты.
    /// </summary>
    public static readonly TimeSpan StartBudget = TimeSpan.FromSeconds(10);

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>
    /// Домен общего списка в настоящий вид. Flowseal пишет их сдвигом букв:
    /// у <c>имя.com</c> каждая буква сдвинута на число букв имени, а настоящая
    /// зона — <c>.co.uk</c>. Так их читает и сам прокси — в шапке они <c>.co.uk</c>.
    /// </summary>
    public static string Decode(string line)
    {
        var name = line.Trim().ToLowerInvariant();

        if (!name.EndsWith(".com", StringComparison.Ordinal))
            return name;

        var prefix = name[..^4];
        int letters = prefix.Count(char.IsAsciiLetter);

        var plain = new string(prefix.Select(c => char.IsAsciiLetterLower(c)
            ? (char)('a' + (((c - 'a' - letters) % 26) + 26) % 26)
            : c).ToArray());

        return plain + ".co.uk";
    }

    /// <summary>Итог прошлой проверки; <c>null</c> — её не было или файл испорчен.</summary>
    public static TgProxyTuning? Load(string? path = null)
    {
        try
        {
            return JsonSerializer.Deserialize<TgProxyTuning>(File.ReadAllText(path ?? StatePath), Json);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public static void Save(TgProxyTuning tuning, string? path = null) =>
        AtomicFile.WriteAllText(path ?? StatePath, JsonSerializer.Serialize(tuning, Json));

    /// <summary>Пути прокси с учётом автонастройки: она включена — решает замер сейчас.</summary>
    /// <remarks>
    /// Не ответило ничего — прошлый итог; его нет и проверка не удалась — пути
    /// из настроек, как без автонастройки.
    /// </remarks>
    public static async Task<TgWsProxyRoutes> RoutesAsync(AppSettings settings, CancellationToken cancellationToken)
    {
        var manual = TgWsProxyRoutes.From(settings);

        if (!settings.TelegramProxyAuto)
            return manual;

        var tuning = Load();
        // Если режим TLS для Cloudflare сменился (например, с 443 на HTTP:80),
        // прошлый кэш другого режима подмешивать нельзя.
        if (tuning is not null && tuning.CfTls != settings.TelegramProxyCfTls)
            tuning = null;

        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(StartBudget);

            var fresh = await RunAsync(budget.Token, settings.TelegramProxyCfTls);

            // Ни одного ответа — скорее сеть, чем Telegram: прежний итог честнее.
            // При отмене или исчерпании бюджета пустой итог не записываем.
            if (!budget.IsCancellationRequested && (fresh.Direct || fresh.Bridges.Count > 0 || tuning is null))
            {
                Save(fresh);
                tuning = fresh;
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Не вышло или кончился бюджет времени — остаётся прежний итог или настройки.
        }

        return Apply(manual, tuning);
    }

    /// <summary>Пути из настроек, поправленные итогом проверки.</summary>
    public static TgWsProxyRoutes Apply(TgWsProxyRoutes manual, TgProxyTuning? tuning)
    {
        if (tuning is null)
            return manual;

        var top = tuning.Bridges.Take(Keep).ToList();
        var ips = top
            .Select(b => b.Address)
            .Where(IsUsableCfIp)
            .Cast<string>()
            .Distinct(StringComparer.Ordinal)
            .Take(KeepIps)
            .ToList();

        return manual with
        {
            DirectMain = tuning.Direct,
            CfDomains = top.Select(b => b.Domain).ToList(),
            CfIps = ips.Count > 0 ? ips : manual.CfIps,
        };
    }

    /// <summary>Годится ли строка как внешний IPv4 Cloudflare для <c>--cf-ip</c> (не локальный и не fakeip).</summary>
    internal static bool IsUsableCfIp(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)
            || !IPAddress.TryParse(text.Trim(), out var ip)
            || ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = ip.GetAddressBytes();

        // 0.0.0.0/8, 10.0.0.0/8, 127.0.0.0/8, 169.254.0.0/16, 172.16.0.0/12,
        // 192.168.0.0/16, 198.18.0.0/15 (подставные адреса sing-box fakeip).
        if (b[0] is 0 or 10 or 127)
            return false;
        if (b[0] == 169 && b[1] == 254)
            return false;
        if (b[0] == 172 && b[1] is >= 16 and <= 31)
            return false;
        if (b[0] == 192 && b[1] == 168)
            return false;
        if (b[0] == 198 && (b[1] & 0xFE) == 18)
            return false;

        return true;
    }

    /// <summary>Итог словами — для вкладки и журнала.</summary>
    public static string Describe(TgProxyTuning? tuning)
    {
        if (tuning is null)
            return "Ещё не проверялось.";

        var direct = tuning.Direct ? $"отвечает, {tuning.DirectMs} мс" : "не отвечает";
        string bridges;
        if (tuning.Bridges.Count == 0)
        {
            var modeSuffix = tuning.CfTls == TgCfTlsMode.NoTls ? " (порт 80, без TLS)" : string.Empty;
            bridges = $"живых доменов Cloudflare нет из {tuning.Tried}{modeSuffix}";
        }
        else
        {
            var first = tuning.Bridges[0];
            var transport = first.PlainHttp ? ", HTTP:80" : string.Empty;
            bridges = $"живых доменов Cloudflare {tuning.Bridges.Count} из {tuning.Tried}, первый — {first.Domain} ({first.Ms} мс{transport})";
        }

        return $"Проверено {tuning.At.ToLocalTime():dd.MM HH:mm}: прямой путь к DC2 и DC4 {direct}; {bridges}.";
    }

    /// <summary>Проверяет прямой путь и общий список доменов (по умолчанию — по TLS 443).</summary>
    public static Task<TgProxyTuning> RunAsync(CancellationToken cancellationToken) =>
        RunAsync(cancellationToken, TgCfTlsMode.Tls);

    /// <summary>Проверяет прямой путь (всегда TLS 443) и общий список доменов Cloudflare в выбранном режиме TLS.</summary>
    public static async Task<TgProxyTuning> RunAsync(CancellationToken cancellationToken, TgCfTlsMode cfTls)
    {
        await Gate.WaitAsync(cancellationToken);

        try
        {
            var domains = await DomainsAsync(cancellationToken);

            // Проба обязана идти мимо TUN (через физический адаптер и десинк), как и сам
            // tg-ws-proxy.exe: иначе при включённом «Гибриде» адреса Cloudflare (в т. ч. из
            // ipset-discord.txt) и 149.154.167.220 уходили в TUN и мерился VPN, а не прямой путь
            // (отчёт 27.11). При этом ProbePorts.Use() не ставим — winws2 должен видеть пробу.
            using var adapter = ProbePorts.Through(PhysicalNetwork.Interface());

            var direct = ProbeDirectAsync(cancellationToken);
            var found = new ConcurrentBag<TgBridge>();
            using var slots = new SemaphoreSlim(10);

            await Task.WhenAll(domains.Select(async domain =>
            {
                try
                {
                    await slots.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                try
                {
                    TgBridge? bridge = null;

                    if (cfTls == TgCfTlsMode.NoTls)
                    {
                        var plain = await ProbeCfDomainAsync(domain, plainHttp: true, cancellationToken);
                        if (plain.Ms is { } ms)
                            bridge = new TgBridge(domain, ms, IsUsableCfIp(plain.Address) ? plain.Address : null, PlainHttp: true);
                    }
                    else
                    {
                        var tls = await ProbeCfDomainAsync(domain, plainHttp: false, cancellationToken);
                        if (tls.Ms is { } ms)
                        {
                            bridge = new TgBridge(domain, ms, IsUsableCfIp(tls.Address) ? tls.Address : null, PlainHttp: false);
                        }
                        else if (cfTls == TgCfTlsMode.HttpFallback
                            && !tls.ReachedServer
                            && !cancellationToken.IsCancellationRequested)
                        {
                            // Поведение --cf-http-fallback: при таймауте/блокировке TLS (443)
                            // пробуем обычный WebSocket upgrade по HTTP на порту 80.
                            var plain = await ProbeCfDomainAsync(domain, plainHttp: true, cancellationToken);
                            if (plain.Ms is { } plainMs)
                                bridge = new TgBridge(domain, plainMs, IsUsableCfIp(plain.Address) ? plain.Address : null, PlainHttp: true);
                        }
                    }

                    if (bridge is not null)
                        found.Add(bridge);
                }
                catch (OperationCanceledException)
                {
                    // Бюджет прогона истёк на этом домене — сохраняем уже найденные мосты.
                }
                finally
                {
                    slots.Release();
                }
            }));

            int? directMs = null;
            try
            {
                directMs = await direct;
            }
            catch (OperationCanceledException)
            {
                // Бюджет истёк — оставляем то, что успело ответить.
            }

            return new TgProxyTuning(
                DateTimeOffset.Now,
                directMs is not null,
                directMs,
                found.OrderBy(b => b.Ms).ToList(),
                domains.Count,
                cfTls);
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<(int? Ms, bool ReachedServer, string? Address)> ProbeCfDomainAsync(
        string domain, bool plainHttp, CancellationToken cancellationToken)
    {
        // Сначала kws2; к kws4 идём только если до сервера достучались
        // (например, 503 на kws2), а не после сетевого таймаута — иначе
        // каждый заблокированный домен тратил два таймаута подряд (Issue #88).
        var first = await ProbeUpgradeAsync(null, $"kws2.{domain}", plainHttp, portOverride: null, cancellationToken);
        if (first.Ms is not null || !first.ReachedServer || cancellationToken.IsCancellationRequested)
            return first;

        var second = await ProbeUpgradeAsync(null, $"kws4.{domain}", plainHttp, portOverride: null, cancellationToken);
        return (second.Ms, first.ReachedServer || second.ReachedServer, second.Address ?? first.Address);
    }

    /// <summary>Общий список Flowseal; не скачался — домены прошлой проверки.</summary>
    private static async Task<IReadOnlyList<string>> DomainsAsync(CancellationToken cancellationToken)
    {
        foreach (var url in ListUrls)
        {
            try
            {
                // Ограничиваем каждое зеркало 3.5 с, чтобы заблокированный
                // raw.githubusercontent.com не сжигал весь бюджет до cdn.jsdelivr.net.
                // Переиспользуем SharedDohHttp вместо создания нового HttpClient на каждый запуск.
                using var step = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                step.CancelAfter(TimeSpan.FromMilliseconds(3500));

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("NetZapret");

                using var response = await SharedDohHttp.SendAsync(request, step.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var text = await response.Content.ReadAsStringAsync(step.Token).ConfigureAwait(false);
                var list = Parse(text);

                if (list.Count >= 3)
                    return list;
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Следующее зеркало.
            }
        }

        return Load()?.Bridges.Select(b => b.Domain).ToList() ?? [];
    }

    /// <summary>Строки списка — в домены, без пустых, заметок и повторов.</summary>
    public static IReadOnlyList<string> Parse(string text) =>
        text.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(Decode)
            .Where(d => d.Contains('.'))
            .Distinct(StringComparer.Ordinal)
            .ToList();

    /// <summary>Прямой путь: переход на WebSocket к kws2, затем kws4.web.telegram.org на адрес DC (всегда TLS 443).</summary>
    private static async Task<int?> ProbeDirectAsync(CancellationToken cancellationToken)
    {
        var first = await ProbeUpgradeAsync(DirectAddress, "kws2.web.telegram.org", plainHttp: false, portOverride: null, cancellationToken);
        if (first.Ms is not null || !first.ReachedServer || cancellationToken.IsCancellationRequested)
            return first.Ms;

        return (await ProbeUpgradeAsync(DirectAddress, "kws4.web.telegram.org", plainHttp: false, portOverride: null, cancellationToken)).Ms;
    }

    /// <summary>
    /// Переход на WebSocket к <c>/apiws</c>, как у прокси; время до ответа 101 или <c>null</c>.
    /// </summary>
    /// <param name="address"><c>null</c> — адрес по имени через системный DNS.</param>
    /// <param name="plainHttp"><c>true</c> — обычный HTTP на порту 80 без TLS (<c>ws://</c>, как при <c>--cf-disable-tls</c>).</param>
    public static async Task<int?> UpgradeAsync(
        string? address, string host, CancellationToken cancellationToken, bool plainHttp = false) =>
        (await ProbeUpgradeAsync(address, host, plainHttp, portOverride: null, cancellationToken)).Ms;

    /// <summary>Перегрузка с явным портом для модульных тестов на локальном loopback-сервере.</summary>
    internal static async Task<int?> UpgradeAtPortAsync(
        string? address, string host, int port, bool plainHttp, CancellationToken cancellationToken) =>
        (await ProbeUpgradeAsync(address, host, plainHttp, portOverride: port, cancellationToken)).Ms;

    private static async Task<(int? Ms, bool ReachedServer, string? Address)> ProbeUpgradeAsync(
        string? address, string host, bool plainHttp, int? portOverride, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ProbeTimeout);

        var clock = Stopwatch.StartNew();

        try
        {
            IPAddress? target;
            if (address is not null)
            {
                target = IPAddress.Parse(address);
            }
            else
            {
                try
                {
                    var resolved = await Dns.GetHostAddressesAsync(host, AddressFamily.InterNetwork, limit.Token).ConfigureAwait(false);
                    target = resolved.FirstOrDefault(ip => IsUsableCfIp(ip.ToString()));
                }
                catch (SocketException)
                {
                    target = null;
                }

                // Если системный DNS отказал или отдал fakeip (198.18.x.x) от работающего TUN —
                // спрашиваем настоящий IPv4 напрямую по DoH.
                if (target is null
                    && await DohResolver.ResolveAsync(host, SharedDohHttp, limit.Token).ConfigureAwait(false) is { } doh
                    && IPAddress.TryParse(doh, out var parsed)
                    && IsUsableCfIp(parsed.ToString()))
                {
                    target = parsed;
                }
            }

            if (target is null)
                return (null, false, null);

            int port = portOverride ?? (plainHttp ? 80 : 443);

            using var client = ProbePorts.Client(AddressFamily.InterNetwork);
            await client.ConnectAsync(target, port, limit.Token).ConfigureAwait(false);

            var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            var request = Encoding.ASCII.GetBytes(
                $"GET /apiws HTTP/1.1\r\nHost: {host}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                + $"Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\nSec-WebSocket-Protocol: binary\r\n\r\n");

            var buffer = new byte[512];
            int read;

            if (plainHttp)
            {
                var stream = client.GetStream();
                await stream.WriteAsync(request, limit.Token).ConfigureAwait(false);
                read = await stream.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
            }
            else
            {
                // Сертификат не сверяется — так и у прокси к доменам Cloudflare
                // (у них свой); судим только по ответу 101.
                using var ssl = new SslStream(client.GetStream(), false, (_, _, _, _) => true);
                await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                }, limit.Token).ConfigureAwait(false);

                await ssl.WriteAsync(request, limit.Token).ConfigureAwait(false);
                read = await ssl.ReadAsync(buffer, limit.Token).ConfigureAwait(false);
            }

            var head = Encoding.ASCII.GetString(buffer, 0, read);

            return head.StartsWith("HTTP/1.1 101", StringComparison.Ordinal)
                ? ((int)clock.ElapsedMilliseconds, true, target.ToString())
                : (null, read > 0, null);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, false, null);
        }
    }
}
