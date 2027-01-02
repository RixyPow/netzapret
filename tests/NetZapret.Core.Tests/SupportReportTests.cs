using System.IO.Compression;
using System.Text;
using NetZapret.Proxy;
using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Отчёт для разбора уходит в общий чат — секретов в нём быть не должно.
/// </summary>
public sealed class SupportReportTests : IDisposable
{
    // Выдуманные: настоящей ссылке в тестах не место (CLAUDE.md).
    private const string Subscription = "https://panel.example.net/sub/Zx9TOKENqQ7-abc?flag=1";
    private const string Vless = "vless://0b3e6d2c-1111-4a2b-9c3d-123456789abc@203.0.113.9:443?security=reality&pbk=KEY#Швеция";
    private const string BookOnly = "https://sub2.example.org/api/BOOKTOKEN";
    private const string Uuid ="0b3e6d2c-2222-4a2b-9c3d-123456789abc";

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"netzapret-report-{Guid.NewGuid():N}");

    public SupportReportTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "runtime"));
        Directory.CreateDirectory(Path.Combine(_root, "config"));
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public void NoSecretLeavesInTheArchive()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        File.WriteAllText(Path.Combine(_root, "runtime", "supervisor.log"),
            $"[19:28:01] подписка: «vpn» не прочиталась, ссылка {Subscription}\n"
            + $"сервер {Vless}\n"
            + $"id {Uuid}\n"
            + $"путь {profile}\\Projects\\netzapret\\runtime\n");

        File.WriteAllText(Path.Combine(_root, "runtime", "sing-box.log"),
            "\u001b[31mERROR\u001b[0m dial: {\"password\": \"hunter2\", \"private_key\": \"AAAA\"}\n");

        File.WriteAllText(Path.Combine(_root, "config", "netzapret.json"),
            $"{{ \"SubscriptionUrl\": \"{Subscription}\", \"DnsVia\": \"Tunnel\" }}");

        File.WriteAllText(Path.Combine(_root, "config", "rules.user.yaml"),
            "rules:\n  - match: domain\n    value: \"*.example.org\"\n    mode: proxy\n");

        // Вторая подписка — только в книге: отчёт обязан найти её сам.
        File.WriteAllText(Path.Combine(_root, "config", "subscriptions.json"),
            $"{{ \"Entries\": [ {{ \"Name\": \"вторая\", \"Url\": \"{BookOnly}\" }} ] }}");
        File.AppendAllText(Path.Combine(_root, "runtime", "supervisor.log"), $"вторая: {BookOnly}\n");

        // Две проверки блокировок: в отчёт идёт свежая, и о ней сказано в сводке.
        Directory.CreateDirectory(Path.Combine(_root, "reports"));
        var old = Path.Combine(_root, "reports", "blockcheck-2026-09-20-1000.txt");
        File.WriteAllText(old, "старая проверка");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-5));
        File.WriteAllText(Path.Combine(_root, "reports", "blockcheck-2026-09-25-2327.txt"),
            $"Проверка блокировок\nyoutube.com ок\nссылка {Subscription}\n"
            + "Выход: 203.0.113.77, RU — мимо туннеля\n");

        var result = SupportReport.Create("0.8.3 (1)", root: _root);
        var text = ReadAll(result.Path);

        // Имена внутри архива — латиницей: русские у части распаковщиков
        // превращаются в кракозябры.
        using (var archive = ZipFile.OpenRead(result.Path))
            Assert.All(archive.Entries, e => Assert.True(e.FullName.All(char.IsAscii), $"не латиницей: {e.FullName}"));

        Assert.DoesNotContain("Zx9TOKEN", text);
        Assert.DoesNotContain("BOOKTOKEN", text);
        Assert.DoesNotContain("sub2.example.org", text);
        Assert.Contains("Подписок: 1", text);
        Assert.DoesNotContain("panel.example.net/sub", text);
        Assert.DoesNotContain("security=reality", text);
        Assert.DoesNotContain(Uuid, text);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("AAAA", text);
        Assert.DoesNotContain("\u001b[", text);

        // Выход мимо туннеля — домашний адрес человека (отчёт владельца 06.10).
        Assert.DoesNotContain("203.0.113.77", text);
        Assert.Contains("Выход: <адрес скрыт>, RU — мимо туннеля", text);

        if (profile.Length > 0)
            Assert.DoesNotContain(profile, text, StringComparison.OrdinalIgnoreCase);

        // А нужное для разбора — на месте.
        Assert.Contains("не прочиталась", text);
        Assert.Contains("DNS: 8.8.4.4, через туннель", text);
        Assert.Contains("*.example.org", text);
        Assert.Contains("ERROR", text);
        Assert.Contains("youtube.com ок", text);
        Assert.DoesNotContain("старая проверка", text);
        Assert.Contains("Проверка блокировок: blockcheck-2026-09-25-2327.txt", text);
    }

    /// <summary>
    /// Замеры скорости — в отчёте (владелец 30.09: «есть ли последние результаты
    /// проверки в отчёте?»): свежий замер каждого пути в сводке, все — в speed.txt.
    /// </summary>
    [Fact]
    public void SpeedMeasurementsAreInTheReport()
    {
        var history = Path.Combine(_root, "runtime", "speed-history.json");
        var noon = new DateTimeOffset(2026, 9, 30, 12, 53, 0, DateTimeOffset.Now.Offset);

        SpeedHistory.Add(new SpeedEntry
        {
            At = noon, Tunnel = true, Exit = "Эстония — TLS XHTTP",
            DownMbps = 156.2, UpMbps = 48.2, PingMs = 37, Country = "EE", Node = "ARN", Bytes = 217L * 1024 * 1024,
        }, history);

        SpeedHistory.Add(new SpeedEntry
        {
            At = noon.AddMinutes(1), Tunnel = false,
            DownMbps = 354.7, UpMbps = 341.6, PingMs = 8, Country = "RU", Node = "DME",
        }, history);

        var result = SupportReport.Create("0.10.0 (4)", root: _root);

        Assert.Contains("speed.txt", result.Files);

        using var archive = ZipFile.OpenRead(result.Path);

        var summary = Read(archive, "summary.txt");
        var speed = Read(archive, "speed.txt");

        Assert.Contains("Замер скорости напрямую, 30.09.2026 12:54: скачивание 355 Мбит/с", summary);
        Assert.Contains("Замер скорости через туннель, 30.09.2026 12:53: скачивание 156 Мбит/с", summary);

        Assert.Contains("через туннель", speed);
        Assert.Contains("сервер Эстония — TLS XHTTP; страна выхода EE, узел Cloudflare ARN; ушло 217 МБ", speed);

        // Свежий — первым.
        Assert.True(speed.IndexOf("12:54", StringComparison.Ordinal) < speed.IndexOf("12:53", StringComparison.Ordinal));

        static string Read(ZipArchive archive, string name)
        {
            using var reader = new StreamReader(archive.GetEntry(name)!.Open());
            return reader.ReadToEnd();
        }
    }

    /// <summary>
    /// Наблюдение — в отчёте сводкой по программам и журналом целиком
    /// (владелец 10.10); без журнала сводка говорит, что не включали.
    /// </summary>
    [Fact]
    public void TheWatchJournalAndItsSummaryAreInTheReport()
    {
        var without = SupportReport.Create("0.14.5 (3)", root: _root);

        Assert.Contains("watch-summary.txt", without.Files);
        Assert.DoesNotContain("watch.log", without.Files);
        Assert.Contains("не включали", ReadAll(without.Path));

        var entry = Core.Connections.WatchEntry.From(
            new Core.Connections.ConnectionEvent
            {
                Timestamp = DateTimeOffset.Now,
                Protocol = Core.Connections.ProtocolKind.Tcp,
                RemoteAddress = System.Net.IPAddress.Parse("142.250.74.46"),
                RemotePort = 443,
                ExecutablePath = @"C:\Program Files\chrome.exe",
                Hostname = "youtube.com",
            },
            new Core.Rules.RuleDecision { Mode = Core.Rules.RoutingMode.Desync, Reason = "youtube" });

        File.WriteAllLines(Path.Combine(_root, "runtime", "watch.log"),
        [
            Core.Connections.WatchEntry.Session(DateTimeOffset.Now, Core.Connections.WatchEntry.Started + ": режим «Гибрид»"),
            entry.ToLine(),
        ]);

        var with = SupportReport.Create("0.14.5 (3)", root: _root, directory: Path.Combine(_root, "second"));

        Assert.Contains("watch.log", with.Files);

        var text = ReadAll(with.Path);

        Assert.Contains("youtube.com:443", text);
        Assert.Matches(@"chrome\.exe\s+1\s+0\s+1", text);
    }

    [Fact]
    public void WithoutMeasurementsTheReportSaysSo()
    {
        var result = SupportReport.Create("0.10.0 (4)", root: _root);

        Assert.DoesNotContain("speed.txt", result.Files);
        Assert.Contains("Замер скорости: не проводился", ReadAll(result.Path));
    }

    /// <summary>
    /// Сторож серверов и прошлое поколение журналов — в отчёте (владелец 06.10:
    /// «всё, что может помочь в диагностике»); прочитанное с машины — только по просьбе.
    /// </summary>
    [Fact]
    public void ServersAndThePreviousLogGenerationAreInTheReport()
    {
        var now = new DateTimeOffset(2026, 10, 6, 21, 31, 22, DateTimeOffset.Now.Offset);

        File.WriteAllText(Path.Combine(_root, "runtime", "server-health.json"), $$"""
            [
              { "Tag": "Бельгия", "Success": true, "LatencyMs": 183, "CheckedAt": "{{now:O}}",
                "Failures": 0, "Recent": [true, true, false, true] },
              { "Tag": "Эстония", "Success": false, "CheckedAt": "{{now.AddMinutes(-2):O}}",
                "Failures": 2, "Recent": [true, false, false, false, true, false] },
              { "Tag": "Россия", "Success": false, "CheckedAt": "{{now.AddMinutes(-3):O}}",
                "Failures": 5, "Recent": [false, false, false, false, false] }
            ]
            """);

        ExitHistory.Note("Бельгия", now, Path.Combine(_root, "runtime", "exit-history.json"));

        File.WriteAllText(Path.Combine(_root, "runtime", "sing-box.log"), "свежий запуск\n");
        File.WriteAllText(Path.Combine(_root, "runtime", "sing-box.log.1"), "первая ошибка прошлого запуска\n");

        var result = SupportReport.Create("0.13.1 (3)", root: _root);

        Assert.Contains("servers.txt", result.Files);
        Assert.Contains("sing-box.1.log", result.Files);

        // Читается с машины, а не из корня — без просьбы этого нет.
        Assert.DoesNotContain("doctor.txt", result.Files);
        Assert.DoesNotContain("voice.txt", result.Files);
        Assert.DoesNotContain("hosts.txt", result.Files);

        var text = ReadAll(result.Path);

        Assert.Contains("Бельгия: ответил за 183 мс, 06.10 21:31:22; ++−+", text);
        Assert.Contains("Эстония: не ответил", text);
        Assert.Contains("промахов подряд 2; мигающий", text);

        // Молчащий совсем — не «мигающий», хоть сторож и отбирает их одинаково.
        Assert.Contains("−−−−−; промахов подряд 5", text);
        Assert.DoesNotContain("промахов подряд 5; мигающий", text);
        Assert.Contains("06.10 21:31:22  Бельгия", text);
        Assert.Contains("первая ошибка прошлого запуска", text);
    }

    /// <summary>
    /// Журнал неудачной проверки сервера — в отчёте, а её конфиг с ключами — нет
    /// (№40, 28.10: молчание AmneziaWG было видно только в журнале пробы).
    /// </summary>
    [Fact]
    public void ProbeLogsAreInTheReportButProbeConfigsAreNot()
    {
        var probes = Path.Combine(_root, "runtime", "probe");
        Directory.CreateDirectory(probes);

        File.WriteAllText(Path.Combine(probes, "probe-AWG.log"),
            "DEBUG endpoint/wireguard[probe-out]: handshake did not complete after 5 seconds, retrying (try 2)\n");
        File.WriteAllText(Path.Combine(probes, "probe-AWG.json"), $"{{\"private_key\": \"{Uuid}\"}}");

        var result = SupportReport.Create("1.2.0 (1)", root: _root);

        Assert.Contains("probe/probe-AWG.log", result.Files);
        Assert.DoesNotContain(result.Files, f => f.Contains("probe-AWG.json", StringComparison.Ordinal));

        var text = ReadAll(result.Path);

        Assert.Contains("handshake did not complete", text);
        Assert.DoesNotContain(Uuid, text);
    }

    /// <summary>Из hosts — строки с адресами и наш блок, без пояснений Microsoft.</summary>
    [Fact]
    public void TheHostsExcerptKeepsPinsAndOurBlock()
    {
        var hosts = string.Join("\r\n",
            "# Copyright (c) 1993-2009 Microsoft Corp.",
            "#\t127.0.0.1       localhost",
            "",
            "149.154.167.220 web.telegram.org",
            HostsEditor.BlockBegin,
            $"57.144.218.34 instagram.com # {HostsEditor.DesyncMark}",
            HostsEditor.BlockEnd);

        var excerpt = SupportReport.HostsExcerpt(hosts);

        Assert.Contains("Строк с адресами: 2", excerpt);
        Assert.Contains("149.154.167.220 web.telegram.org", excerpt);
        Assert.Contains($"57.144.218.34 instagram.com # {HostsEditor.DesyncMark}", excerpt);
        Assert.Contains(HostsEditor.BlockBegin + "\n", excerpt);
        Assert.DoesNotContain("Copyright", excerpt);
        Assert.DoesNotContain("localhost", excerpt);
    }

    /// <summary>Проверки «Диагностики» текстом: итог первым, поломка видна словом.</summary>
    [Fact]
    public void DoctorTextStartsWithTheVerdict()
    {
        var text = Doctor.Describe(
        [
            new("Десинк", [new("winws2.exe на месте.", DoctorLevel.Ok)]),
            new("Браузеры и сертификаты", [new("Chrome резолвит имена сам.", DoctorLevel.Warn)]),
            new("Супервизор", [new("sing-box: процесс умер.", DoctorLevel.Bad)]),
        ]);

        Assert.StartsWith("Проверок 3: поломок 1, оговорок 1.", text);
        Assert.Contains("  [ок] winws2.exe на месте.", text);
        Assert.Contains("  [оговорка] Chrome резолвит имена сам.", text);
        Assert.Contains("  [ПОЛОМКА] sing-box: процесс умер.", text);
    }

    [Fact]
    public void ALinkKeepsItsHostButNotItsPath()
    {
        var redacted = SupportReport.Redact(
            "fetch https://api.github.com/repos/x/y/releases?page=2 failed", []);

        Assert.Contains("https://api.github.com/…", redacted);
        Assert.DoesNotContain("releases", redacted);
    }

    /// <summary>
    /// Имя пользователя в путях скрыто, как бы движок их ни писал.
    /// </summary>
    /// <remarks>
    /// winws2 под Cygwin пишет <c>/cygdrive/c/Users/имя/…</c>, родная сборка
    /// (с 07.10) — <c>C:/Users/имя/…</c>: прямыми слэшами, как мы их ей и даём
    /// (<c>WinwsCommandLine.Forward</c>). Второе до 07.10 не скрывалось.
    /// </remarks>
    [Fact]
    public void TheProfileIsHiddenInEverySpelling()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile))
            return;

        var forward = profile.Replace('\\', '/');
        var lines = new List<string>
        {
            $"Loading hostlist {profile}\\nz\\runtime\\desync-keep.txt",
            $"Loading hostlist {forward}/nz/runtime/desync-keep.txt",
        };

        // Вариант /cygdrive/<диск>/... существует только для Windows-путей с буквой диска.
        if (profile.Length >= 3 && profile[1] == ':')
        {
            var cygwin = "/cygdrive/" + char.ToLowerInvariant(profile[0]) + profile[2..].Replace('\\', '/');
            lines.Add($"Loading hostlist {cygwin}/nz/runtime/desync-keep.txt");
        }

        var log = string.Join('\n', lines);

        var redacted = SupportReport.Redact(log, []);
        var user = Path.GetFileName(profile);

        Assert.DoesNotContain(user, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(lines.Count, redacted.Split("%USERPROFILE%").Length - 1);
    }

    /// <summary>
    /// Дамп WireGuard в журнале движка: ключи скрыты, структура для разбора — на месте.
    /// </summary>
    /// <remarks>
    /// Вид — с настоящего отказа sing-box 2.7.3 (05.11, AmneziaWG 3 с малым S3);
    /// ключи здесь выдуманные. preshared_key и header_protection_key прежде уходили в отчёт.
    /// </remarks>
    [Fact]
    public void AWireGuardDumpKeepsItsShapeButNotItsKeys()
    {
        var keys = Enumerable.Range(1, 4).Select(i => new string((char)('a' + i), 64)).ToArray();
        var log = string.Join('\n',
            "FATAL[0000] start service: start outbound: start endpoint/wireguard[wg]: setup wireguard: ",
            $"private_key={keys[0]}",
            "jc=4",
            "s3=5",
            "h1=1",
            "i1=<b 0xc700>",
            $"header_protection_key={keys[1]}",
            $"public_key={keys[2]}",
            "endpoint=203.0.113.7:51820",
            $"preshared_key={keys[3]}",
            "allowed_ip=0.0.0.0/0: IPC error -22: failed to merge with device: S3 must be more then 12 to use headerProtection",
            $"PresharedKey = {keys[3]}");

        var redacted = SupportReport.Redact(log, []);

        foreach (var key in keys)
            Assert.DoesNotContain(key, redacted);

        foreach (var shape in new[]
        {
            "private_key=", "header_protection_key=", "public_key=", "preshared_key=", "PresharedKey = ",
            "jc=4", "s3=5", "i1=<b 0xc700>", "endpoint=203.0.113.7:51820", "S3 must be more then 12",
        })
        {
            Assert.Contains(shape, redacted);
        }
    }

    [Fact]
    public void ExcerptForLogKeepsHeadLatestLaunchAndTail()
    {
        var lines = Enumerable.Range(1, 2000).Select(i => $"строка {i}").ToArray();
        lines[899] = $"{SupervisedService.LaunchMarker}winws2 (PID 42, 2026-12-03 02:00:00) ===";
        lines[904] = "первая ошибка текущего запуска";

        var excerpt = SupportReport.ExcerptForLog(string.Join('\n', lines), head: 10, launch: 20, tail: 30);

        Assert.Contains("строка 1\n", excerpt);
        Assert.Contains(SupervisedService.LaunchMarker + "winws2", excerpt);
        Assert.Contains("первая ошибка текущего запуска", excerpt);
        Assert.Contains("строка 2000", excerpt);
        Assert.DoesNotContain("строка 500\n", excerpt);
        Assert.DoesNotContain("строка 1500\n", excerpt);

        // Когда старт последнего запуска близко к хвосту — строки не дублируются.
        var nearTail = Enumerable.Range(1, 500).Select(i => $"строка {i}").ToArray();
        nearTail[465] = $"{SupervisedService.LaunchMarker}sing-box (PID 99, 2026-12-03 02:10:00) ===";
        var merged = SupportReport.ExcerptForLog(string.Join('\n', nearTail), head: 10, launch: 20, tail: 30);

        Assert.Contains("строка 470", merged);
        Assert.Equal(1, merged.Split("строка 471").Length - 1);
    }

    [Fact]
    public void NewDiagnosticFilesAreInTheReportAndSanitized()
    {
        Directory.CreateDirectory(Path.Combine(_root, "logs"));
        File.WriteAllText(Path.Combine(_root, "logs", "gui.log"),
            $"2026-12-03 01:00:00  InvalidOperationException: gui boom {Uuid}\n");

        File.WriteAllText(Path.Combine(_root, "runtime", "dnscrypt-proxy.log"), "dnscrypt listening on 127.0.0.1:53530\n");
        File.WriteAllText(Path.Combine(_root, "runtime", "dnscrypt-proxy.log.1"), "dnscrypt old generation\n");
        File.WriteAllText(Path.Combine(_root, "runtime", "tg-proxy-tune.json"), """{"Direct":true,"DirectMs":120}""");
        File.WriteAllText(Path.Combine(_root, "runtime", "tg-ws-proxy-state.json"), $$"""
            {
              "SupervisorProcessId": 999999,
              "StartedAt": "2026-12-03T01:00:00+03:00",
              "UpdatedAt": "2026-12-03T01:05:00+03:00",
              "Services": [
                { "Name": "tg-ws-proxy", "Health": 1, "RestartCount": 2 }
              ]
            }
            """);
        File.WriteAllText(Path.Combine(_root, "runtime", "desync-own.json"), """[{"Name":"pass"}]""");
        File.WriteAllText(Path.Combine(_root, "runtime", "desync-apps.json"), """{"DirectAppListPath":"direct.txt"}""");
        var desyncAppsDir = Path.Combine(_root, "runtime", "desync-apps");
        Directory.CreateDirectory(desyncAppsDir);
        File.WriteAllText(Path.Combine(desyncAppsDir, "direct.txt"), "KLETKA.exe\n");
        File.WriteAllText(Path.Combine(_root, "runtime", "desync-ipset-off.txt"), "photon-network.txt\n");
        File.WriteAllText(Path.Combine(_root, "runtime", "desync-udp-off.txt"), "43.229.64.0/22\n");
        File.WriteAllText(Path.Combine(_root, "runtime", "winws2-args.txt"), "Пресет: Test\n--wf-tcp-out=80,443\n");
        File.WriteAllText(Path.Combine(_root, "runtime", "resolver-verdicts.json"), """{"8.8.4.4":{"Kind":"UdpSpoofed"}}""");
        File.WriteAllText(Path.Combine(_root, "runtime", "dns-provider-addresses.json"), """{"dns.comss.one":{"Address":"45.8.146.108"}}""");
        File.WriteAllText(Path.Combine(_root, "runtime", "pin-suspects.json"), """["31.58.216.201"]""");
        File.WriteAllText(Path.Combine(_root, "runtime", "singbox.json.router-dns-state.json"), """{"RequestedRouterAddress":null}""");

        var reach = Path.Combine(_root, "runtime", "reach");
        Directory.CreateDirectory(reach);
        File.WriteAllText(Path.Combine(reach, "reach-19001.log"), "WARN reach timeout\n");
        File.WriteAllText(Path.Combine(reach, "reach-19001.json"), $"{{\"private_key\": \"{Uuid}\"}}");

        // Свой DNS: нестандартный путь DoH (как NextDNS/ControlD ID) обязан быть скрыт.
        File.WriteAllText(Path.Combine(_root, "config", "dns.user.json"), """
            [
              { "name": "NextPrivate", "address": "45.90.28.0", "dohName": "dns.nextdns.io", "dohPath": "/SecretProfile99" },
              { "name": "Standard", "address": "9.9.9.9", "dohName": "dns.quad9.net", "dohPath": "/dns-query" }
            ]
            """);

        var result = SupportReport.Create("1.7.0 (1)", root: _root);
        var text = ReadAll(result.Path);

        foreach (var expected in new[]
        {
            "gui.log", "dnscrypt-proxy.log", "dnscrypt-proxy.1.log",
            "tg-ws-proxy-state.json", "tg-proxy-tune.json",
            "desync-own.json", "desync-apps.json", "desync-apps/direct.txt",
            "desync-ipset-off.txt", "desync-udp-off.txt", "winws2-args.txt",
            "resolver-verdicts.json", "dns-provider-addresses.json", "pin-suspects.json", "router-dns-state.json",
            "reach/reach-19001.log", "dns-user.txt",
        })
        {
            Assert.Contains(expected, result.Files);
        }

        Assert.DoesNotContain(result.Files, f => f.Contains("reach-19001.json", StringComparison.Ordinal));
        Assert.DoesNotContain(Uuid, text);
        Assert.DoesNotContain("SecretProfile99", text);
        Assert.Contains("gui boom", text);
        Assert.Contains("dnscrypt listening", text);
        Assert.Contains("Прокси Telegram (отдельно)", text);
        Assert.Contains("NextPrivate: 45.90.28.0 · DoH dns.nextdns.io/<скрыт>", text);
        Assert.Contains("Standard: 9.9.9.9 · DoH dns.quad9.net/dns-query", text);
    }

    [Fact]
    public void SingBoxSummaryShowsPortsAndStalenessWithoutLeakingSecrets()
    {
        var configPath = Path.Combine(_root, "runtime", "singbox.json");
        var settingsPath = Path.Combine(_root, "config", "netzapret.json");

        File.WriteAllText(configPath, $$"""
            {
              "experimental": {
                "clash_api": { "external_controller": "127.0.0.1:9091", "secret": "SUPER_CLASH_SECRET", "default_mode": "rule" }
              },
              "inbounds": [
                { "type": "tun", "tag": "tun-in", "interface_name": "sing-tun", "mtu": 1400, "auto_route": true, "stack": "system" },
                { "type": "socks", "tag": "health-in", "listen": "127.0.0.1", "listen_port": 18081, "users": [{ "username": "u", "password": "HEALTH_PASSWORD" }] }
              ],
              "outbounds": [
                { "type": "vless", "tag": "secret-node", "server": "198.51.100.77", "uuid": "{{Uuid}}" },
                { "type": "direct", "tag": "direct" }
              ],
              "endpoints": [
                { "type": "wireguard", "tag": "wg-node", "private_key": "WG_PRIVATE_SECRET" }
              ],
              "route": {
                "final": "direct",
                "auto_detect_interface": true,
                "rules": [{ "action": "sniff" }, { "outbound": "direct" }]
              }
            }
            """);
        File.WriteAllText(settingsPath, """{"DnsVia":"Auto"}""");
        File.SetLastWriteTime(configPath, DateTime.Now.AddMinutes(-10));
        File.SetLastWriteTime(settingsPath, DateTime.Now);

        var result = SupportReport.Create("1.7.0 (1)", root: _root);
        var text = ReadAll(result.Path);

        Assert.Contains("Clash API: 127.0.0.1:9091, default_mode=rule", text);
        Assert.Contains("tun(sing-tun, mtu=1400, auto_route, system)", text);
        Assert.Contains("socks[health-in] 127.0.0.1:18081", text);
        Assert.Contains("Выходы по типам:", text);
        Assert.Contains("Маршруты: правил 2, final=direct, auto_detect_interface=да", text);
        Assert.Contains("настройки менялись позже", text);

        // Ни ключей, ни паролей, ни адреса сервера из singbox.json в отчёте нет.
        Assert.DoesNotContain("SUPER_CLASH_SECRET", text);
        Assert.DoesNotContain("HEALTH_PASSWORD", text);
        Assert.DoesNotContain("WG_PRIVATE_SECRET", text);
        Assert.DoesNotContain("198.51.100.77", text);
        Assert.DoesNotContain(Uuid, text);
    }

    [Fact]
    public void WinwsArgsSnapshotHidesServerIpsAndProxyCredentialsAreStripped()
    {
        var serverV4 = System.Net.IPAddress.Parse("198.51.100.42");
        var serverV6 = System.Net.IPAddress.Parse("2001:db8::99");
        var args = new[]
        {
            "--wf-tcp-out=80,443",
            "--wf-raw-filter=(ip.DstAddr=198.51.100.42 or ipv6.DstAddr=2001:db8::99 or ip.DstAddr=172.19.0.1 ? false : true)",
            "--lua-desync=fake:blob=fake_default_tls",
        };

        var snapshot = NetZapret.Zapret.WinwsCommandLine.FormatArgsSnapshot("Universal V13", args, [serverV4, serverV6]);

        Assert.Contains("Пресет: Universal V13", snapshot);
        Assert.Contains("--wf-tcp-out=80,443", snapshot);
        Assert.Contains("172.19.0.1", snapshot);
        Assert.Contains("<server-ip>", snapshot);
        Assert.DoesNotContain("198.51.100.42", snapshot);
        Assert.DoesNotContain("2001:db8::99", snapshot);

        var cleaned = NetworkSnapshot.StripProxyCredentials("http=alice:secret123@127.0.0.1:8080;https=bob:pw@127.0.0.1:8443");
        Assert.DoesNotContain("secret123", cleaned);
        Assert.DoesNotContain("bob:pw", cleaned);
        Assert.Contains("http=<учётка скрыта>@127.0.0.1:8080;https=<учётка скрыта>@127.0.0.1:8443", cleaned);
    }

    /// <summary>
    /// Коды ошибок из состояния служб и исторических журналов попадают в errors.txt и summary.txt
    /// даже после восстановления движков, а обычные сетевые ERROR в sing-box не создают шума.
    /// </summary>
    [Fact]
    public void ReportIncludesErrorCodesFromStateAndLogsAndRedactsSecrets()
    {
        var state = new SupervisorState
        {
            SupervisorProcessId = Environment.ProcessId,
            StartedAt = DateTimeOffset.Now,
            Services =
            [
                new ServiceState
                {
                    Name = "winws2",
                    Health = ServiceHealth.Faulted,
                    LastErrorCode = "NZ-WD-WFP-INUSE",
                    LastExitCode = NetZapret.Zapret.WinDivertDriver.FilterInUse,
                    LastError = "процесс завершился с кодом -2144206838: windivert: error opening filter",
                },
                new ServiceState
                {
                    Name = "sing-box",
                    Health = ServiceHealth.Healthy,
                },
            ],
        };
        state.Save(Path.Combine(_root, "runtime", "supervisor.state.json"));

        File.WriteAllText(Path.Combine(_root, "runtime", "sing-box.log"),
            "ERROR[0012] connection: dial tcp 1.2.3.4:443: i/o timeout\n"
            + $"FATAL[0015] start service: configure tun interface: The driver could not be loaded because a previous version of the driver is still in memory. {Subscription}\n");

        File.WriteAllText(Path.Combine(_root, "runtime", "winws2.log"),
            "windivert: error opening filter: The system cannot find the file specified.\n"
            + "windivert: error opening filter: There are no more endpoints available from the endpoint mapper.\n");

        File.WriteAllText(Path.Combine(_root, "runtime", "update.log"),
            $"{DateTime.Now:yyyy/MM/dd HH:mm:ss} ERROR 32 (0x00000020) Copying File engines\\zapret\\exe\\Monkey64.sys\n");

        File.WriteAllText(Path.Combine(_root, "runtime", "tg-ws-proxy.log"),
            "Error: failed to bind 127.0.0.1:1443 (os error 10048)\n");

        File.WriteAllText(Path.Combine(_root, "config", "netzapret.json"),
            $"{{ \"SubscriptionUrl\": \"{Subscription}\" }}");

        var result = SupportReport.Create("1.7.2 (1)", root: _root);

        Assert.Contains("errors.txt", result.Files);

        using var archive = ZipFile.OpenRead(result.Path);
        using var summaryReader = new StreamReader(archive.GetEntry("summary.txt")!.Open(), Encoding.UTF8);
        using var errorsReader = new StreamReader(archive.GetEntry("errors.txt")!.Open(), Encoding.UTF8);

        var summary = summaryReader.ReadToEnd();
        var errors = errorsReader.ReadToEnd();

        Assert.Contains("код ошибки: NZ-WD-WFP-INUSE (выход -2144206838 (0x8032000A))", summary);
        Assert.Contains("Коды ошибок в отчёте", summary);
        Assert.Contains("[NZ-SB-WINTUN-MEM]", summary);
        Assert.Contains("[NZ-WD-002]", summary);
        Assert.Contains("[NZ-WD-1753]", summary);
        Assert.Contains("[NZ-UPD-LOCKED]", summary);
        Assert.Contains("[NZ-PORT-INUSE]", summary);

        Assert.Contains("[NZ-WD-WFP-INUSE]", errors);
        Assert.Contains("[NZ-SB-WINTUN-MEM]", errors);
        Assert.Contains("[NZ-WD-002]", errors);
        Assert.Contains("[NZ-WD-1753]", errors);
        Assert.Contains("[NZ-UPD-LOCKED]", errors);
        Assert.Contains("[NZ-PORT-INUSE]", errors);
        Assert.DoesNotContain("i/o timeout", errors);
        Assert.DoesNotContain("Zx9TOKEN", errors);
        Assert.DoesNotContain("Zx9TOKEN", summary);
    }

    [Fact]
    public void CleanReportStillWritesErrorsTxtWithoutNoise()
    {
        File.WriteAllText(Path.Combine(_root, "runtime", "winws2.log"), "windivert initialized. capture is started.\n");
        File.WriteAllText(Path.Combine(_root, "runtime", "sing-box.log"), "INFO[0001] sing-box started\n");

        var result = SupportReport.Create("1.7.2 (1)", root: _root);

        Assert.Contains("errors.txt", result.Files);

        using var archive = ZipFile.OpenRead(result.Path);
        using var summaryReader = new StreamReader(archive.GetEntry("summary.txt")!.Open(), Encoding.UTF8);
        using var errorsReader = new StreamReader(archive.GetEntry("errors.txt")!.Open(), Encoding.UTF8);

        var summary = summaryReader.ReadToEnd();
        var errors = errorsReader.ReadToEnd();

        Assert.DoesNotContain("Коды ошибок в отчёте", summary);
        Assert.Contains("Известных кодов ошибок в состоянии движков и журналах не найдено.", errors);
    }

    /// <summary>
    /// JSON-экранированные пути вида <c>C:\\Users\\имя\\...</c> (например в desync-own.json)
    /// тоже заменяются на <c>%USERPROFILE%</c> (отчёт NZ-14CDF2, 12.12).
    /// </summary>
    [Fact]
    public void RedactMasksJsonEscapedUserProfilePath()
    {
        var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(profile))
            return;

        var escaped = profile.Replace("\\", "\\\\");
        var json = $$"""[{"Name":"pass","HostListPath":"{{escaped}}\\Desktop\\NetZapret\\runtime\\desync\\pass.txt"}]""";

        var redacted = SupportReport.Redact(json, []);

        Assert.DoesNotContain(escaped, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(profile, redacted, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("%USERPROFILE%\\\\Desktop\\\\NetZapret", redacted);
    }

    [Fact]
    public void WinwsOptimizerReportAndSummaryAppearInArchive()
    {
        var reportText = NetZapret.Zapret.WinwsOptimizer.FormatReport(
            "Universal V14",
            enabled: true,
            new NetZapret.Zapret.WinwsOptimizationSummary
            {
                ProfilesBefore = 84,
                ProfilesAfter = 61,
                FileListsBefore = 78,
                FileListsAfter = 6,
                InlinedLists = 72,
                RemovedBlobs = 61,
                StrippedScaleRamps = 6,
                AddedConntrackTimeouts = true,
                CommandLineLengthBefore = 29129,
                CommandLineLengthAfter = 28635,
                ElapsedMs = 44,
                RemainingFiles = [new NetZapret.Zapret.WinwsRemainingFile("--hostlist=", "desync-exclude.txt", "живой щит", 5120)],
            });

        File.WriteAllText(Path.Combine(_root, "runtime", "winws2-optimizer.txt"), reportText);

        var result = SupportReport.Create("1.11.0 (3)", root: _root);
        using var archive = ZipFile.OpenRead(result.Path);

        var optEntry = archive.GetEntry("winws2-optimizer.txt");
        Assert.NotNull(optEntry);
        using (var r = new StreamReader(optEntry.Open(), Encoding.UTF8))
            Assert.Contains("Оставшиеся файловые списки (1):", r.ReadToEnd());

        using var summaryReader = new StreamReader(archive.GetEntry("summary.txt")!.Open(), Encoding.UTF8);
        var summary = summaryReader.ReadToEnd();
        Assert.Contains("оптимизация winws2: да", summary);
        Assert.Contains("Оптимизация winws2 (последний запуск): включена (44 мс); профили 84 → 61", summary);
    }

    [Fact]
    public void DnsDebugReport_includes_split_dns_per_rule_dns_rule_set_doh_and_redacts_secrets()
    {
        var settings = new Core.AppSettings
        {
            Mode = Core.Rules.OperatingMode.Selective,
            DnsMode = Core.DnsMode.Split,
            DirectDnsServer = "77.88.8.8",
            TunnelDnsServer = "1.1.1.1",
            DesyncDnsVia = Core.DesyncDnsRoute.Direct,
            AutoDesyncDirectDoh = true,
            AllowPlaintextTcpFallback = false,
            SubscriptionUrl = Subscription,
        };
        settings.Save(Path.Combine(_root, "config", "netzapret.json"));

        var userRules = Core.Rules.UserRulesFile.Load(Path.Combine(_root, "config", "rules.user.yaml"));
        userRules.Set(Core.Rules.MatchKind.Domain, "*.tmdb.org", Core.Rules.RoutingMode.Direct, dns: "direct:1.1.1.1");
        userRules.Save();

        var bigDomains = Enumerable.Range(1, 270).Select(i => $"site-{i}.example.test").ToList();
        var bigRule = new Core.Rules.RoutingRule
        {
            Match = Core.Rules.MatchKind.HostList,
            Value = "big-list.txt",
            Mode = Core.Rules.RoutingMode.Direct,
        };
        bigRule.LoadHostList(bigDomains);

        var ruleSet = new Core.Rules.RuleSet
        {
            Operating = Core.Rules.OperatingMode.ProxyAll,
            DefaultMode = Core.Rules.RoutingMode.Proxy,
            Rules =
            [
                new Core.Rules.RoutingRule
                {
                    Match = Core.Rules.MatchKind.Process,
                    Value = "qBittorrent.exe",
                    Mode = Core.Rules.RoutingMode.Direct,
                },
                new Core.Rules.RoutingRule
                {
                    Match = Core.Rules.MatchKind.Process,
                    Value = "Discord.exe",
                    Mode = Core.Rules.RoutingMode.Proxy,
                },
                new Core.Rules.RoutingRule
                {
                    Match = Core.Rules.MatchKind.Domain,
                    Value = "*.tmdb.org",
                    Mode = Core.Rules.RoutingMode.Direct,
                    Dns = "direct:1.1.1.1",
                },
                bigRule,
            ],
        };

        var server = new Subscriptions.ProxyServer
        {
            Tag = "de-1",
            Protocol = Subscriptions.ProxyProtocol.Vless,
            Host = "203.0.113.9",
            Port = 443,
            Credential = Uuid,
        };

        var compiled = new SingBoxConfigCompiler().Compile(ruleSet, [server], new SingBoxOptions
        {
            Scope = TunnelScope.Everything,
            DnsMode = Core.DnsMode.Split,
            DirectDnsServer = "1.1.1.1",
            DirectDnsServerName = "cloudflare-dns.com",
            DirectDnsServerPath = "/secret-nextdns-token-xyz",
            TunnelDnsServer = "8.8.4.4",
            TunnelDnsServerName = "dns.google",
            TunnelDnsServerPath = "/dns-query",
            DnsSpare = DnsSpare.For("1.1.1.1"),
            Keys = EngineKeys.Generate(),
            HandleLocalZones = true,
        });

        File.WriteAllText(Path.Combine(_root, "runtime", "singbox.json"), compiled.Json);
        File.WriteAllText(Path.Combine(_root, "runtime", "desync-doh.txt"), "# auto\ncloudflare-dns.com\n");
        File.WriteAllText(Path.Combine(_root, "runtime", "winws2-args.txt"), "--name=NetZapret: прямой DoH --hostlist=runtime/desync-doh.txt\n");

        var result = SupportReport.Create("1.13.0 (1)", root: _root);
        using var archive = ZipFile.OpenRead(result.Path);

        var dnsEntry = archive.GetEntry("dns.txt");
        Assert.NotNull(dnsEntry);
        using var dnsReader = new StreamReader(dnsEntry.Open(), Encoding.UTF8);
        var dnsText = dnsReader.ReadToEnd();

        Assert.Contains("раздельный (Split-DNS)", dnsText);
        Assert.Contains("dns-direct", dnsText);
        Assert.Contains("dns-tunnel", dnsText);
        Assert.Contains("dns-profile-", dnsText);
        Assert.Contains("*.tmdb.org", dnsText);
        Assert.Contains("direct:1.1.1.1", dnsText);
        Assert.Contains("Открытый remote-tcp в конфиге: нет", dnsText);
        Assert.Contains("Профиль «прямой DoH» в winws2-args.txt: да", dnsText);
        Assert.Contains("cloudflare-dns.com", dnsText);
        Assert.Contains("Наборы route.rule_set", dnsText);
        Assert.Contains("path=/<скрыт>", dnsText);

        // Секреты, личный путь DoH и ключи серверов не должны протекать ни в dns.txt, ни в архив целиком.
        Assert.DoesNotContain("secret-nextdns-token-xyz", dnsText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Uuid, dnsText, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Subscription, dnsText, StringComparison.OrdinalIgnoreCase);

        using var summaryReader = new StreamReader(archive.GetEntry("summary.txt")!.Open(), Encoding.UTF8);
        var summary = summaryReader.ReadToEnd();
        Assert.Contains("КБ)", summary);
        Assert.Contains("rule_set", summary);
        Assert.Contains("Процессы мимо TUN (direct): qBittorrent.exe", summary);
        Assert.Contains("Процессы через VPN: Discord.exe", summary);
    }

    [Theory]
    [InlineData("(?i)(^|[/\\\\])Discord\\.exe$", "Discord.exe")]
    [InlineData("(?i)(^|[/\\\\])Diablo IV\\.exe$", "Diablo IV.exe")]
    [InlineData("(?i)^C:[/\\\\]Games[/\\\\]App\\.exe$", @"C:\Games\App.exe")]
    public void ExtractProcessLabel_decodes_go_re2_process_path_regex(string regex, string expected)
    {
        Assert.Equal(expected, DnsDebugReport.ExtractProcessLabel(regex));
    }

    /// <summary>
    /// Отчёт NZ-6AB1F0 (20.12): строка формата <c>:0.1</c> в C# трактует единицу как литерал,
    /// превращая 437.8 КБ в «4381 КБ». Проверяем верное округление до десятых в <c>dns.txt</c>
    /// и <c>summary.txt</c>.
    /// </summary>
    [Fact]
    public void SingBoxConfigSizeInReportUsesTenthsNotLiteralOne()
    {
        // Делаем валидный JSON ровно 448 287 байт (437.78 КБ), как в отчёте NZ-6AB1F0.
        const int targetBytes = 448_287;
        const string prefix = "{\"outbounds\":[],\"route\":{\"rules\":[]},\"_pad\":\"";
        const string suffix = "\"}";
        var json = prefix + new string('a', targetBytes - prefix.Length - suffix.Length) + suffix;
        Assert.Equal(targetBytes, Encoding.UTF8.GetByteCount(json));

        File.WriteAllText(Path.Combine(_root, "runtime", "singbox.json"), json, new UTF8Encoding(false));

        var dnsText = DnsDebugReport.Build(new AppSettings(), state: null, root: _root, singBoxJson: json);
        Assert.Matches(@"Размер singbox\.json: 437[.,]8 КБ \(448287 Б\)", dnsText);
        Assert.DoesNotContain("4381 КБ", dnsText);

        var result = SupportReport.Create("1.12.0 (1)", root: _root);
        using var archive = ZipFile.OpenRead(result.Path);
        using var summaryReader = new StreamReader(archive.GetEntry("summary.txt")!.Open(), Encoding.UTF8);
        var summary = summaryReader.ReadToEnd();
        Assert.Matches(@"437[.,]8 КБ", summary);
        Assert.DoesNotContain("4381 КБ", summary);
    }

    /// <summary>
    /// Отчёт NZ-6AB1F0 (20.12): в хвосте <c>setupapi.dev.log</c> иногда лежат нулевые и управляющие
    /// байты от незавершённой записи Windows, из-за чего <c>setupapi-wintun.txt</c> выглядит как бинарник.
    /// </summary>
    [Fact]
    public void ExtractWintunSetupApiSections_strips_null_and_control_bytes()
    {
        var raw = ">>>  [Delete Device - SWD\\WINTUN\\{1234}]\r\n"
            + "     !    dvi: Device removal failed: 0x05\0\0\x01\x1B\uFFFD\r\n"
            + "<<<  [Exit status: FAILURE(0x00000005)]\r\n";

        var extracted = SupportReport.ExtractWintunSetupApiSections(raw);

        Assert.NotNull(extracted);
        Assert.Contains("SWD\\WINTUN", extracted);
        Assert.Contains("FAILURE(0x00000005)", extracted);
        Assert.DoesNotContain('\0', extracted);
        Assert.DoesNotContain('\x01', extracted);
        Assert.DoesNotContain('\x1B', extracted);
        Assert.DoesNotContain('\uFFFD', extracted);
    }

    /// <summary>
    /// Отчёт NZ-3756A5 (26.12): <c>WebLink</c> в <see cref="SupportReport.Redact"/> не должен
    /// съедать закрывающую скобку и точку вокруг ссылки DoH браузера в <c>doctor.txt</c>.
    /// </summary>
    [Fact]
    public void RedactWebLinkPreservesClosingParenthesisAroundUrl()
    {
        const string line = "Chrome резолвит имена сам, через свой DNS (https://chrome.cloudflare-dns.com/dns-query). "
            + "Такой браузер обходит и файл hosts, и туннель.";

        var redacted = SupportReport.Redact(line, []);

        Assert.Contains("(https://chrome.cloudflare-dns.com/…). Такой браузер", redacted);
    }

    private static string ReadAll(string zip)
    {
        using var archive = ZipFile.OpenRead(zip);
        var all = new StringBuilder();

        foreach (var entry in archive.Entries)
        {
            using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
            all.AppendLine(reader.ReadToEnd());
        }

        return all.ToString();
    }
}
