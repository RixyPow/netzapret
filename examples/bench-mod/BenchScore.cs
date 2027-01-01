namespace NetZapret.BenchMod;

internal sealed record ScorePart(string Name, int? Points, int Maximum, string Method);

internal sealed class BenchScore
{
    internal ScorePart[] Parts { get; }
    internal int? Total => Parts.All(p => p.Points.HasValue) ? Parts.Sum(p => p.Points!.Value) : null;
    internal string Title => Total switch
    {
        null => "Неполный замер",
        >= 90 => "Отличное соединение",
        >= 75 => "Хорошее соединение",
        >= 55 => "Средний результат",
        _ => "Слабое соединение"
    };
    internal string Note { get; }

    internal static string Color(double? fraction) => fraction switch
    {
        null => "Muted",
        >= 0.75 => "Accent",
        >= 0.5 => "Warn",
        _ => "Danger"
    };

    private static double Ratio(double value, double maximum) => Math.Clamp(value / maximum, 0, 1);
    private static int Round(double points) => (int)Math.Round(points, MidpointRounding.AwayFromZero);

    internal BenchScore(BenchReport report)
    {
        // Шкала NZ Bench 1. Не переносим вес пропущенной пробы на удачные.
        var speed = report.Speed;
        int? throughput = speed is { DownMbps: double down, UpMbps: double up }
            && report.Transfer is { Mbps: double single } t && t.Target == t.Received
            ? Round(15 * Ratio(down, 100) + 10 * Ratio(up, 30) + 5 * Ratio(single, 50)) : null;
        double? extra = null;
        int? latency = null;
        if (speed?.PingMs is double ping && report.LoadedDown is double dl && report.LoadedUp is double ul)
        {
            extra = Math.Max(0, Math.Max(dl, ul) - ping);
            latency = Round(15 * (1 - Ratio(ping - 30, 170)) + 15 * (1 - Ratio(extra.Value - 20, 200)));
        }
        var udp = report.Udp;
        int? voice = udp is { Sent: > 0 }
            ? Round(15d * udp.Replies / udp.Sent + (udp.JitterMs is double jitter ? 5 * (1 - Ratio(jitter - 5, 35)) : 0)) : null;
        int n = report.Full ? BenchRun.Targets.Length : 3;
        int? web = report.Sites.Count == n && report.Sites.All(s => s.Status != "Не проверено")
            ? Round(20d * report.Sites.Sum(s => s.Status switch
                { "Ответ получен" => 1d, "Перенаправление" => 0.5, _ => 0 }) / n) : null;
        Parts = Breakdown(throughput, latency, voice, web);
        Note = Total == null ? "Не хватает данных по разделам «" +
            string.Join("», «", Parts.Where(p => p.Points == null).Select(p => p.Name)) + "»."
            : udp!.Replies == 0 ? "Нет ответов по UDP. Голосовая связь может не работать."
            : extra >= 50 ? $"При {(report.LoadedUp >= report.LoadedDown ? "отдаче" : "скачивании")} отклик вырос на {extra:0} мс."
            : udp.Replies < udp.Sent ? $"Без ответа остались {udp.Sent - udp.Replies} из {udp.Sent} проб UDP."
            : web < 20 ? "Проверьте ответы сайтов ниже."
            : speed!.PingMs > 100 ? "Высокий отклик без нагрузки."
            : "Все сайты ответили, пропусков UDP нет.";
    }

    internal static ScorePart[] Breakdown(int? throughput = null, int? latency = null, int? voice = null, int? web = null) =>
    [
        new("Скорость", throughput, 30, "Приём до 15 баллов за 100 Мбит/с, отдача до 10 за 30 Мбит/с, один поток до 5 за 50 Мбит/с."),
        new("Задержка", latency, 30, "По 15 баллов за отклик до 30 мс и рост под нагрузкой до 20 мс. При 200 и 220 мс соответственно — ноль."),
        new("Голос и UDP", voice, 20, "До 15 баллов за долю ответов STUN и до 5 за джиттер. При 5 мс и меньше — все 5 баллов, при 40 мс и больше — ноль."),
        new("Сайты", web, 20, "Ответ 2xx даёт полный балл, перенаправление — половину. Проверка на робота, ошибка или таймаут — ноль.")
    ];
}
