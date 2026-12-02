using NetZapret.Proxy;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Отказ REALITY нового Xray узнаётся по журналу sing-box и называется словами.
/// </summary>
/// <remarks>
/// Строки — из журнала 13.10 на подписке autoXRAY, с раскраской движка;
/// адреса и имена заменены.
/// </remarks>
public sealed class RealityRefusalTests : IDisposable
{
    /// <summary>RAW REALITY через автоподбор — так его увидел владелец сервера.</summary>
    private const string Raw =
        "\u001b[31mERROR\u001b[0m[0012] [\u001b[38;5;193m2387630001\u001b[0m 104ms] connection: "
        + "open connection to 203.0.113.90:443 using outbound/selector[auto]: reality verification failed";

    /// <summary>XHTTP REALITY: причина за адресом запроса транспорта.</summary>
    private const string Xhttp =
        "\u001b[31mERROR\u001b[0m[0001] [\u001b[38;5;108m1549834588\u001b[0m 109ms] connection: "
        + "open connection to www.cloudflare.com:443 using outbound/vless[proxy]: "
        + "Post \"https://srv.example.com/abcdef/\": reality verification failed";

    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (var file in _files)
        {
            try { File.Delete(file); } catch (IOException) { }
        }
    }

    [Theory]
    [InlineData(Raw)]
    [InlineData(Xhttp)]
    public void TheEngineLineIsRecognised(string line) => Assert.True(RealityRefusal.In(line));

    [Theory]
    [InlineData("connection: open connection to example.com:443 using outbound/vless[x]: EOF")]
    [InlineData("connection: open connection to example.com:443 using outbound/vless[x]: invalid public_key")]
    [InlineData("timeout: no recent network activity")]
    [InlineData("")]
    [InlineData(null)]
    public void OtherFailuresAreNotIt(string? line) => Assert.False(RealityRefusal.In(line));

    /// <summary>
    /// Жалоба движка в «Проверке блокировок» несёт слова отказа — по ним окно
    /// и добавляет объяснение.
    /// </summary>
    [Fact]
    public void AComplaintCarriesTheRefusal()
    {
        var path = Path.Combine(Path.GetTempPath(), $"netzapret-reality-{Guid.NewGuid():N}.log");
        File.WriteAllLines(path, [Xhttp]);
        _files.Add(path);

        var complaint = Assert.Single(EngineLog.Complaints(["cloudflare.com"], path));

        Assert.True(RealityRefusal.In(complaint.Error));
    }

    [Fact]
    public void AFreshRefusalExplainsTheFailure()
    {
        var now = DateTimeOffset.Now;

        Assert.True(RealityRefusal.Recent(now - TimeSpan.FromSeconds(30), now));
    }

    /// <summary>
    /// Автоподбор мог уйти с сервера REALITY, и старый отказ объяснял бы чужую беду.
    /// </summary>
    [Fact]
    public void AnOldRefusalDoesNotExplainANewFailure()
    {
        var now = DateTimeOffset.Now;

        Assert.False(RealityRefusal.Recent(now - RealityRefusal.Fresh - TimeSpan.FromSeconds(1), now));
        Assert.False(RealityRefusal.Recent(null, now));
    }

    /// <summary>
    /// Те же слова sing-box пишет и при устаревшем ключе — объяснение называет
    /// все возможные причины (ключ, выключенный постквантовый REALITY, требование
    /// версии Xray новее 26.7.11) и не уверяет, что подписка ни при чём.
    /// </summary>
    [Fact]
    public void TheExplanationNamesBothCausesAndTheWayOut()
    {
        Assert.Contains("Постквантовый REALITY (Xray 26.9+)", RealityRefusal.Explanation);
        Assert.Contains("26.7.11", RealityRefusal.Explanation);
        Assert.Contains("TLS", RealityRefusal.Explanation);
        Assert.Contains("ключ в подписке устарел", RealityRefusal.Explanation);
        Assert.Contains("Обновите подписку", RealityRefusal.Explanation);
        Assert.DoesNotContain("ни при чём", RealityRefusal.Explanation);
    }

    /// <summary>
    /// При автовыборе ML-KEM пробник перепроверяет короткое приветствие на оба признака
    /// отказа Xray 26.9+: явный отказ верификации и уход на чужой сертификат маскировки.
    /// </summary>
    [Fact]
    public void LooksLikeMlkemRefusalCatchesBothVerificationAndCertMismatch()
    {
        const string certMismatch =
            "+0500 2026-11-27 17:23:12 ERROR [3714143645 206ms] connection: open connection to www.gstatic.com:80 "
            + "using outbound/vless[probe-out]: x509: certificate is valid for www.microsoft.com, not cdn-fra1.xecox.com";
        const string selfSigned =
            "+0300 2026-12-03 00:50:24 ERROR [4220464667 6ms] connection: open connection to 127.0.0.1:28080 "
            + "using outbound/vless[probe-out]: x509: certificate signed by unknown authority";
        const string outboundEof =
            "+0300 2026-12-03 01:40:11 ERROR [123456 210ms] connection: open connection to cp.cloudflare.com:80 "
            + "using outbound/vless[probe-out]: EOF";
        const string outboundTlsAlert =
            "+0300 2026-12-03 01:40:11 ERROR [123456 210ms] connection: open connection to cp.cloudflare.com:80 "
            + "using outbound/vless[probe-out]: remote error: tls: unrecognized name";
        const string inboundPeekEof =
            "+0300 2026-12-03 01:42:33 DEBUG [953655464 1ms] inbound/mixed[probe-in]: connection closed: peek first byte: EOF";

        Assert.True(RealityRefusal.LooksLikeMlkemRefusal(Raw));
        Assert.True(RealityRefusal.LooksLikeMlkemRefusal(certMismatch));
        Assert.True(RealityRefusal.LooksLikeMlkemRefusal(selfSigned));
        Assert.True(RealityRefusal.LooksLikeMlkemRefusal(outboundEof));
        Assert.True(RealityRefusal.LooksLikeMlkemRefusal(outboundTlsAlert));
        Assert.True(RealityRefusal.LooksLikeMlkemRefusal(["info: started", certMismatch]));
        Assert.False(RealityRefusal.LooksLikeMlkemRefusal(inboundPeekEof));
        Assert.False(RealityRefusal.LooksLikeMlkemRefusal("dial tcp 1.2.3.4:443: i/o timeout"));
        Assert.False(RealityRefusal.LooksLikeMlkemRefusal(
            "ERROR connection: open connection to cp.cloudflare.com:80 using outbound/vless[probe-out]: dial tcp 1.2.3.4:443: i/o timeout"));

        // ReadLogTail обязан читать лог, пока другой процесс держит его открытым на запись.
        var openLog = Path.Combine(Path.GetTempPath(), $"netzapret-open-{Guid.NewGuid():N}.log");
        _files.Add(openLog);
        using (var writer = new FileStream(openLog, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
        using (var sw = new StreamWriter(writer) { AutoFlush = true })
        {
            sw.WriteLine("line 1");
            sw.WriteLine(certMismatch);

            var tail = ProxyProbe.ReadLogTail(openLog, 5);
            Assert.Equal(2, tail.Count);
            Assert.True(RealityRefusal.LooksLikeMlkemRefusal(tail));
        }

        var autoOpts = new ProbeOptions { RealityMlkem = false, RealityMlkemAuto = true };
        var certFail = new ProbeResult { ServerTag = "DE", Success = false, LogTail = [certMismatch] };
        var timeoutFail = new ProbeResult { ServerTag = "DE", Success = false, LogTail = ["dial tcp: i/o timeout"] };

        // Короткое приветствие (initialMlkem = false): повторяем только на отказе REALITY, не на таймауте.
        Assert.True(ProxyProbe.ShouldRetryMlkem(isReality: true, initialMlkem: false, autoOpts, certFail));
        Assert.False(ProxyProbe.ShouldRetryMlkem(isReality: true, initialMlkem: false, autoOpts, timeoutFail));
        Assert.False(ProxyProbe.ShouldRetryMlkem(isReality: false, initialMlkem: false, autoOpts, certFail));

        // Запомненный ранее ML-KEM (initialMlkem = true): повторяем без ML-KEM и на таймауте.
        Assert.True(ProxyProbe.ShouldRetryMlkem(isReality: true, initialMlkem: true, autoOpts, timeoutFail));

        // При выключенном автовыборе или принудительном ML-KEM повторов нет.
        Assert.False(ProxyProbe.ShouldRetryMlkem(isReality: true, initialMlkem: false,
            autoOpts with { RealityMlkemAuto = false }, certFail));
        Assert.False(ProxyProbe.ShouldRetryMlkem(isReality: true, initialMlkem: true,
            autoOpts with { RealityMlkem = true, RealityMlkemAuto = false }, timeoutFail));
    }

    /// <summary>
    /// Пометка ML-KEM хранится в server-health.json, переживает обычные проверки сторожа
    /// (с <c>RealityMlkem = null</c>) и сбрасывается только явным <c>false</c>.
    /// </summary>
    [Fact]
    public void ServerHealthCachePreservesRealityMlkemAcrossPlainChecks()
    {
        var path = Path.Combine(Path.GetTempPath(), $"netzapret-health-{Guid.NewGuid():N}.json");
        _files.Add(path);

        var cache = ServerHealthCache.Load(path);
        cache.Set(new ServerHealth
        {
            Tag = "DE-26.9",
            Success = true,
            LatencyMs = 240,
            CheckedAt = DateTimeOffset.Now,
            RealityMlkem = true,
        }, () => true);
        cache.Save(path);

        // Обычная проверка сторожа без знания о ML-KEM пометку не затирает.
        var reloaded = ServerHealthCache.Load(path);
        Assert.Contains("DE-26.9", reloaded.RealityMlkemTags());

        reloaded.Set(new ServerHealth
        {
            Tag = "DE-26.9",
            Success = true,
            LatencyMs = 210,
            CheckedAt = DateTimeOffset.Now,
        }, () => true);
        reloaded.Save(path);

        var afterWatch = ServerHealthCache.Load(path);
        Assert.True(afterWatch.Find("DE-26.9")?.RealityMlkem);
        Assert.Contains("DE-26.9", afterWatch.RealityMlkemTags());

        // Явный сброс автоподбора на false убирает сервер из ML-KEM.
        afterWatch.Set(new ServerHealth
        {
            Tag = "DE-26.9",
            Success = true,
            LatencyMs = 190,
            CheckedAt = DateTimeOffset.Now,
            RealityMlkem = false,
        }, () => true);
        afterWatch.Save(path);

        var afterFlip = ServerHealthCache.Load(path);
        Assert.False(afterFlip.Find("DE-26.9")?.RealityMlkem);
        Assert.DoesNotContain("DE-26.9", afterFlip.RealityMlkemTags());
    }

    /// <summary>
    /// Старые настройки 1.6.7 (с <c>RealityMlkem: true</c> без <c>RealityMlkemReset</c>)
    /// переводятся один раз на взаимоисключающий автовыбор; руками вписанные оба флага
    /// сводятся к принудительному режиму.
    /// </summary>
    [Fact]
    public void SettingsMigrate167MlkemDefaultAndKeepMutualExclusion()
    {
        var oldPath = Path.Combine(Path.GetTempPath(), $"netzapret-old167-{Guid.NewGuid():N}.json");
        var bothPath = Path.Combine(Path.GetTempPath(), $"netzapret-both-{Guid.NewGuid():N}.json");
        var offPath = Path.Combine(Path.GetTempPath(), $"netzapret-off-{Guid.NewGuid():N}.json");
        _files.AddRange([oldPath, bothPath, offPath]);

        File.WriteAllText(oldPath, """{"RealityMlkem":true}""");
        var migrated = AppSettings.Load(oldPath);
        Assert.False(migrated.RealityMlkem);
        Assert.True(migrated.RealityMlkemAuto);
        Assert.True(migrated.RealityMlkemReset);

        File.WriteAllText(bothPath, """{"RealityMlkem":true,"RealityMlkemAuto":true,"RealityMlkemReset":true}""");
        var both = AppSettings.Load(bothPath);
        Assert.True(both.RealityMlkem);
        Assert.False(both.RealityMlkemAuto);

        File.WriteAllText(offPath, """{"RealityMlkem":false,"RealityMlkemAuto":false,"RealityMlkemReset":true}""");
        var off = AppSettings.Load(offPath);
        Assert.False(off.RealityMlkem);
        Assert.False(off.RealityMlkemAuto);
        Assert.False(off.UseRealityMlkemFor("DE", new HashSet<string> { "DE" }));
    }
}
