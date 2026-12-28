using System.Globalization;

namespace NetZapret.Proxy;

/// <summary>Исход одной ступени в цепочке прохождения соединения.</summary>
public enum StageTone
{
    /// <summary>Ступень пройдена.</summary>
    Ok,

    /// <summary>Прошла с оговоркой (заморозка в браузере с ECH, 403 без страны, капча, не наш TLS, молчащий QUIC).</summary>
    Warn,

    /// <summary>На этой ступени соединение встало или получило отказ.</summary>
    Bad,

    /// <summary>До этой ступени проверка не дошла или данных не было.</summary>
    Skip,
}

/// <summary>Одна ступень пути соединения: DNS → TCP → TLS → Данные → HTTP (плюс боковые пробы).</summary>
/// <param name="Name">Короткое имя ступени: DNS, TCP, TLS, Данные, HTTP, Порт 80, QUIC.</param>
/// <param name="Tone">Исход ступени.</param>
/// <param name="Short">Краткая подпись внутри капсулы (время, версия TLS, объём, код, причина); может быть пустой при простом успехе.</param>
/// <param name="Detail">Подробность для всплывающей подсказки.</param>
/// <param name="Side">Боковая проба (Порт 80, QUIC): не звено линейной цепочки, рисуется отдельно.</param>
public sealed record ProbeStage(
    string Name,
    StageTone Tone,
    string Short,
    string Detail,
    bool Side = false);

/// <summary>
/// Раскладывает <see cref="TargetReport"/> на понятную цепочку ступеней:
/// DNS → TCP → TLS → Данные → HTTP (и боковые Порт 80 / QUIC).
/// </summary>
/// <remarks>
/// Логика держится в библиотеке, а не в окне, чтобы «Проверка блокировок»
/// и «Сайт не открывается?» показывали один и тот же разбор по одним правилам
/// и его можно было проверять юнит-тестами на всех значениях <see cref="BlockKind"/>.
/// </remarks>
public static class ProbeChain
{
    public static IReadOnlyList<ProbeStage> Of(TargetReport report, DnsResolutionInfo? dnsInfo = null)
    {
        var stages = new List<ProbeStage>(7);

        var dns = DnsStage(report, dnsInfo, out bool dnsFailed, out bool foreignCert);
        stages.Add(dns);

        var tcp = TcpStage(report, dnsFailed, foreignCert, out bool tcpPassed);
        stages.Add(tcp);

        var tls = TlsStage(report, tcpPassed, foreignCert, out bool tlsPassed);
        stages.Add(tls);

        var data = DataStage(report, tlsPassed, out bool dataPassed);
        stages.Add(data);

        stages.Add(HttpStage(report, dataPassed));

        // Порт 80 спрашивается только при упавшем TCP на 443 — чтобы отличить
        // закрытый порт от закрытого маршрута.
        if (report.Http.Detail is not null || report.Http.Ok)
            stages.Add(Port80Stage(report.Http));

        if (report.Quic is { } quic)
            stages.Add(QuicStage(quic, report.QuicBlockedByName));

        return stages;
    }

