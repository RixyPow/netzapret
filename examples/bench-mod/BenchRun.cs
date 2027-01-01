using System.Diagnostics;
using System.Net;
using System.Net.Http;
using NetZapret.ModApi;
using NetZapret.Proxy;

namespace NetZapret.BenchMod;

internal sealed record SiteSample(string Name, string Status, double? HeaderMs = null);

internal sealed record BenchReport(BenchSeries Series, Receipt? Receipt,
    UdpSample? Udp, IReadOnlyList<SiteSample> Sites, BenchSeries? Control = null,
    BenchHistory? History = null, string? Player = null, string? Gateway = null, string? UdpError = null)
{
    internal bool Full => Series.Full;
    internal DateTimeOffset Started => Series.Started;
    internal SpeedResult? Speed => Series.Speed;
    internal Transfer? Transfer => Series.Transfer;
    internal double? LoadedDown => Series.LoadedDown;
    internal double? LoadedUp => Series.LoadedUp;
    internal bool Paired => Series.Mismatch(Control) == null;
    internal string Scale => Paired ? "Сравнение с замером без движков" : "Ориентир без сравнения";
    internal static string Value(double? value) => value is double d ? $"{d:0.#}" : "—";

    internal IEnumerable<(string Label, string Text)> Rows()
    {
        yield return ("Приём в 4 потока", Value(Speed?.DownMbps) + " Мбит/с");
        yield return ("Отдача в 4 потока", Value(Speed?.UpMbps) + " Мбит/с");
        yield return ("Отклик без нагрузки", Value(Speed?.PingMs) + " мс");
        yield return ("При скачивании / отдаче", $"{Value(LoadedDown)} / {Value(LoadedUp)} мс");
        yield return ("Один поток", Transfer?.Description ?? "Нет данных");
        yield return ("STUN по UDP", Udp == null ? UdpError ?? "Нет данных" : $"{Udp.Replies} из {Udp.Sent} ответов");
        yield return ("UDP · отклик / джиттер", $"{Value(Udp?.MedianMs)} / {Value(Udp?.JitterMs)} мс");
        yield return ("Повторы канала", $"{Series.Rounds.Count(r => r.Complete)} из {Series.Expected}");
        yield return ("Повторяемость", Series.Repeatability);
        if (Series.Missing is { } why) yield return ("Пропуски", why);
        if (Series.Independent is { } second) yield return ("Hetzner", second.Description);
        if (Player != null) yield return ("YouTube · скрипт плеера", Player);
        if (Gateway != null) yield return ("Discord · запрос шлюза", Gateway);
        if (History != null) yield return ("Последние проверки VPN", History.Description);
        if (Udp != null) yield return ("Подряд без ответа STUN", Udp.LongestGap.ToString());
        if (Udp?.P99 is { } p99) yield return ("UDP p99", Value(p99) + " мс");
        foreach (var line in Series.Distributions()) yield return line;
        if (Series.Range(s => s.DownMbps) is { } down) yield return ("Разброс приёма", down + " Мбит/с");
        if (Series.Range(s => s.UpMbps) is { } up) yield return ("Разброс отдачи", up + " Мбит/с");
        yield return ("Джиттер HTTP", Value(Speed?.JitterMs) + " мс");
        if (Series.Attempts > 0) yield return ("Сбои HTTP под нагрузкой", $"{Series.Missed} из {Series.Attempts}");
        if (Udp is { Sent: > 0 } u) yield return ("Без ответа STUN", $"{100d * (u.Sent - u.Replies) / u.Sent:0.#} %");
        if (Udp?.P95 is { } tail) yield return ("UDP p95", Value(tail) + " мс");
        foreach (var site in Sites) yield return (site.Name, site.Status + (site.HeaderMs is double ms ? $" · {ms:0} мс" : ""));
        if (Paired)
        {
            yield return ("Без движков", $"{Control!.Started.UtcDateTime:dd.MM.yyyy HH:mm} UTC");
            foreach (var row in ComparisonRow.Create(Series, Control))
                yield return (row.Name, $"{row.Control:0.#} → {row.Vpn:0.#} {row.Unit} ({row.Difference})");
        }
    }

    // В буфер попадает только сводка из фиксированных полей. Даже текст
    // исключения или имя сервера иногда содержит ссылку на подписку.
    internal string Summary() => $"NZ Bench 0.1.3 · шкала 2 · {Scale} · {(Full ? "Полный" : "Быстрый")} · {Started.UtcDateTime:dd.MM.yyyy HH:mm} UTC\n"
        + $"NZ Score · {new BenchScore(this).Display}/100 · локально, без подтверждения сервера\n"
        + string.Join("\n", Rows().Select(row => $"{row.Label} — {row.Text}"))
        + "\nПроверены ответы HTTPS без входа и перехода по ссылкам. Прочерк — нет данных.";
}

