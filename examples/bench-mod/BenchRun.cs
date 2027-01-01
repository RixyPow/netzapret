using System.Diagnostics;
using System.Net;
using System.Net.Http;
using NetZapret.ModApi;
using NetZapret.Proxy;

namespace NetZapret.BenchMod;

internal sealed record SiteSample(string Name, string Status);
internal sealed record Transfer(long Received, long Target, double? Mbps);

internal sealed record BenchReport(bool Full, DateTimeOffset Started, Receipt? Receipt,
    Transfer? Transfer, SpeedResult? Speed, double? LoadedDown, double? LoadedUp,
    UdpSample? Udp, IReadOnlyList<SiteSample> Sites)
{
    internal static string Value(double? value) => value is double d ? $"{d:0.#}" : "—";

    internal IEnumerable<(string Label, string Text)> Rows()
    {
        yield return ("Приём в 4 потока", Value(Speed?.DownMbps) + " Мбит/с");
        yield return ("Отдача в 4 потока", Value(Speed?.UpMbps) + " Мбит/с");
        yield return ("Отклик без нагрузки", Value(Speed?.PingMs) + " мс");
        yield return ("При скачивании / отдаче", $"{Value(LoadedDown)} / {Value(LoadedUp)} мс");
        yield return ("Один поток", Transfer is { } t
            ? t.Received == t.Target ? $"{t.Target / 1048576} МиБ · {Value(t.Mbps)} Мбит/с"
                : $"{t.Received:N0} из {t.Target:N0} Б" : "Нет данных");
        yield return ("STUN по UDP", Udp == null ? "Нет данных" : $"{Udp.Replies} из {Udp.Sent} ответов");
        yield return ("UDP · отклик / джиттер", $"{Value(Udp?.MedianMs)} / {Value(Udp?.JitterMs)} мс");
        foreach (var site in Sites) yield return (site.Name, site.Status);
    }

    // В буфер попадает только сводка из фиксированных полей. Даже текст
    // исключения или имя сервера иногда содержит ссылку на подписку.
    internal string Summary() => $"NZ Bench v1 · {(Full ? "Полный" : "Быстрый")} · {Started.UtcDateTime:dd.MM.yyyy HH:mm} UTC\n"
        + $"NZ Score · {new BenchScore(this).Total?.ToString() ?? "—"}/100 · локально, без подтверждения сервера\n"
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
        // Корневой youtube.com обычно ведёт на www. Начинаем сразу с адреса страницы.
        var destination = host == "youtube.com" ? "www.youtube.com" : host;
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

    internal static async Task<T?> Stage<T>(Func<CancellationToken, Task<T>> run, int seconds, CancellationToken ct)
        where T : class
    {
        ct.ThrowIfCancellationRequested();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try { return await run(limit.Token); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    internal async Task<BenchReport> RunAsync(bool full, bool witness, CancellationToken cancel)
    {
        var started = DateTimeOffset.UtcNow;
        var route = await BenchRoute.CaptureAsync(api.GetStatus(), cancel);
        var proxy = route.Keys.Proxy(route.Port);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        budget.CancelAfter(TimeSpan.FromSeconds(full ? 300 : 60));
        var ct = budget.Token;
        Receipt? receipt = null;
        Transfer? transfer = null;
        SpeedResult? speed = null;
        UdpSample? udp = null;
        var sites = new List<SiteSample>();
        var loaded = new LoadSampler(proxy);
        try
        {
            if (witness)
            {
                progress.Report("Контрольный обмен с NZ Bench");
                receipt = await Stage(t => BenchWitness.MeasureAsync(BenchWitness.Origin, proxy, full, t), full ? 35 : 12, ct);
            }
            progress.Report("Проверяем передачу в один поток");
            transfer = await Stage(t => DownloadAsync(proxy, full, t), full ? 30 : 6, ct);

            progress.Report("Измеряем скорость и отклик под нагрузкой");
            speed = await Stage(t => loaded.RunAsync(full, t), full ? 50 : 18, ct);

            progress.Report("Проверяем UDP через туннель");
            udp = await Stage(t => BenchUdp.MeasureAsync(route.Port, route.Keys, full, t), full ? 50 : 10, ct);

            using var client = Client(proxy);
            foreach (string host in Targets.Take(full ? Targets.Length : 3))
            {
                progress.Report($"Проверяем {host}");
                var result = await Stage(t => ProbeSiteAsync(client, host, t), full ? 12 : 4, ct);
                sites.Add(new(host, result ?? "Нет ответа"));
            }
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested) { }
        cancel.ThrowIfCancellationRequested();
        foreach (var host in Targets.Take(full ? Targets.Length : 3).Skip(sites.Count))
            sites.Add(new(host, "Не проверено"));
        return new(full, started, receipt, transfer, speed, loaded.Down, loaded.Up, udp, sites);
    }

    private static async Task<Transfer> DownloadAsync(IWebProxy proxy, bool full, CancellationToken ct)
    {
        int target = (full ? 10 : 1) * 1048576;
        using var http = Client(proxy);
        using var response = await http.GetAsync($"__down?bytes={target}", HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentEncoding.Count > 0
            || response.Content.Headers.ContentLength is long length && length != target)
            throw new HttpRequestException();
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[65536];
        int total = 0;
        var timer = Stopwatch.StartNew();
        try
        {
            while (total < target)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(0, Math.Min(target - total, buffer.Length)), ct);
                if (read == 0) break;
                total += read;
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or HttpRequestException or OperationCanceledException)
        {
            // Место обрыва важнее общей ошибки. Оно само по себе не доказывает вмешательство ТСПУ.
        }
        return new(total, target, total == target ? total * 8d / timer.Elapsed.TotalMilliseconds / 1000 : null);
    }

    private static HttpClient Client(IWebProxy proxy) => new(new SocketsHttpHandler
    {
        UseProxy = true, Proxy = proxy, AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromSeconds(5)
    }) { BaseAddress = new Uri("https://speed.cloudflare.com/") };

    private sealed class LoadSampler(IWebProxy proxy) : IProgress<SpeedReading>
    {
        private volatile SpeedPhase _phase;
        internal double? Down { get; private set; }
        internal double? Up { get; private set; }
        public void Report(SpeedReading reading) => _phase = reading.Done ? SpeedPhase.Connect : reading.Phase;

        internal async Task<SpeedResult> RunAsync(bool full, CancellationToken ct)
        {
            var duration = TimeSpan.FromSeconds(full ? 7 : 3);
            var speed = new SpeedTest(new SpeedTestOptions
            {
                Proxy = proxy, DownloadFor = duration, UploadFor = duration, Streams = 4, Pings = full ? 10 : 5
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
            var down = new List<double>();
            var up = new List<double>();
            bool warm = false;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(350, ct);
                    var phase = _phase;
                    if (phase == SpeedPhase.Connect || (warm && phase == SpeedPhase.Ping)) continue;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(2500);
                    var watch = Stopwatch.StartNew();
                    using var response = await http.GetAsync("__down?bytes=0", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                    if (response.StatusCode != HttpStatusCode.OK) continue;
                    double server = response.Headers.TryGetValues("Server-Timing", out var h) ? SpeedTest.ServerTime(h) : 0;
                    double ms = Math.Max(0, watch.Elapsed.TotalMilliseconds - server);
                    if (warm && phase == _phase && phase is SpeedPhase.Download or SpeedPhase.Upload)
                        (phase == SpeedPhase.Download ? down : up).Add(ms);
                    warm = true;
                }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException) { warm = false; }
            }
            Down = down.Count >= 3 ? SpeedTest.Median(down) : null;
            Up = up.Count >= 3 ? SpeedTest.Median(up) : null;
        }
    }
}

internal sealed class NoTunnelException : Exception;