    private static ProbeStage DnsStage(TargetReport report, DnsResolutionInfo? dnsInfo, out bool failed, out bool foreignCert)
    {
        foreignCert = report.Kind == BlockKind.Dns && report.Spoof.Verdict == DnsVerdict.ForeignCertificate;

        if (report.Kind is BlockKind.Dns or BlockKind.Sinkhole or BlockKind.BrokenCname
            or BlockKind.NoAddress or BlockKind.ForeignFakeIp or BlockKind.RouterFakeIp)
        {
            failed = true;

            var label = report.Kind switch
            {
                BlockKind.Dns when report.Spoof.Spoofed => "подмена",
                BlockKind.Dns => "неверен",
                BlockKind.Sinkhole => "заглушка",
                BlockKind.BrokenCname => "CNAME",
                BlockKind.NoAddress => "нет A",
                BlockKind.ForeignFakeIp => "чужой VPN",
                BlockKind.RouterFakeIp => "роутер",
                _ => "ошибка",
            };

            var detail = report.Spoof.Spoofed && report.Spoof.Detail is { Length: > 0 } spoofDetail
                ? spoofDetail
                : report.Tcp.Detail is { Length: > 0 } tcpDetail
                    ? tcpDetail
                    : report.Describe();

            return new("DNS", StageTone.Bad, label, detail);
        }

        failed = false;

        if (report.Spoof.Spoofed)
        {
            return new("DNS", StageTone.Warn, "подмена",
                report.Spoof.Detail is { Length: > 0 } sd ? sd : "подмена ответа DNS");
        }

        if (report.Tunnelled)
        {
            var detail = report.Addresses.Count > 0
                ? $"подставной адрес {report.Addresses[0]} (через туннель)"
                : "подставной адрес туннеля";
            if (dnsInfo?.RealUpstreamLabel is { Length: > 0 } realUpstream)
                detail += $" · реальный DNS: {realUpstream}";
            return new("DNS", StageTone.Ok, "fakeip", detail);
        }

        var ip = report.Answered ?? report.Addresses.FirstOrDefault();
        var okDetail = ip is not null
            ? report.Addresses.Count > 1
                ? $"адрес {ip} (всего {report.Addresses.Count})"
                : $"адрес {ip}"
            : "адрес получен";

        if (dnsInfo is not null)
        {
            var shortLabel = dnsInfo.ShortLabel;
            var enriched = $"{dnsInfo.ResolverLabel} · {okDetail}";
            return new("DNS", StageTone.Ok, shortLabel, enriched);
        }

        return new("DNS", StageTone.Ok, string.Empty, okDetail);
    }

    private static ProbeStage TcpStage(TargetReport report, bool dnsFailed, bool foreignCert, out bool passed)
    {
        // При отказе DNS (кроме чужого сертификата, где соединение до чужого адреса
        // всё же поднялось) виновата первая ступень, и красный крест на TCP только
        // уводил бы взгляд в сторону от резолвера/hosts.
        if (dnsFailed && !foreignCert)
        {
            passed = false;
            var reason = report.Kind is BlockKind.ForeignFakeIp or BlockKind.RouterFakeIp
                ? "имя разрешилось в чужой подставной адрес 198.18.x"
                : report.Tcp.Detail ?? "до соединения на порт 443 не дошло";
            return new("TCP", StageTone.Skip, "—", reason);
        }

        if (report.Tcp.Ok)
        {
            passed = true;
            var time = report.Tcp.Elapsed > TimeSpan.Zero ? Ms(report.Tcp.Elapsed) : string.Empty;
            var detail = report.Tcp.Elapsed > TimeSpan.Zero
                ? $"порт 443 ответил за {Ms(report.Tcp.Elapsed)}"
                : "порт 443 ответил";

            if (report.Tcp.Silent.Count > 0)
                detail += $" (молчали: {string.Join(", ", report.Tcp.Silent)})";

            return new("TCP", StageTone.Ok, time, detail);
        }

        passed = false;
        if (report.Kind == BlockKind.NotHttps)
        {
            var detail = report.Tcp.Detail is { Length: > 0 } nd ? nd : "порт 443 не отвечает даже через рабочий туннель";
            return new("TCP", StageTone.Warn, "не HTTPS", detail);
        }

        var label = report.Tcp.Reset ? "RST" : "нет";
        var failDetail = report.Tcp.Detail is { Length: > 0 } d ? d : "порт 443 не ответил";
        return new("TCP", StageTone.Bad, label, failDetail);
    }

