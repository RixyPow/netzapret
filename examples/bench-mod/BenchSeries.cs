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
    IReadOnlyList<double>? Idle = null, int LostProbes = 0, int LoadProbes = 0)
{
    internal bool Complete => Transfer is { Mbps: > 0 } t && t.Target == t.Received
        && Speed is { DownMbps: > 0, UpMbps: > 0, PingMs: >= 0, Problem: null }
        && LoadedDown is >= 0 && LoadedUp is >= 0;
}

internal sealed record BenchSeries(bool Full, DateTimeOffset Started, BenchNetwork? Network, IReadOnlyList<BenchRound> Rounds)
{
    internal int Expected => Full ? 3 : 1;
    internal bool Complete => Rounds.Count == Expected && Rounds.All(r => r.Complete);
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
    internal static double? Tail(IEnumerable<double> values)
    {
        var sorted = values.Order().ToArray();
        return sorted.Length < 20 ? null : sorted[(int)Math.Ceiling(sorted.Length * 0.95) - 1];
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
            var sample = Rounds.Select(r => r.Transfer).OfType<Transfer>().MinBy(t => t.Received);
            return sample == null || sample.Received != sample.Target ? sample
                : sample with { Mbps = Median(r => r.Transfer?.Mbps) };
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
        if (!control.Complete || !Complete) return "Для сравнения нужны все повторы скорости и отклика.";
        if (Network == null || Network != control.Network) return "Сеть изменилась или её не удалось определить.";
        if ((Started - control.Started).Duration() > TimeSpan.FromMinutes(Minutes))
            return $"Между началами замеров прошло больше {Minutes} минут.";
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
        return
        [
            new("Приём", "Мбит/с", v.DownMbps!.Value, c.DownMbps!.Value, true),
            new("Отдача", "Мбит/с", v.UpMbps!.Value, c.UpMbps!.Value, true),
            new("Один поток", "Мбит/с", vpn.Transfer!.Mbps!.Value, control.Transfer!.Mbps!.Value, true),
            new("Отклик", "мс", v.PingMs!.Value, c.PingMs!.Value, false),
            new("При скачивании", "мс", vpn.LoadedDown!.Value, control.LoadedDown!.Value, false),
            new("При отдаче", "мс", vpn.LoadedUp!.Value, control.LoadedUp!.Value, false)
        ];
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
