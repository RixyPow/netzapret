using NetZapret.Supervisor;
using Xunit;

namespace NetZapret.Core.Tests;

/// <summary>
/// Причина выхода движка на старте — строкой FATAL, а не одним кодом (№29, 19.10).
/// </summary>
public sealed class EngineExitReasonTests
{
    [Fact]
    public void WithoutFatalLineOnlyTheCodeIsNamed() =>
        Assert.Equal("процесс завершился с кодом 1", SupervisedService.ExitReason(1, null));

    [Fact]
    public void FatalLineIsNamedWithoutLevelAndColours()
    {
        var line = "\u001b[31mFATAL\u001b[0m[0000] start service: start inbound/tun[tun-in]: "
            + "configure tun interface: Cannot create a file when that file already exists.";

        Assert.Equal(
            "процесс завершился с кодом 1: start service: start inbound/tun[tun-in]: "
            + "configure tun interface: Cannot create a file when that file already exists.",
            SupervisedService.ExitReason(1, line));
    }

    /// <summary>Снимок окна выкладывают в обсуждения — ключей сервера в нём быть не должно.</summary>
    [Fact]
    public void ServerKeysDoNotReachTheWindow()
    {
        var line = "FATAL[0000] initialize outbound[3]: \"uuid\": \"0b3c2f4e-1a2b-4c3d-9e8f-123456789abc\" is bad";

        var said = SupervisedService.ExitReason(1, line);

        Assert.DoesNotContain("0b3c2f4e", said);
        Assert.StartsWith("процесс завершился с кодом 1: initialize outbound[3]:", said);
    }

    [Fact]
    public void LongLineIsCut()
    {
        var said = SupervisedService.ExitReason(1, "FATAL[0000] " + new string('x', 1000));

        Assert.True(said.Length < 400);
        Assert.EndsWith("…", said);
    }

    /// <summary>
    /// winws2 FATAL не пишет: причину его отказа несёт строка «windivert: error …»
    /// (обсуждение №33, 22.10 — код 433 и больше ничего).
    /// </summary>
    [Fact]
    public void WinwsFailureLineIsTheReason()
    {
        const string line = "windivert: error opening filter: A device which does not exist was specified.";

        Assert.True(WinwsService.IsFailure(line));
        Assert.False(WinwsService.IsFailure("windivert initialized. capture is started."));
        Assert.False(WinwsService.IsFailure("Loading hostlist lists/error-pages.txt"));

        Assert.Equal(
            "процесс завершился с кодом 433: windivert: error opening filter: A device which does not exist was specified.",
            SupervisedService.ExitReason(433, line));
    }

    [Fact]
    public void Code433IsExplained()
    {
        Assert.Contains("WinDivert", NetZapret.Zapret.WinDivertDriver.Diagnose(433)?.Advice);
        Assert.Contains("GoodbyeDPI", NetZapret.Zapret.WinDivertDriver.Diagnose(433)?.Advice);
        Assert.Null(NetZapret.Zapret.WinDivertDriver.Diagnose(1));
    }

    /// <summary>
    /// Код из обсуждения №47 (29.10) — так его и показывает «Главная»: FWP_E_IN_USE
    /// знаковым числом.
    /// </summary>
    [Fact]
    public void FilterInUseIsExplained()
    {
        const int shown = -2144206838;

        Assert.Equal(NetZapret.Zapret.WinDivertDriver.FilterInUse, shown);

        var text = NetZapret.Zapret.WinDivertDriver.Diagnose(shown)?.Advice;

        Assert.NotNull(text);
        Assert.Contains("WinDivert", text);
        Assert.Contains("перезагрузите", text);
    }

    [Fact]
    public void FilterInUseWithVanguardMentionsRebootAndIsPermanent()
    {
        var vanguard = new Diagnostics.VanguardState(false, null, false, DriverInstalled: true);
        var diag = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterInUse,
            vanguard: vanguard);

