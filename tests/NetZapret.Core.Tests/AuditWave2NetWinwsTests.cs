using System.Diagnostics;
using System.Net;
using System.Net.Quic;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using NetZapret.Core;
using NetZapret.Core.Connections;
using NetZapret.Core.Programs;
using NetZapret.Core.Rules;
using NetZapret.Etw;
using NetZapret.Proxy;
using NetZapret.Subscriptions;
using NetZapret.Zapret;
using Xunit;

#pragma warning disable CA2252 // System.Net.Quic помечен preview в .NET 8 (как в QuicProbe.cs).

namespace NetZapret.Core.Tests;

/// <summary>
/// Регрессионные тесты Волны 2 глубокого аудита:
/// незакрытые находки Волны 1, Win32/COM/ETW, протокольные и подписочные парсеры,
/// конвейер winws2 и движок правил маршрутизации.
/// </summary>
public sealed class AuditWave2NetWinwsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"nz-audit-w2-{Guid.NewGuid():N}");

    public AuditWave2NetWinwsTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string PathIn(params string[] parts) => Path.Combine([_root, .. parts]);

    // -------------------------------------------------------------------------
    // 1. Незакрытые находки Волны 1: ServerPools, SynSections, ProgramRoutes
    // -------------------------------------------------------------------------

    [Fact]
    public void ServerPools_Put_Take_Pin_SetAuto_are_case_insensitive_and_IdOf_rejects_whitespace()
    {
        IReadOnlyList<ServerPool> pools = [new ServerPool("pool-eu", "Европа", ["de-1"])];

        var afterPut = ServerPools.Put(pools, "POOL-EU", "nl-1");
        Assert.Equal(["de-1", "nl-1"], afterPut[0].Servers);

        var afterPin = ServerPools.Pin(afterPut, "Pool-Eu", "nl-1");
        Assert.Equal("nl-1", afterPin[0].Preferred);

        var afterAuto = ServerPools.SetAuto(afterPin, "POOL-eu", auto: true);
        Assert.Null(afterAuto[0].Preferred);
        Assert.Equal("nl-1", afterAuto[0].Held);

        var afterUnauto = ServerPools.SetAuto(afterAuto, "POOL-EU", auto: false);
        Assert.Equal("nl-1", afterUnauto[0].Preferred);

        var afterTake = ServerPools.Take(afterUnauto, "POOL-EU", "de-1");
        Assert.Equal(["nl-1"], afterTake[0].Servers);

        Assert.Null(ServerPools.IdOf("pool:"));
        Assert.Null(ServerPools.IdOf("pool:   "));
        Assert.Equal("pool-eu", ServerPools.IdOf("pool: pool-eu "));
    }

    [Fact]
    public void SynSections_caches_file_and_inline_owners_invalidates_on_change_and_checks_port_bounds()
    {
        var listsDir = PathIn("zapret", "lists");
        Directory.CreateDirectory(listsDir);
        var listFile = Path.Combine(listsDir, "custom-syn.txt");
        File.WriteAllText(listFile, "198.51.100.0/24\n");
        // Ставим отметку старше 2 с, чтобы файл штатно попал в кэш SynSections.
        File.SetLastWriteTimeUtc(listFile, DateTime.UtcNow.AddSeconds(-10));

        var freshFile = Path.Combine(listsDir, "fresh-syn.txt");
        File.WriteAllText(freshFile, "198.51.102.0/24\n");
        var freshStamp = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(freshFile, freshStamp);

        var preset = new ZapretPreset
        {
            Name = "SynTest",
            FilePath = PathIn("zapret", "preset.txt"),
            GlobalArguments = [],
            Sections =
            [
                new ZapretSection
                {
                    Name = "MissingSec",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = ["lists/does-not-exist-yet.txt"],
                    DesyncRecipes = ["fake:blob=fake_default_tls"],
                    RawArguments = ["--name=MissingSec", "--filter-tcp=443", "--ipset=lists/does-not-exist-yet.txt", "--lua-desync=fake:blob=fake_default_tls"],
                },
                new ZapretSection
                {
                    Name = "FileSec",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = ["lists/custom-syn.txt"],
                    DesyncRecipes = ["fake:blob=fake_default_tls"],
                    RawArguments = ["--name=FileSec", "--filter-tcp=443", "--ipset=lists/custom-syn.txt", "--lua-desync=fake:blob=fake_default_tls"],
                },
                new ZapretSection
                {
                    Name = "FreshSec",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = ["lists/fresh-syn.txt"],
                    DesyncRecipes = ["fake:blob=fake_default_tls"],
                    RawArguments = ["--name=FreshSec", "--filter-tcp=443", "--ipset=lists/fresh-syn.txt", "--lua-desync=fake:blob=fake_default_tls"],
                },
                new ZapretSection
                {
                    Name = "InlineSec",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = [],
                    DesyncRecipes = ["fake:blob=fake_default_tls"],
                    RawArguments =
                    [
                        "--name=InlineSec",
                        "--filter-tcp=443",
                        "--ipset-ip=::ffff:203.0.113.0/120,198.51.104.7,2001:db8:abcd::9,2001:db8:abcd::10",
                        "--ipset-exclude-ip=203.0.113.8,2001:db8:abcd::10",
                        "--lua-desync=fake:blob=fake_default_tls",
                    ],
                },
            ],
        };

        var zapretRoot = PathIn("zapret");
        int inlineBeforeMissing = SynSections.CachedInlineCount;

        // Файловый список попадает в кэш и разворачивает ::ffff: на входе;
        // отсутствующий lists/does-not-exist-yet.txt не засоряет InlineOwnersCache.
        var hit1 = SynSections.Find(preset, zapretRoot, IPAddress.Parse("::ffff:198.51.100.42"), 443);
        Assert.NotNull(hit1);
        Assert.Equal("FileSec", hit1!.Section);
        Assert.True(SynSections.CachedFileCount >= 1);
        Assert.Equal(inlineBeforeMissing, SynSections.CachedInlineCount);

        // Свежий файл (< 2 с) не кэшируется, поэтому мгновенная перезапись той же длины
        // с тем же штампом времени сразу видна.
        var freshHit1 = SynSections.Find(preset, zapretRoot, IPAddress.Parse("198.51.102.5"), 443);
        Assert.NotNull(freshHit1);
        Assert.Equal("FreshSec", freshHit1!.Section);
        File.WriteAllText(freshFile, "198.51.103.0/24\n");
        File.SetLastWriteTimeUtc(freshFile, freshStamp);
        Assert.Null(SynSections.Find(preset, zapretRoot, IPAddress.Parse("198.51.102.5"), 443));
        Assert.Equal("FreshSec", SynSections.Find(preset, zapretRoot, IPAddress.Parse("198.51.103.5"), 443)?.Section);

        // Инлайн-список: CIDR с ::ffff:, голые IPv4/IPv6 без маски и исключение по голому --ipset-exclude-ip=.
        var inlineHit = SynSections.Find(preset, zapretRoot, IPAddress.Parse("203.0.113.7"), 443);
        Assert.NotNull(inlineHit);
        Assert.Equal("InlineSec", inlineHit!.Section);
        Assert.Equal("InlineSec", SynSections.Find(preset, zapretRoot, IPAddress.Parse("198.51.104.7"), 443)?.Section);
        Assert.Equal("InlineSec", SynSections.Find(preset, zapretRoot, IPAddress.Parse("2001:db8:abcd::9"), 443)?.Section);
        Assert.Null(SynSections.Find(preset, zapretRoot, IPAddress.Parse("203.0.113.8"), 443));
        Assert.Null(SynSections.Find(preset, zapretRoot, IPAddress.Parse("2001:db8:abcd::10"), 443));
        Assert.True(SynSections.CachedInlineCount >= 1);

        // При изменении закэшированного файла кэш обязан инвалидироваться по (LastWriteTimeUtc, Length).
        File.WriteAllText(listFile, "198.51.101.0/24\n# updated length\n");
        File.SetLastWriteTimeUtc(listFile, DateTime.UtcNow.AddSeconds(-5));

        Assert.Null(SynSections.Find(preset, zapretRoot, IPAddress.Parse("198.51.100.42"), 443));
        var hit2 = SynSections.Find(preset, zapretRoot, IPAddress.Parse("198.51.101.9"), 443);
        Assert.NotNull(hit2);
        Assert.Equal("FileSec", hit2!.Section);

        // Порты вне 1..65535 не попадают даже под '*'.
        Assert.False(SynSections.PortsInclude("*", 0));
        Assert.False(SynSections.PortsInclude("*", -1));
        Assert.False(SynSections.PortsInclude("*", 65536));
        Assert.True(SynSections.PortsInclude("*,~80", 443));
        Assert.False(SynSections.PortsInclude("*,~443", 443));
    }

    [Fact]
    public void AddressOwners_unwraps_ipv4_mapped_ipv6_cidrs_and_rejects_zone_ids()
    {
        var owners = AddressOwners.From(("mapped", ["::ffff:198.51.100.0/120", "fe80::1%5/128"]));

        Assert.Equal("mapped", owners.Of("198.51.100.77"));
        Assert.Equal("mapped", owners.Of("::ffff:198.51.100.77"));
        Assert.Null(owners.Of("fe80::1"));
    }

    [Fact]
    public void ProgramRoutes_Prune_prunes_decided_domains_for_unified_process_proxy_rules()
    {
        var settingsPath = PathIn("settings.json");
        new AppSettings { ProgramRoutes = [] }.Save(settingsPath);

        // Создаём список доменов для мигрированной программы (записи в settings.ProgramRoutes нет).
        ProgramRoutes.EnsureLists("MyApp.exe", _root);
        var domainsFull = Path.Combine(_root, ProgramRoutes.DomainsPath("MyApp.exe").Replace('/', Path.DirectorySeparatorChar));
        File.AppendAllLines(domainsFull, ["decided.example", "undecided.example"]);

        var processRule = new RoutingRule
        {
            Match = MatchKind.Process,
            Value = "MyApp.exe",
            Mode = RoutingMode.Proxy,
            Source = RuleSource.User,
        };
        var personDomainRule = new RoutingRule
        {
            Match = MatchKind.Domain,
            Value = "*.decided.example",
            Mode = RoutingMode.Direct,
            Source = RuleSource.User,
        };

        var engine = RuleEngine.Build([processRule, personDomainRule], RoutingMode.Desync);
        var removed = ProgramRoutes.Prune(engine, settingsPath, _root);

        Assert.Contains(removed, r =>
            r.Program.Equals("MyApp.exe", StringComparison.OrdinalIgnoreCase)
            && r.Name.Equals("decided.example", StringComparison.OrdinalIgnoreCase));

        var remaining = ProgramRoutes.Entries(ProgramRoutes.DomainsPath("MyApp.exe"), _root);
        Assert.DoesNotContain("decided.example", remaining, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("undecided.example", remaining, StringComparer.OrdinalIgnoreCase);
    }

    // -------------------------------------------------------------------------
    // 2. Win32 P/Invoke, VDF/ACF, ProcessSnapshot, RunningPrograms, ETW
    // -------------------------------------------------------------------------

    [Fact]
    public void InstalledPrograms_UnescapeVdf_is_single_pass_and_ScanSteam_blocks_traversal()
    {
        // Однопроходное разэкранирование: \\" превращается в \" (а не сжимается до " за два прохода).
        Assert.Equal("""a\"b""", InstalledPrograms.UnescapeVdf("""a\\"b"""));
        Assert.Equal("""C:\Games\"Quoted"\app.exe""", InstalledPrograms.UnescapeVdf("""C:\\Games\\\"Quoted\"\\app.exe"""));
        Assert.Equal("line1\tline2\nend", InstalledPrograms.UnescapeVdf("""line1\tline2\nend"""));

        // Обход пути в Steam appmanifest (installdir = "..\\..\\outside") отклоняется.
        var steamRoot = PathIn("steam");
        var steamApps = Path.Combine(steamRoot, "steamapps");
        var outside = PathIn("outside");
        Directory.CreateDirectory(Path.Combine(steamApps, "common"));
        Directory.CreateDirectory(outside);
        File.WriteAllBytes(Path.Combine(outside, "escaped.exe"), new byte[128]);

        File.WriteAllText(Path.Combine(steamApps, "appmanifest_1.acf"), """
            "AppState"
            {
                "name" "EscapeGame"
                "installdir" "..\\..\\outside"
            }
            """);

        // А законная игра с экранированными кавычками в имени находится.
        var okGame = Path.Combine(steamApps, "common", "GoodGame");
        Directory.CreateDirectory(okGame);
        File.WriteAllBytes(Path.Combine(okGame, "GoodGame.exe"), new byte[128]);
        File.WriteAllText(Path.Combine(steamApps, "appmanifest_2.acf"), """
            "AppState"
            {
                "name" "Good \"Quoted\" Game"
                "installdir" "GoodGame"
            }
            """);

        var found = InstalledPrograms.ScanSteam(steamRoot);
        Assert.DoesNotContain(found, p => p.ExeName.Equals("escaped.exe", StringComparison.OrdinalIgnoreCase));
        var game = Assert.Single(found);
        Assert.Equal("Good \"Quoted\" Game", game.DisplayName);
        Assert.Equal("GoodGame.exe", game.ExeName);
    }

    [Fact]
    public void ProcessSnapshot_and_RunningPrograms_handle_current_pid_and_negative_pids()
    {
        var selfPath = ProcessSnapshot.TryGetExecutablePath(Environment.ProcessId);
        Assert.False(string.IsNullOrWhiteSpace(selfPath));
        Assert.True(File.Exists(selfPath));

        Assert.Null(ProcessSnapshot.TryGetExecutablePath(-1));
        Assert.Null(ProcessSnapshot.TryGetExecutablePath(0));
        Assert.Null(ProcessSnapshot.TryGetCommandLine(-1));
        Assert.Null(RunningPrograms.PathOf(-1));
        Assert.Equal(selfPath, RunningPrograms.PathOf(Environment.ProcessId));
    }

    [Fact]
    public void EtwConnectionSource_unwraps_ipv4_mapped_loopback_and_deduplicates_udp()
    {
        var mappedLoopback = IPAddress.Parse("::ffff:127.0.0.1");
        Assert.Equal(IPAddress.Loopback, EtwConnectionSource.NormalizeAddress(mappedLoopback));

        var source = new EtwConnectionSource(new EtwConnectionSourceOptions
        {
            SkipLoopback = true,
            UdpDeduplicationWindow = TimeSpan.FromMinutes(1),
        });

        // ::ffff:127.0.0.1 должен отбрасываться как loopback.
        Assert.False(source.TryPrepare(ProtocolKind.Tcp, 1234, mappedLoopback, 443, out bool isLoopback));
        Assert.True(isLoopback);

        // UDP к 198.51.100.10 и ::ffff:198.51.100.10 дедуплицируется по одному ключу.
        Assert.True(source.TryPrepare(ProtocolKind.Udp, 1234, IPAddress.Parse("198.51.100.10"), 443, out bool lb1));
        Assert.False(lb1);
        Assert.False(source.TryPrepare(ProtocolKind.Udp, 1234, IPAddress.Parse("::ffff:198.51.100.10"), 443, out _));
    }

    // -------------------------------------------------------------------------
    // 3. Байтовые и протокольные парсеры: DnsWire, EchRecord, QuicProbe, BrowserHello
    // -------------------------------------------------------------------------

    [Fact]
    public void DnsWire_Query_rejects_null_non_ascii_control_chars_and_names_over_255_bytes()
    {
        Assert.Throws<ArgumentNullException>(() => DnsWire.Query(null!, DnsWire.TypeA));
        Assert.Throws<ArgumentException>(() => DnsWire.Query("тест.рф", DnsWire.TypeA));
        Assert.Throws<ArgumentException>(() => DnsWire.Query("bad host.com", DnsWire.TypeA));
        Assert.Throws<ArgumentException>(() => DnsWire.Query("bad\nhost.com", DnsWire.TypeA));

        // 5 меток по 51 символу → 5 * 52 + 1 = 261 байт (> 255).
        var over255 = string.Join('.', Enumerable.Repeat(new string('a', 51), 5));
        Assert.Throws<ArgumentException>(() => DnsWire.Query(over255, DnsWire.TypeA));
    }

    [Fact]
    public void DnsWire_Parse_stops_on_truncated_question_skips_corrupt_txt_and_rejects_bad_pointers()
    {
        // 1) Обрезанный вопрос (не хватает 2 байт QCLASS), но ANCOUNT=1 — не должен проваливаться в ответы.
        byte[] truncatedQuestion =
        [
            0x12, 0x34, 0x81, 0x80,
            0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00,
            0x01, (byte)'a', 0x00, // имя "a"
            0x00, 0x01, // только QTYPE, без QCLASS
        ];
        var ans1 = DnsWire.Parse(truncatedQuestion);
        Assert.NotNull(ans1);
        Assert.Empty(ans1!.Addresses);

        // 2) Битая TXT-запись: заявлено 20 байт строки при RDLENGTH=4 — не выдавать обрезанный мусор.
        var q = DnsWire.Query("example.com", DnsWire.TypeTxt).ToList();
        q[2] = 0x81;
        q[3] = 0x80;
        q[7] = 1; // ANCOUNT = 1
        q.AddRange([0xC0, 0x0C, 0, 16, 0, 1, 0, 0, 0, 60, 0, 4, 20, (byte)'a', (byte)'b', (byte)'c']);
        var ans2 = DnsWire.Parse([.. q]);
        Assert.NotNull(ans2);
        Assert.Empty(ans2!.Texts);

        // 3) Указатель сжатия на самого себя (0xC0 0x0C в смещении 12) и в заголовок (0xC0 0x00).
        byte[] selfLoop = [0x12, 0x34, 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0, 0xC0, 0x0C, 0, 1, 0, 1];
        byte[] headerPtr = [0x12, 0x34, 0x81, 0x80, 0, 1, 0, 1, 0, 0, 0, 0, 0xC0, 0x00, 0, 1, 0, 1];
        Assert.Empty(DnsWire.Parse(selfLoop)!.Addresses);
        Assert.Empty(DnsWire.Parse(headerPtr)!.Addresses);
    }

    [Fact]
    public void EchRecord_validates_whitespace_key_ciphers_extensions_and_public_name()
    {
        const string validEch = "AEX+DQBBTAAgACBJ6sYVajf+pqLQvBHqreq6Em5ENZYhK6XVL9Pqn02KagAEAAEAAQASY2xvdWRmbGFyZS1lY2guY29tAAA=";
        Assert.Equal("cloudflare-ech.com", EchRecord.PublicName($"1\t.\talpn=h3\tech={validEch}"));

        static byte[] BuildEchConfig(byte[] publicKey, byte[] cipherSuites, string publicName, byte[]? extensions, byte[]? trailing = null)
        {
            var body = new List<byte> { 0x01, 0x00, 0x20 }; // config_id=1, kem_id=0x0020
            body.Add((byte)(publicKey.Length >> 8));
            body.Add((byte)publicKey.Length);
            body.AddRange(publicKey);

            body.Add((byte)(cipherSuites.Length >> 8));
            body.Add((byte)cipherSuites.Length);
            body.AddRange(cipherSuites);

            body.Add(64); // maximum_name_length
            var nameBytes = Encoding.ASCII.GetBytes(publicName);
            body.Add((byte)nameBytes.Length);
            body.AddRange(nameBytes);

            if (extensions is not null)
            {
                body.Add((byte)(extensions.Length >> 8));
                body.Add((byte)extensions.Length);
                body.AddRange(extensions);
            }

            if (trailing is not null)
                body.AddRange(trailing);

            var list = new List<byte>();
            int total = 4 + body.Count;
            list.Add((byte)(total >> 8));
            list.Add((byte)total);
            list.AddRange([0xfe, 0x0d, (byte)(body.Count >> 8), (byte)body.Count]);
            list.AddRange(body);
            return [.. list];
        }

        byte[] goodKey = [1, 2, 3, 4];
        byte[] goodSuites = [0, 1, 0, 1];

        Assert.Equal("ech.example.com", EchRecord.PublicNameOf(BuildEchConfig(goodKey, goodSuites, "ech.example.com", [])));
        // Пустой public_key.
        Assert.Null(EchRecord.PublicNameOf(BuildEchConfig([], goodSuites, "ech.example.com", [])));
        // Длина cipher_suites не кратна 4.
        Assert.Null(EchRecord.PublicNameOf(BuildEchConfig(goodKey, [0, 1], "ech.example.com", [])));
        // Обрезанные extensions (нет 2 байт длины).
        Assert.Null(EchRecord.PublicNameOf(BuildEchConfig(goodKey, goodSuites, "ech.example.com", null)));
        // Лишний хвост за extensions.
        Assert.Null(EchRecord.PublicNameOf(BuildEchConfig(goodKey, goodSuites, "ech.example.com", [], [0xAA])));
        // Некорректные имена хоста.
        Assert.Null(EchRecord.PublicNameOf(BuildEchConfig(goodKey, goodSuites, "-bad.example.com", [])));
        Assert.Null(EchRecord.PublicNameOf(BuildEchConfig(goodKey, goodSuites, "bad..example.com", [])));
        Assert.Null(EchRecord.PublicNameOf(BuildEchConfig(goodKey, goodSuites, ".example.com", [])));
    }

    // System.Net.Quic в .NET 10 помечен SupportedOSPlatform для windows/linux/macos;
    // атрибуты нужны на методе, чтобы CA1416 не срабатывал на аргументах [InlineData(QuicError.*)].
    [Theory]
    [SupportedOSPlatform("windows")]
    [SupportedOSPlatform("linux")]
    [SupportedOSPlatform("macos")]
    [InlineData(QuicError.TransportError, null, null, true)]
    [InlineData(QuicError.ConnectionRefused, null, null, true)]
    [InlineData(QuicError.ConnectionAborted, null, null, true)]
    [InlineData(QuicError.VersionNegotiationError, null, null, true)]
    [InlineData(QuicError.StreamAborted, null, null, true)]
    [InlineData(QuicError.InternalError, 0x0AL, null, true)]
    [InlineData(QuicError.InternalError, null, null, false)]
    [InlineData(QuicError.OperationAborted, null, null, false)]
    [InlineData(QuicError.CallbackError, null, null, false)]
    [InlineData(QuicError.AlpnInUse, null, null, false)]
    [InlineData(QuicError.ConnectionTimeout, null, null, false)]
    [InlineData(QuicError.ConnectionIdle, null, null, false)]
    public void QuicProbe_IsPeerRejection_distinguishes_peer_rejection_from_local_errors(
        QuicError error,
        long? transportCode,
        long? appCode,
        bool expected)
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
            return;

        Assert.Equal(expected, QuicProbe.IsPeerRejection(error, transportCode, appCode));
    }

    [Fact]
    public async Task BrowserHello_validates_host_and_rejects_invalid_tls_record_headers()
    {
        Assert.Throws<ArgumentNullException>(() => BrowserHello.Build(null!));
        Assert.Throws<ArgumentException>(() => BrowserHello.Build(""));
        Assert.Throws<ArgumentException>(() => BrowserHello.Build(new string('a', 256)));
        Assert.Throws<ArgumentException>(() => BrowserHello.Build("тест.рф"));
        Assert.Throws<ArgumentException>(() => BrowserHello.Build("bad\nhost.com"));

        static Task<HelloResult> Read(byte[] payload) =>
            BrowserHello.ReadAnswerAsync(new MemoryStream(payload), Stopwatch.StartNew(), CancellationToken.None);

        // Неверная версия записи TLS (0x0000).
        var badVer = await Read([0x16, 0x00, 0x00, 0x00, 0x05, 0x02]);
        Assert.Equal(HelloAnswer.Reset, badVer.Answer);
        Assert.Contains("не похож на TLS", badVer.Detail);

        // Нулевая длина записи — следующий байт 0x02 не должен приниматься за ServerHello.
        var zeroLen = await Read([0x16, 0x03, 0x03, 0x00, 0x00, 0x02]);
        Assert.Equal(HelloAnswer.Reset, zeroLen.Answer);
        Assert.Contains("не похож на TLS", zeroLen.Detail);

        // Слишком большая длина записи (> 18432 Б).
        var hugeLen = await Read([0x16, 0x03, 0x03, 0xFF, 0xFF, 0x02]);
        Assert.Equal(HelloAnswer.Reset, hugeLen.Answer);

        // Короткий alert (1 байт вместо минимум 2).
        var shortAlert = await Read([0x15, 0x03, 0x03, 0x00, 0x01, 0x02, 40]);
        Assert.Equal(HelloAnswer.Reset, shortAlert.Answer);
    }

    // -------------------------------------------------------------------------
    // 4. Парсеры подписок: ProxyUriParser, WireGuardConf, Subscription*, Xray, SingBox, Mihomo, AmneziaKey
    // -------------------------------------------------------------------------

    [Fact]
    public void ProxyUriParser_validates_credentials_vmess_shadowsocks_and_wireguard_edges()
    {
        // Пустые/пробельные учётные данные отклоняются.
        Assert.False(ProxyUriParser.TryParse("vless://%20%20@node.example:443?type=tcp#a", out _, out _));
        Assert.False(ProxyUriParser.TryParse("trojan://@node.example:443#a", out _, out _));
        Assert.False(ProxyUriParser.TryParse("hysteria2://%20@node.example:443/#a", out _, out _));
        Assert.False(ProxyUriParser.TryParse("anytls://@node.example:443#a", out _, out _));
        Assert.False(ProxyUriParser.TryParse("tuic://:pass@node.example:443#a", out _, out _));
        Assert.False(ProxyUriParser.TryParse("wireguard://%20@node.example:51820?publickey=pk&address=10.0.0.2/32#a", out _, out _));

        // Хост с пробелом отклоняется.
        Assert.False(ProxyUriParser.TryParse("vless://id@bad host.example:443?type=tcp#a", out _, out _));

        // Регистр security нормализуется.
        Assert.True(ProxyUriParser.TryParse("vless://uuid-1@node.example:443?security=REALITY&type=tcp#a", out var vless, out _));
        Assert.Equal("reality", vless!.Security);

        // VMess с JSON-массивом вместо объекта не падает, отрицательный aid прижимается к 0, tls нормализуется.
        var badVmess = "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes("[1,2,3]"));
        Assert.False(ProxyUriParser.TryParse(badVmess, out _, out _));

        var negAidJson = """{"add":"node.example","port":"443","id":"u1","aid":"-5","net":"tcp","tls":"TLS"}""";
        var negAidUri = "vmess://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(negAidJson));
        Assert.True(ProxyUriParser.TryParse(negAidUri, out var vm, out _));
        Assert.Equal(0, vm!.AlterId);
        Assert.Equal("tls", vm.Security);

        // Shadowsocks: пустой метод отклоняется; query внутри legacy-base64 разбирается.
        var emptyMethod = "ss://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(":pass@node.example:8388"));
        Assert.False(ProxyUriParser.TryParse(emptyMethod, out _, out _));

        var legacyQuery = "ss://" + Convert.ToBase64String(Encoding.UTF8.GetBytes("aes-256-gcm:pass@node.example:8388/?plugin=v2ray"));
        Assert.True(ProxyUriParser.TryParse(legacyQuery, out var ss, out var ssErr), ssErr);
        Assert.Equal("v2ray", ss!.Extra["plugin"]);

        // WireGuard с '@' только во фрагменте не ломает разбор и чисто отказывает.
        Assert.False(ProxyUriParser.TryParse("wireguard://node.example:51820/path#tag@home", out _, out _));
    }

    [Fact]
    public void WireGuardConf_rejects_bad_addresses_zone_ids_and_empty_ipv6_brackets()
    {
        const string badAddress = """
            [Interface]
            PrivateKey = privkey
            Address = not-an-ip
            [Peer]
            PublicKey = pubkey
            Endpoint = node.example:51820
            """;
        Assert.False(WireGuardConf.TryParse(badAddress, "wg", out _, out _));

        const string emptyBrackets = """
            [Interface]
            PrivateKey = privkey
            Address = 10.0.0.2/32
            [Peer]
            PublicKey = pubkey
            Endpoint = [   ]:51820
            """;
        Assert.False(WireGuardConf.TryParse(emptyBrackets, "wg", out _, out _));

        var addrs = WireGuardConf.Addresses("fe80::1%6/64, 10.0.0.2/32, 10.0.0.3/+24");
        Assert.Equal(["10.0.0.2/32"], addrs);
    }

    [Fact]
    public void SubscriptionParser_SubscriptionInfo_and_SubscriptionClient_harden_bounds_and_schemes()
    {
        var info = SubscriptionParser.BuildInfo(
            [],
            [],
            userInfo: "upload=-50; download=-10; total=-100",
            title: null,
            updateInterval: "NaN");

        Assert.Equal(0, info.UploadBytes);
        Assert.Equal(0, info.DownloadBytes);
        Assert.Equal(0, info.TotalBytes);
        Assert.Null(info.UpdateIntervalHours);

        var inf = SubscriptionParser.BuildInfo([], [], null, null, "Infinity");
        Assert.Null(inf.UpdateIntervalHours);

        var zero = SubscriptionParser.BuildInfo([], [], null, null, "-2");
        Assert.Null(zero.UpdateIntervalHours);

        // Насыщающее сложение без переполнения long.
        var huge = new SubscriptionInfo
        {
            Servers = [],
            UploadBytes = long.MaxValue - 10,
            DownloadBytes = 100,
        };
        Assert.Equal(long.MaxValue, huge.UsedBytes);

        // Unwrap не разворачивает не-http(s) схемы вроде file:// или javascript:.
        var fileWrap = new Uri("happ://add/file:///C:/Windows/win.ini");
        Assert.Equal(fileWrap, SubscriptionClient.Unwrap(fileWrap));

        var jsWrap = new Uri("clash://install-config?url=javascript%3Aalert(1)");
        Assert.Equal(jsWrap, SubscriptionClient.Unwrap(jsWrap));
    }

    [Fact]
    public void Xray_SingBox_Mihomo_and_AmneziaKey_handle_bom_numeric_socks_bad_wg_ip_and_ini_injection()
    {
        Assert.True(XrayConfigParser.LooksLikeConfig("\uFEFF{\"outbounds\":[]}"));
        Assert.True(MihomoConfigParser.LooksLikeConfig("\uFEFFproxies:\n  - name: a\n"));

        // SingBoxOutboundReader: числовая версия SOCKS и зажим отрицательного alter_id.
        const string singBoxJson = """
            {
              "outbounds": [
                { "type": "socks", "tag": "s4", "server": "proxy.example", "server_port": 1080, "version": 4 },
                { "type": "vmess", "tag": "vm", "server": "vm.example", "server_port": 443, "uuid": "u1", "alter_id": -3 }
              ]
            }
            """;
        var (sbServers, sbErrors) = XrayConfigParser.Parse(singBoxJson);
        Assert.Empty(sbErrors);
        Assert.Equal("4", sbServers[0].SocksVersion);
        Assert.Equal(0, sbServers[1].AlterId);

        // Mihomo: невалидный IP в WireGuard отклоняется.
        const string mihomoBadWg = """
            proxies:
              - name: wg-bad
                type: wireguard
                server: node.example
                port: 51820
                private-key: AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=
                public-key: BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=
                ip: not-an-ip
            """;
        var (mServers, mErrors) = MihomoConfigParser.Parse(mihomoBadWg);
        Assert.Empty(mServers);
        Assert.NotEmpty(mErrors);

        // AmneziaKey: перевод строки в JSON-поле не способен внедрить новую INI-директиву в [Peer].
        var innerLastConfig = JsonSerializer.Serialize(new
        {
            client_priv_key = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=",
            client_ip = "10.0.0.2/32",
            server_pub_key = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB=\nEndpoint = evil.invalid:9999",
            hostName = "good.example",
            port = 51820,
        });
        var payload = JsonSerializer.Serialize(new
        {
            hostName = "good.example",
            containers = new[]
            {
                new Dictionary<string, object>
                {
                    ["wireguard"] = new Dictionary<string, object>
                    {
                        ["last_config"] = innerLastConfig,
                    },
                },
            },
        });
        var vpnKey = "vpn://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(payload))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        Assert.True(AmneziaKey.TryParse(vpnKey, "wg", out var parsedAmnezia, out var amErr), amErr);
        var srv = Assert.Single(parsedAmnezia);
        Assert.Equal("good.example", srv.Host);
        Assert.Equal((ushort)51820, srv.Port);
    }

    // -------------------------------------------------------------------------
    // 5. NetZapret.Zapret: PresetFiles, PresetReader, CommandLine, Addons, Optimizer
    // -------------------------------------------------------------------------

    [Fact]
    public void PresetFiles_blocks_reserved_names_bounds_CopyName_and_handles_case_only_headers_and_rename()
    {
        var dir = PathIn("presets");
        Directory.CreateDirectory(dir);

        Assert.NotNull(PresetFiles.Problem("CON", dir));
        Assert.NotNull(PresetFiles.Problem("nul.extra", dir));
        Assert.NotNull(PresetFiles.Problem("COM1", dir));
        Assert.NotNull(PresetFiles.Problem("lpt9", dir));

        // CopyName при длинном базовом имени остаётся ≤ 80 и не оканчивается точкой.
        var longBase = new string('a', 73) + ".";
        var copy1 = PresetFiles.CopyName(dir, longBase);
        Assert.True(copy1.Length <= 80);
        Assert.False(copy1.EndsWith('.'));
        File.WriteAllText(Path.Combine(dir, copy1 + ".txt"), "# Preset: x\n--name=a\n");

        var copy2 = PresetFiles.CopyName(dir, longBase);
        Assert.True(copy2.Length <= 80);
        Assert.EndsWith(" (2)", copy2);
        Assert.Null(PresetFiles.Problem(copy2, dir));

        // Регистронезависимое распознавание # BuiltinVersion: и # Preset: с лишними пробелами.
        var shipped = Path.Combine(dir, "shipped.txt");
        File.WriteAllLines(shipped, ["#   preset: Old", "#  builtinversion: 1.0", "--new", "--name=a"]);
        Assert.True(PresetFiles.Shipped(shipped));

        var dupFile = PresetFiles.DuplicateFromPath(shipped, dir, "my custom");
        Assert.False(PresetFiles.Shipped(Path.Combine(dir, dupFile)));

        // Переименование со сменой одного регистра сохраняет содержимое и меняет регистр имени.
        var renamed = PresetFiles.Rename(dir, dupFile, "My Custom");
        Assert.Equal("My Custom.txt", renamed);
        Assert.Equal("# Preset: My Custom", File.ReadAllLines(Path.Combine(dir, renamed))[0]);
    }

    [Fact]
    public void PresetReader_unquotes_paths_and_accepts_case_insensitive_flags()
    {
        var file = PathIn("quoted-preset.txt");
        File.WriteAllLines(file,
        [
            "--wf-tcp-out=443",
            "--new",
            "--Name=\"My Section\"",
            "--HostList=\"lists/my list.txt\"",
            "--IpSet=\"lists/my ips.txt\"",
            "--Lua-Desync=pass",
        ]);

        var preset = new PresetReader().Load(file);
        var section = Assert.Single(preset.Sections);
        Assert.Equal("My Section", section.Name);
        Assert.Equal(["lists/my list.txt"], section.HostListPaths);
        Assert.Equal(["lists/my ips.txt"], section.IpSetPaths);
        Assert.True(section.IsPassThrough);
    }

    [Fact]
    public void WinwsCommandLine_AddressSectionsOff_GameFilter_TunnelCapture_YoutubeAddon_and_FakeChoice_edges()
    {
        // NeedsOwnExclude: отрицание --filter-udp=~80 выходит за UDP:443 щита.
        var negatedUdpSection = new ZapretSection
        {
            Name = "NegUdp",
            HostListPaths = ["lists/a.txt"],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = ["fake:blob=fake_default_quic"],
            RawArguments = ["--filter-udp=~80", "--hostlist=lists/a.txt"],
        };
        Assert.True(WinwsCommandLine.NeedsOwnExclude(negatedUdpSection, shielded: true));

        // AddressSectionsOff.Strip не выбрасывает смешанную секцию с --ipset-ip=.
        var mixedPreset = new ZapretPreset
        {
            Name = "Mixed",
            FilePath = PathIn("mixed.txt"),
            GlobalArguments = [],
            Sections =
            [
                new ZapretSection
                {
                    Name = "MixedIp",
                    HostListPaths = [],
                    InlineDomains = [],
                    IpSetPaths = ["lists/ipset-discord.txt"],
                    DesyncRecipes = ["fake:blob=fake_default_tls"],
                    RawArguments = ["--name=MixedIp", "--filter-tcp=443", "--ipset=lists/ipset-discord.txt", "--ipset-ip=198.51.100.0/24"],
                },
            ],
        };
        var stripped = AddressSectionsOff.Strip(mixedPreset, ["ipset-discord.txt"], out var removed);
        Assert.Empty(removed);
        Assert.Single(stripped.Sections);

        // PrepareWritable: регистронезависимый --WRITABLE=, хвостовой слеш и корень файловой системы.
        var writableRoot = PathIn("wr-root");
        Directory.CreateDirectory(writableRoot);
        WinwsCommandLine.PrepareWritable(["--WRITABLE=sub/leaf/"], writableRoot);
        Assert.True(Directory.Exists(Path.Combine(writableRoot, "sub")));
        Assert.False(Directory.Exists(Path.Combine(writableRoot, "sub", "leaf")));
        var fsRoot = OperatingSystem.IsWindows() ? @"C:\" : "/";
        Assert.Equal(Path.Combine(fsRoot, "sub"), WinwsCommandLine.ResolveWritableParent("sub/leaf/", fsRoot));
        Assert.Null(WinwsCommandLine.ResolveWritableParent(Path.Combine("..", "escape", "leaf"), writableRoot));

        // GameFilter: Covers, EnsureTcpPorts и WidenPorts корректно снимают/расщепляют отрицания (~) и идемпотентны.
        Assert.False(GameFilter.Covers("*,~5000"));
        Assert.True(GameFilter.Covers("*,~80"));
        Assert.True(GameFilter.Covers("~80"));

        var gf1 = new List<string> { "--wf-tcp-out=*,~853" };
        GameFilter.EnsureTcpPorts(gf1, [853]);
        Assert.Equal("--wf-tcp-out=*", gf1[0]);
        Assert.True(SynSections.PortsInclude(gf1[0]["--wf-tcp-out=".Length..], 853));
        GameFilter.EnsureTcpPorts(gf1, [853]);
        Assert.Equal("--wf-tcp-out=*", gf1[0]);

        var gf2 = new List<string> { "--wf-tcp-out=*,~800-900" };
        GameFilter.EnsureTcpPorts(gf2, [853]);
        Assert.Equal("--wf-tcp-out=*,~800-852,~854-900", gf2[0]);
        Assert.True(SynSections.PortsInclude(gf2[0]["--wf-tcp-out=".Length..], 853));
        Assert.False(SynSections.PortsInclude(gf2[0]["--wf-tcp-out=".Length..], 852));
        Assert.False(SynSections.PortsInclude(gf2[0]["--wf-tcp-out=".Length..], 854));
        GameFilter.EnsureTcpPorts(gf2, [853]);
        Assert.Equal("--wf-tcp-out=*,~800-852,~854-900", gf2[0]);

        var gf3 = new List<string> { "--wf-tcp-out=80,443,~853" };
        GameFilter.EnsureTcpPorts(gf3, [853]);
        Assert.Equal("--wf-tcp-out=80,443,853", gf3[0]);
        GameFilter.EnsureTcpPorts(gf3, [853]);
        Assert.Equal("--wf-tcp-out=80,443,853", gf3[0]);

        var gf4 = new List<string> { "--wf-tcp-out=~853" };
        GameFilter.EnsureTcpPorts(gf4, [853]);
        Assert.Equal("--wf-tcp-out=*", gf4[0]);

        var widen1 = new List<string> { "--wf-tcp-out=*,~5000", "--wf-udp-out=*,~100-2000" };
        GameFilter.WidenPorts(widen1, widenTcp: true, widenUdp: true);
        Assert.Equal("--wf-tcp-out=*", widen1[0]);
        Assert.Equal("--wf-udp-out=*,~100-1023", widen1[1]);
        Assert.True(GameFilter.Covers(widen1[0]["--wf-tcp-out=".Length..]));
        Assert.True(GameFilter.Covers(widen1[1]["--wf-udp-out=".Length..]));
        Assert.False(SynSections.PortsInclude(widen1[1]["--wf-udp-out=".Length..], 500));
        Assert.True(SynSections.PortsInclude(widen1[1]["--wf-udp-out=".Length..], 1024));
        GameFilter.WidenPorts(widen1, widenTcp: true, widenUdp: true);
        Assert.Equal("--wf-tcp-out=*", widen1[0]);
        Assert.Equal("--wf-udp-out=*,~100-1023", widen1[1]);

        var widen2 = new List<string> { "--wf-tcp-out=80,443,~5000" };
        GameFilter.WidenPorts(widen2, widenTcp: true, widenUdp: false);
        Assert.Equal("--wf-tcp-out=80,443,1024-65535", widen2[0]);
        Assert.True(GameFilter.Covers(widen2[0]["--wf-tcp-out=".Length..]));
        GameFilter.WidenPorts(widen2, widenTcp: true, widenUdp: false);
        Assert.Equal("--wf-tcp-out=80,443,1024-65535", widen2[0]);

        // TunnelCapture: разворот ::ffff: в tun и отклонение %zone / знака в Span.
        var filter = TunnelCapture.Filter([], tun: [IPAddress.Parse("::ffff:172.19.0.1")]);
        Assert.Contains("ip.DstAddr=172.19.0.1", filter);
        Assert.DoesNotContain("ipv6", filter);
        Assert.Null(TunnelCapture.Span("fe80::1%5/64"));
        Assert.Null(TunnelCapture.Span("10.0.0.0/+24"));

        // YoutubeAddon: распознавание --filter-udp=* и --filter-udp=~80.
        var ytWildcard = new ZapretSection
        {
            Name = "YT QUIC",
            HostListPaths = ["lists/youtube.txt"],
            InlineDomains = [],
            IpSetPaths = [],
            DesyncRecipes = ["fake:blob=quic_google"],
            RawArguments = ["--filter-udp=*", "--hostlist=lists/youtube.txt", "--lua-desync=fake:blob=quic_google"],
        };
        Assert.True(YoutubeAddon.IsVideoQuicSection(ytWildcard));

        // FakeChoice: избегает коллизии с уже объявленным --blob=nz_fake_custom:@bin/other.bin
        // и регистронезависимо сопоставляет GameFilterKey.
        var fakeArgs = new List<string>
        {
            "--blob=nz_fake_custom:@bin/other.bin",
            "--new",
            $"--name={GameFilter.UdpName}",
            "--filter-udp=1024-65535",
            "--lua-desync=fake:blob=nz_game_udp",
        };
        int swapped = FakeChoice.Apply(
            fakeArgs,
            "AnyPreset",
            [new FakeSwap("GAME FILTER", GameFilter.UdpName, 0, "custom.bin")]);
        Assert.Equal(1, swapped);
        Assert.Contains("--blob=nz_fake_custom_2:@bin/custom.bin", fakeArgs);
        Assert.Contains("--lua-desync=fake:blob=nz_fake_custom_2", fakeArgs);
    }

    [Fact]
    public void WinwsOptimizer_guards_orchestra_exclusions_wildcard_barriers_and_unsafe_list_tokens()
    {
        var zapretRoot = PathIn("opt-root");
        var listsDir = Path.Combine(zapretRoot, "lists");
        Directory.CreateDirectory(listsDir);
        File.WriteAllLines(Path.Combine(listsDir, "hash.txt"), ["example.com#nospace"]);
        File.WriteAllLines(Path.Combine(listsDir, "zone.txt"), ["fe80::1%5"]);

        // 1) Оркестратор orchestra не даёт вырезать блобы и сливать профили.
        var orchArgs = new List<string>
        {
            "--blob=unused_b:@bin/unused.bin",
            "--name=Orch",
            "--filter-tcp=443",
            "--lua-desync=orchestra:fails=3",
        };
        var sOrch = WinwsOptimizer.Apply(orchArgs, zapretRoot);
        Assert.True(sOrch.SkippedOrchestrator);
        Assert.Equal(0, sOrch.RemovedBlobs);
        Assert.Contains("--blob=unused_b:@bin/unused.bin", orchArgs);

        // 2) Префикс ^! (исключение) не даёт сливать профили и склеивать встроенные списки.
        var exclArgs = new List<string>
        {
            "--name=P1",
            "--filter-tcp=443",
            "--hostlist-domains=example.com,^!sub.example.com",
            "--hostlist-domains=other.example",
            "--lua-desync=pass",
            "--new",
            "--name=P2",
            "--filter-tcp=443",
            "--hostlist-domains=third.example",
            "--lua-desync=pass",
        };
        var sExcl = WinwsOptimizer.Apply(exclArgs, zapretRoot);
        Assert.Equal(2, sExcl.ProfilesAfter);
        // Ни два --hostlist-domains= в P1 не склеились, ни P2 не слился с P1 (итого 3).
        Assert.Equal(3, exclArgs.Count(a => a.StartsWith("--hostlist-domains=", StringComparison.Ordinal)));

        // 3) Барьер пересечения с ведущей '*' (*.discord.com vs sub.discord.com) сохраняет first-match.
        var barrierArgs = new List<string>
        {
            "--name=A",
            "--filter-tcp=443",
            "--hostlist-domains=alpha.example",
            "--lua-desync=hostfakesplit:host=ozon.ru",
            "--new",
            "--name=WildMid",
            "--filter-tcp=443",
            "--hostlist-domains=*.discord.com",
            "--lua-desync=pass",
            "--new",
            "--name=SubAfter",
            "--filter-tcp=443",
            "--hostlist-domains=sub.discord.com",
            "--lua-desync=hostfakesplit:host=ozon.ru",
        };
        var sBarrier = WinwsOptimizer.Apply(barrierArgs, zapretRoot);
        Assert.Equal(3, sBarrier.ProfilesAfter);

        // 4) Файлы с '#' без пробела и IPv6 с %zone не переносятся в командную строку.
        var unsafeArgs = new List<string>
        {
            "--name=Unsafe",
            "--filter-tcp=443",
            "--hostlist=lists/hash.txt",
            "--ipset=lists/zone.txt",
            "--lua-desync=pass",
        };
        WinwsOptimizer.Apply(unsafeArgs, zapretRoot);
        Assert.Contains("--hostlist=lists/hash.txt", unsafeArgs);
        Assert.Contains("--ipset=lists/zone.txt", unsafeArgs);
    }

    // -------------------------------------------------------------------------
    // 6. Core/Rules: IpCidrRange, RuleEngine, RuleSetLoader, UserRulesFile, PartOrder, RouteShadowing, Inputs
    // -------------------------------------------------------------------------

    [Fact]
    public void IpCidrRange_RuleEngine_RuleSet_and_RouteConflicts_handle_mapped_cidrs_trailing_dots_and_off_rules()
    {
        // IPv4-mapped IPv6 CIDR разворачивается в IPv4 и ловит оба представления.
        var mappedRange = IpCidrRange.Parse("::ffff:10.20.0.0/112");
        Assert.True(mappedRange.Contains(IPAddress.Parse("10.20.1.5")));
        Assert.True(mappedRange.Contains(IPAddress.Parse("::ffff:10.20.1.5")));
        Assert.False(mappedRange.Contains(IPAddress.Parse("10.21.1.5")));
        Assert.Throws<RuleConfigurationException>(() => IpCidrRange.Parse("fe80::1%5/64"));
        Assert.Throws<RuleConfigurationException>(() => IpCidrRange.Parse("10.0.0.0/+24"));

        // Завершающая точка FQDN («cdn.example.com.») не обходит правила Domain и HostList.
        var domainRule = new RoutingRule { Match = MatchKind.Domain, Value = "*.example.com", Mode = RoutingMode.Proxy };
        var listRule = new RoutingRule { Match = MatchKind.HostList, Value = "custom.txt", Mode = RoutingMode.Direct };
        listRule.LoadHostList(["listed.org"]);
        var engine = RuleEngine.Build([domainRule, listRule], RoutingMode.Desync);

        var conn1 = new ConnectionEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            Protocol = ProtocolKind.Tcp,
            Hostname = "cdn.example.com.",
            RemotePort = 443,
        };
        Assert.Equal(RoutingMode.Proxy, engine.Evaluate(conn1).Mode);

        var conn2 = new ConnectionEvent
        {
            Timestamp = DateTimeOffset.UtcNow,
            Protocol = ProtocolKind.Tcp,
            Hostname = "sub.listed.org.",
            RemotePort = 443,
        };
        Assert.Equal(RoutingMode.Direct, engine.Evaluate(conn2).Mode);

        // RuleSet.RoutesProgramIntoTunnel и RouteConflicts.Find пропускают Off-правила.
        var offRuleSet = new RuleSet
        {
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Process, Value = "game.exe", Mode = RoutingMode.Proxy, Off = true },
                new RoutingRule { Match = MatchKind.Domain, Value = "*.example.com", Mode = RoutingMode.Proxy, Off = true },
                new RoutingRule { Match = MatchKind.Domain, Value = "*.sub.example.com", Mode = RoutingMode.Direct },
            ],
        };
        Assert.False(offRuleSet.RoutesProgramIntoTunnel);
        Assert.Empty(RouteConflicts.Find(offRuleSet));
    }

    [Fact]
    public void RuleSetLoader_rejects_null_rule_item_cleanly_and_skips_null_capture_items()
    {
        const string nullRuleYaml = """
            mode: selective
            rules:
              -
            """;
        Assert.Throws<RuleConfigurationException>(() => RuleSetLoader.Load(nullRuleYaml));

        const string nullCaptureYaml = """
            mode: selective
            capture:
              -
              - "   "
              - "198.51.100.0/24"
            rules: []
            """;
        var engine = RuleSetLoader.Load(nullCaptureYaml);
        Assert.Equal(["198.51.100.0/24"], engine.RuleSet.CaptureEntries);
    }

    [Fact]
    public void UserRulesFile_Matches_normalizes_slashes_for_HostList_and_IpSet()
    {
        var path = PathIn("rules.user.yaml");
        var file = UserRulesFile.Load(path);
        file.Set(MatchKind.HostList, @"config\lists\discord.txt", RoutingMode.Proxy);
        file.Set(MatchKind.HostList, "config/lists/discord.txt", RoutingMode.Desync);

        var entry = Assert.Single(file.Entries);
        Assert.Equal(RoutingMode.Desync, entry.Mode);
        Assert.True(entry.Matches(@"config\lists\discord.txt"));
    }

    [Fact]
    public void PartOrder_HoistWithin_resolves_3_level_chain_and_handles_backslashes()
    {
        var within = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["a.txt"] = "b.txt",
            ["b.txt"] = "c.txt",
        };

        RoutingRule Make(string list) => new()
        {
            Match = MatchKind.HostList,
            Value = list,
            Mode = RoutingMode.Direct,
            Source = RuleSource.User,
        };

        // Исходный порядок [C, A, B]: за один проход A остался бы после B и C;
        // неподвижная точка обязана выстроить [A, B, C].
        var ordered = PartOrder.HoistWithin([Make("c.txt"), Make("a.txt"), Make("b.txt")], within);
        Assert.Equal(["a.txt", "b.txt", "c.txt"], ordered.Select(r => r.Value));

        // Обратные слеши в путях каталога тоже поднимаются перед широкой частью.
        var catalogOrdered = PartOrder.Apply(
            [
                Make(@"config\lists\discord.txt"),
                Make(@"config\lists\discord-updates.txt"),
            ],
            RoutingMode.Desync);
        Assert.Equal(@"config\lists\discord-updates.txt", catalogOrdered[0].Value);
    }

    [Fact]
    public void RouteShadowing_detects_user_tld_shadowing_and_skips_disabled_duplicates_in_FixOrder()
    {
        // 1) Пользовательское TLD-правило *.gg поверх *.discord.gg обнаруживается.
        var tldSet = new RuleSet
        {
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "*.gg", Mode = RoutingMode.Direct, Source = RuleSource.User, Ordinal = 0 },
                new RoutingRule { Match = MatchKind.Domain, Value = "*.discord.gg", Mode = RoutingMode.Proxy, Source = RuleSource.User, Ordinal = 1 },
            ],
        };
        var tldReport = RouteShadowing.Analyze(tldSet);
        var conflict = Assert.Single(tldReport.Conflicts);
        Assert.Equal(RouteShadowKind.Subdomain, conflict.Kind);
        Assert.Equal("gg", conflict.BlockerDomain);
        Assert.True(conflict.CanAutoFix);

        // 2) Отключённый дубль в начале файла не путает FixOrder — двигается активная запись.
        var file = UserRulesFile.Load(PathIn("shadow-dup.yaml"));
        file.ReplaceAll(
        [
            new UserRuleEntry { Match = MatchKind.Domain, Value = "*.bm1.osu.ppy.sh", Mode = RoutingMode.Direct, Enabled = false },
            new UserRuleEntry { Match = MatchKind.Domain, Value = "*.osu.ppy.sh", Mode = RoutingMode.Proxy, Enabled = true },
            new UserRuleEntry { Match = MatchKind.Domain, Value = "*.bm1.osu.ppy.sh", Mode = RoutingMode.Direct, Enabled = true },
        ]);

        var activeRuleSet = new RuleSet
        {
            DefaultMode = RoutingMode.Direct,
            Rules =
            [
                new RoutingRule { Match = MatchKind.Domain, Value = "*.osu.ppy.sh", Mode = RoutingMode.Proxy, Source = RuleSource.User, Ordinal = 0 },
                new RoutingRule { Match = MatchKind.Domain, Value = "*.bm1.osu.ppy.sh", Mode = RoutingMode.Direct, Source = RuleSource.User, Ordinal = 1 },
            ],
        };

        var fix = RouteShadowing.FixOrder(file, activeRuleSet);
        Assert.True(fix.MovedCount > 0);
        Assert.Empty(fix.RemainingConflicts);

        // Отключённая запись осталась на индексе 0, а активная *.bm1.osu.ppy.sh поднялась перед *.osu.ppy.sh.
        Assert.False(file.Entries[0].Enabled);
        Assert.Equal("*.bm1.osu.ppy.sh", file.Entries[1].Value);
        Assert.True(file.Entries[1].Enabled);
        Assert.Equal("*.osu.ppy.sh", file.Entries[2].Value);
    }

    [Fact]
    public void AddressInput_DomainInput_and_OwnLists_reject_malformed_and_reserved_inputs()
    {
        Assert.Equal("10.20.30.40", AddressInput.Normalize("::ffff:10.20.30.40"));
        Assert.Equal("10.20.30.0/24", AddressInput.Normalize("::ffff:10.20.30.40/120"));
        Assert.Equal("10.20.30.40", AddressInput.Normalize("::ffff:10.20.30.40/128"));
        Assert.Null(AddressInput.Normalize("::ffff:0.0.0.0/96"));
        Assert.Null(AddressInput.Normalize("fe80::1%5"));
        Assert.Null(AddressInput.Normalize("10.0.0.0/+24"));

        Assert.Null(DomainInput.Normalize("a..b.com"));
        Assert.Null(DomainInput.Normalize("user@example.com"));
        Assert.Null(DomainInput.Normalize("example.com\nfoo"));
        Assert.Null(DomainInput.ToAsciiHost("a..com"));

        Assert.Null(OwnLists.Normalize("con"));
        Assert.Null(OwnLists.Normalize("nul.txt"));
        Assert.Null(OwnLists.Normalize("COM1"));
        Assert.Null(OwnLists.Normalize("valid."));
        Assert.Equal("my-sites", OwnLists.Normalize("My Sites"));
    }
}
