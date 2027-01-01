using System.Diagnostics;
using NetZapret.Core;
using NetZapret.ModApi;
using NetZapret.Proxy;

namespace NetZapret.BenchMod;

// Отпечаток живёт в памяти окна. Ни адрес, ни имя адаптера в отчёт не попадают.
internal readonly record struct BenchNetwork(int Index, int Fingerprint)
{
    internal static BenchNetwork? Current()
    {
        var network = PhysicalNetwork.PrimaryState();
        return network == null ? null : new BenchNetwork(network.Index, network.NetworkFingerprint);
    }
}

internal sealed record BenchRound(Transfer? Transfer, SpeedResult? Speed, double? LoadedDown, double? LoadedUp,
    IReadOnlyList<double>? Idle = null, int LostProbes = 0, int LoadProbes = 0,
    IReadOnlyList<double>? DownloadTimes = null, IReadOnlyList<double>? UploadTimes = null)
{
    internal bool Complete => Transfer is { Mbps: > 0 } t && t.Target == t.Received
        && Speed is { DownMbps: > 0, UpMbps: > 0, PingMs: >= 0, Problem: null }
        && LoadedDown is >= 0 && LoadedUp is >= 0;
}

internal sealed record BenchSeries(bool Full, DateTimeOffset Started, BenchNetwork? Network, IReadOnlyList<BenchRound> Rounds,
    Transfer? Independent = null)
{
    internal int Expected => Full ? 3 : 1;
    internal bool Complete => Rounds.Count == Expected && Rounds.All(r => r.Complete);
    internal bool Enough(Func<BenchRound, bool> valid) => Rounds.Count(valid) >= (Full ? 2 : 1);
    internal bool HasSingle => Enough(r => r.Transfer?.Finished == true);
    internal bool HasDown => Enough(r => r.Speed?.DownMbps > 0);
    internal bool HasUp => Enough(r => r.Speed?.UpMbps > 0);
    internal bool HasPing => Enough(r => r.Speed?.PingMs >= 0);
    internal bool HasLoadedDown => Enough(r => r.LoadedDown >= 0);
    internal bool HasLoadedUp => Enough(r => r.LoadedUp >= 0);
    internal bool Comparable => HasDown && HasUp && HasPing && HasLoadedDown && HasLoadedUp;
    internal string? Missing
    {
        get
        {
            var problems = new List<string>();
            if (Rounds.Count < Expected) problems.Add($"Запущено {Rounds.Count}/{Expected} повторов");
            void Add(string name, Func<BenchRound, string?> select)
            {
                foreach (var group in Rounds.Select(select).OfType<string>().GroupBy(s => s))
                    problems.Add($"{name} · {group.Key} ({group.Count()}/{Expected})");
            }
            Add("Один поток", r => r.Transfer?.Finished == true ? null : r.Transfer?.Problem ?? "нет ответа");
            // Сторонний текст SpeedResult.Problem иногда содержит адрес. В сводке
            // разрешены только известные причины и названия пропущенных этапов.
            Add("Четыре потока", r => r.Speed switch
            {
                { DownMbps: > 0, UpMbps: > 0, PingMs: >= 0 } => null,
                { Problem: "Время истекло" or "Лимит серии" } speed => speed.Problem,
                { PingMs: null } => "Нет отклика Cloudflare",
                { DownMbps: null } => "Нет приёма",
                { UpMbps: null } => "Нет отдачи",
                _ => "Не все данные получены"
            });
            Add("Отклик при приёме", r => r.Speed?.DownMbps != null && r.LoadedDown == null
                ? $"ответов {r.DownloadTimes?.Count ?? 0} из 3 необходимых" : null);
            Add("Отклик при отдаче", r => r.Speed?.UpMbps != null && r.LoadedUp == null
                ? $"ответов {r.UploadTimes?.Count ?? 0} из 3 необходимых" : null);
            return problems.Count == 0 ? null : string.Join("   /   ", problems);
        }
    }

    internal string Repeatability
    {
        get
        {
            if (!Full) return "Один прогон · повторяемость не проверена";
            if (!HasDown && !HasUp && !HasSingle) return "Недостаточно повторов для сравнения скорости";
            double Spread(Func<BenchRound, double?> select)
            {
                var values = Rounds.Select(select).OfType<double>().ToArray();
                return (values.Max() - values.Min()) / Math.Max(0.001, SpeedTest.Median(values)!.Value);
            }
            double worst = new[] { HasDown ? Spread(r => r.Speed?.DownMbps) : 0, HasUp ? Spread(r => r.Speed?.UpMbps) : 0,
                HasSingle ? Spread(r => r.Transfer?.Mbps) : 0 }.Max();
            return (Complete ? "" : "Есть пропуски · ")
                + $"{(worst > 0.3 ? "большой разброс" : "близкие повторы")} · до {worst:P0} от медианы скорости";
        }
    }
    internal int Missed => Rounds.Sum(r => r.LostProbes);
    internal int Attempts => Rounds.Sum(r => r.LoadProbes);
    internal string? Node
    {
        get
        {
            var nodes = Rounds.Select(r => r.Speed?.Node).Distinct().ToArray();
            return nodes.Length == 1 ? nodes[0] : null;
        }
    }
    internal double? P95 => Tail(Rounds.SelectMany(r => r.Idle ?? []));
    internal IEnumerable<(string Label, string Text)> Distributions()
    {
        static string Describe(IEnumerable<double> points)
        {
            double[] data = points.ToArray();
            return $"медиана {BenchReport.Value(SpeedTest.Median(data))} мс"
                + (Tail(data) is double p ? $" · p95 {p:0.#} мс" : "")
                + (Tail(data, 99) is double t ? $" · p99 {t:0.#} мс" : "") + $" · {data.Length} ответов";
        }
        yield return ("В покое", Describe(Rounds.SelectMany(r => r.Idle ?? [])));
        yield return ("При скачивании", Describe(Rounds.SelectMany(r => r.DownloadTimes ?? [])));
        yield return ("При отдаче", Describe(Rounds.SelectMany(r => r.UploadTimes ?? [])));
    }
    internal static double? Tail(IEnumerable<double> values, int percentile = 95)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length < (percentile == 99 ? 100 : 20) ? null
            : sorted[(int)Math.Ceiling(sorted.Length * percentile / 100d) - 1];
    }

    private double? Median(Func<BenchRound, double?> select)
    {
        var samples = Rounds.Select(select).OfType<double>().ToArray();
        return samples.Length == 0 ? null : SpeedTest.Median(samples);
    }

    internal double? LoadedDown => Median(r => r.LoadedDown);
    internal double? LoadedUp => Median(r => r.LoadedUp);
    internal SpeedResult? Speed => Rounds.Any(r => r.Speed != null) ? new SpeedResult
    {
        DownMbps = Median(r => r.Speed?.DownMbps), UpMbps = Median(r => r.Speed?.UpMbps),
        PingMs = Median(r => r.Speed?.PingMs), JitterMs = Median(r => r.Speed?.JitterMs),
        Problem = Rounds.Any(r => r.Speed?.Problem != null) ? "Сбой передачи" : null
    } : null;
    internal Transfer? Transfer
    {
        get
        {
            var attempts = Rounds.Select(r => r.Transfer).OfType<Transfer>().ToArray();
            var sample = attempts.FirstOrDefault(t => t.Finished);
            return sample == null ? attempts.MaxBy(t => t.Received)
                : sample with { Mbps = Median(r => r.Transfer?.Finished == true ? r.Transfer.Mbps : null) };
        }
    }

    internal string? Range(Func<SpeedResult, double?> select)
    {
        var values = Rounds.Select(r => r.Speed == null ? null : select(r.Speed)).OfType<double>().ToArray();
        return values.Length < 2 ? null : $"{values.Min():0.#}–{values.Max():0.#}";
    }

    internal const int Minutes = 15;

    internal string? Mismatch(BenchSeries? control)
    {
        if (control == null) return "Нет замера без движков.";
        if (control.Full != Full) return "Для сравнения нужен тот же режим.";
        if (Network == null || Network != control.Network) return "Сеть изменилась или её не удалось определить.";
        if ((Started - control.Started).Duration() > TimeSpan.FromMinutes(Minutes))
            return $"Между началами замеров прошло больше {Minutes} минут.";
        if (!control.Comparable) return "Недостаточно данных без движков.";
        if (!Comparable) return "Недостаточно данных скорости или задержки VPN.";
        return null;
    }
}