internal sealed class BenchRun(IModAutomation api, IProgress<string> progress)
{
    internal static readonly string[] Targets = ["youtube.com", "chatgpt.com", "discord.com",
        "claude.ai", "gemini.google.com", "web.telegram.org", "twitch.tv", "github.com"];

    // ProbeSiteAsync("tunnel") заново взял бы общую учётку health-in.
    // Редиректы не считаем успешной загрузкой и не ходим по чужим Location.
    internal static async Task<string> ProbeSiteAsync(HttpClient client, string host, CancellationToken ct)
    {
        // Берём адреса страниц с www, чтобы не снижать оценку за переход с корневого домена.
        var destination = host is "youtube.com" or "twitch.tv" ? "www." + host : host;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{destination}/");
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.Headers.TryGetValues("cf-mitigated", out var values)
            && values.Contains("challenge", StringComparer.OrdinalIgnoreCase)) return "Проверка сайта";
        return (int)response.StatusCode switch
        {
            >= 200 and < 300 => "Ответ получен",
            >= 300 and < 400 => "Перенаправление",
            var status => $"HTTP {status}"
        };
    }

    internal static async Task<T?> Stage<T>(Func<CancellationToken, Task<T>> run, int seconds, CancellationToken ct,
        Action<string>? failure = null)
        where T : class
    {
        ct.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { return await run(limit.Token); }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            failure?.Invoke(BenchEvidence.Reason(ex));
            return null;
        }
    }

    // Единственная точка запуска прямой пробы. Здесь нет сайтов, UDP и обращения к воркеру.
    internal Task<BenchSeries> ControlAsync(bool full, CancellationToken cancel) =>
        BenchControl.RunAsync(() => BenchControl.Check(api), async (network, ct) =>
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(full ? 300 : 60));
            return await ChannelAsync(null, full, network, budget.Token);
        }, cancel);

    private async Task<BenchSeries> ChannelAsync(IWebProxy? proxy, bool full, BenchNetwork? network, CancellationToken cancel)
    {
        // Оставляем время на второй узел, UDP и сайты даже при медленном канале.
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        limit.CancelAfter(TimeSpan.FromSeconds(full ? 148 : 25));
        var ct = limit.Token;
        var started = DateTimeOffset.UtcNow;
        var samples = new List<BenchRound>();
        int count = full ? 3 : 1;
        string path = proxy == null ? "Без движков" : "VPN";
        for (int i = 1; i <= count && !ct.IsCancellationRequested; i++)
        {
            string prefix = $"{path} · {i}/{count} · ";
            progress.Report(prefix + "передача в один поток");
            var transfer = await DownloadAsync(proxy, full, false, ct);
            if (ct.IsCancellationRequested)
            {
                samples.Add(new(transfer, null, null, null));
                break;
            }
            progress.Report(prefix + "скорость и отклик под нагрузкой");
            var loaded = new LoadSampler(proxy);
            string? problem = null;
            SpeedResult? speed = null;
            try { speed = await Stage(t => loaded.RunAsync(full, t), full ? 50 : 18, ct, why => problem = why); }
            catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { problem = "Лимит серии"; }
            speed = loaded.Result(speed, problem);
            samples.Add(new(transfer, speed, loaded.Down, loaded.Up, loaded.Idle, loaded.Missed, loaded.Attempts,
                loaded.DownloadTimes, loaded.UploadTimes));
            if (speed.DownMbps == null && transfer?.Mbps == null && i >= 2) break;
        }
        cancel.ThrowIfCancellationRequested();
        Transfer? second = null;
        if (full)
        {
            progress.Report($"{path} · непрерывная передача Hetzner, до 32 МиБ");
            second = await DownloadAsync(proxy, true, true, cancel);
        }
        return new(full, started, network, samples, second);
    }

    internal async Task<BenchReport> RunAsync(bool full, bool witness, CancellationToken cancel)
    {
        var route = await BenchRoute.CaptureAsync(api.GetStatus(), cancel);
        var proxy = route.Keys.Proxy(route.Port);
        var network = BenchNetwork.Current();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(TimeSpan.FromSeconds(full ? 300 : 60));
        var ct = budget.Token;
        Receipt? receipt = null;
        UdpSample? udp = null;
        string? player = null, gateway = null, udpError = null;
        var sites = new List<SiteSample>();
        var series = new BenchSeries(full, DateTimeOffset.UtcNow, null, []);
        try
        {
            if (witness)
            {
                progress.Report("Контрольный обмен с NZ Bench");
                receipt = await Stage(t => BenchWitness.MeasureAsync(BenchWitness.Origin, proxy, full, t), full ? 35 : 12, ct);
            }
            series = await ChannelAsync(proxy, full, network, ct);
            progress.Report("Проверяем UDP через туннель");
            udp = await Stage(t => BenchUdp.MeasureAsync(route.Port, route.Keys, full, t), full ? 26 : 9, ct,
                reason => udpError = reason);

            using var client = Client(proxy);
            foreach (string host in Targets.Take(full ? Targets.Length : 3))
            {
                progress.Report($"Проверяем {host}");
                var watch = Stopwatch.StartNew();
                string? failure = null;
                var result = await Stage(t => ProbeSiteAsync(client, host, t), full ? 7 : 4, ct, why => failure = why);
                sites.Add(new(host, result ?? failure ?? "Нет ответа", result == null ? null : watch.Elapsed.TotalMilliseconds));
            }
            if (full)
            {
                progress.Report("Проверяем скрипт плеера YouTube и запрос шлюза Discord");
                player = await Stage(t => BenchEvidence.ServiceAsync(client, true, t), 5, ct) ?? "Нет ответа";
                gateway = await Stage(t => BenchEvidence.ServiceAsync(client, false, t), 5, ct) ?? "Нет ответа";
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { }
        cancel.ThrowIfCancellationRequested();
        foreach (var host in Targets.Take(full ? Targets.Length : 3).Skip(sites.Count))
            sites.Add(new(host, "Не проверено"));
        if (network != BenchNetwork.Current()) series = series with { Network = null };
        return new(series, receipt, udp, sites, History: route.History(), Player: player, Gateway: gateway, UdpError: udpError);
    }

    private static async Task<Transfer?> DownloadAsync(IWebProxy? proxy, bool full, bool independent, CancellationToken ct)
    {
        using var client = Client(proxy);
        return await Stage(t => BenchEvidence.DownloadAsync(client, full, independent, t),
            independent ? 20 : full ? 30 : 6, ct);
    }

    private static HttpClient Client(IWebProxy? proxy) => new(new SocketsHttpHandler
    {
        UseProxy = proxy != null, Proxy = proxy, AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    }) { BaseAddress = new Uri("https://speed.cloudflare.com/") };

    internal sealed class LoadSampler(IWebProxy? proxy) : IProgress<SpeedReading>
    {
        private volatile SpeedPhase _phase;
        internal double? Down { get; private set; }
        internal double? Up { get; private set; }
        internal List<double> Idle { get; } = [];
        internal List<double> DownloadTimes { get; } = [];
        internal List<double> UploadTimes { get; } = [];
        private double? _download;
        private double? _upload;
        private double? _ping;
        internal int Missed { get; private set; }
        internal int Attempts { get; private set; }
        public void Report(SpeedReading reading)
        {
            if (reading is { Phase: SpeedPhase.Ping, Done: false, PingMs: double ms }) Idle.Add(ms);
            if (reading.Done)
            {
                if (reading.Phase == SpeedPhase.Ping) _ping = reading.PingMs;
                if (reading.Phase == SpeedPhase.Download) _download = reading.Mbps;
                if (reading.Phase == SpeedPhase.Upload) _upload = reading.Mbps;
            }
            _phase = reading.Done ? SpeedPhase.Connect : reading.Phase;
        }

        internal SpeedResult Result(SpeedResult? speed, string? failure)
        {
            // При таймауте отдачи SpeedTest бросает исключение, но завершённые
            // ранее этапы уже пришли через IProgress. Промежуточные скорости не берём.
            var ping = speed?.PingMs ?? _ping;
            var down = speed?.DownMbps ?? _download;
            var up = speed?.UpMbps ?? _upload;
            return new SpeedResult
            {
                PingMs = ping, DownMbps = down, UpMbps = up,
                JitterMs = speed?.JitterMs ?? SpeedTest.Jitter(Idle),
                Node = speed?.Node is { Length: 3 } node && node.All(char.IsAsciiLetterUpper) ? node : null,
                Problem = failure ?? (ping == null ? "Нет отклика Cloudflare" : down == null ? "Нет приёма"
                    : up == null ? "Нет отдачи" : null)
            };
        }

        internal async Task<SpeedResult> RunAsync(bool full, CancellationToken ct)
        {
            var duration = TimeSpan.FromSeconds(full ? 7 : 3);
            var speed = new SpeedTest(new SpeedTestOptions
            {
                Proxy = proxy, DownloadFor = duration, UploadFor = duration, Streams = 4, Pings = full ? 34 : 5
            });
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var monitor = MonitorAsync(stop.Token);
            try { return await speed.RunAsync(this, ct); }
            finally
            {
                await stop.CancelAsync();
                await monitor;
            }
        }

        private async Task MonitorAsync(CancellationToken ct)
        {
            using var http = Client(proxy);
            var down = DownloadTimes;
            var up = UploadTimes;
            bool warm = false;
            while (!ct.IsCancellationRequested)
            {
                bool measured = false;
                try
                {
                    await Task.Delay(200, ct);
                    var phase = _phase;
                    if (phase == SpeedPhase.Connect || (warm && phase == SpeedPhase.Ping)) continue;
                    measured = warm && phase is SpeedPhase.Download or SpeedPhase.Upload;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(2500);
                    var watch = Stopwatch.StartNew();
                    using var response = await http.GetAsync("__down?bytes=0", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        if (measured) { Attempts++; Missed++; }
                        continue;
                    }
                    double server = response.Headers.TryGetValues("Server-Timing", out var h) ? SpeedTest.ServerTime(h) : 0;
                    double ms = Math.Max(0, watch.Elapsed.TotalMilliseconds - server);
                    if (measured && phase == _phase)
                    {
                        Attempts++;
                        (phase == SpeedPhase.Download ? down : up).Add(ms);
                    }
                    warm = true;
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException)
                {
                    if (measured && !ct.IsCancellationRequested) { Attempts++; Missed++; }
                    warm = false;
                }
            }
            Down = down.Count >= 3 ? SpeedTest.Median(down) : null;
            Up = up.Count >= 3 ? SpeedTest.Median(up) : null;
        }
    }
}

internal sealed class NoTunnelException : Exception;
