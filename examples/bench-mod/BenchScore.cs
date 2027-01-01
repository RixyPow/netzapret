namespace NetZapret.BenchMod;

internal sealed record ScorePart(string Name, int? Points, int Maximum, string Method, int Unknown = 0)
{
    internal string Display => Points == null ? "—" : Unknown == 0 ? Points.ToString()! : $"{Points}–{Points + Unknown}";
}

internal sealed class BenchScore
{
    internal ScorePart[] Parts { get; }
    internal bool Paired { get; }
    internal int Lower => Parts.Sum(p => p.Points ?? 0);
    internal int Upper => Lower + Parts.Sum(p => p.Points.HasValue ? p.Unknown : p.Maximum);
    internal int? Total => Upper == Lower ? Lower : null;
    internal string Display => Total?.ToString() ?? (Upper - Lower == 100 ? "—" : $"{Lower}–{Upper}");
    internal string Title => Total == null && Display != "—" ? "Диапазон оценки"
        : Paired && Total != null ? "Относительно своей сети" : Total switch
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

    // Добавленные миллисекунды сравниваем отдельно при каждом виде нагрузки.
    // Деление на исходный пинг слишком сильно штрафовало бы быстрые локальные сети.
    private static double Lag(double vpn, double direct) => 50 / (50 + Math.Max(0, vpn - direct));

    internal BenchScore(BenchReport report)
    {
        // Без подходящей пары оставляем отдельный ориентир по фиксированным порогам.
        Paired = report.Paired;
        var basis = Paired ? report.Control : null;
        var original = basis?.Speed;
        var speed = report.Speed;
        var series = report.Series;
        bool single = series.HasSingle && (basis?.HasSingle ?? true);
        int unknown = (series.HasDown ? 0 : 15) + (series.HasUp ? 0 : 10) + (single ? 0 : 5);
        int? throughput = unknown == 30 ? null : Round(
            (series.HasDown ? 15 * Ratio(speed!.DownMbps!.Value, original?.DownMbps ?? 100) : 0)
            + (series.HasUp ? 10 * Ratio(speed!.UpMbps!.Value, original?.UpMbps ?? 30) : 0)
            + (single ? 5 * Ratio(report.Transfer!.Mbps!.Value, basis?.Transfer?.Mbps ?? 50) : 0));
        double? extra = null;
        int? latency = null;
        if (series.HasPing && series.HasLoadedDown && series.HasLoadedUp
            && speed?.PingMs is double ping && report.LoadedDown is double dl && report.LoadedUp is double ul)
        {
            extra = Math.Max(0, Math.Max(dl, ul) - ping);
            latency = basis == null
                ? Round(15 * (1 - Ratio(ping - 30, 170)) + 15 * (1 - Ratio(extra.Value - 20, 200)))
                : Round(15 * Lag(ping, original!.PingMs!.Value) + 7.5 * Lag(dl, basis.LoadedDown!.Value)
                    + 7.5 * Lag(ul, basis.LoadedUp!.Value));
        }
        var udp = report.Udp;
        int? voice = udp is { Sent: > 0 }
            ? Round(15d * udp.Replies / udp.Sent + (udp.JitterMs is double jitter ? 5 * (1 - Ratio(jitter - 5, 35)) : 0)) : null;
        int n = report.Full ? BenchRun.Targets.Length : 3;
        var checkedSites = report.Sites.Take(n).Where(s => s.Status != "Не проверено").ToArray();
        double webPoints = checkedSites.Sum(s => s.Status switch
            { "Ответ получен" => 1d, "Перенаправление" or "Проверка сайта" => 0.5, _ => 0 });
        int? web = checkedSites.Length == 0 ? null : Round(20d * webPoints / n);
        Parts = Breakdown(Paired, throughput, latency, voice, web);
        Parts[0] = Parts[0] with { Unknown = unknown };
        if (latency == null && series.HasPing && speed?.PingMs is double idle)
            Parts[1] = Parts[1] with { Points = Round(15 * (1 - Ratio(idle - 30, 170))), Unknown = 15 };
        if (web is int known && checkedSites.Length < n)
            Parts[3] = Parts[3] with { Unknown = Round(20d * (webPoints + n - checkedSites.Length) / n) - known };
        Note = Total == null && Upper - Lower == 5 && !single ? "Недостаточно замеров в один поток. Не определены 5 баллов."
            : Total == null ? "Не хватает данных по разделам «" +
            string.Join("», «", Parts.Where(p => p.Points == null || p.Unknown > 0).Select(p => p.Name)) + "»."
            : udp!.Replies == 0 ? "Нет ответов по UDP. Голосовая связь может не работать."
            : Paired ? $"Приём {100 * (speed!.DownMbps / original!.DownMbps - 1):+0.#;-0.#;0} % · отклик {speed.PingMs - original.PingMs:+0.#;-0.#;0} мс к замеру без движков."
            : extra >= 50 ? $"При {(report.LoadedUp >= report.LoadedDown ? "отдаче" : "скачивании")} отклик вырос на {extra:0} мс."
            : udp.Replies < udp.Sent ? $"Без ответа остались {udp.Sent - udp.Replies} из {udp.Sent} проб UDP."
            : web < 20 ? "Проверьте ответы сайтов ниже."
            : speed!.PingMs > 100 ? "Высокий отклик без нагрузки."
            : "Все сайты ответили, пропусков UDP нет.";
    }

    internal static ScorePart[] Breakdown(bool paired = false, int? throughput = null, int? latency = null, int? voice = null, int? web = null) =>
    [
        new("Скорость", throughput, 30, paired
            ? "Доля скорости от замера без движков, до 100 % за каждую пробу. Приём даёт до 15 баллов, отдача до 10, один поток до 5."
            : "Приём до 15 баллов за 100 Мбит/с, отдача до 10 за 30 Мбит/с, один поток до 5 за 50 Мбит/с."),
        new("Задержка", latency, 30, paired
            ? "Без нагрузки до 15 баллов, при приёме и отдаче по 7,5. Каждый вес умножаем на 50 / (50 + добавка в мс). Улучшение даёт полный балл."
            : "По 15 баллов за отклик до 30 мс и рост под нагрузкой до 20 мс. При 200 и 220 мс соответственно — ноль."),
        new("Голос и UDP", voice, 20, "До 15 баллов за долю ответов STUN и до 5 за джиттер. При 5 мс и меньше — все 5 баллов, при 40 мс и больше — ноль."),
        new("Сайты", web, 20, "Ответ 2xx даёт полный балл. Перенаправление или проверка на робота — половину. Ошибка или таймаут — ноль.")
    ];
}