internal sealed record ComparisonRow(string Name, string Unit, double Vpn, double Control, bool Rate)
{
    internal double Change => Rate ? (Vpn / Control - 1) * 100 : Vpn - Control;
    internal string Difference => $"{Change:+0.#;-0.#;0} {(Rate ? "%" : "мс")}";
    internal bool Worse => Rate ? Change < 0 : Change > 0;
    internal static ComparisonRow[] Create(BenchSeries vpn, BenchSeries? control)
    {
        if (control == null || vpn.Mismatch(control) != null) return [];
        var v = vpn.Speed!;
        var c = control.Speed!;
        var rows = new List<ComparisonRow>
        {
            new("Приём", "Мбит/с", v.DownMbps!.Value, c.DownMbps!.Value, true),
            new("Отдача", "Мбит/с", v.UpMbps!.Value, c.UpMbps!.Value, true),
            new("Отклик", "мс", v.PingMs!.Value, c.PingMs!.Value, false),
            new("При скачивании", "мс", vpn.LoadedDown!.Value, control.LoadedDown!.Value, false),
            new("При отдаче", "мс", vpn.LoadedUp!.Value, control.LoadedUp!.Value, false)
        };
        if (vpn.HasSingle && control.HasSingle)
            rows.Insert(2, new("Один поток", "Мбит/с", vpn.Transfer!.Mbps!.Value, control.Transfer!.Mbps!.Value, true));
        if (vpn.Independent is { Finished: true, Mbps: double a } && control.Independent is { Finished: true, Mbps: double b })
            rows.Add(new("Hetzner", "Мбит/с", a, b, true));
        return rows.ToArray();
    }
}