    private static ProbeStage TlsStage(TargetReport report, bool tcpPassed, bool foreignCert, out bool passed)
    {
        if (!tcpPassed)
        {
            passed = false;
            return new("TLS", StageTone.Skip, "—", "до рукопожатия TLS не дошло");
        }

        if (foreignCert)
        {
            passed = false;
            return new("TLS", StageTone.Bad, "чужой cert",
                report.Spoof.Detail ?? "сертификат выписан на другое имя");
        }

        // При LongHello системное короткое приветствие проходит (Tls.Ok == true),
        // а браузерное с ML-KEM срезают: ступень TLS должна быть красной, иначе
        // цепочка противоречила бы вердикту.
        if (report.Kind == BlockKind.LongHello)
        {
            passed = false;
            return new("TLS", StageTone.Bad, "длинное",
                report.Tls.Detail ?? "режут длинное приветствие браузера");
        }

        if (report.Kind == BlockKind.Handshake)
        {
            passed = false;
            return new("TLS", StageTone.Warn, "не наш",
                report.Tls.Detail ?? "сторона отвергла наше приветствие, но приняла браузерное");
        }

        if (report.Tls.Ok)
        {
            passed = true;
            var version = ShortTlsVersion(report.Version);
            var detail = (report.Version ?? "рукопожатие прошло")
                + (report.Tls.Elapsed > TimeSpan.Zero ? $" за {Ms(report.Tls.Elapsed)}" : string.Empty);
            if (report.CertIssue != CertTrustIssue.None && !string.IsNullOrWhiteSpace(report.CertIssueDetail))
                detail += $"; {report.CertIssueDetail}";
            return new("TLS", StageTone.Ok, version, detail);
        }

        passed = false;

        if (report.Kind == BlockKind.TlsDpi && report.EchHelloAccepted)
        {
            var detail = (report.Tls.Detail is { Length: > 0 } td ? td + "; " : string.Empty)
                + $"с общим именем {report.EchName ?? "ECH"} откроется в браузере";
            return new("TLS", StageTone.Warn, "ECH", detail);
        }

        var label = report.Kind switch
        {
            BlockKind.TlsWhiteOnly => "белый SNI",
            BlockKind.TlsByAddress => "по адресу",
            BlockKind.TunnelFailed => "туннель",
            _ => report.Tls.Reset ? "RST" : "молчит",
        };

        var failDetail = report.Tls.Detail is { Length: > 0 } d ? d : report.Describe();
        return new("TLS", StageTone.Bad, label, failDetail);
    }

    private static ProbeStage DataStage(TargetReport report, bool tlsPassed, out bool passed)
    {
        if (!tlsPassed)
        {
            passed = false;
            return new("Данные", StageTone.Skip, "—", "до передачи данных не дошло");
        }

        if (report.Kind == BlockKind.Stall)
        {
            passed = false;
            var label = report.Data.Received is { } b and > 0 ? FormatBytes(b) : "обрыв";
            return new("Данные", StageTone.Bad, label,
                report.Data.Detail ?? "поток оборвался после рукопожатия");
        }

        if (report.Kind == BlockKind.Throttled)
        {
            passed = true;
            var label = report.Data.TailKbps is { } kbps
                ? string.Format(CultureInfo.InvariantCulture, "{0:0.#} КБ/с", kbps).Replace('.', ',')
                : "медленно";
            return new("Данные", StageTone.Warn, label,
                report.Data.Detail ?? "скорость потока резко упала после 16 КБ");
        }

        if (!report.Data.Ok)
        {
            passed = false;

            if (report.ServerUnresponsive)
            {
                return new("Данные", StageTone.Warn, "молчит",
                    report.Data.Detail ?? "TLS прошёл, но сервер не ответил на HTTP-запрос");
            }

            if (!report.Data.Started && report.Kind == BlockKind.None)
            {
                return new("Данные", StageTone.Skip, "н/с",
                    report.Data.Detail ?? "обмен данными не начался, но рукопожатие прошло");
            }

            var label = report.Kind == BlockKind.TunnelFailed ? "туннель" : "обрыв";
            return new("Данные", StageTone.Bad, label,
                report.Data.Detail ?? "данные не дошли");
        }

        passed = true;
        var size = report.Data.Received is { } bytes and > 0 ? FormatBytes(bytes) : string.Empty;
        var okDetail = report.Data.Detail is { Length: > 0 } dd
            ? dd
            : report.Data.Received is { } r and > 0
                ? $"пришло {FormatBytes(r)}"
                : "данные дошли";
        return new("Данные", StageTone.Ok, size, okDetail);
    }