        Assert.NotNull(diag);
        Assert.Equal("NZ-WD-WFP-INUSE", diag!.Code);
        Assert.True(diag.Permanent);
        Assert.Contains("Riot Vanguard", diag.Advice);
        Assert.Contains("Перезагрузка", diag.Advice);
    }

    [Theory]
    [InlineData(unchecked((int)0x8032000A), 0, true)]
    [InlineData(unchecked((int)0x80320009), 0, true)]
    [InlineData(unchecked((int)0x8032000A), 1, false)]
    [InlineData(433, 0, false)]
    [InlineData(2, 0, false)]
    [InlineData(null, 0, false)]
    public void WinwsShouldAttemptDriverResetOnlyOnceOnFilterInUse(int? exitCode, int repairs, bool expected)
    {
        Assert.Equal(expected, WinwsService.ShouldAttemptDriverReset(exitCode, repairs));
    }

    [Fact]
    public async Task WinwsServiceUnloadsDriverAndRecoversOnFilterInUse()
    {
        // Тест запускает cmd.exe и проверяет 32-битный код выхода Win32/WFP (на POSIX код выхода обрезается до 8 бит).
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"nz-winws-reset-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, "unloaded.flag");
        var script = Path.Combine(dir, "fake-winws.cmd");
        File.WriteAllText(script,
            "@echo off\r\n"
            + $"if exist \"{marker}\" (\r\n"
            + "  echo windivert initialized. capture is started.\r\n"
            + "  ping -n 30 127.0.0.1 >nul\r\n"
            + "  exit /b 0\r\n"
            + ") else (\r\n"
            + "  echo windivert: error opening filter: The object is referenced by other objects so cannot be deleted. 1>&2\r\n"
            + "  exit /b -2144206838\r\n"
            + ")\r\n");

        int unloadCalls = 0;
        var cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var service = new WinwsService(cmdExe, ["/c", script], dir)
        {
            UnloadSettleDelay = TimeSpan.Zero,
            UnloadDriverAsync = _ =>
            {
                unloadCalls++;
                File.WriteAllText(marker, "ok");
                return Task.FromResult(new NetZapret.Zapret.WinDivertDriver.UnloadResult(
                    true, "Драйвер перехвата выгружен (Monkey): файлы движка свободны."));
            },
        };

        try
        {
            bool started = await service.StartAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.True(started, $"Ожидали успешный старт после сброса драйвера, ошибка: {service.LastError}");
            Assert.Equal(1, unloadCalls);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task WinwsServiceDoesNotRetryWhenDriverUnloadFails()
    {
        // Тест запускает cmd.exe и проверяет 32-битный код выхода Win32/WFP (на POSIX код выхода обрезается до 8 бит).
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"nz-winws-nounload-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "fake-winws.cmd");
        File.WriteAllText(script,
            "@echo off\r\n"
            + "echo windivert: error opening filter: The object is referenced by other objects so cannot be deleted. 1>&2\r\n"
            + "exit /b -2144206838\r\n");

        int unloadCalls = 0;
        var cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var service = new WinwsService(cmdExe, ["/c", script], dir)
        {
            UnloadSettleDelay = TimeSpan.Zero,
            UnloadDriverAsync = _ =>
            {
                unloadCalls++;
                return Task.FromResult(new NetZapret.Zapret.WinDivertDriver.UnloadResult(
                    false, "Драйвер Monkey не выгружен: sc stop вернул 1052."));
            },
        };

        try
        {
            bool started = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(started);
            Assert.Equal(1, unloadCalls);
            Assert.Equal("NZ-WD-WFP-INUSE", service.LastErrorCode);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Найденный рядом обход назван по имени и с процессом, а служба с автозапуском —
    /// отдельно (владелец 24.10; случай знакомого 22.10: goodbyedpi.exe и служба GoodbyeDPI).
    /// </summary>
    [Fact]
    public void Code433NamesTheBypassFoundNearby()
    {
        Diagnostics.OtherBypass[] nearby =
        [
            new("GoodbyeDPI", "процесс goodbyedpi.exe, №5176", Running: true),
            new("GoodbyeDPI", "служба «GoodbyeDPI»", Running: false),
        ];

        var text = NetZapret.Zapret.WinDivertDriver.Diagnose(433, nearby)?.Advice;

        Assert.StartsWith("драйвер перехвата WinDivert занят: рядом работает GoodbyeDPI (процесс goodbyedpi.exe, №5176)", text);
        Assert.Contains("служба «GoodbyeDPI»", text);
        Assert.DoesNotContain("Zapret)", text);

        // Только служба, процесса нет — драйвер держит не она: общее объяснение.
        Assert.Equal(NetZapret.Zapret.WinDivertDriver.Diagnose(433)?.Advice, NetZapret.Zapret.WinDivertDriver.Diagnose(433, [nearby[1]])?.Advice);
        Assert.Null(NetZapret.Zapret.WinDivertDriver.Diagnose(1, nearby));
    }

    /// <summary>
    /// Выгрузка драйвера трогает только свой: под именем WinDivert свой драйвер
    /// держат GoodbyeDPI и другие обходы (22.10).
    /// </summary>
    [Theory]
    [InlineData(@"\??\C:\NetZapret\engines\zapret\exe\Monkey64.sys", true)]
    [InlineData(@"C:\NetZapret\engines\zapret\exe\Monkey64.sys", true)]
    [InlineData(@"\??\C:\GoodbyeDPI\x86_64\WinDivert64.sys", false)]
    [InlineData(@"\??\C:\Zapret\Dev\exe\Monkey64.sys", false)]
    [InlineData(@"System32\drivers\WinDivert.sys", false)]
    [InlineData(@"\??\C:\NetZapret\enginesX\Monkey64.sys", false)]
    [InlineData(null, false)]
    public void OnlyOurDriverIsOurs(string? imagePath, bool ours) =>
        Assert.Equal(ours, NetZapret.Zapret.WinDivertDriver.IsOurs(imagePath, @"C:\NetZapret\engines"));

    /// <summary>
    /// Код 2 у winws2: отличает удалённый антивирусом файл от застрявшего в памяти
    /// драйвера при наличии Monkey64.sys на диске (отчёт 04.12).
    /// </summary>
    [Fact]
    public void Code2DistinguishesMissingFileFromStuckDriverAndVanguard()
    {
        var missing = NetZapret.Zapret.WinDivertDriver.Diagnose(2, driverFilePresent: false)?.Advice;
        Assert.NotNull(missing);
        Assert.Contains("не найден", missing);
        Assert.Contains("Defender", missing);

        var stuckNoVanguard = NetZapret.Zapret.WinDivertDriver.Diagnose(2, driverFilePresent: true, vanguard: null)?.Advice;
        Assert.NotNull(stuckNoVanguard);
        Assert.Contains("перезагрузка", stuckNoVanguard);
        Assert.DoesNotContain("Vanguard", stuckNoVanguard);

        var vanguard = new Diagnostics.VanguardState(true, "VALORANT-Win64-Shipping", true, true);
        var stuckVanguard = NetZapret.Zapret.WinDivertDriver.Diagnose(2, driverFilePresent: true, vanguard: vanguard)?.Advice;
        Assert.NotNull(stuckVanguard);
        Assert.Contains("Riot Vanguard", stuckVanguard);
        Assert.Contains("перезагрузка", stuckVanguard);

        Assert.True(NetZapret.Zapret.WinDivertDriver.Diagnose(2, driverFilePresent: true)?.Permanent == true);
        Assert.False(NetZapret.Zapret.WinDivertDriver.Diagnose(2, driverFilePresent: false)?.Permanent == true);
        Assert.False(NetZapret.Zapret.WinDivertDriver.Diagnose(433, driverFilePresent: true)?.Permanent == true);
    }

    /// <summary>Code 38 у sing-box (Wintun застрял в памяти) распознаётся и объясняется.</summary>
    [Fact]
    public void SingBoxWintunStuckInMemoryIsExplained()
    {
        const string fatal = "FATAL[0015] start service: start inbound: start inbound/tun[tun-in]: "
            + "configure tun interface: The driver could not be loaded because a previous version of the driver is still in memory.";

        Assert.True(SingBoxService.IsDriverStuckInMemory(fatal));
        Assert.False(SingBoxService.IsDriverStuckInMemory("FATAL[0000] address already in use"));
        Assert.Null(SingBoxService.ExplainFatal("FATAL[0000] address already in use"));

        var plain = SingBoxService.ExplainFatal(fatal);
        Assert.NotNull(plain);
        Assert.Contains("Wintun", plain);
        Assert.Contains("перезагрузка", plain);
        Assert.DoesNotContain("Vanguard", plain);

        var withVanguard = SingBoxService.ExplainFatal(
            fatal, new Diagnostics.VanguardState(false, null, false, DriverInstalled: true));
        Assert.NotNull(withVanguard);
        Assert.Contains("Riot Vanguard", withVanguard);
        Assert.Contains("Wintun", withVanguard);
    }

    [Fact]
    public void VanguardScanClassifiesGameServiceAndDriver()
    {
        var none = Diagnostics.VanguardScan.Classify(["explorer", "steam"], driverInstalled: false);
        Assert.False(none.Present);
        Assert.False(none.Active);
        Assert.Equal("не найден", none.Describe());

        var driverOnly = Diagnostics.VanguardScan.Classify(["explorer"], driverInstalled: true);
        Assert.True(driverOnly.Present);
        Assert.False(driverOnly.Active);
        Assert.Contains("драйвер vgk установлен", driverOnly.Describe());

        var playing = Diagnostics.VanguardScan.Classify(
            ["explorer", "valorant-win64-shipping.exe", "vgc"], driverInstalled: true);
        Assert.True(playing.GameRunning);
        Assert.Equal("VALORANT-Win64-Shipping", playing.GameProcess);
        Assert.True(playing.ServiceRunning);
        Assert.True(playing.Active);
        Assert.Contains("VALORANT-Win64-Shipping", playing.Describe());
        Assert.Contains("vgc", playing.Describe());
    }

    [Theory]
    [InlineData(5, "NZ-WD-005", true)]
    [InlineData(87, "NZ-WD-087", true)]
    [InlineData(577, "NZ-WD-577", true)]
    [InlineData(654, "NZ-WD-654", true)]
    [InlineData(1058, "NZ-WD-1058", true)]
    [InlineData(1072, "NZ-WD-1072", true)]
    [InlineData(1275, "NZ-WD-1275", true)]
    [InlineData(1753, "NZ-WD-1753", true)]
    [InlineData(unchecked((int)0x8032000A), "NZ-WD-WFP-INUSE", false)]
    [InlineData(unchecked((int)0x80320009), "NZ-WD-WFP-INUSE", false)]
    [InlineData(unchecked((int)0x80320001), "NZ-WD-WFP-LAYER", false)]
    [InlineData(unchecked((int)0x80320003), "NZ-WD-WFP-LAYER", false)]
    [InlineData(unchecked((int)0x80320004), "NZ-WD-WFP-LAYER", false)]
    public void ExtendedWinDivertCodesAreDiagnosed(int exitCode, string expectedCode, bool expectedPermanent)
    {
        var diag = NetZapret.Zapret.WinDivertDriver.Diagnose(exitCode, fromDriver: true);
        Assert.NotNull(diag);
        Assert.Equal(expectedCode, diag.Code);
        Assert.Equal(expectedPermanent, diag.Permanent);
        Assert.False(string.IsNullOrWhiteSpace(diag.Advice));
    }

    /// <summary>
    /// Защита от ложного диагноза кода 2/5/87: если winws2 не печатал «windivert: … error»,
    /// отказ чтения списка или параметра не приписывается драйверу WinDivert.
    /// </summary>
    [Fact]
    public void SmallExitCodesWithoutWinDivertLineAreNotMisdiagnosedAsDriverStuck()
    {
        Assert.Null(NetZapret.Zapret.WinDivertDriver.Diagnose(2, driverFilePresent: true, fromDriver: false));
        Assert.Null(NetZapret.Zapret.WinDivertDriver.Diagnose(5, fromDriver: false));
        Assert.Null(NetZapret.Zapret.WinDivertDriver.Diagnose(87, fromDriver: false));

        var configErr = EngineErrors.DiagnoseWinws(2, "cannot open lists/missing.txt", driverFilePresent: true, fromDriver: false);
        Assert.NotNull(configErr);
        Assert.Equal("NZ-WD-CONFIG", configErr.Code);

        var dupErr = EngineErrors.DiagnoseWinws(1, "A copy of winws2 is already running with the same filter");
        Assert.NotNull(dupErr);
        Assert.Equal("NZ-WD-DUP", dupErr.Code);
    }

    [Theory]
    [InlineData("FATAL[0001] start service: start inbound/tun[tun-in]: configure tun interface: The driver could not be loaded because a previous version of the driver is still in memory.", "NZ-SB-WINTUN-MEM", true)]
    [InlineData("FATAL[0000] start service: start inbound/tun[tun-in]: configure tun interface: Cannot create a file when that file already exists.", "NZ-SB-TUN-EXISTS", false)]
    [InlineData("FATAL[0000] start service: start inbound/tun[tun-in]: configure tun interface: Access is denied.", "NZ-SB-WINTUN-LOAD", true)]
    [InlineData("FATAL[0000] start service: listen tcp 127.0.0.1:9090: bind: Only one usage of each socket address is normally permitted.", "NZ-SB-PORT-INUSE", false)]
    [InlineData("FATAL[0000] start service: listen tcp 127.0.0.1:9090: bind: An attempt was made to access a socket in a way forbidden by its access permissions.", "NZ-SB-PORT-FORBIDDEN", false)]
    [InlineData("FATAL[0000] start service: open cache runtime/engine-cache.db: bbolt timeout", "NZ-SB-CACHE", false)]
    [InlineData("FATAL[0000] start service: no available network interface", "NZ-SB-NO-IFACE", false)]
    [InlineData("FATAL[0000] decode config: initialize outbound[2]: unknown outbound", "NZ-SB-CONFIG", true)]
    public void SingBoxFatalCodesAreClassified(string fatal, string expectedCode, bool expectedPermanent)
    {
        var match = EngineErrors.DiagnoseSingBox(1, fatal);
        Assert.NotNull(match);
        Assert.Equal(expectedCode, match.Code);
        Assert.Equal(expectedPermanent, match.Permanent);
    }

    [Fact]
    public void SystemNtstatusAndAuxServiceCodesAreClassified()
    {
        var dll = EngineErrors.DiagnoseSystemExit(EngineErrors.StatusDllNotFound);
        Assert.NotNull(dll);
        Assert.Equal("NZ-SYS-DLL", dll.Code);
        Assert.True(dll.Permanent);
        Assert.DoesNotContain("wintun.dll", dll.Advice, StringComparison.OrdinalIgnoreCase);

        var wintunLoad = EngineErrors.DiagnoseSingBox(
            1,
            "FATAL[0015] start service: start inbound: start inbound/tun[tun-in]: configure tun interface: The system cannot find the file specified.");
        Assert.NotNull(wintunLoad);
        Assert.Equal("NZ-SB-WINTUN-LOAD", wintunLoad.Code);
        Assert.DoesNotContain("wintun.dll", wintunLoad.Advice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("sing-box.exe", wintunLoad.Advice, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("перезагрузите", wintunLoad.Advice, StringComparison.OrdinalIgnoreCase);

        var access = EngineErrors.DiagnoseSystemExit(EngineErrors.StatusAccessDenied);
        Assert.NotNull(access);
        Assert.Equal("NZ-SYS-ACCESS", access.Code);

        var crash = EngineErrors.DiagnoseSystemExit(EngineErrors.StatusAccessViolation);
        Assert.NotNull(crash);
        Assert.Equal("NZ-SYS-CRASH", crash.Code);
        Assert.Contains("0xC0000005", crash.Title);

        Assert.Equal("-2144206838 (0x8032000A)", EngineErrors.FormatExitCode(NetZapret.Zapret.WinDivertDriver.FilterInUse));
        Assert.Equal("433", EngineErrors.FormatExitCode(433));

        var tgPort = EngineErrors.DiagnoseAuxService(TgWsProxyService.ServiceName, 1, "Error: os error 10048");
        Assert.NotNull(tgPort);
        Assert.Equal("NZ-PORT-INUSE", tgPort.Code);

        var dnsPort = EngineErrors.DiagnoseAuxService(DnsCryptService.ServiceName, 1, "[FATAL] bind: forbidden by its access permissions");
        Assert.NotNull(dnsPort);
        Assert.Equal("NZ-PORT-FORBIDDEN", dnsPort.Code);

        var dnsNoServer = EngineErrors.DiagnoseAuxService(DnsCryptService.ServiceName, 1, "[FATAL] No servers configured");
        Assert.NotNull(dnsNoServer);
        Assert.Equal("NZ-DNS-NO-SERVER", dnsNoServer.Code);

        var statusWithCode = EngineHealth.Status(new ServiceState
        {
            Name = "winws2",
            Health = ServiceHealth.Faulted,
            LastError = "процесс завершился с кодом 1753",
            LastErrorCode = "NZ-WD-1753",
        });
        Assert.Contains("[NZ-WD-1753]", statusWithCode);
    }

    [Fact]
    public void OutboundWsaEaccesIsClassifiedAsFirewallBlockedNotPortForbidden()
    {
        const string tgOutbound =
            "2026-12-10T13:49:15.096238Z  WARN tg_ws_proxy_rs::server: Failed to fetch default CF domain list "
            + "(TCP connect: Сделана попытка доступа к сокету методом, запрещенным правами доступа. (os error 10013))";
        var tgMatch = EngineErrors.DiagnoseAuxService(TgWsProxyService.ServiceName, 1, tgOutbound);
        Assert.NotNull(tgMatch);
        Assert.Equal("NZ-FW-BLOCKED", tgMatch.Code);
        Assert.False(tgMatch.Permanent);

        const string tgBind =
            "cannot bind 127.0.0.1:1443: Сделана попытка доступа к сокету методом, запрещенным правами доступа. (os error 10013)";
        var tgBindMatch = EngineErrors.DiagnoseAuxService(TgWsProxyService.ServiceName, 1, tgBind);
        Assert.NotNull(tgBindMatch);
        Assert.Equal("NZ-PORT-FORBIDDEN", tgBindMatch.Code);

        const string sbOutbound =
            "ERROR[0008] [3294712406 0ms] router: process DNS packet: dial tcp 8.8.4.4:443: connectex: "
            + "An attempt was made to access a socket in a way forbidden by its access permissions.";
        var now = new DateTimeOffset(2026, 12, 10, 16, 50, 0, TimeSpan.FromHours(3));
        var findings = EngineErrors.ScanReport(null, null, [("sing-box.log", sbOutbound)], now);
        var finding = Assert.Single(findings);
        Assert.Equal("NZ-FW-BLOCKED", finding.Code);
    }

    /// <summary>
    /// Неперехваченное SEH-исключение LuaJIT (0xE24C4A00..05, на практике 0xE24C4A02 = LUA_ERRRUN,
    /// отчёт NZ-60EABA 11.12) классифицируется только у winws2 как NZ-WD-LUA-PANIC и подхватывается
    /// при сканировании supervisor.log.
    /// </summary>
    [Fact]
    public void LuaJitPanicExitCodeIsClassifiedForWinwsOnly()
    {
        const int luaErrRun = unchecked((int)0xE24C4A02); // -498316798

        Assert.True(EngineErrors.IsLuaJitPanic(unchecked((int)0xE24C4A00)));
        Assert.True(EngineErrors.IsLuaJitPanic(luaErrRun));
        Assert.True(EngineErrors.IsLuaJitPanic(unchecked((int)0xE24C4A05)));
        Assert.False(EngineErrors.IsLuaJitPanic(0));
        Assert.False(EngineErrors.IsLuaJitPanic(1));
        Assert.False(EngineErrors.IsLuaJitPanic(EngineErrors.StatusAccessViolation));
        Assert.False(EngineErrors.IsLuaJitPanic(unchecked((int)0xE24C4A06)));

        var winws = EngineErrors.DiagnoseWinws(luaErrRun, null);
        Assert.NotNull(winws);
        Assert.Equal("NZ-WD-LUA-PANIC", winws.Code);
        Assert.False(winws.Permanent);
        Assert.Contains("0xE24C4A02", winws.Title);

        Assert.Null(EngineErrors.DiagnoseSingBox(luaErrRun, null));
        Assert.Null(EngineErrors.DiagnoseAuxService(TgWsProxyService.ServiceName, luaErrRun, null));

        const string supLog =
            "2026-12-11 08:31:25 winws2: процесс исчез — процесс завершился с кодом -498316798 (0xE24C4A02)";
        var now = new DateTimeOffset(2026, 12, 11, 9, 0, 0, TimeSpan.FromHours(3));
        var findings = EngineErrors.ScanReport(null, null, [("supervisor.log", supLog)], now);
        var finding = Assert.Single(findings);
        Assert.Equal("NZ-WD-LUA-PANIC", finding.Code);
        Assert.Contains("0xE24C4A02", finding.Title);
    }

    /// <summary>
    /// Отчёты NZ-828EA1 и NZ-928E9F (12.12): после выгрузки драйвера Monkey повторный отказ
    /// winws2 с 0x8032000A означает залипание системной подсистемы WFP/BFE — ошибка становится
    /// постоянной и советует полную перезагрузку вместо бесконечных рестартов.
    /// </summary>
    [Fact]
    public async Task WinwsServiceMarksWfpInUsePermanentWhenFilterRemainsBusyAfterUnload()
    {
        // Тест запускает cmd.exe и проверяет 32-битный код выхода Win32/WFP (на POSIX код выхода обрезается до 8 бит).
        if (!OperatingSystem.IsWindows())
            return;

        var diag = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterInUse,
            afterDriverReset: true);
        Assert.NotNull(diag);
        Assert.Equal("NZ-WD-WFP-INUSE", diag.Code);
        Assert.True(diag.Permanent);
        Assert.Contains("WFP", diag.Advice);
        Assert.Contains("Перезагрузка", diag.Advice);

        var dir = Path.Combine(Path.GetTempPath(), $"nz-winws-wfpstuck-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "fake-winws.cmd");
        File.WriteAllText(script,
            "@echo off\r\n"
            + "echo windivert: error opening filter: The object is referenced by other objects so cannot be deleted. 1>&2\r\n"
            + "exit /b -2144206838\r\n");

        int unloadCalls = 0;
        var cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var service = new WinwsService(cmdExe, ["/c", script], dir)
        {
            UnloadSettleDelay = TimeSpan.Zero,
            DetectVanguard = () => new(false, null, false, false),
            DetectNearby = () => [],
            UnloadDriverAsync = _ =>
            {
                unloadCalls++;
                return Task.FromResult(new NetZapret.Zapret.WinDivertDriver.UnloadResult(
                    true, "Драйвер перехвата выгружен (Monkey): файлы движка свободны."));
            },
        };

        try
        {
            bool first = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(first);
            Assert.Equal(1, unloadCalls);
            Assert.Equal("NZ-WD-WFP-INUSE", service.LastErrorCode);
            Assert.True(service.PermanentStartFailure);
            Assert.Contains("Перезагрузка", service.LastError);

            // Повторный запуск после уже провалившейся выгрузки драйвера не должен снова выгружать Monkey.
            bool second = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(second);
            Assert.Equal(1, unloadCalls);
            Assert.True(service.PermanentStartFailure);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ScanReportClassifiesKillSwitchWfpInUseAsNzWfpInUse()
    {
        const string supLog =
            "[супервизор] === запуск (PID 7180, 2026-12-12 00:23:10) ===\n"
            + "Защита DNS не включилась (kill switch: не удалось применить правила, код 0x8032000A) — движки работают без неё.";
        var now = new DateTimeOffset(2026, 12, 12, 0, 30, 0, TimeSpan.FromHours(3));
        var findings = EngineErrors.ScanReport(null, null, [("supervisor.log", supLog)], now);
        var finding = Assert.Single(findings);
        Assert.Equal("NZ-WFP-INUSE", finding.Code);
        Assert.Contains("0x8032000A", finding.Title);
        Assert.Contains("Перезагрузка", finding.Advice);
    }

    /// <summary>
    /// При 0x80320009 (FWP_E_ALREADY_EXISTS) драйвер Monkey иногда уже успел выгрузиться сам
    /// (sc stop вернул 1062, отчёт NZ-5CC0D7 14.12): надзор всё равно ждёт освобождения WFP
    /// и один раз повторяет запуск внутри StartAsync, не сваливая winws2 в Dead.
    /// </summary>
    [Fact]
    public async Task WinwsServiceRetriesOnceWhenDriverAlreadyStoppedOnWfpExists()
    {
        // Тест запускает cmd.exe и проверяет 32-битный код выхода Win32/WFP (на POSIX код выхода обрезается до 8 бит).
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"nz-winws-already-stopped-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var marker = Path.Combine(dir, "ok.flag");
        var script = Path.Combine(dir, "fake-winws.cmd");
        File.WriteAllText(script,
            "@echo off\r\n"
            + $"if exist \"{marker}\" (\r\n"
            + "  echo windivert initialized. capture is started.\r\n"
            + "  ping -n 30 127.0.0.1 >nul\r\n"
            + "  exit /b 0\r\n"
            + ") else (\r\n"
            + "  echo windivert: error opening filter: An object with that GUID or LUID already exists. 1>&2\r\n"
            + "  exit /b -2144206839\r\n"
            + ")\r\n");

        int unloadCalls = 0;
        var cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var service = new WinwsService(cmdExe, ["/c", script], dir)
        {
            UnloadSettleDelay = TimeSpan.Zero,
            UnloadDriverAsync = _ =>
            {
                unloadCalls++;
                File.WriteAllText(marker, "ok");
                return Task.FromResult(new NetZapret.Zapret.WinDivertDriver.UnloadResult(
                    Unloaded: false,
                    Message: "Драйвер перехвата не был загружен.",
                    AlreadyStopped: true));
            },
        };

        try
        {
            bool started = await service.StartAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            Assert.True(started, $"Ожидали успешный старт после паузы WFP, ошибка: {service.LastError}");
            Assert.Equal(1, unloadCalls);
            Assert.False(service.PermanentStartFailure);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Если после AlreadyStopped повтор внутри StartAsync тоже вернул 0x80320009,
    /// PermanentStartFailure остаётся false: мы не выгружали Monkey, и обычный
    /// перезапуск надзора через пару секунд всё ещё может поднять winws2.
    /// </summary>
    [Fact]
    public async Task WinwsServiceAlreadyStoppedRetryFailureKeepsNonPermanent()
    {
        // Тест запускает cmd.exe и проверяет 32-битный код выхода Win32/WFP (на POSIX код выхода обрезается до 8 бит).
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"nz-winws-already-stopped-fail-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "fake-winws.cmd");
        File.WriteAllText(script,
            "@echo off\r\n"
            + "echo windivert: error opening filter: An object with that GUID or LUID already exists. 1>&2\r\n"
            + "exit /b -2144206839\r\n");

        int unloadCalls = 0;
        var cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var service = new WinwsService(cmdExe, ["/c", script], dir)
        {
            UnloadSettleDelay = TimeSpan.Zero,
            DetectVanguard = () => new(false, null, false, false),
            DetectNearby = () => [],
            UnloadDriverAsync = _ =>
            {
                unloadCalls++;
                return Task.FromResult(new NetZapret.Zapret.WinDivertDriver.UnloadResult(
                    Unloaded: false,
                    Message: "Драйвер перехвата не был загружен.",
                    AlreadyStopped: true));
            },
        };

        try
        {
            bool started = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(started);
            Assert.Equal(1, unloadCalls);
            Assert.Equal("NZ-WD-WFP-INUSE", service.LastErrorCode);
            Assert.False(service.PermanentStartFailure);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// В <c>errors.txt</c> и <c>summary.txt</c> ошибки из прежних запусков (до последнего
    /// баннера запуска) помечаются «из прошлых запусков» с точной датой последнего раза
    /// (включая расчёт <c>FATAL[0018]</c> относительно времени запуска <c>sing-box</c>,
    /// отчёт NZ-2C3C98, 14.12).
    /// </summary>
    [Fact]
    public void ScanReportTracksLastSeenAndHistoricalRunsWithSingBoxElapsedSeconds()
    {
        const string singBoxLog =
            "[супервизор] === запуск DNS (PID 4416, 2026-12-08 20:10:32) ===\n"
            + "FATAL[0018] start service: start inbound: start inbound/tun[tun-in]: configure tun interface: (create adapter: Cannot create a file when that file already exists. | open existing adapter: Element not found.)\n"
            + "[супервизор] === запуск DNS (PID 22536, 2026-12-14 10:24:25) ===\n"
            + "[супервизор 2026-12-14 10:25:00] DNS: резолвер Google (8.8.4.4) снова отвечает — имена спрашиваются у него.\n";

        const string supervisorLog =
            "2026-12-14 10:24:23 супервизор запущен, PID 1236\n"
            + "2026-12-14 10:24:28 winws2: процесс исчез — процесс завершился с кодом -498316798\n";

        var now = new DateTimeOffset(2026, 12, 14, 13, 22, 37, TimeSpan.FromHours(3));
        var findings = EngineErrors.ScanReport(
            null,
            null,
            [("sing-box.log", singBoxLog), ("supervisor.log", supervisorLog)],
            now);

        Assert.Equal(2, findings.Count);
        // Ошибка текущего запуска идёт раньше исторической.
        Assert.Equal("NZ-WD-LUA-PANIC", findings[0].Code);
        Assert.True(findings[0].InLatestRun);
        Assert.Equal(new DateTime(2026, 12, 14, 10, 24, 28), findings[0].LastSeen);

        var old = findings[1];
        Assert.Equal("NZ-SB-TUN-EXISTS", old.Code);
        Assert.False(old.InLatestRun);
        Assert.Equal(new DateTime(2026, 12, 8, 20, 10, 50), old.LastSeen);

        var report = EngineErrors.FormatReport(null, null, findings);
        Assert.Contains("Последний раз: 14.12.2026 10:24:28", report);
        Assert.Contains("Последний раз: 08.12.2026 20:10:50 (из прошлых запусков)", report);

        var summary = EngineErrors.FormatSummaryBlock(findings);
        Assert.Contains("из прошлых запусков, посл. 08.12 20:10", summary);
        Assert.DoesNotContain("[NZ-WD-LUA-PANIC] — из прошлых запусков", summary);
    }

    [Fact]
    public void WinDivertDriverFormatUnloadMessageIncludesScStopCode()
    {
        Assert.Equal(
            "Драйвер перехвата не был загружен (Monkey: 1062).",
            NetZapret.Zapret.WinDivertDriver.FormatUnloadMessage([], ["Monkey: 1062"], []));

        Assert.Equal(
            "Драйвер перехвата не был загружен (служб в реестре нет).",
            NetZapret.Zapret.WinDivertDriver.FormatUnloadMessage([], [], []));

        Assert.Equal(
            "Драйвер перехвата выгружен (Monkey): файлы движка свободны. Чужие драйверы не тронуты: WinDivert (WinDivert64.sys).",
            NetZapret.Zapret.WinDivertDriver.FormatUnloadMessage(["Monkey"], [], ["WinDivert (WinDivert64.sys)"]));
    }

    /// <summary>
    /// Отчёт NZ-7C5F6D (14.12): протухшие записи в <c>update-failed.log</c> старше 7 дней
    /// (21.11) не должны поднимать <c>NZ-UPD-LOCKED</c> / <c>NZ-UPD-FAILED</c> в свежем отчёте.
    /// </summary>
    [Fact]
    public void OldUpdateFailedLogIsFilteredByFreshness()
    {
        const string staleLog =
            "2026.11.21 15:01:26 подмена: 1011 файлов, заменено раньше — 0\n"
            + "2026.11.21 15:01:37 ERROR 32 Copying File NetZapret.exe: The process cannot access the file because it is being used by another process.\n";

        var now = new DateTimeOffset(2026, 12, 14, 23, 53, 22, TimeSpan.FromHours(3));
        var staleFindings = EngineErrors.ScanReport(null, null, [("update-failed.log", staleLog)], now);
        Assert.Empty(staleFindings);

        const string freshLog =
            "2026.11.21 15:01:37 ERROR 32 Copying File NetZapret.exe: being used by another process.\n"
            + "2026.12.14 23:10:00 ERROR 32 Copying File sing-box.exe: being used by another process.\n";

        var freshFindings = EngineErrors.ScanReport(null, null, [("update-failed.log", freshLog)], now);
        var finding = Assert.Single(freshFindings);
        Assert.Equal("NZ-UPD-LOCKED", finding.Code);
        Assert.Equal(1, finding.Count);
        Assert.Equal(new DateTime(2026, 12, 14, 23, 10, 0), finding.LastSeen);
    }

    /// <summary>
    /// Отчёт NZ-A6478C (25.12): записи <c>dnscrypt-proxy.log</c> с датой в квадратных скобках
    /// (<c>[2026-11-19 15:49:39] [FATAL] ...</c>) старше 7 дней не должны попадать в коды ошибок
    /// свежего отчёта, а свежие записи получают точную дату <c>LastSeen</c>.
    /// </summary>
    [Fact]
    public void DnscryptProxyLogIgnoresStaleBracketedEntriesOlderThan7Days()
    {
        const string staleLog =
            "[супервизор] режим DNSCrypt, 127.0.0.1:53530\n"
            + "[2026-11-19 15:49:39] [NOTICE] dnscrypt-proxy 2.1.20\n"
            + "[2026-11-19 15:49:39] [FATAL] listen udp4 127.0.0.1:53530: bind: An attempt was made to access a socket in a way forbidden by its access permissions.\n";

        var now = new DateTimeOffset(2026, 12, 25, 3, 17, 46, TimeSpan.FromHours(3));
        Assert.Empty(EngineErrors.ScanReport(null, null, [("dnscrypt-proxy.log", staleLog)], now));

        const string mixedLog =
            staleLog
            + "[2026-12-24 12:30:05] [FATAL] listen udp4 127.0.0.1:53530: bind: An attempt was made to access a socket in a way forbidden by its access permissions.\n";

        var findings = EngineErrors.ScanReport(null, null, [("dnscrypt-proxy.log", mixedLog)], now);
        var finding = Assert.Single(findings);
        Assert.Equal("NZ-PORT-FORBIDDEN", finding.Code);
        Assert.Equal(1, finding.Count);
        Assert.Equal(new DateTime(2026, 12, 24, 12, 30, 5), finding.LastSeen);
    }

    /// <summary>
    /// Отчёт NZ-7C5F6D (14.12): подписка с одной заглушкой <c>Limit of devices reached</c> (0.0.0.0:1)
    /// даёт 0 рабочих серверов; <see cref="TunnelEndpoints.TryHasProxyExits"/> отличает такой конфиг
    /// с одним <c>direct</c> от рабочего, а <see cref="Doctor.CheckTunnelConfigExits"/> сообщает
    /// правду вместо ложного обвинения стороннего DNS.
    /// </summary>
    [Fact]
    public void EmptyTunnelConfigWithoutProxyExitsIsDetectedByTunnelEndpointsAndDoctor()
    {
        var stub = new NetZapret.Subscriptions.ProxyServer
        {
            Tag = "Limit of devices reached",
            Protocol = NetZapret.Subscriptions.ProxyProtocol.Vless,
            Host = "0.0.0.0",
            Port = 1,
            Credential = "00000000-0000-0000-0000-000000000000",
        };
        Assert.False(stub.IsUsableOutbound);

        var engine = NetZapret.Core.Rules.RuleSetLoader.Load("mode: selective\nrules: []\n");
        var compiler = new NetZapret.Proxy.SingBoxConfigCompiler();
        var emptyResult = compiler.Compile(engine.RuleSet, [stub], new NetZapret.Proxy.SingBoxOptions());

        Assert.Empty(emptyResult.UsedServers);
        Assert.Single(emptyResult.SkippedServers);

        var msg = NetZapret.Proxy.SingBoxConfigCompiler.DescribeNoUsableServers(emptyResult.SkippedServers);
        Assert.Contains("Limit of devices reached", msg);
        Assert.Contains("заглушка", msg);

        var emptyPath = Path.Combine(Path.GetTempPath(), $"nz-empty-sb-{Guid.NewGuid():N}.json");
        var validPath = Path.Combine(Path.GetTempPath(), $"nz-valid-sb-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(emptyPath, emptyResult.Json);
            Assert.False(NetZapret.Proxy.TunnelEndpoints.TryHasProxyExits(emptyPath));
            Assert.False(NetZapret.Proxy.TunnelEndpoints.HasProxyExits(emptyPath));

            var check = Doctor.CheckTunnelConfigExits(emptyPath);
            Assert.NotNull(check);
            Assert.Equal(DoctorLevel.Bad, check.Level);
            Assert.False(check.OfferReport);
            Assert.Contains("нет ни одного рабочего VPN-сервера", check.Text);

            var validServer = new NetZapret.Subscriptions.ProxyServer
            {
                Tag = "EU-1",
                Protocol = NetZapret.Subscriptions.ProxyProtocol.Vless,
                Host = "203.0.113.10",
                Port = 443,
                Credential = "11111111-1111-1111-1111-111111111111",
            };
            var validResult = compiler.Compile(engine.RuleSet, [validServer], new NetZapret.Proxy.SingBoxOptions());
            File.WriteAllText(validPath, validResult.Json);

            Assert.True(NetZapret.Proxy.TunnelEndpoints.TryHasProxyExits(validPath));
            Assert.Null(Doctor.CheckTunnelConfigExits(validPath));
            Assert.Null(NetZapret.Proxy.TunnelEndpoints.TryHasProxyExits(validPath + ".missing"));
        }
        finally
        {
            if (File.Exists(emptyPath)) File.Delete(emptyPath);
            if (File.Exists(validPath)) File.Delete(validPath);
        }
    }

    /// <summary>
    /// Отчёт NZ-74D054 (17.12): при FWP_E_IN_USE / FWP_E_ALREADY_EXISTS чужой обход
    /// (запущенный процесс или служба автозапуска вроде «zapret») должен попадать в диагноз
    /// NZ-WD-WFP-INUSE как до, так и после выгрузки Monkey (и вместе с Riot Vanguard).
    /// </summary>
    [Fact]
    public void FilterInUseNamesCompetingBypassProcessAndService()
    {
        Diagnostics.OtherBypass[] svcOnly = [new("Zapret (winws)", "служба «zapret»", Running: false)];
        Diagnostics.OtherBypass[] runningAndSvc =
        [
            new("Zapret (winws)", "процесс winws.exe, №3860", Running: true),
            new("Zapret (winws)", "служба «zapret»", Running: false),
        ];

        var beforeReset = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterInUse,
            nearby: svcOnly,
            afterDriverReset: false);
        Assert.NotNull(beforeReset);
        Assert.Equal("NZ-WD-WFP-INUSE", beforeReset!.Code);
        Assert.False(beforeReset.Permanent);
        Assert.Contains("служба «zapret»", beforeReset.Advice);
        Assert.Contains("services.msc", beforeReset.Advice);

        var afterResetSvc = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterInUse,
            nearby: svcOnly,
            afterDriverReset: true);
        Assert.NotNull(afterResetSvc);
        Assert.Equal("NZ-WD-WFP-INUSE", afterResetSvc!.Code);
        Assert.True(afterResetSvc.Permanent);
        Assert.Contains("WFP", afterResetSvc.Advice);
        Assert.Contains("служба «zapret»", afterResetSvc.Advice);
        Assert.Contains("Перезагрузка", afterResetSvc.Advice);

        var afterResetRunning = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterAlreadyExists,
            nearby: runningAndSvc,
            afterDriverReset: true);
        Assert.NotNull(afterResetRunning);
        Assert.Equal("NZ-WD-WFP-INUSE", afterResetRunning!.Code);
        Assert.True(afterResetRunning.Permanent);
        Assert.Contains("процесс winws.exe, №3860", afterResetRunning.Advice);
        Assert.Contains("служба «zapret»", afterResetRunning.Advice);
        Assert.Contains("Перезагрузка", afterResetRunning.Advice);

        var withVanguard = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterInUse,
            nearby: svcOnly,
            vanguard: new Diagnostics.VanguardState(false, null, false, DriverInstalled: true));
        Assert.NotNull(withVanguard);
        Assert.True(withVanguard!.Permanent);
        Assert.Contains("Riot Vanguard", withVanguard.Advice);
        Assert.Contains("служба «zapret»", withVanguard.Advice);
    }

    [Fact]
    public async Task WinwsServiceIncludesNearbyBypassInWfpInUseErrorAfterUnload()
    {
        // Тест запускает cmd.exe и проверяет 32-битный код выхода Win32/WFP (на POSIX код выхода обрезается до 8 бит).
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"nz-winws-nearby-wfp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "fake-winws.cmd");
        File.WriteAllText(script,
            "@echo off\r\n"
            + "echo windivert: error opening filter: The object is referenced by other objects so cannot be deleted. 1>&2\r\n"
            + "exit /b -2144206838\r\n");

        var cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var service = new WinwsService(cmdExe, ["/c", script], dir)
        {
            UnloadSettleDelay = TimeSpan.Zero,
            DetectVanguard = () => new(false, null, false, false),
            DetectNearby = () => [new("Zapret (winws)", "служба «zapret»", Running: false)],
            UnloadDriverAsync = _ => Task.FromResult(new NetZapret.Zapret.WinDivertDriver.UnloadResult(
                true, "Драйвер перехвата выгружен (Monkey): файлы движка свободны.")),
        };

        try
        {
            bool started = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(started);
            Assert.Equal("NZ-WD-WFP-INUSE", service.LastErrorCode);
            Assert.True(service.PermanentStartFailure);
            Assert.Contains("служба «zapret»", service.LastError);
            Assert.Contains("Перезагрузка", service.LastError);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Отчёт NZ-41D7F9 (18.12): при FWP_E_IN_USE / FWP_E_ALREADY_EXISTS и загруженном в ядре
    /// чужом драйвере перехвата (например WinDivert64.sys от службы «zapret») диагноз сразу
    /// помечается Permanent=true и называет чужой драйвер, а WinwsService не тратит 5 перезапусков.
    /// </summary>
    [Fact]
    public void FilterInUseWithRunningForeignDriverIsPermanentAndNamesDriver()
    {
        string[] foreign = ["WinDivert (WinDivert64.sys)"];
        Diagnostics.OtherBypass[] svcOnly = [new("Zapret (winws)", "служба «zapret»", Running: false)];
        Diagnostics.OtherBypass[] running = [new("Zapret (winws)", "процесс winws.exe, №3860", Running: true)];

        var alone = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterInUse,
            runningForeignDrivers: foreign);
        Assert.NotNull(alone);
        Assert.Equal("NZ-WD-WFP-INUSE", alone!.Code);
        Assert.True(alone.Permanent);
        Assert.Contains("WinDivert (WinDivert64.sys)", alone.Advice);
        Assert.Contains("Перезагрузка", alone.Advice);

        var withSvc = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterInUse,
            nearby: svcOnly,
            runningForeignDrivers: foreign);
        Assert.NotNull(withSvc);
        Assert.True(withSvc!.Permanent);
        Assert.Contains("WinDivert (WinDivert64.sys)", withSvc.Advice);
        Assert.Contains("служба «zapret»", withSvc.Advice);

        var withRunning = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterAlreadyExists,
            nearby: running,
            runningForeignDrivers: foreign);
        Assert.NotNull(withRunning);
        Assert.True(withRunning!.Permanent);
        Assert.Contains("WinDivert (WinDivert64.sys)", withRunning.Advice);
        Assert.Contains("процесс winws.exe, №3860", withRunning.Advice);

        var withVanguard = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.FilterInUse,
            nearby: svcOnly,
            vanguard: new Diagnostics.VanguardState(false, null, false, DriverInstalled: true),
            runningForeignDrivers: foreign);
        Assert.NotNull(withVanguard);
        Assert.True(withVanguard!.Permanent);
        Assert.Contains("Riot Vanguard", withVanguard.Advice);
        Assert.Contains("WinDivert (WinDivert64.sys)", withVanguard.Advice);
    }

    [Fact]
    public async Task WinwsServiceStopsImmediatelyWhenForeignWinDivertDriverIsRunning()
    {
        // Тест запускает cmd.exe и проверяет 32-битный код выхода Win32/WFP (на POSIX код выхода обрезается до 8 бит).
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"nz-winws-foreign-drv-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "fake-winws.cmd");
        File.WriteAllText(script,
            "@echo off\r\n"
            + "echo windivert: error opening filter: The object is referenced by other objects so cannot be deleted. 1>&2\r\n"
            + "exit /b -2144206838\r\n");

        int unloadCalls = 0;
        var cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var service = new WinwsService(cmdExe, ["/c", script], dir)
        {
            UnloadSettleDelay = TimeSpan.Zero,
            DetectVanguard = () => new(false, null, false, false),
            DetectNearby = () => [new("Zapret (winws)", "служба «zapret»", Running: false)],
            UnloadDriverAsync = _ =>
            {
                unloadCalls++;
                return Task.FromResult(new NetZapret.Zapret.WinDivertDriver.UnloadResult(
                    Unloaded: false,
                    Message: "Драйвер перехвата не был загружен. Чужие драйверы не тронуты: WinDivert (WinDivert64.sys).",
                    AlreadyStopped: false,
                    RunningForeignDrivers: ["WinDivert (WinDivert64.sys)"]));
            },
        };

        try
        {
            bool first = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(first);
            Assert.Equal(1, unloadCalls);
            Assert.Equal("NZ-WD-WFP-INUSE", service.LastErrorCode);
            Assert.True(service.PermanentStartFailure);
            Assert.Contains("WinDivert (WinDivert64.sys)", service.LastError);
            Assert.Contains("служба «zapret»", service.LastError);

            // Повторный старт не должен снова дёргать выгрузку при уже найденном чужом драйвере.
            bool second = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(second);
            Assert.Equal(1, unloadCalls);
            Assert.True(service.PermanentStartFailure);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Отчёт NZ-221A3F (20.12): когда драйвер Monkey застрял в SCM в состоянии
    /// <c>SERVICE_STOP_PENDING</c> («останавливается»), код 433 должен сразу получать
    /// <c>Permanent: true</c> и совет про полную перезагрузку без догадок о GoodbyeDPI.
    /// </summary>
    [Fact]
    public void WinDivert433WithStopPendingDriverIsPermanentAndExplainsReboot()
    {
        var stuck = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.NoSuchDevice,
            nearby: [],
            fromDriver: true,
            stoppingDrivers: ["Monkey"]);

        Assert.NotNull(stuck);
        Assert.Equal("NZ-WD-433", stuck!.Code);
        Assert.True(stuck.Permanent);
        Assert.Contains("STOP_PENDING", stuck.Title);
        Assert.Contains("Monkey", stuck.Advice);
        Assert.Contains("Перезагрузка", stuck.Advice);
        Assert.DoesNotContain("GoodbyeDPI", stuck.Advice);

        var withBypass = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.NoSuchDevice,
            nearby: [new Diagnostics.OtherBypass("GoodbyeDPI", "процесс goodbyedpi.exe", Running: true)],
            fromDriver: true,
            stoppingDrivers: ["Monkey"]);

        Assert.NotNull(withBypass);
        Assert.True(withBypass!.Permanent);
        Assert.Contains("STOP_PENDING", withBypass.Advice);
        Assert.Contains("GoodbyeDPI", withBypass.Advice);

        var pendingMsg = NetZapret.Zapret.WinDivertDriver.FormatUnloadMessage(
            stopped: [],
            alreadyStoppedDetails: [],
            foreign: [],
            stoppingPending: ["Monkey"]);
        Assert.Contains("STOP_PENDING", pendingMsg);
        Assert.Contains("Monkey", pendingMsg);
        Assert.DoesNotContain("файлы движка свободны", pendingMsg);
    }

    [Fact]
    public async Task WinwsServiceMarks433PermanentWhenMonkeyIsStopPending()
    {
        // Тест запускает cmd.exe и проверяет код выхода Win32 433 (на POSIX код выхода обрезается до 8 бит).
        if (!OperatingSystem.IsWindows())
            return;

        var dir = Path.Combine(Path.GetTempPath(), $"nz-winws-stop-pending-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "fake-winws-433.cmd");
        File.WriteAllText(script,
            "@echo off\r\n"
            + "echo windivert: error opening filter: A device which does not exist was specified. 1>&2\r\n"
            + "exit /b 433\r\n");

        var cmdExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var service = new WinwsService(cmdExe, ["/c", script], dir)
        {
            DetectNearby = () => [],
            DetectStoppingDrivers = () => ["Monkey"],
        };

        try
        {
            bool started = await service.StartAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(started);
            Assert.Equal("NZ-WD-433", service.LastErrorCode);
            Assert.True(service.PermanentStartFailure);
            Assert.Contains("STOP_PENDING", service.LastError);
            Assert.Contains("Перезагрузка", service.LastError);
        }
        finally
        {
            await service.StopAsync(CancellationToken.None);
            service.Dispose();
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void DriverBlocked1275DistinguishesArm64FromX64()
    {
        var arm64 = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.DriverBlocked,
            fromDriver: true,
            osArchitecture: System.Runtime.InteropServices.Architecture.Arm64);

        Assert.NotNull(arm64);
        Assert.Equal("NZ-WD-1275", arm64!.Code);
        Assert.True(arm64.Permanent);
        Assert.Contains("ARM64", arm64.Title);
        Assert.Contains("Туннель", arm64.Advice);
        Assert.DoesNotContain("HVCI", arm64.Advice);

        var x64 = NetZapret.Zapret.WinDivertDriver.Diagnose(
            NetZapret.Zapret.WinDivertDriver.DriverBlocked,
            fromDriver: true,
            osArchitecture: System.Runtime.InteropServices.Architecture.X64);

        Assert.NotNull(x64);
        Assert.Equal("NZ-WD-1275", x64!.Code);
        Assert.True(x64.Permanent);
        Assert.Contains("HVCI", x64.Advice);
        Assert.DoesNotContain("ARM64", x64.Title);
    }

    /// <summary>
    /// Отчёты NZ-8DDC8B и NZ-D670AC (23.12): многострочный стек в <c>gui.log</c> с кадрами
    /// <c>ConvertHresultToException</c>/<c>ExceptionWrapper</c>/<c>---&gt;</c> считается одной
    /// записью на сбой, а безвредный шум выгрузки WPF CRT (<c>_app_exit_callback</c>) отбрасывается.
    /// </summary>
    [Fact]
    public void GuiLogScanCountsEntriesNotStackFramesAndSkipsWpfExitNoise()
    {
        var now = new DateTimeOffset(2026, 12, 23, 18, 0, 0, TimeSpan.FromHours(3));
        const string guiLog = """
            2026-12-23 17:40:00  System.IO.FileNotFoundException: Unable to find the specified file.
               at MS.Internal.Text.TextInterface.Native.Util.ConvertHresultToException(Int32 hr)
               at MS.Internal.Text.TextInterface.Font.AddFontFaceToCache()
               ---> System.IO.FileNotFoundException: Inner
               at System.Windows.Threading.ExceptionWrapper.InternalRealCall(Delegate callback, Object args, Int32 numArgs)
               at System.Windows.Threading.ExceptionWrapper.TryCatchWhen(Object source, Delegate callback, Object args, Int32 numArgs, Delegate catchHandler)

            2026-12-23 17:45:00  System.DllNotFoundException: Dll was not found.
               at __std_type_info_destroy_list(__type_info_node*)
               at __scrt_uninitialize_type_info()
               at _app_exit_callback()
               at <CrtImplementationDetails>.ModuleUninitializer.SingletonDomainUnload(Object source, EventArgs arguments)

            2026-12-23 17:50:00  System.InvalidOperationException: Real crash
               в NetZapret.Gui.MainWindow.Run()
               at System.Windows.Threading.ExceptionWrapper.TryCatchWhen(Object source, Delegate callback, Object args, Int32 numArgs, Delegate catchHandler)
            """;

        var findings = EngineErrors.ScanReport(null, null, [("gui.log", guiLog)], now);
        var crash = Assert.Single(findings);
        Assert.Equal("NZ-GUI-CRASH", crash.Code);
        Assert.Equal(2, crash.Count);

        const string exitNoiseOnly = """
            2026-12-23 17:45:00  System.DllNotFoundException: Dll was not found.
               at __std_type_info_destroy_list(__type_info_node*)
               at _app_exit_callback()
            """;
        Assert.Empty(EngineErrors.ScanReport(null, null, [("gui.log", exitNoiseOnly)], now));

        const string realDllMissing = """
            2026-12-23 17:46:00  System.DllNotFoundException: Unable to load DLL 'PresentationNative_cor3.dll'
               at NetZapret.Gui.App.OnStartup()
            """;
        var realFinding = Assert.Single(EngineErrors.ScanReport(null, null, [("gui.log", realDllMissing)], now));
        Assert.Equal("NZ-GUI-CRASH", realFinding.Code);
        Assert.Equal(1, realFinding.Count);
    }

    /// <summary>
    /// Отчёт NZ-D670AC (23.12): отказ исходящего соединения с <c>WSAEADDRNOTAVAIL (10049)</c>
    /// в журнале <c>sing-box</c> классифицируется как <c>NZ-SOCK-ADDR</c>.
    /// </summary>
    [Fact]
    public void OutboundWsaEaddrNotAvailIsClassifiedAsSockAddr()
    {
        const string sbLog =
            "[супервизор] === запуск DNS (PID 11920, 2026-12-23 22:20:00) ===\n"
            + "ERROR[0012] [3294712406 0ms] router: process DNS packet: dial tcp 77.88.8.8:443: connectex: "
            + "The requested address is not valid in its context.\n"
            + "ERROR[0013] [3294712407 0ms] router: process DNS packet: dial tcp 8.8.4.4:443: connectex: "
            + "Требуемый адрес для своего контекста неверен. (os error 10049)\n";

        var now = new DateTimeOffset(2026, 12, 23, 22, 25, 0, TimeSpan.FromHours(3));
        var findings = EngineErrors.ScanReport(null, null, [("sing-box.log", sbLog)], now);
        var finding = Assert.Single(findings);
        Assert.Equal("NZ-SOCK-ADDR", finding.Code);
        Assert.Equal(2, finding.Count);
        Assert.Contains("10049", finding.Title);

        var aux = EngineErrors.DiagnoseAuxService(
            TgWsProxyService.ServiceName,
            1,
            "TCP connect: The requested address is not valid in its context. (os error 10049)");
        Assert.NotNull(aux);
        Assert.Equal("NZ-SOCK-ADDR", aux!.Code);

        // Ошибка bind не является исходящим соединением.
        Assert.Null(EngineErrors.DiagnoseAuxService(
            TgWsProxyService.ServiceName,
            1,
            "cannot bind 127.0.0.1:1443: The requested address is not valid in its context. (os error 10049)"));
    }

    /// <summary>
    /// Отчёт NZ-9B362D (27.12): <c>sing-box 1.14</c> при заблокированном <c>runtime\engine-cache.db</c>
    /// падает с <c>start service: initialize cache-file: timeout</c>; также проверяем распознавание
    /// <c>NZ-PROC-STUCK</c> в журналах и увеличение окна мягкой остановки Wintun.
    /// </summary>
    [Fact]
    public void SingBoxCacheInitializeTimeoutAndKernelStuckProcessAreClassified()
    {
        var timeoutMatch = EngineErrors.DiagnoseSingBox(
            1,
            "FATAL[0009] start service: initialize cache-file: timeout");
        Assert.NotNull(timeoutMatch);
        Assert.Equal("NZ-SB-CACHE", timeoutMatch!.Code);
        Assert.Contains("timeout", timeoutMatch.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("engine-cache.db", timeoutMatch.Advice);
        Assert.Contains("Перезагрузка", timeoutMatch.Advice);
        Assert.False(timeoutMatch.Permanent);

        var otherCacheMatch = EngineErrors.DiagnoseSingBox(
            1,
            "FATAL[0000] start service: initialize cache-file: invalid database");
        Assert.NotNull(otherCacheMatch);
        Assert.Equal("NZ-SB-CACHE", otherCacheMatch!.Code);

        var (cacheTitle, cacheAdvice) = EngineErrors.DescribeKnownCode("NZ-SB-CACHE");
        Assert.False(string.IsNullOrWhiteSpace(cacheTitle));
        Assert.False(string.IsNullOrWhiteSpace(cacheAdvice));

        var (stuckTitle, stuckAdvice) = EngineErrors.DescribeKnownCode(EngineErrors.ProcessStuckInKernel);
        Assert.Contains("Kill", stuckTitle);
        Assert.Contains("Перезагрузка", stuckAdvice);

        var now = new DateTimeOffset(2026, 12, 27, 22, 5, 0, TimeSpan.FromHours(3));
        const string sbLog =
            "[супервизор] === запуск sing-box (PID 10316, 2026-12-27 21:59:28) ===\n"
            + "[супервизор 2026-12-27 22:00:16] [NZ-PROC-STUCK] процесс (PID 10316) пережил принудительное завершение (Kill) за 5 с\n"
            + "[супервизор] === запуск sing-box (PID 10292, 2026-12-27 22:00:19) ===\n"
            + "FATAL[0009] start service: initialize cache-file: timeout\n";
        const string supLog =
            "2026-12-27 22:00:29 sing-box: не запустился — процесс завершился с кодом 1: start service: initialize cache-file: timeout\n";

        var findings = EngineErrors.ScanReport(null, null, [("sing-box.log", sbLog), ("supervisor.log", supLog)], now);
        Assert.Contains(findings, f => f.Code == "NZ-SB-CACHE" && f.Count == 2);
        Assert.Contains(findings, f => f.Code == EngineErrors.ProcessStuckInKernel && f.Count == 1);

        Assert.True(SingBoxService.DefaultGentleStopTimeout >= TimeSpan.FromSeconds(8));
    }

    /// <summary>
    /// Отчёт NZ-9B362D (27.12): предупреждение <c>inbound/tun[tun-in]: open interface take too much time</c>
    /// распознаётся и попадает в объяснение <c>NZ-START-TIMEOUT</c>.
    /// </summary>
    [Fact]
    public void SingBoxSlowTunOpenReadinessTimeoutIsExplained()
    {
        Assert.True(SingBoxService.IsSlowTunOpenLine(
            "WARN[0010] inbound/tun[tun-in]: open interface take too much time to finish!"));
        Assert.False(SingBoxService.IsSlowTunOpenLine(
            "INFO[0001] inbound/tun[tun-in]: started at netzapret0"));

        var (alone, aloneLog) = SingBoxService.DescribeReadinessTimeout(
            9090,
            TimeSpan.FromSeconds(40),
            slowNetworkInit: false,
            foreignTunnels: [],
            slowTunOpen: true);
        Assert.Contains("Wintun: open interface", alone);
        Assert.Contains("Перезагрузка", alone);
        Assert.Contains("open interface", aloneLog);

        var (withForeign, _) = SingBoxService.DescribeReadinessTimeout(
            9090,
            TimeSpan.FromSeconds(40),
            slowNetworkInit: false,
            foreignTunnels: [new Diagnostics.OtherTunnel("AmneziaWG", "AmneziaWG Tunnel")],
            slowTunOpen: true);
        Assert.Contains("Wintun: open interface", withForeign);
        Assert.Contains("AmneziaWG", withForeign);
    }
}