internal sealed class ControlUnavailableException(string reason) : Exception(reason);

// Для контроля не меняем маршруты живого туннеля. Даже при перезапуске
// движков во время пробы нельзя засчитать смешанный результат.
internal static class BenchControl
{
    internal static BenchNetwork Check(IModAutomation api)
    {
        var state = api.GetStatus();
        if (state.SupervisorAlive || state.EnginesStarting || PhysicalNetwork.TunnelActive() || EnginesRunning())
            throw new ControlUnavailableException("Для замера без движков остановите их на «Главной» и отключите другие VPN. Автоматически ничего не отключается.");
        return BenchNetwork.Current() ?? throw new ControlUnavailableException("Не удалось определить исходную сеть.");
    }

    private static bool EnginesRunning()
    {
        foreach (var name in new[] { "sing-box", "winws", "winws2", "xray" })
        {
            var list = Process.GetProcessesByName(name);
            foreach (var process in list) process.Dispose();
            if (list.Length > 0) return true;
        }
        return false;
    }

    internal static async Task<BenchSeries> RunAsync(Func<BenchNetwork> check,
        Func<BenchNetwork, CancellationToken, Task<BenchSeries>> measure, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var network = check();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var task = measure(network, limit.Token);
        try
        {
            while (true)
            {
                await Task.WhenAny(task, Task.Delay(750, ct));
                ct.ThrowIfCancellationRequested();
                if (check() != network) throw new ControlUnavailableException("Во время контроля сеть изменилась. Повторите замер.");
                if (task.IsCompleted) return await task;
            }
        }
        finally
        {
            await limit.CancelAsync();
            try { await task; }
            catch (Exception) when (limit.IsCancellationRequested) { }
        }
    }
}