    private static ProbeStage HttpStage(TargetReport report, bool dataPassed)
    {
        if (!dataPassed)
            return new("HTTP", StageTone.Skip, "—", "ответа сайта не получено");

        if (report.Kind == BlockKind.GeoBlock)
        {
            var code = report.Data.StatusCode is 451 ? "451" : "геоблок";
            return new("HTTP", StageTone.Bad, code,
                report.Data.Detail ?? "сайт отказывает по стране");
        }

        if (report.Kind == BlockKind.Forbidden)
        {
            var code = report.Data.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "403";
            return new("HTTP", StageTone.Warn, code,
                report.Data.Detail ?? "сайт ответил 403 и причину не назвал");
        }

        if (report.BehindBotWall)
        {
            return new("HTTP", StageTone.Warn, "капча",
                report.Data.Detail ?? "вместо страницы пришла проверка на робота");
        }

        if (report.ServerUnresponsive)
        {
            var code = report.Data.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? "5xx";
            return new("HTTP", StageTone.Warn, code,
                report.Data.Detail ?? $"сервер сайта ответил ошибкой {code}");
        }

        var okCode = report.Data.StatusCode?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        var okDetail = report.Data.StatusCode is { } sc
            ? $"сайт ответил HTTP {sc}"
            : report.Data.Detail ?? "сайт ответил";
        return new("HTTP", StageTone.Ok, okCode, okDetail);
    }

    private static ProbeStage Port80Stage(ProbeOutcome http)
    {
        if (http.HttpRedirectTarget is { Length: > 0 } target)
        {
            var detail = $"порт 80 перенаправляет на чужой адрес ({target}) — похоже на заглушку провайдера";
            return new("Порт 80", StageTone.Bad, "редирект", detail, Side: true);
        }

        if (http.Ok)
        {
            var time = http.Elapsed > TimeSpan.Zero ? Ms(http.Elapsed) : string.Empty;
            var detail = http.Elapsed > TimeSpan.Zero
                ? $"порт 80 отвечает за {Ms(http.Elapsed)}"
                : "порт 80 отвечает";
            return new("Порт 80", StageTone.Ok, time, detail, Side: true);
        }

        return new("Порт 80", StageTone.Bad, http.Describe(),
            http.Detail ?? "порт 80 не отвечает", Side: true);
    }

    private static ProbeStage QuicStage(ProbeOutcome quic, bool? blockedByName = null)
    {
        if (quic.Ok)
        {
            var time = quic.Elapsed > TimeSpan.Zero ? Ms(quic.Elapsed) : string.Empty;
            var detail = quic.Elapsed > TimeSpan.Zero
                ? $"рукопожатие QUIC (HTTP/3) за {Ms(quic.Elapsed)}"
                : "рукопожатие QUIC (HTTP/3) прошло";
            return new("QUIC", StageTone.Ok, time, detail, Side: true);
        }

        var label = blockedByName switch
        {
            true => "по имени",
            false => "нет на узле",
            null => "молчит",
        };

        return new("QUIC", StageTone.Warn, label,
            quic.Detail ?? "сайт объявил HTTP/3, но QUIC не отвечает", Side: true);
    }

    private static string ShortTlsVersion(string? version) => version switch
    {
        null or "" => string.Empty,
        "TLS 1.3" => "1.3",
        "TLS 1.2" => "1.2",
        "TLS 1.1" => "1.1",
        _ => version,
    };

    private static string Ms(TimeSpan elapsed) =>
        elapsed.TotalSeconds >= 1
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.0} с", elapsed.TotalSeconds).Replace('.', ',')
            : string.Format(CultureInfo.InvariantCulture, "{0:0} мс", elapsed.TotalMilliseconds);

    private static string FormatBytes(int bytes) =>
        bytes >= 1024
            ? string.Format(CultureInfo.InvariantCulture, "{0:0.#} КБ", bytes / 1024.0).Replace('.', ',')
            : string.Format(CultureInfo.InvariantCulture, "{0} Б", bytes);
}
